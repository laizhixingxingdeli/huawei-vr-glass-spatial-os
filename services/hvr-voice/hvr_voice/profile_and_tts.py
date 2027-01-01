#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Persistent User Profile Memory Store & Multi-Backend Neural TTS Engine (Local Kokoro / Edge / SAPI)."""

from __future__ import annotations

import asyncio
import base64
import collections
import io
import json
import os
import subprocess
import sys
import threading
import time
import wave
from pathlib import Path

from .audio_endpoints import clean_text_for_speech, decode_compressed_audio_to_wav_24k, wrap_pcm16_mono_to_wav
from .env_config import USER_PROFILE_PATH

try:
    import edge_tts
    HAS_EDGE_TTS = True
except Exception:
    edge_tts = None  # type: ignore
    HAS_EDGE_TTS = False

try:
    from .fd_models import LocalKokoroTtsWrapper, resolve_hvr_model_paths
    HAS_FULL_DUPLEX_ENGINE = True
except Exception as _fd_err:
    sys.stderr.write(f"[HVR-FD] Full-duplex model import warning: {_fd_err}\n")
    LocalKokoroTtsWrapper = None  # type: ignore
    resolve_hvr_model_paths = None  # type: ignore
    HAS_FULL_DUPLEX_ENGINE = False

class UserProfileStore:
    """Persistent cross-restart user habit & preference memory stored at config/hvr_user_profile.json."""

    def __init__(self, path: Path | None = None) -> None:
        self.path = path or USER_PROFILE_PATH
        self._lock = threading.Lock()
        self._prefs: dict[str, str] = {}
        self.load()

    def load(self) -> None:
        with self._lock:
            if not self.path.exists():
                self._prefs = {}
                return
            try:
                data = json.loads(self.path.read_text(encoding="utf-8-sig"))
                raw_prefs = data.get("preferences") if isinstance(data, dict) else {}
                if isinstance(raw_prefs, dict):
                    self._prefs = {
                        str(k).strip(): str(v).strip()
                        for k, v in raw_prefs.items()
                        if str(k).strip() and str(v).strip()
                    }
            except Exception as ex:
                sys.stderr.write(f"[HVR-PROFILE] Failed to load {self.path}: {ex}\n")

    def _save_locked(self) -> None:
        try:
            self.path.parent.mkdir(parents=True, exist_ok=True)
            payload = {
                "preferences": self._prefs,
                "updated_at": time.strftime("%Y-%m-%d %H:%M:%S"),
            }
            tmp = self.path.with_suffix(".tmp")
            tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
            tmp.replace(self.path)
        except Exception as ex:
            sys.stderr.write(f"[HVR-PROFILE] Failed to save {self.path}: {ex}\n")

    def get_all(self) -> dict[str, str]:
        with self._lock:
            return dict(self._prefs)

    def set_preference(self, key: str, value: str) -> None:
        k = (key or "").strip()[:48]
        v = (value or "").strip()[:160]
        if not k or not v:
            return
        with self._lock:
            self._prefs[k] = v
            if len(self._prefs) > 32:
                oldest = next(iter(self._prefs))
                self._prefs.pop(oldest, None)
            self._save_locked()

    def forget_preference(self, key: str) -> bool:
        k = (key or "").strip()
        if not k:
            return False
        with self._lock:
            if k.lower() in ("all", "*", "全部"):
                self._prefs.clear()
                self._save_locked()
                return True
            if k in self._prefs:
                self._prefs.pop(k, None)
                self._save_locked()
                return True
            # Fuzzy substring remove if user gave slightly different wording
            for existing in list(self._prefs.keys()):
                if k in existing or existing in k:
                    self._prefs.pop(existing, None)
                    self._save_locked()
                    return True
            return False


class TtsEngine:
    """
    High-Fidelity Low-Latency Neural TTS Engine:
    - Priority 1 (default): Offline Local Kokoro-82M-v1.1-zh on RTX 4070 SUPER CUDA (~100-400ms, 24kHz native, 0 network jitter!)
    - Priority 2: Microsoft Edge Neural TTS (zh-CN-XiaoxiaoNeural) cloud fallback
    - Priority 3: Windows SAPI offline emergency fallback
    Supports scene-adaptive speech delivery (gentler/crisper when cinema is playing) + LRU cache!
    """

    def __init__(self) -> None:
        self._cache_lock = threading.Lock()
        self._cache: dict[str, tuple[bytes, str]] = {}
        self.local_kokoro = None
        self.local_tts_ready = False
        self.local_tts_backend = "none"
        self.local_tts_device = "none"

    def load_local_tts(self) -> None:
        if not HAS_FULL_DUPLEX_ENGINE or LocalKokoroTtsWrapper is None or resolve_hvr_model_paths is None:
            return
        try:
            mpaths = resolve_hvr_model_paths()
            kdir = mpaths.get("kokoro_tts_dir")
            if kdir is None:
                return
            t0 = time.perf_counter()
            self.local_kokoro = LocalKokoroTtsWrapper(kdir, prefer_cuda=True)
            self.local_tts_ready = True
            self.local_tts_backend = f"local_kokoro:{self.local_kokoro.model_name}"
            self.local_tts_device = self.local_kokoro.device
            dt_ms = (time.perf_counter() - t0) * 1000.0
            sys.stdout.write(
                f"[HVR-TTS] Local High-Fidelity TTS ready: {self.local_tts_backend} "
                f"({self.local_tts_device}, {self.local_kokoro.num_speakers} speakers, 24kHz) in {dt_ms:.0f} ms\n"
            )
            sys.stdout.flush()
        except Exception as ex:
            sys.stderr.write(f"[HVR-TTS] Local Kokoro TTS init skipped ({ex}); Edge/SAPI fallback active\n")

    def synthesize_wav(
        self,
        text: str,
        voice: str = "zh-CN-XiaoxiaoNeural",
        rate: str = "+10%",
        provider: str = "local_kokoro",
        speaker_id: int = 52,
        speed: float = 1.16,
        scene_mode: str = "normal",
    ) -> tuple[bytes, str]:
        clean = clean_text_for_speech(text)
        if not clean:
            return b"", "empty"

        prov = (provider or "local_kokoro").strip().lower()
        eff_speed = float(speed) * (1.06 if scene_mode == "cinema_playing" else 1.0)
        eff_gain = 0.78 if scene_mode == "cinema_playing" else 1.0
        cache_key = f"{prov}|{speaker_id}|{eff_speed:.2f}|{eff_gain:.2f}|{voice}|{rate}|{clean}"
        with self._cache_lock:
            cached = self._cache.get(cache_key)
            if cached is not None:
                return cached

        # 1. Primary: Local High-Fidelity Kokoro v1.1-zh (100% offline, 24kHz native, CUDA ~100-400ms!)
        if prov in ("auto", "local_kokoro", "kokoro", "local") and self.local_kokoro is not None:
            try:
                raw_pcm = self.local_kokoro.synthesize_pcm16_24k(
                    clean, sid=int(speaker_id), speed=eff_speed, gain=eff_gain
                )
                if len(raw_pcm) > 400:
                    wav_bytes = wrap_pcm16_mono_to_wav(raw_pcm, 24000, pad_lead_ms=30)
                    backend_tag = f"local_kokoro:sid{int(speaker_id)}({self.local_kokoro.provider})"
                    self._store_cache(cache_key, wav_bytes, backend_tag)
                    return wav_bytes, backend_tag
            except Exception as ex:
                sys.stderr.write(f"[HVR-TTS] Local Kokoro synth failed ({ex}), falling back...\n")

        # 2. Secondary: Microsoft Edge Neural TTS (cloud)
        if HAS_EDGE_TTS and prov != "windows_sapi":
            eff_rate = "+16%" if (scene_mode == "cinema_playing" and rate == "+10%") else rate
            for attempt in range(2):
                try:
                    mp3_bytes = asyncio.run(
                        asyncio.wait_for(self._edge_tts_collect_mp3(clean, voice, eff_rate), timeout=6.5)
                    )
                    if mp3_bytes:
                        wav_bytes = decode_compressed_audio_to_wav_24k(mp3_bytes, 24000)
                        if len(wav_bytes) > 100:
                            self._store_cache(cache_key, wav_bytes, f"edge_neural:{voice}")
                            return wav_bytes, f"edge_neural:{voice}"
                except Exception as ex:
                    if attempt == 1:
                        sys.stderr.write(f"[HVR-TTS] Edge Neural TTS failed ({ex}), falling back to Windows SAPI...\n")

        # 3. Emergency Offline Fallback: Windows SAPI
        try:
            wav_bytes = self._windows_sapi_wav(clean)
            if len(wav_bytes) > 100:
                wav_24k = decode_compressed_audio_to_wav_24k(wav_bytes, 24000)
                final_wav = wav_24k if len(wav_24k) > 100 else wav_bytes
                self._store_cache(cache_key, final_wav, "windows_sapi")
                return final_wav, "windows_sapi"
        except Exception as ex:
            sys.stderr.write(f"[HVR-TTS] Windows SAPI fallback failed: {ex}\n")

        return b"", "failed"

    def synthesize_pcm16_24k(
        self,
        text: str,
        voice: str = "zh-CN-XiaoxiaoNeural",
        rate: str = "+10%",
        provider: str = "local_kokoro",
        speaker_id: int = 52,
        speed: float = 1.16,
        scene_mode: str = "normal",
    ) -> tuple[bytes, str]:
        """Synthesize gapless 24kHz signed 16-bit mono raw PCM bytes for zero-click streaming playback."""
        clean = clean_text_for_speech(text)
        if not clean:
            return b"", "empty"

        prov = (provider or "local_kokoro").strip().lower()
        eff_speed = float(speed) * (1.06 if scene_mode == "cinema_playing" else 1.0)
        eff_gain = 0.78 if scene_mode == "cinema_playing" else 1.0

        # Direct zero-overhead raw PCM path for local Kokoro (avoids extra WAV pack/unpack)
        if prov in ("auto", "local_kokoro", "kokoro", "local") and self.local_kokoro is not None:
            try:
                raw_pcm = self.local_kokoro.synthesize_pcm16_24k(
                    clean, sid=int(speaker_id), speed=eff_speed, gain=eff_gain
                )
                if len(raw_pcm) > 400:
                    return raw_pcm, f"local_kokoro:sid{int(speaker_id)}({self.local_kokoro.provider})"
            except Exception as ex:
                sys.stderr.write(f"[HVR-TTS] Local Kokoro PCM synth failed ({ex}), falling back...\n")

        wav_bytes, backend = self.synthesize_wav(
            clean,
            voice=voice,
            rate=rate,
            provider=provider,
            speaker_id=speaker_id,
            speed=speed,
            scene_mode=scene_mode,
        )
        if not wav_bytes or len(wav_bytes) <= 44:
            return b"", backend
        try:
            with wave.open(io.BytesIO(wav_bytes), "rb") as wf:
                raw_pcm = wf.readframes(wf.getnframes())
            return raw_pcm, backend
        except Exception:
            return wav_bytes[44:], backend

    def _store_cache(self, key: str, wav_bytes: bytes, backend: str) -> None:
        if len(wav_bytes) > 1_200_000:
            return
        with self._cache_lock:
            if len(self._cache) >= 64:
                oldest = next(iter(self._cache))
                self._cache.pop(oldest, None)
            self._cache[key] = (wav_bytes, backend)

    @staticmethod
    async def _edge_tts_collect_mp3(text: str, voice: str, rate: str) -> bytes:
        comm = edge_tts.Communicate(text=text, voice=voice or "zh-CN-XiaoxiaoNeural", rate=rate or "+10%")
        chunks: list[bytes] = []
        async for chunk in comm.stream():
            if chunk.get("type") == "audio" and chunk.get("data"):
                chunks.append(chunk["data"])
        return b"".join(chunks)

    @staticmethod
    def _windows_sapi_wav(text: str) -> bytes:
        b64_text = base64.b64encode(text.encode("utf-8")).decode("ascii")
        ps_cmd = (
            "Add-Type -AssemblyName System.Speech; "
            f"$t = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('{b64_text}')); "
            "$ms = New-Object System.IO.MemoryStream; "
            "$s = New-Object System.Speech.Synthesis.SpeechSynthesizer; "
            "$s.Rate = 1; "
            "$s.SetOutputToWaveStream($ms); "
            "$s.Speak($t); "
            "[System.Convert]::ToBase64String($ms.ToArray())"
        )
        creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000) if os.name == "nt" else 0
        proc = subprocess.run(
            ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", ps_cmd],
            capture_output=True,
            text=True,
            timeout=8,
            creationflags=creationflags,
        )
        if proc.returncode == 0 and proc.stdout.strip():
            return base64.b64decode(proc.stdout.strip())
        return b""


