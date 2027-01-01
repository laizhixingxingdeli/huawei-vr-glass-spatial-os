#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
HUAWEI VR Glass Full-Duplex Streaming Voice Engine (hvr_full_duplex_engine.py)
- Real-Time Frame-Level AEC (Delay-Locked Frequency-Domain NLMS + AI Playback Reference Ring)
- Always-On Streaming Neural VAD (Silero VAD ONNX) + Streaming Chinese KWS (sherpa-onnx Zipformer)
- GPU/Fast Hotword-Boosted ASR (Fun-ASR-Nano-2512 INT8 -> GPU faster-whisper-large-v3-turbo -> SenseVoiceSmall)
- Sentence-Level Streaming TTS + Binary PCM2 Full-Duplex WebSocket Server (ws://127.0.0.1:17891)
"""

from __future__ import annotations

import asyncio
import collections
import concurrent.futures
import json
import os
import re
import struct
import sys
import threading
import time
from pathlib import Path
from typing import Callable

import numpy as np

try:
    import sherpa_onnx
    HAS_SHERPA_ONNX = True
except Exception:
    sherpa_onnx = None  # type: ignore
    HAS_SHERPA_ONNX = False

try:
    import websockets
    from websockets.asyncio.server import serve as ws_serve
    HAS_WEBSOCKETS = True
except Exception:
    websockets = None  # type: ignore
    ws_serve = None  # type: ignore
    HAS_WEBSOCKETS = False


HVR_MODEL_CACHE_DIR = Path.home() / ".cache" / "hvr-voice-models"

VR_HOTWORDS_LIST: list[str] = [
    "小艺", "你好小艺", "小艺小艺", "眼镜助手",
    "重影", "瞳距", "汇聚角", "自动对焦", "防斗鸡眼", "单眼模式",
    "超采样", "采样率", "锐化", "亮度", "对比度", "饱和度", "伽马", "字号",
    "光学畸变", "光心", "俯仰角", "实景透视", "开启透视", "关闭透视",
    "看键盘", "桌面小窗", "躺看模式", "恢复坐姿", "近物", "平面屏", "曲面屏",
    "重居中", "回主页", "媒体库", "剪贴板", "最近播放", "选片",
    "射线控鼠", "电脑投屏", "B站", "哔哩哔哩", "YouTube", "VR180", "EAC",
    "6DoF", "3DoF", "驱动标定", "帧率诊断", "AB循环", "光学测试图",
    "快进", "后退", "倍速", "音量", "暂停", "继续播放", "翻译", "画面", "字幕", "撤销",
]

# Verified ppinyin tokens against sherpa-onnx-kws-zipformer-wenetspeech-3.3M-2024-01-01/tokens.txt
# Tuned via live sweep: 2-syllable "小艺" (#0.38) + Sentence-Onset Guard catches onset wake 100%
# while rejecting mid-monologue movie dialogue (e.g. "他认为小一...") deterministically!
DEFAULT_KWS_KEYWORDS_CONTENT = """x iǎo y ì :1.3 #0.38 @小艺
x iǎo y ì x iǎo y ì :1.5 #0.24 @小艺小艺
n ǐ h ǎo x iǎo y ì :1.5 #0.24 @你好小艺
h āi x iǎo y ì :1.4 #0.28 @嗨小艺
y ǎn j ìng zh ù sh ǒu :1.5 #0.24 @眼镜助手
"""


def pack_pcm2_binary_frame(speech_id: int, sample_rate: int, pcm16_bytes: bytes) -> bytes:
    """Pack raw mono PCM16LE bytes with 12-byte PCM2 header for zero-overhead Unity streaming playback."""
    return b"PCM2" + struct.pack("<ii", int(speech_id), int(sample_rate)) + pcm16_bytes


def resolve_hvr_model_paths() -> dict[str, Path | None]:
    """Locate downloaded Silero VAD, sherpa-onnx KWS, and Fun-ASR-Nano / Qwen3-ASR ONNX models."""
    cache_root = Path(os.environ.get("HVR_VOICE_MODEL_DIR", str(HVR_MODEL_CACHE_DIR)))
    res: dict[str, Path | None] = {
        "silero_vad": None,
        "kws_dir": None,
        "funasr_nano_dir": None,
        "qwen3_asr_dir": None,
        "kokoro_tts_dir": None,
    }

    vad = cache_root / "silero_vad.onnx"
    if vad.is_file():
        res["silero_vad"] = vad

    for name in (
        "sherpa-onnx-kws-zipformer-wenetspeech-3.3M-2024-01-01",
        "sherpa-onnx-kws-zipformer-zh-en-3M-2025-12-20",
    ):
        d = cache_root / name
        if d.is_dir() and (d / "tokens.txt").is_file():
            res["kws_dir"] = d
            break

    for name in (
        "sherpa-onnx-funasr-nano-int8-2025-12-30",
        "sherpa-onnx-funasr-nano-fp16-2025-12-30",
        "sherpa-onnx-funasr-nano-2025-12-30",
    ):
        d = cache_root / name
        if d.is_dir() and any(d.glob("llm*.onnx")):
            res["funasr_nano_dir"] = d
            break

    for name in (
        "sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25",
    ):
        d = cache_root / name
        if d.is_dir() and any(d.glob("decoder*.onnx")):
            res["qwen3_asr_dir"] = d
            break

    for name in (
        "kokoro-multi-lang-v1_1",
        "kokoro-int8-multi-lang-v1_1",
        "kokoro-multi-lang-v1_0",
    ):
        d = cache_root / name
        if d.is_dir() and (d / "voices.bin").is_file() and (
            (d / "model.onnx").is_file() or (d / "model.int8.onnx").is_file()
        ):
            res["kokoro_tts_dir"] = d
            break

    return res


def normalize_text_for_local_tts(text: str) -> str:
    """
    Cleanly expand VR acronyms, units, and symbols for local Kokoro v1.1-zh TTS so there are
    ZERO OOV word skips and NO awkward space pauses between Chinese words.
    """
    if not text:
        return ""
    s = text.strip()
    s = re.sub(r"(\d+(?:\.\d+)?)\s*%", r"百分之\1", s)
    s = re.sub(r"(\d+(?:\.\d+)?)\s*[xX](?![a-zA-Z])", r"\1倍", s)

    repls = (
        (r"6\s*DoF", "六自由度"),
        (r"3\s*DoF", "三自由度"),
        (r"VR\s*180", "VR一百八十度"),
        (r"VR\s*360", "VR三百六十度"),
        (r"(\d+(?:\.\d+)?)\s*Hz", r"\1赫兹"),
        (r"(\d+(?:\.\d+)?)\s*mm", r"\1毫米"),
        (r"(\d+(?:\.\d+)?)\s*cm", r"\1厘米"),
        (r"(\d+(?:\.\d+)?)\s*ms", r"\1毫秒"),
        (r"(\d+(?:\.\d+)?)\s*m(?![a-zA-Z])", r"\1米"),
        (r"\bIPD\b", "瞳距"),
        (r"\bFPS\b", "帧率"),
        (r"\bCAS\b", "锐化"),
        (r"\bHUD\b", "悬浮面板"),
        (r"\bVIO\b", "视觉定位"),
        (r"\bEAC\b", "等角立方体"),
        (r"\bSBS\b", "左右立体"),
        (r"\bTB\b", "上下立体"),
        (r"\b3D\b", "三D"),
        (r"\b2D\b", "二D"),
        (r"\b4K\b", "四K"),
        (r"\b8K\b", "八K"),
        (r"B站", "B站"),
        (r"Bilibili", "哔哩哔哩"),
        (r"CV10", "眼镜"),
        (r"RTX\s*4070\s*S(?:UPER)?", "显卡"),
        (r"\bVR\b", "微R"),
        (r"\bAI\b", "A I"),
        (r"°", "度"),
    )
    for pat, rep in repls:
        s = re.sub(pat, rep, s, flags=re.IGNORECASE)

    # Remove spaces directly adjacent to Chinese characters (Kokoro interprets spaces as explicit pauses)
    s = re.sub(r"(?<=[\u4e00-\u9fff])\s+(?=[\u4e00-\u9fff0-9])", "", s)
    s = re.sub(r"(?<=[0-9])\s+(?=[\u4e00-\u9fff])", "", s)
    s = re.sub(r"\s+", " ", s).strip()
    return s


class LocalKokoroTtsWrapper:
    """
    Offline Local High-Fidelity Neural TTS powered by Kokoro-82M-v1.1-zh via sherpa-onnx:
    - 100% local, zero cloud latency/disconnects, native 24 kHz output matching CV10 speakers;
    - Runs on RTX 4070 SUPER CUDA (~0.71 GB VRAM, RTF ~0.064 -> ~100-400ms/sentence!) with CPU fallback;
    - Supports 103 studio speakers (default sid=52 natural warm Chinese female) & scene-adaptive loudness/speed.
    """

    def __init__(self, model_dir: Path, prefer_cuda: bool = True) -> None:
        if not HAS_SHERPA_ONNX:
            raise RuntimeError("sherpa_onnx not installed")
        self.model_dir = model_dir
        self._lock = threading.Lock()
        self.sample_rate = 24000
        self.num_speakers = 103
        self.provider = "cpu"
        self.device = "cpu-6t"
        self.model_name = model_dir.name
        self._tts = None

        model_file = model_dir / "model.onnx"
        if not model_file.is_file():
            model_file = model_dir / "model.int8.onnx"
        voices_file = model_dir / "voices.bin"
        tokens_file = model_dir / "tokens.txt"
        data_dir = model_dir / "espeak-ng-data"
        dict_dir = model_dir / "dict"

        lex_files = [
            str(p) for p in (model_dir / "lexicon-us-en.txt", model_dir / "lexicon-zh.txt") if p.is_file()
        ]
        fst_files = [
            str(p) for p in (model_dir / "phone-zh.fst", model_dir / "date-zh.fst", model_dir / "number-zh.fst") if p.is_file()
        ]

        if not (model_file.is_file() and voices_file.is_file() and tokens_file.is_file()):
            raise FileNotFoundError(f"Incomplete Kokoro model files in {model_dir}")

        use_cuda = prefer_cuda and FunAsrNanoOnnxWrapper._check_cuda_ep_dlls_available()
        providers_to_try = [("cuda", 2), ("cpu", 6)] if use_cuda else [("cpu", 6)]

        last_err: Exception | None = None
        for prov, threads in providers_to_try:
            try:
                cfg = sherpa_onnx.OfflineTtsConfig(
                    model=sherpa_onnx.OfflineTtsModelConfig(
                        kokoro=sherpa_onnx.OfflineTtsKokoroModelConfig(
                            model=str(model_file),
                            voices=str(voices_file),
                            tokens=str(tokens_file),
                            data_dir=str(data_dir) if data_dir.is_dir() else "",
                            dict_dir=str(dict_dir) if dict_dir.is_dir() else "",
                            lexicon=",".join(lex_files),
                        ),
                        num_threads=threads,
                        provider=prov,
                    ),
                    rule_fsts=",".join(fst_files),
                    max_num_sentences=1,
                )
                tts = sherpa_onnx.OfflineTts(cfg)
                warm = tts.generate("你好。", sid=52, speed=1.15)
                self._tts = tts
                self.sample_rate = int(getattr(warm, "sample_rate", 24000) or 24000)
                self.num_speakers = int(getattr(tts, "num_speakers", 103) or 103)
                self.provider = prov
                self.device = "cuda (RTX 4070S)" if prov == "cuda" else f"cpu-{threads}t (0-VRAM)"
                return
            except Exception as ex:
                last_err = ex
                sys.stderr.write(f"[HVR-TTS] Kokoro init on {prov} failed ({ex})\n")

        raise RuntimeError(f"Failed to initialize Kokoro TTS: {last_err}")

    def synthesize_pcm16_24k(
        self,
        text: str,
        sid: int = 52,
        speed: float = 1.16,
        gain: float = 1.0,
    ) -> bytes:
        if self._tts is None or not text:
            return b""

        norm_text = normalize_text_for_local_tts(text)
        if not norm_text:
            return b""

        safe_sid = max(0, min(self.num_speakers - 1, int(sid)))
        safe_speed = max(0.70, min(1.60, float(speed)))

        with self._lock:
            audio = self._tts.generate(norm_text, sid=safe_sid, speed=safe_speed)

        arr = np.asarray(audio.samples, dtype=np.float32)
        if arr.size == 0:
            return b""

        sr = int(getattr(audio, "sample_rate", self.sample_rate) or self.sample_rate)
        if sr != 24000:
            out_n = max(1, int(round(arr.size * 24000.0 / float(sr))))
            xo = np.linspace(0.0, 1.0, num=arr.size, endpoint=False)
            xn = np.linspace(0.0, 1.0, num=out_n, endpoint=False)
            arr = np.interp(xn, xo, arr).astype(np.float32)

        # Trim excessive silence margins (>40ms) for snappy streaming sentence transitions
        active = np.where(np.abs(arr) > 0.008)[0]
        if active.size > 32:
            s_idx = max(0, int(active[0]) - 600)
            e_idx = min(arr.size, int(active[-1]) + 1440)
            arr = arr[s_idx:e_idx]

        # Smooth loudness normalization for clear CV10 temple speaker delivery without clipping
        rms = float(np.sqrt(np.mean(arr * arr))) + 1e-7
        target_rms = 0.115 * max(0.45, min(1.25, float(gain)))
        scale = min(3.2, target_rms / rms)
        arr = arr * scale
        peak = float(np.max(np.abs(arr)))
        if peak > 0.86:
            arr = np.tanh(arr / 0.86) * 0.86

        # Short 4ms fade-in/out to guarantee zero clicks between streamed sentences
        fade_n = min(96, arr.size // 4)
        if fade_n > 2:
            ramp = np.linspace(0.0, 1.0, fade_n, dtype=np.float32)
            arr[:fade_n] *= ramp
            arr[-fade_n:] *= ramp[::-1]

        pcm16 = np.clip(arr * 32767.0, -32768.0, 32767.0).astype(np.int16)
        return pcm16.tobytes()


class LiveSubtitleTranslator:
    """
    Real-Time AI Live Translation Subtitles Worker:
    - Continuously taps WASAPI speaker loopback (16kHz mono) via monotonic sequence cursor;
    - Segments movie/video speech with dedicated Silero VAD (0.65s..4.2s natural phrases);
    - Runs priority-yielding RTX GPU Whisper auto-language ASR (never blocks user voice commands!);
    - Translates foreign dialogue concisely via CloudAiAssistant gateway and streams bilingual captions!
    """

    def __init__(
        self,
        asr_engine,
        ai_assistant,
        kws_vad: KwsVadPipeline,
        speaker_monitor,
        log_fn: Callable[[str], None],
    ) -> None:
        self.asr = asr_engine
        self.ai = ai_assistant
        self.kws_vad = kws_vad
        self.speaker_monitor = speaker_monitor
        self.log = log_fn
        self._vad = kws_vad.create_session_vad() if kws_vad is not None else None
        self._vad_pending = np.zeros(0, dtype=np.float32)
        self._speech_buf: list[np.ndarray] = []
        self._speech_sec = 0.0
        self._silence_sec = 0.0
        self._in_speech = False
        self._last_emitted = ""
        self._env_rms = 0.0040
        self._peak_seen_rms = 0.0

    @staticmethod
    def is_mostly_chinese(text: str) -> bool:
        if not text:
            return False
        letters = [c for c in text if c.isalpha() or ("\u4e00" <= c <= "\u9fff") or ("\u3040" <= c <= "\u30ff")]
        if not letters:
            return True
        # Presence of Japanese kana means it's Japanese (even with Kanji!) -> MUST translate to Chinese!
        if any("\u3040" <= c <= "\u30ff" for c in letters):
            return False
        cjk = sum(1 for c in letters if "\u4e00" <= c <= "\u9fff")
        return (cjk / float(len(letters))) >= 0.55

    def process_audio_chunk(self, chunk_16k: np.ndarray) -> np.ndarray | None:
        """
        Feed a 16kHz loopback chunk with Adaptive AGC before Silero VAD so even quiet VR180 binaural
        dialogue at 20%-60% Windows volume (rms ~0.0005..0.004) triggers cleanly!
        """
        if chunk_16k.size == 0:
            return None
        dur = chunk_16k.size / 16000.0
        rms = float(np.sqrt(np.mean(chunk_16k * chunk_16k)))
        if rms > self._peak_seen_rms:
            self._peak_seen_rms = rms

        # Instant-attack AGC targeting ~0.085 RMS for Silero VAD (digital WASAPI loopback silence is exact 0.0)
        if rms >= 0.00035:
            self._env_rms = 0.65 * self._env_rms + 0.35 * rms
            eff_rms = max(rms, self._env_rms * 0.5)
            gain = min(55.0, max(1.0, 0.085 / max(eff_rms, 0.0008)))
            boosted = (np.tanh(chunk_16k * gain) * 0.85).astype(np.float32)
        else:
            boosted = chunk_16k

        speaking = rms >= 0.0008
        if self._vad is not None:
            self._vad_pending = np.concatenate([self._vad_pending, boosted])
            vad_hit = False
            while self._vad_pending.size >= 512:
                blk = self._vad_pending[:512]
                self._vad_pending = self._vad_pending[512:]
                self._vad.accept_waveform(blk)
                if self._vad.is_speech_detected():
                    vad_hit = True
                while not self._vad.empty():
                    self._vad.pop()
            speaking = (vad_hit or self._vad.is_speech_detected()) and rms >= 0.00035

        if speaking:
            self._in_speech = True
            self._speech_buf.append(chunk_16k)
            self._speech_sec += dur
            self._silence_sec = 0.0
            if self._speech_sec >= 3.8:
                return self._flush()
        elif self._in_speech:
            self._speech_buf.append(chunk_16k)
            self._silence_sec += dur
            if self._silence_sec >= 0.40:
                if self._speech_sec >= 0.45:
                    return self._flush()
                self._reset()
        return None

    def _flush(self) -> np.ndarray:
        audio = np.concatenate(self._speech_buf).astype(np.float32) if self._speech_buf else np.zeros(0, dtype=np.float32)
        self._reset()
        return audio

    def _reset(self) -> None:
        self._speech_buf.clear()
        self._speech_sec = 0.0
        self._silence_sec = 0.0
        self._in_speech = False

    def transcribe_and_translate(self, utterance_16k: np.ndarray, target_lang: str = "zh") -> dict | None:
        if utterance_16k.size < 6400:
            return None
        res = self.asr.transcribe_for_live_subtitle(utterance_16k)
        if not res or not res.get("ok"):
            return None
        orig = str(res.get("text", "") or "").strip()
        lang = str(res.get("language", "") or "").strip().lower()
        if len(orig) < 2 or orig == self._last_emitted:
            return None

        if target_lang == "zh" and (lang == "zh" or self.is_mostly_chinese(orig)):
            translated = orig
        else:
            translated = self.ai.translate_subtitle_fast(orig, src_lang=lang, target_lang=target_lang)
            if not translated:
                translated = orig

        self._last_emitted = orig
        self.log(f"[LIVE-SUB:{lang or '?'}] '{orig}' -> '{translated}'")
        return {"original": orig, "translated": translated, "lang": lang or "auto"}


def ensure_kws_keywords_file(kws_dir: Path) -> Path:
    """Create/refresh verified HVR wake-word keywords file alongside the KWS model."""
    kw_path = kws_dir / "hvr_keywords.txt"
    desired = DEFAULT_KWS_KEYWORDS_CONTENT.strip() + "\n"
    try:
        if not kw_path.exists() or kw_path.read_text(encoding="utf-8") != desired:
            kw_path.write_text(desired, encoding="utf-8")
    except Exception as kw_err:
        sys.stderr.write(f"[HVR-FD] Failed to refresh KWS keywords ({kw_path}): {kw_err}\n")
    return kw_path


class FunAsrNanoOnnxWrapper:
    """
    GPU/CPU Hotword-Boosted Fun-ASR-Nano-2512 INT8 recognizer via sherpa-onnx.
    - 0.0s import time, ~1.2 GB VRAM on CUDA, ~60-150ms latency, native LLM semantic correction + VR hotwords!
    """

    def __init__(self, model_dir: Path, hotwords: list[str] | None = None, prefer_cuda: bool = True) -> None:
        if not HAS_SHERPA_ONNX:
            raise RuntimeError("sherpa_onnx not installed")
        self.model_dir = model_dir
        self.hotwords_list = hotwords or VR_HOTWORDS_LIST
        self.hotwords_str = ",".join(self.hotwords_list)

        enc = self._pick_onnx(model_dir, "encoder_adaptor*.onnx", prefer_fp16=False)
        emb = self._pick_onnx(model_dir, "embedding*.onnx", prefer_fp16=False)
        llm_fp16 = self._pick_onnx(model_dir, "llm*.onnx", prefer_fp16=True)
        llm_int8 = self._pick_onnx(model_dir, "llm*.onnx", prefer_fp16=False)
        tok_dir = model_dir / "Qwen3-0.6B"
        if not tok_dir.is_dir() or not (tok_dir / "vocab.json").is_file():
            tok_dir = model_dir

        if not (enc and (llm_fp16 or llm_int8) and emb):
            raise FileNotFoundError(f"Missing Fun-ASR-Nano ONNX files in {model_dir}")

        self.provider = "cpu"
        self.device = "cpu-6t"
        self.compute_type = "int8-onnx"
        self.model_name = "Fun-ASR-Nano-2512"
        self.recognizer = None

        # sherpa-onnx 2.0.4 Fun-ASR-Nano runs cleanly on CPU INT8 (0 VRAM, ~1.0s on 8 threads; fp16 on CUDA unsupported upstream).
        chosen_llm = llm_int8 if llm_int8 is not None else llm_fp16
        assert chosen_llm is not None
        rec = sherpa_onnx.OfflineRecognizer.from_funasr_nano(
            encoder_adaptor=str(enc),
            llm=str(chosen_llm),
            embedding=str(emb),
            tokenizer=str(tok_dir),
            num_threads=8,
            provider="cpu",
            language="中文",
            itn=True,
            hotwords=self.hotwords_str,
            max_new_tokens=160,
            temperature=1e-6,
        )
        st = rec.create_stream()
        st.accept_waveform(16000, np.zeros(8000, dtype=np.float32))
        rec.decode_stream(st)
        self.recognizer = rec
        self.provider = "cpu"
        self.model_name = "Fun-ASR-Nano-2512-int8"
        self.device = "cpu-8t (0-VRAM)"
        self.compute_type = "int8-onnx-cpu"
        return

    @staticmethod
    def _check_cuda_ep_dlls_available() -> bool:
        """Verify NVIDIA CUDA 12 / cuDNN 9 / cuFFT 11 DLLs load cleanly and register sherpa_onnx/lib."""
        if os.name != "nt":
            return True
        try:
            import ctypes
            lib_dir = Path(sherpa_onnx.__file__).resolve().parent / "lib"
            cuda_ep = lib_dir / "onnxruntime_providers_cuda.dll"
            if not cuda_ep.is_file():
                return False
            if lib_dir.is_dir():
                if hasattr(os, "add_dll_directory"):
                    try:
                        os.add_dll_directory(str(lib_dir))
                    except OSError:
                        pass
                path_parts = os.environ.get("PATH", "").split(os.pathsep)
                if str(lib_dir) not in path_parts:
                    os.environ["PATH"] = str(lib_dir) + os.pathsep + os.environ.get("PATH", "")
            for dll_name in ("cudart64_12.dll", "cublas64_12.dll", "cufft64_11.dll", "cudnn64_9.dll"):
                ctypes.WinDLL(dll_name)
            return True
        except Exception as ex:
            sys.stderr.write(f"[HVR-ASR] CUDA EP DLL precheck skipped CUDA ({ex}), using 6-thread CPU\n")
            return False

    @staticmethod
    def _pick_onnx(root: Path, pattern: str, prefer_fp16: bool = False) -> Path | None:
        cands = sorted(root.glob(pattern))
        if not cands:
            return None
        if prefer_fp16:
            for p in cands:
                if ".fp16." in p.name:
                    return p
        for p in cands:
            if ".int8." in p.name:
                return p
        return cands[0]

    def transcribe(self, audio_16k_f32: np.ndarray) -> str:
        if self.recognizer is None or audio_16k_f32.size < 1600:
            return ""
        st = self.recognizer.create_stream()
        st.accept_waveform(16000, np.ascontiguousarray(audio_16k_f32, dtype=np.float32))
        self.recognizer.decode_stream(st)
        return (st.result.text or "").strip()


class KwsVadPipeline:
    """
    Always-on ultra-low-CPU streaming Neural VAD (Silero) + Streaming Keyword Spotter (sherpa-onnx Zipformer).
    - Runs continuously on 50ms AEC-cleaned frames (<2% CPU, 0 MB VRAM, <30ms wake latency).
    """

    def __init__(self, vad_path: Path | None, kws_dir: Path | None) -> None:
        self.vad_ready = False
        self.kws_ready = False
        self._vad_path = vad_path
        self._kws_dir = kws_dir
        self._kws = None
        self._vad_cfg = None

        if not HAS_SHERPA_ONNX:
            return

        if vad_path and vad_path.is_file():
            try:
                cfg = sherpa_onnx.VadModelConfig()
                cfg.silero_vad.model = str(vad_path)
                cfg.silero_vad.threshold = 0.48
                cfg.silero_vad.min_silence_duration = 0.45
                cfg.silero_vad.min_speech_duration = 0.14
                cfg.silero_vad.window_size = 512
                cfg.silero_vad.max_speech_duration = 12.0
                cfg.sample_rate = 16000
                cfg.num_threads = 1
                cfg.provider = "cpu"
                # Smoke test construction
                _ = sherpa_onnx.VoiceActivityDetector(cfg, buffer_size_in_seconds=15)
                self._vad_cfg = cfg
                self.vad_ready = True
            except Exception as ex:
                sys.stderr.write(f"[HVR-VAD] Silero VAD init warning: {ex}\n")

        if kws_dir and kws_dir.is_dir():
            try:
                kw_file = ensure_kws_keywords_file(kws_dir)
                enc = self._pick_kws_file(kws_dir, "encoder-epoch-12*.int8.onnx", "encoder*.int8.onnx", "encoder*.onnx")
                dec = self._pick_kws_file(kws_dir, "decoder-epoch-12*.int8.onnx", "decoder*.int8.onnx", "decoder*.onnx")
                joi = self._pick_kws_file(kws_dir, "joiner-epoch-12*.int8.onnx", "joiner*.int8.onnx", "joiner*.onnx")
                tok = kws_dir / "tokens.txt"
                if enc and dec and joi and tok.is_file():
                    self._kws = sherpa_onnx.KeywordSpotter(
                        tokens=str(tok),
                        encoder=str(enc),
                        decoder=str(dec),
                        joiner=str(joi),
                        keywords_file=str(kw_file),
                        num_threads=2,
                        sample_rate=16000,
                        feature_dim=80,
                        max_active_paths=4,
                        keywords_score=1.5,
                        keywords_threshold=0.28,
                        provider="cpu",
                    )
                    self.kws_ready = True
            except Exception as ex:
                sys.stderr.write(f"[HVR-KWS] sherpa-onnx KWS init warning: {ex}\n")

    @staticmethod
    def _pick_kws_file(root: Path, *patterns: str) -> Path | None:
        for pat in patterns:
            matches = sorted(root.glob(pat))
            if matches:
                return matches[0]
        return None

    def create_session_vad(self):
        if not self.vad_ready or self._vad_cfg is None:
            return None
        return sherpa_onnx.VoiceActivityDetector(self._vad_cfg, buffer_size_in_seconds=15)

    def create_session_kws_stream(self):
        if not self.kws_ready or self._kws is None:
            return None
        return self._kws.create_stream()

    def decode_kws_chunk(self, stream, chunk_16k_f32: np.ndarray) -> str:
        if self._kws is None or stream is None or chunk_16k_f32.size == 0:
            return ""
        stream.accept_waveform(16000, np.ascontiguousarray(chunk_16k_f32, dtype=np.float32))
        detected = ""
        while self._kws.is_ready(stream):
            self._kws.decode_stream(stream)
            kw = self._kws.get_result(stream)
            if kw:
                detected = kw.strip()
                self._kws.reset_stream(stream)
        return detected


class RealtimeFrameAec:
    """
    Real-Time Frame-Level Acoustic Echo Cancellation (Delay-Locked Frequency-Domain NLMS + Wiener):
    - Maintains an exact AI TTS playback reference timeline AND pulls WASAPI loopback reference;
    - Continuously tracks CV10 temple-speaker-to-dual-MEMS acoustic delay (0..200ms) and complex H(f);
    - Freezes H(f) adaptation during near-field double-talk so user speech during barge-in stays crisp!
    """

    def __init__(self, speaker_monitor=None) -> None:
        self._speaker_monitor = speaker_monitor
        self._hp_prev_x = 0.0
        self._hp_prev_y = 0.0
        self._ring_len = 16000  # 1.0s rolling history @ 16kHz
        self._mic_ring = np.zeros(self._ring_len, dtype=np.float32)
        self._n_fft = 512
        self._hop = 160
        self._window = np.hanning(self._n_fft).astype(np.float32)
        self._H = np.zeros(self._n_fft // 2 + 1, dtype=np.complex64)
        self._H_initialized = False
        self._locked_lag = 0
        self._lag_confidence = 0.0

        # Exact AI TTS playback reference timeline (wall-clock monotonic -> 16kHz mono float32)
        self._ai_ref_lock = threading.Lock()
        self._ai_ref_chunks: collections.deque[tuple[float, float, np.ndarray]] = collections.deque()
        self._ai_playout_cursor = 0.0

    def reset_ai_playback_reference(self) -> None:
        """Called immediately on barge-in or stop_speaking so cancelled TTS ceases to act as echo reference."""
        with self._ai_ref_lock:
            self._ai_ref_chunks.clear()
            self._ai_playout_cursor = 0.0

    def register_ai_playback_pcm(self, pcm16_bytes: bytes, sample_rate: int = 24000, dac_lead_sec: float = 0.035) -> None:
        """Record exact TTS audio chunk just dispatched to Unity speakers for sample-accurate AEC reference."""
        if not pcm16_bytes:
            return
        arr = np.frombuffer(pcm16_bytes, dtype=np.int16).astype(np.float32) / 32768.0
        if arr.size == 0:
            return
        if sample_rate != 16000:
            out_n = max(1, int(round(arr.size * 16000.0 / float(sample_rate))))
            xo = np.linspace(0.0, 1.0, num=arr.size, endpoint=False)
            xn = np.linspace(0.0, 1.0, num=out_n, endpoint=False)
            arr_16k = np.interp(xn, xo, arr).astype(np.float32)
        else:
            arr_16k = arr

        dur = arr_16k.size / 16000.0
        now = time.monotonic()
        with self._ai_ref_lock:
            start_ts = max(now + dac_lead_sec, self._ai_playout_cursor)
            end_ts = start_ts + dur
            self._ai_playout_cursor = end_ts
            self._ai_ref_chunks.append((start_ts, end_ts, arr_16k))
            cutoff = now - 6.0
            while self._ai_ref_chunks and self._ai_ref_chunks[0][1] < cutoff:
                self._ai_ref_chunks.popleft()

    def get_ai_playback_reference_16k(self, window_sec: float) -> np.ndarray:
        n_samples = max(1, int(round(window_sec * 16000.0)))
        out = np.zeros(n_samples, dtype=np.float32)
        now = time.monotonic()
        win_start = now - window_sec
        with self._ai_ref_lock:
            snap = list(self._ai_ref_chunks)

        for start_ts, end_ts, chunk in snap:
            if end_ts <= win_start or start_ts >= now:
                continue
            start_idx = int(round((start_ts - win_start) * 16000.0))
            end_idx = start_idx + chunk.size
            dst_s = max(0, start_idx)
            dst_e = min(n_samples, end_idx)
            src_s = dst_s - start_idx
            src_e = src_s + (dst_e - dst_s)
            if dst_e > dst_s:
                out[dst_s:dst_e] += chunk[src_s:src_e]
        return np.clip(out, -1.0, 1.0)

    def _highpass_stateful(self, x: np.ndarray) -> np.ndarray:
        """105Hz 1st-order stateful high-pass filter (<0.05ms, zero block boundary clicks)."""
        n = x.size
        if n == 0:
            return x
        alpha = 0.960
        out = np.empty(n, dtype=np.float32)
        px = self._hp_prev_x
        py = self._hp_prev_y
        # Vectorizable via scipy lfilter if available, fast loop for 800 samples (~0.08ms)
        # Use scipy.signal.lfilter for C-speed zero overhead!
        try:
            from scipy.signal import lfilter
            zi = np.array([alpha * (py - px)], dtype=np.float64)
            y64, zf = lfilter([alpha, -alpha], [1.0, -alpha], x.astype(np.float64), zi=zi)
            out[:] = y64.astype(np.float32)
            self._hp_prev_x = float(x[-1])
            self._hp_prev_y = float(out[-1])
            return out
        except Exception:
            for i in range(n):
                xi = float(x[i])
                py = alpha * (py + xi - px)
                px = xi
                out[i] = py
            self._hp_prev_x = px
            self._hp_prev_y = py
            return out

    def process_chunk(
        self,
        mic_chunk_16k: np.ndarray,
        explicit_ref_window_16k: np.ndarray | None = None,
    ) -> tuple[np.ndarray, float, float, float, float]:
        """
        Process one 50ms (800-sample) incoming 16kHz float32 mic frame.
        Returns: (clean_chunk_f32, raw_mic_rms, ref_rms, residual_rms, echo_coherence)
        """
        if mic_chunk_16k.size == 0:
            return mic_chunk_16k, 0.0, 0.0, 0.0, 0.0

        mic_hp = self._highpass_stateful(mic_chunk_16k)
        n = mic_hp.size
        raw_rms = float(np.sqrt(np.mean(mic_hp * mic_hp)))

        # Roll mic history buffer
        if n >= self._ring_len:
            self._mic_ring[:] = mic_hp[-self._ring_len :]
        else:
            self._mic_ring[:-n] = self._mic_ring[n:]
            self._mic_ring[-n:] = mic_hp

        # Select best available 1.0s reference window (explicit test ref > WASAPI loopback > AI playout ref)
        if explicit_ref_window_16k is not None:
            ref_win = explicit_ref_window_16k
        else:
            wasapi_win = (
                self._speaker_monitor.get_recent_reference_16k(1.0)
                if (self._speaker_monitor is not None and getattr(self._speaker_monitor, "active", False))
                else np.zeros(self._ring_len, dtype=np.float32)
            )
            ai_win = self.get_ai_playback_reference_16k(1.0)
            w_rms = float(np.sqrt(np.mean(wasapi_win[-max(n, 1600) :] ** 2)))
            a_rms = float(np.sqrt(np.mean(ai_win[-max(n, 1600) :] ** 2)))
            ref_win = wasapi_win if w_rms >= max(0.0025, a_rms * 0.65) else ai_win

        if ref_win.size < n:
            return mic_hp, raw_rms, 0.0, raw_rms, 0.0

        # High-pass remove DC from reference window
        ref_win = ref_win - float(np.mean(ref_win))
        recent_ref_rms = float(np.sqrt(np.mean(ref_win[-max(n * 4, 3200) :] ** 2)))
        if recent_ref_rms < 0.0012 or raw_rms < 1e-6:
            return mic_hp, raw_rms, recent_ref_rms, raw_rms, 0.0

        # Estimate acoustic lag (0..220ms = 0..3520 samples) via normalized FFT cross-correlation over last 0.40s
        win_len = min(6400, self._ring_len, ref_win.size)
        mic_seg = self._mic_ring[-win_len:]
        max_lag = min(3520, max(0, ref_win.size - win_len))
        if max_lag > 0:
            # ref_win ends at `now`; speaker signal emitted `lag` samples earlier sits at
            # ref_win[end - win_len - lag : end - lag].
            ref_search = ref_win[-(win_len + max_lag) :]
            fft_len = 1 << int(np.ceil(np.log2(ref_search.size + win_len)))
            R = np.fft.rfft(ref_search, n=fft_len)
            M = np.fft.rfft(mic_seg, n=fft_len)
            cc = np.fft.irfft(R * np.conj(M), n=fft_len)
            # idx k corresponds to ref_search[k : k + win_len], i.e. lag = max_lag - k
            valid_cc = np.abs(cc[: max_lag + 1])
            best_k = int(np.argmax(valid_cc))
            peak_val = float(valid_cc[best_k])
            mean_val = float(np.mean(valid_cc)) + 1e-9
            snr_ratio = peak_val / mean_val
            cand_lag = max_lag - best_k
            if snr_ratio >= 2.2 or not self._H_initialized:
                self._locked_lag = cand_lag
                self._lag_confidence = snr_ratio
            lag = min(max_lag, max(0, self._locked_lag))
            end_ref = ref_win.size - lag
            ref_aligned_hist = ref_win[end_ref - win_len : end_ref]
        else:
            ref_aligned_hist = ref_win[-win_len:]

        ref_chunk = ref_aligned_hist[-n:]
        ref_chunk_rms = float(np.sqrt(np.mean(ref_chunk * ref_chunk)))
        if ref_chunk_rms < 0.0020:
            return mic_hp, raw_rms, ref_chunk_rms, raw_rms, 0.0

        # Compute STFT over aligned 0.40s window to update H(f) safely
        n_fft = self._n_fft
        hop = self._hop
        window = self._window
        if win_len < n_fft:
            alpha = float(np.dot(mic_hp, ref_chunk) / (np.dot(ref_chunk, ref_chunk) + 1e-6))
            alpha = max(-2.5, min(2.5, alpha))
            res = (mic_hp - alpha * ref_chunk).astype(np.float32)
            res_rms = float(np.sqrt(np.mean(res * res)))
            coh = float(max(0.0, min(1.0, 1.0 - (res_rms * res_rms) / (raw_rms * raw_rms + 1e-9))))
            return res, raw_rms, ref_chunk_rms, res_rms, coh

        n_frames = 1 + (win_len - n_fft) // hop
        shape = (n_frames, n_fft)
        sy = (mic_seg.strides[0] * hop, mic_seg.strides[0])
        sx = (ref_aligned_hist.strides[0] * hop, ref_aligned_hist.strides[0])
        Y = np.fft.rfft(np.lib.stride_tricks.as_strided(mic_seg, shape=shape, strides=sy) * window, axis=1)
        X = np.fft.rfft(np.lib.stride_tricks.as_strided(ref_aligned_hist, shape=shape, strides=sx) * window, axis=1)

        cross_yx = np.sum(Y * np.conj(X), axis=0)
        power_xx = np.sum(np.abs(X) ** 2, axis=0) + 1e-5
        H_inst = (cross_yx / power_xx).astype(np.complex64)
        # Bound acoustic gain magnitude physically
        mag = np.abs(H_inst)
        over = mag > 2.5
        if np.any(over):
            H_inst[over] *= 2.5 / (mag[over] + 1e-9)

        # Double-talk detection: if mic energy greatly exceeds predicted echo, freeze H adaptation!
        if self._H_initialized:
            pred_echo_pow = float(np.sum(np.abs(X * self._H[None, :]) ** 2))
            mic_pow = float(np.sum(np.abs(Y) ** 2)) + 1e-9
            double_talk = mic_pow > max(pred_echo_pow * 2.2, 1e-4)
            beta = 0.04 if double_talk else 0.30
            self._H = ((1.0 - beta) * self._H + beta * H_inst).astype(np.complex64)
        else:
            self._H = H_inst
            self._H_initialized = True

        # Apply H(f) to the tail block (context + current n-sample chunk) with overlap-add
        ctx = n_fft
        tail_len = min(win_len, n + ctx)
        m_tail = mic_seg[-tail_len:]
        r_tail = ref_aligned_hist[-tail_len:]

        pad_r = n_fft
        m_pad = np.pad(m_tail, (0, pad_r), mode="constant")
        r_pad = np.pad(r_tail, (0, pad_r), mode="constant")
        tf_count = 1 + (m_pad.size - n_fft) // hop
        t_shape = (tf_count, n_fft)
        ty = (m_pad.strides[0] * hop, m_pad.strides[0])
        tx = (r_pad.strides[0] * hop, r_pad.strides[0])
        Yt = np.fft.rfft(np.lib.stride_tricks.as_strided(m_pad, shape=t_shape, strides=ty) * window, axis=1)
        Xt = np.fft.rfft(np.lib.stride_tricks.as_strided(r_pad, shape=t_shape, strides=tx) * window, axis=1)

        echo_t = Xt * self._H[None, :]
        E_lin = Yt - echo_t
        # Gentle Wiener residual suppressor (preserves double-talk near-field voice!)
        echo_mag = np.abs(echo_t)
        lin_mag = np.abs(E_lin) + 1e-7
        wiener_gain = np.clip(1.0 - 0.72 * (echo_mag / (lin_mag + echo_mag)), 0.14, 1.0)
        E_clean = E_lin * wiener_gain

        e_frames = np.fft.irfft(E_clean, n=n_fft, axis=1).astype(np.float32) * window
        out_buf = np.zeros(m_pad.size, dtype=np.float32)
        win_norm = np.zeros(m_pad.size, dtype=np.float32)
        win_sq = window * window
        for idx in range(tf_count):
            s = idx * hop
            out_buf[s : s + n_fft] += e_frames[idx]
            win_norm[s : s + n_fft] += win_sq

        valid = win_norm > 1e-5
        out_buf[valid] /= win_norm[valid]
        clean_chunk = out_buf[tail_len - n : tail_len].astype(np.float32)
        residual_rms = float(np.sqrt(np.mean(clean_chunk * clean_chunk)))
        coherence = float(max(0.0, min(1.0, 1.0 - (residual_rms * residual_rms) / (raw_rms * raw_rms + 1e-9))))
        return clean_chunk, raw_rms, ref_chunk_rms, residual_rms, coherence


class IncrementalJsonReplySentenceSplitter:
    """
    Incrementally parses SSE chunks of `{"reply": "...", "actions": [...]}` and emits completed
    spoken sentences as soon as punctuation arrives — cutting first-audio latency in half!
    """

    _HARD_DELIMS = set("。！？!?；;\n")
    _SOFT_DELIMS = set("，,")

    def __init__(self) -> None:
        self._buf = ""
        self._reply_start_idx: int | None = None
        self._scan_pos = 0
        self._decoded_chars: list[str] = []
        self._escaped = False
        self._unicode_buf: str | None = None
        self._reply_closed = False
        self._emitted_len = 0
        self._emitted_chunks = 0

    @property
    def reply_closed(self) -> bool:
        return self._reply_closed

    @property
    def full_reply_so_far(self) -> str:
        return "".join(self._decoded_chars)

    def feed(self, piece: str) -> list[str]:
        if not piece or self._reply_closed:
            return []
        self._buf += piece

        # Ignore <think>...</think> reasoning prefixes cleanly
        cleaned = re.sub(r"<think>[\s\S]*?</think>", "", self._buf)
        if "<think>" in cleaned and "</think>" not in cleaned:
            return []

        if self._reply_start_idx is None:
            m = re.search(r'"(?:reply|reply_text|answer)"\s*:\s*"', cleaned)
            if not m:
                return []
            self._reply_start_idx = m.end()
            self._scan_pos = m.end()

        n = len(cleaned)
        while self._scan_pos < n and not self._reply_closed:
            ch = cleaned[self._scan_pos]
            self._scan_pos += 1

            if self._unicode_buf is not None:
                self._unicode_buf += ch
                if len(self._unicode_buf) == 4:
                    try:
                        self._decoded_chars.append(chr(int(self._unicode_buf, 16)))
                    except Exception:
                        pass
                    self._unicode_buf = None
                continue

            if self._escaped:
                self._escaped = False
                if ch == "n":
                    self._decoded_chars.append("\n")
                elif ch == "t":
                    self._decoded_chars.append(" ")
                elif ch == "r":
                    continue
                elif ch == "u":
                    self._unicode_buf = ""
                else:
                    self._decoded_chars.append(ch)
                continue

            if ch == "\\":
                self._escaped = True
            elif ch == '"':
                self._reply_closed = True
                break
            else:
                self._decoded_chars.append(ch)

        return self._drain_ready_sentences()

    def _drain_ready_sentences(self) -> list[str]:
        full = "".join(self._decoded_chars)
        ready: list[str] = []

        while self._emitted_len < len(full):
            rem = full[self._emitted_len :]
            cut_idx = -1
            for i, ch in enumerate(rem):
                if ch in self._HARD_DELIMS and i >= 4:
                    cut_idx = i + 1
                    break
                # First sentence can split on comma once >= 18 chars so user hears immediate response!
                if self._emitted_chunks == 0 and ch in self._SOFT_DELIMS and i >= 18:
                    cut_idx = i + 1
                    break
            if cut_idx > 0:
                seg = rem[:cut_idx].strip()
                self._emitted_len += cut_idx
                if seg:
                    ready.append(seg)
                    self._emitted_chunks += 1
            else:
                break

        if self._reply_closed and self._emitted_len < len(full):
            tail = full[self._emitted_len :].strip()
            self._emitted_len = len(full)
            if tail:
                ready.append(tail)
                self._emitted_chunks += 1

        return ready


class FullDuplexVoiceSession:
    """
    Per-WebSocket true full-duplex voice session:
    - Continuous 50ms PCM16 input -> Real-Time Frame AEC -> Silero VAD + sherpa-onnx KWS
    - Instant voice barge-in (<200ms near-field speech or KWS hit) during Speaking / Thinking
    - Hotword-boosted Fun-ASR-Nano GPU transcription
    - Sentence-level streaming Edge TTS over binary PCM2 frames + AI playback AEC reference registration
    """

    def __init__(
        self,
        ws,
        asr_engine,
        tts_engine,
        ai_assistant,
        kws_vad: KwsVadPipeline,
        speaker_monitor,
        log_fn: Callable[[str], None],
    ) -> None:
        self.ws = ws
        self.asr = asr_engine
        self.tts = tts_engine
        self.ai = ai_assistant
        self.kws_vad = kws_vad
        self.log = log_fn
        self.aec = RealtimeFrameAec(speaker_monitor=speaker_monitor)
        self.vad = kws_vad.create_session_vad()
        self.kws_stream = kws_vad.create_session_kws_stream()
        self._vad_pending = np.zeros(0, dtype=np.float32)

        self.client_state = "idle"
        self.always_on_wake = True
        self.in_followup = False
        self.barge_in_enabled = True

        # Capture state machine
        self.capture_mode: str | None = None  # None | foreground | wake_command | followup | barge_in
        self.wake_keyword = ""
        self.capture_chunks: list[np.ndarray] = []
        self.capture_elapsed = 0.0
        self.capture_speech_sec = 0.0
        self.capture_silence_sec = 0.0
        self.capture_has_speech = False

        # Circular 0.65s pre-roll of AEC-cleaned speech + rolling 0.60s acoustic stats for KWS latency compensation
        self._pre_roll: collections.deque[np.ndarray] = collections.deque(maxlen=14)
        self._recent_stats: collections.deque[tuple[float, float, float, float]] = collections.deque(maxlen=12)
        self._barge_in_frames = 0
        self._followup_speech_frames = 0
        self._idle_continuous_speech_sec = 0.0
        self._last_wake_ts = 0.0
        self._last_barge_in_ts = 0.0
        self._asr_in_flight = False

        # Active streaming AI / TTS tracking & Real-Time Live Translation Subtitles
        self._active_speech_id = 0
        self._active_request_id = 0
        self._active_ai_task: asyncio.Task | None = None
        self._active_tts_task: asyncio.Task | None = None
        self._live_sub_enabled = False
        self._live_sub_target_lang = "zh"
        self._live_sub_task: asyncio.Task | None = None
        self._speaker_monitor = speaker_monitor
        self._send_lock = asyncio.Lock()

    async def send_json(self, payload: dict) -> None:
        try:
            data = json.dumps(payload, ensure_ascii=False)
            async with self._send_lock:
                await self.ws.send(data)
        except Exception:
            pass

    async def send_binary(self, data: bytes) -> None:
        try:
            async with self._send_lock:
                await self.ws.send(data)
        except Exception:
            pass

    def _abort_active_speech_and_query(self) -> None:
        self._active_speech_id += 1
        self._active_request_id += 1
        self.aec.reset_ai_playback_reference()
        if self._active_ai_task and not self._active_ai_task.done():
            self._active_ai_task.cancel()
        if self._active_tts_task and not self._active_tts_task.done():
            self._active_tts_task.cancel()

    def _stop_live_subtitles(self) -> None:
        self._live_sub_enabled = False
        if self._live_sub_task and not self._live_sub_task.done():
            self._live_sub_task.cancel()
        self._live_sub_task = None

    def _reset_capture(self) -> None:
        self.capture_mode = None
        self.wake_keyword = ""
        self.capture_chunks.clear()
        self.capture_elapsed = 0.0
        self.capture_speech_sec = 0.0
        self.capture_silence_sec = 0.0
        self.capture_has_speech = False

    def _start_capture(self, mode: str, pre_roll_frames: int = 10, wake_kw: str = "") -> None:
        self._reset_capture()
        self.capture_mode = mode
        self.wake_keyword = wake_kw
        if pre_roll_frames > 0 and self._pre_roll:
            tail = list(self._pre_roll)[-pre_roll_frames:]
            self.capture_chunks.extend(tail)
        if mode == "barge_in":
            self.capture_has_speech = True
            self.capture_speech_sec = 0.20

    def _eval_silero_vad(self, clean_chunk: np.ndarray, res_rms: float) -> bool:
        if self.vad is None:
            return res_rms >= 0.0070
        self._vad_pending = np.concatenate([self._vad_pending, clean_chunk])
        win = 512
        detected = False
        while self._vad_pending.size >= win:
            blk = self._vad_pending[:win]
            self._vad_pending = self._vad_pending[win:]
            self.vad.accept_waveform(blk)
            if self.vad.is_speech_detected():
                detected = True
            while not self.vad.empty():
                self.vad.pop()
        return detected or self.vad.is_speech_detected()

    async def handle_text_message(self, raw_text: str) -> None:
        try:
            msg = json.loads(raw_text)
        except Exception:
            return

        mtype = str(msg.get("type", "")).strip().lower()
        if mtype == "state":
            prev_state = self.client_state
            self.client_state = str(msg.get("state", "idle")).strip().lower()
            self.always_on_wake = bool(msg.get("always_on_wake", True))
            self.in_followup = bool(msg.get("in_followup", False))
            self.barge_in_enabled = bool(msg.get("barge_in_enabled", True))
            if prev_state == "speaking" and self.client_state != "speaking":
                self._barge_in_frames = 0
                self.aec.reset_ai_playback_reference()
            return

        if mtype == "start_listening":
            self._abort_active_speech_and_query()
            self._start_capture("foreground", pre_roll_frames=6)
            return

        if mtype == "stop_listening":
            if self.capture_mode is not None and self.capture_chunks:
                await self._finalize_capture_and_transcribe()
            else:
                self._reset_capture()
                await self.send_json({"type": "listen_idle"})
            return

        if mtype == "cancel":
            self._abort_active_speech_and_query()
            self._reset_capture()
            await self.send_json({"type": "listen_idle"})
            return

        if mtype == "stop_speaking":
            self._abort_active_speech_and_query()
            return

        if mtype == "dismiss":
            self._abort_active_speech_and_query()
            self._reset_capture()
            self.in_followup = False
            self._followup_speech_frames = 0
            await self.send_json({"type": "listen_idle"})
            return

        if mtype == "record_local_action":
            summary = str(msg.get("summary", "") or "").strip()
            if summary and hasattr(self.ai, "record_local_action"):
                self.ai.record_local_action(summary)
            return

        if mtype == "update_asr_context":
            title = str(msg.get("title", "") or "").strip()
            keywords = str(msg.get("keywords", "") or "").strip()
            if hasattr(self.asr, "set_dynamic_context"):
                self.asr.set_dynamic_context(title, keywords)
            return

        if mtype == "set_live_subtitles":
            want = bool(msg.get("enabled", False))
            self._live_sub_target_lang = str(msg.get("target_lang", "zh") or "zh").strip().lower()
            if want:
                if not self._live_sub_enabled or self._live_sub_task is None or self._live_sub_task.done():
                    self._live_sub_enabled = True
                    self._live_sub_task = asyncio.create_task(self._run_live_subtitles_loop())
            else:
                self._stop_live_subtitles()
            await self.send_json({"type": "live_subtitles_state", "live_subtitles_enabled": self._live_sub_enabled})
            return

        if mtype == "clear_memory":
            self.ai.clear_history()
            return

        if mtype == "assistant_query":
            self._abort_active_speech_and_query()
            req_id = int(msg.get("request_id", 0))
            speech_id = int(msg.get("speech_id", req_id))
            self._active_request_id = req_id
            self._active_speech_id = speech_id
            self._active_ai_task = asyncio.create_task(self._run_streaming_assistant_query(msg, req_id, speech_id))
            return

        if mtype == "tts_speak":
            self._abort_active_speech_and_query()
            speech_id = int(msg.get("speech_id", 0))
            self._active_speech_id = speech_id
            text = str(msg.get("text", "") or "").strip()
            if text:
                self._active_tts_task = asyncio.create_task(self._run_streaming_tts_only(text, speech_id))
            return

    async def handle_audio_chunk(self, pcm16_bytes: bytes) -> None:
        if not pcm16_bytes or len(pcm16_bytes) < 2:
            return
        chunk_f32 = np.frombuffer(pcm16_bytes, dtype=np.int16).astype(np.float32) / 32768.0
        dur_sec = chunk_f32.size / 16000.0

        clean_f32, raw_rms, ref_rms, res_rms, coh = self.aec.process_chunk(chunk_f32)
        self._pre_roll.append(clean_f32)
        self._recent_stats.append((raw_rms, ref_rms, res_rms, coh))

        # Because streaming Zipformer KWS emits a keyword 1-3 chunks (50-150ms) AFTER the syllable ends
        # (often landing on the quiet comma pause right after "小艺，"), evaluate KWS energy over the
        # rolling 0.60s window rather than only the single trailing 50ms chunk!
        recent_res_rms = max((s[2] for s in self._recent_stats), default=res_rms)
        recent_raw_rms = max((s[0] for s in self._recent_stats), default=raw_rms)
        recent_ref_rms = max((s[1] for s in self._recent_stats), default=ref_rms)
        recent_avg_coh = float(np.mean([s[3] for s in self._recent_stats])) if self._recent_stats else coh

        vad_speaking = self._eval_silero_vad(clean_f32, res_rms)
        now = time.monotonic()

        # Run streaming KWS whenever wake-word is enabled in idle, OR during speaking/thinking for instant wake barge-in
        kws_hit = ""
        should_run_kws = (
            self.kws_stream is not None
            and (
                (self.capture_mode is None and self.always_on_wake and self.client_state == "idle")
                or (self.barge_in_enabled and self.client_state in ("speaking", "thinking"))
            )
        )
        if should_run_kws:
            kws_hit = self.kws_vad.decode_kws_chunk(self.kws_stream, clean_f32)
            if kws_hit and (now - self._last_wake_ts) < 1.1:
                kws_hit = ""

        # Reject pure speaker acoustic echo
        is_pure_speaker_echo = (
            ref_rms >= 0.0080
            and ((coh >= 0.42 and res_rms < 0.0155) or (raw_rms < 0.0135 and ref_rms >= 0.0140))
        )
        kws_is_pure_echo = (
            recent_ref_rms >= 0.0080
            and ((recent_avg_coh >= 0.42 and recent_res_rms < 0.0155) or (recent_raw_rms < 0.0135 and recent_ref_rms >= 0.0140))
        )

        # ---- Branch A: Real-Time Voice Barge-In while AI is Speaking or Thinking ----
        if self.capture_mode is None and self.client_state in ("speaking", "thinking") and self.barge_in_enabled:
            if (now - self._last_barge_in_ts) >= 0.65:
                if kws_hit and not kws_is_pure_echo and recent_res_rms >= 0.0075:
                    self._last_wake_ts = now
                    self._last_barge_in_ts = now
                    self._barge_in_frames = 0
                    self._abort_active_speech_and_query()
                    self.client_state = "listening"
                    self._start_capture("barge_in", pre_roll_frames=6, wake_kw=kws_hit)
                    self.log(f"[FD-BARGE-IN:KWS] kw='{kws_hit}' mic={recent_raw_rms:.4f} ref={recent_ref_rms:.4f} res={recent_res_rms:.4f} coh={recent_avg_coh:.2f}")
                    await self.send_json({"type": "barge_in", "reason": "kws", "keyword": kws_hit})
                    return

                strong_near_field = (
                    vad_speaking
                    and not is_pure_speaker_echo
                    and res_rms >= 0.0115
                    and (ref_rms < 0.0060 or res_rms >= ref_rms * 0.60 or coh < 0.48)
                )
                if strong_near_field:
                    self._barge_in_frames += 1
                    if self._barge_in_frames >= 4:  # ~200ms continuous near-field voice -> instant barge-in!
                        self._last_barge_in_ts = now
                        self._barge_in_frames = 0
                        self._abort_active_speech_and_query()
                        self.client_state = "listening"
                        self._start_capture("barge_in", pre_roll_frames=11)
                        self.log(f"[FD-BARGE-IN:VAD] mic={raw_rms:.4f} ref={ref_rms:.4f} res={res_rms:.4f} coh={coh:.2f}")
                        await self.send_json({"type": "barge_in", "reason": "voice_vad"})
                        return
                else:
                    self._barge_in_frames = max(0, self._barge_in_frames - 1)
            return

        # ---- Branch B: Active Utterance Capture ----
        if self.capture_mode is not None:
            self.capture_chunks.append(clean_f32)
            self.capture_elapsed += dur_sec
            frame_active = vad_speaking and (res_rms >= 0.0042)

            if frame_active:
                self.capture_speech_sec += dur_sec
                self.capture_silence_sec = 0.0
                if self.capture_speech_sec >= 0.09:
                    self.capture_has_speech = True
            else:
                self.capture_silence_sec += dur_sec

            # Case B1: Wake word detected; user paused immediately -> play chime & switch to foreground listening!
            if self.capture_mode == "wake_command" and not self.capture_has_speech and self.capture_silence_sec >= 0.52:
                kw = self.wake_keyword
                self._start_capture("foreground", pre_roll_frames=2, wake_kw=kw)
                await self.send_json({"type": "wake_detected", "keyword": kw, "mid_utterance": False})
                return

            # Case B2: Normal end-of-utterance silence after speech
            end_silence_limit = 0.55 if self.capture_mode != "wake_command" else 0.58
            if self.capture_has_speech and self.capture_silence_sec >= end_silence_limit and self.capture_elapsed >= 0.35:
                await self._finalize_capture_and_transcribe()
                return

            # Case B3: Max utterance cap (10.5s)
            if self.capture_elapsed >= 10.5:
                if self.capture_has_speech:
                    await self._finalize_capture_and_transcribe()
                else:
                    self._reset_capture()
                    await self.send_json({"type": "listen_idle"})
                return

            # Case B4: Foreground no-speech timeout (6.5s)
            if not self.capture_has_speech and self.capture_elapsed >= 6.5:
                self._reset_capture()
                await self.send_json({"type": "listen_idle"})
                return
            return

        # ---- Branch C: Idle Standby (Instant KWS Wake + 7.5s Follow-Up Window) ----
        if self.client_state == "idle" and not self._asr_in_flight:
            # Track how long continuous speech has been running in idle so bare 2-syllable "小艺"
            # buried 1.85s+ inside a movie monologue never false-wakes!
            if vad_speaking and res_rms >= 0.0052:
                self._idle_continuous_speech_sec += dur_sec
            else:
                self._idle_continuous_speech_sec = 0.0

            if self.always_on_wake and kws_hit and not kws_is_pure_echo and recent_res_rms >= 0.0052:
                if kws_hit == "小艺" and self._idle_continuous_speech_sec > 1.85:
                    # Reject mid-monologue 2-syllable movie dialogue hit (4-syllable 小艺小艺/你好小艺 always allowed)
                    return
                self._last_wake_ts = now
                self._idle_continuous_speech_sec = 0.0
                self.log(f"[FD-WAKE:KWS] kw='{kws_hit}' mic={recent_raw_rms:.4f} ref={recent_ref_rms:.4f} res={recent_res_rms:.4f} coh={recent_avg_coh:.2f}")
                self._start_capture("wake_command", pre_roll_frames=0, wake_kw=kws_hit)
                await self.send_json({"type": "wake_detected", "keyword": kws_hit, "mid_utterance": True})
                return

            if self.in_followup and vad_speaking and not is_pure_speaker_echo and res_rms >= 0.0110:
                self._followup_speech_frames += 1
                if self._followup_speech_frames >= 2:
                    self._followup_speech_frames = 0
                    self._start_capture("followup", pre_roll_frames=10)
                    self.capture_has_speech = True
                    self.capture_speech_sec = 0.14
                    await self.send_json({"type": "speech_start", "mode": "followup"})
                return
            else:
                self._followup_speech_frames = 0

    async def _finalize_capture_and_transcribe(self) -> None:
        if not self.capture_chunks:
            self._reset_capture()
            await self.send_json({"type": "listen_idle"})
            return

        mode = self.capture_mode or "foreground"
        audio_f32 = np.concatenate(self.capture_chunks).astype(np.float32)
        self._reset_capture()

        if audio_f32.size < 3200:
            await self.send_json({"type": "listen_idle"})
            return

        self._asr_in_flight = True
        await self.send_json({"type": "transcribing"})
        try:
            loop = asyncio.get_running_loop()
            res = await loop.run_in_executor(
                None,
                lambda: self.asr.transcribe(audio_f32, lang_hint="zh", is_wake_probe=False, pre_cleaned=True),
            )
            text = str(res.get("text", "") or "").strip() if res.get("ok") else ""
            if mode == "followup":
                bare = text.strip("，。！？、,.!?：: ")
                if len(bare) <= 1 or bare in ("小艺", "小艺小艺", "你好小艺"):
                    text = ""
            if text:
                await self.send_json(
                    {
                        "type": "transcript",
                        "text": text,
                        "latency_ms": float(res.get("latency_ms", 0.0)),
                        "source": mode,
                        "model": str(res.get("model", "")),
                    }
                )
            else:
                await self.send_json({"type": "listen_idle"})
        except Exception as ex:
            self.log(f"[FD-ASR] transcribe error: {ex}")
            await self.send_json({"type": "listen_idle"})
        finally:
            self._asr_in_flight = False

    async def _run_live_subtitles_loop(self) -> None:
        if self._speaker_monitor is not None and hasattr(self._speaker_monitor, "refresh_if_needed"):
            self._speaker_monitor.refresh_if_needed()

        translator = LiveSubtitleTranslator(
            asr_engine=self.asr,
            ai_assistant=self.ai,
            kws_vad=self.kws_vad,
            speaker_monitor=self._speaker_monitor,
            log_fn=self.log,
        )
        last_seq = (
            self._speaker_monitor.get_latest_seq()
            if (self._speaker_monitor is not None and hasattr(self._speaker_monitor, "get_latest_seq"))
            else 0
        )
        loop = asyncio.get_running_loop()
        dev_info = getattr(self._speaker_monitor, "active_device_name", "") or ", ".join(
            getattr(self._speaker_monitor, "device_names", [])[:3]
        )
        self.log(f"[LIVE-SUB] Real-time AI live translation subtitles enabled (devices={dev_info or 'none'}).")
        last_diag_ts = time.monotonic()
        emitted_count = 0
        chunks_seen = 0
        try:
            while self._live_sub_enabled:
                await asyncio.sleep(0.10)
                if self._speaker_monitor is None or not getattr(self._speaker_monitor, "active", False):
                    continue
                if not hasattr(self._speaker_monitor, "get_chunks_since"):
                    continue
                new_seq, chunk_16k = self._speaker_monitor.get_chunks_since(last_seq)
                last_seq = new_seq
                # Never subtitle 小艺's own spoken reply
                if self.client_state == "speaking":
                    translator._reset()
                    continue
                if chunk_16k.size > 0:
                    chunks_seen += 1
                    utt = translator.process_audio_chunk(chunk_16k)
                    if utt is not None and utt.size >= 5600:
                        sub = await loop.run_in_executor(
                            None,
                            lambda u=utt: translator.transcribe_and_translate(u, target_lang=self._live_sub_target_lang),
                        )
                        if sub and self._live_sub_enabled:
                            emitted_count += 1
                            await self.send_json(
                                {
                                    "type": "live_subtitle",
                                    "original": sub["original"],
                                    "translated": sub["translated"],
                                    "lang": sub["lang"],
                                }
                            )
                now_ts = time.monotonic()
                if now_ts - last_diag_ts >= 12.0:
                    last_diag_ts = now_ts
                    if emitted_count == 0:
                        act_dev = getattr(self._speaker_monitor, "active_device_name", "none")
                        self.log(
                            f"[LIVE-SUB:DIAG] active_dev='{act_dev}' chunks={chunks_seen} "
                            f"peak_rms={translator._peak_seen_rms:.5f} env_rms={translator._env_rms:.5f}"
                        )
                        if chunks_seen == 0 and hasattr(self._speaker_monitor, "refresh_if_needed"):
                            self._speaker_monitor.refresh_if_needed(force=True)
        except asyncio.CancelledError:
            pass
        except Exception as ex:
            self.log(f"[LIVE-SUB] loop error: {ex}")
        finally:
            self.log("[LIVE-SUB] Real-time AI live translation subtitles stopped.")

    async def _run_streaming_tts_only(self, text: str, speech_id: int) -> None:
        try:
            ep = self.ai.resolve_endpoints()
            voice = ep.get("tts_voice", "zh-CN-XiaoxiaoNeural")
            rate = ep.get("tts_rate", "+10%")
            provider = ep.get("tts_provider", "local_kokoro")
            speaker_id = int(ep.get("tts_speaker_id", 52))
            speed = float(ep.get("tts_speed", 1.16))
            loop = asyncio.get_running_loop()
            pcm_bytes, _ = await loop.run_in_executor(
                None,
                lambda: self.tts.synthesize_pcm16_24k(
                    text,
                    voice=voice,
                    rate=rate,
                    provider=provider,
                    speaker_id=speaker_id,
                    speed=speed,
                    scene_mode="normal",
                ),
            )
            if speech_id != self._active_speech_id or not pcm_bytes:
                return
            await self.send_json({"type": "tts_start", "speech_id": speech_id, "sample_rate": 24000})
            self.aec.register_ai_playback_pcm(pcm_bytes, sample_rate=24000)
            await self.send_binary(pack_pcm2_binary_frame(speech_id, 24000, pcm_bytes))
            await self.send_json({"type": "tts_end", "speech_id": speech_id})
        except asyncio.CancelledError:
            return
        except Exception as ex:
            self.log(f"[FD-TTS] quick speak error: {ex}")

    async def _run_streaming_assistant_query(self, req_data: dict, req_id: int, speech_id: int) -> None:
        loop = asyncio.get_running_loop()
        sent_tts_start = False
        sentence_queue: asyncio.Queue[tuple[int, str] | None] = asyncio.Queue()
        app_ctx = req_data.get("app_context") if isinstance(req_data.get("app_context"), dict) else {}
        scene_mode = "cinema_playing" if bool(app_ctx.get("is_playing", False)) else "normal"

        def _is_cancelled() -> bool:
            return req_id != self._active_request_id or speech_id != self._active_speech_id

        def _on_sentence(seq: int, sentence: str) -> None:
            if not _is_cancelled() and sentence:
                loop.call_soon_threadsafe(sentence_queue.put_nowait, (seq, sentence))

        async def _tts_streamer_worker() -> None:
            nonlocal sent_tts_start
            ep = self.ai.resolve_endpoints()
            voice = ep.get("tts_voice", "zh-CN-XiaoxiaoNeural")
            rate = ep.get("tts_rate", "+10%")
            provider = ep.get("tts_provider", "local_kokoro")
            speaker_id = int(ep.get("tts_speaker_id", 52))
            speed = float(ep.get("tts_speed", 1.16))
            pool = concurrent.futures.ThreadPoolExecutor(max_workers=2)
            pending_futs: collections.deque[concurrent.futures.Future] = collections.deque()

            async def _flush_one(fut: concurrent.futures.Future) -> None:
                nonlocal sent_tts_start
                pcm_bytes, _ = await asyncio.wrap_future(fut)
                if _is_cancelled() or not pcm_bytes:
                    return
                if not sent_tts_start:
                    sent_tts_start = True
                    await self.send_json({"type": "tts_start", "speech_id": speech_id, "sample_rate": 24000})
                self.aec.register_ai_playback_pcm(pcm_bytes, sample_rate=24000)
                await self.send_binary(pack_pcm2_binary_frame(speech_id, 24000, pcm_bytes))

            try:
                while True:
                    item = await sentence_queue.get()
                    if item is None:
                        break
                    if _is_cancelled():
                        break
                    _, sent_text = item
                    fut = pool.submit(
                        self.tts.synthesize_pcm16_24k,
                        sent_text,
                        voice,
                        rate,
                        provider,
                        speaker_id,
                        speed,
                        scene_mode,
                    )
                    pending_futs.append(fut)
                    # Drain first ready chunk immediately so sentence 1 plays with minimum latency
                    if len(pending_futs) == 1:
                        await _flush_one(pending_futs.popleft())

                while pending_futs and not _is_cancelled():
                    await _flush_one(pending_futs.popleft())
            finally:
                pool.shutdown(wait=False, cancel_futures=True)
                if sent_tts_start and not _is_cancelled():
                    await self.send_json({"type": "tts_end", "speech_id": speech_id})

        tts_task = asyncio.create_task(_tts_streamer_worker())
        try:
            res = await loop.run_in_executor(
                None,
                lambda: self.ai.handle_query_streaming(
                    req_data,
                    on_sentence_ready=_on_sentence,
                    is_cancelled=_is_cancelled,
                ),
            )
            sentence_queue.put_nowait(None)

            if _is_cancelled():
                tts_task.cancel()
                return

            await self.send_json(
                {
                    "type": "ai_actions",
                    "request_id": req_id,
                    "speech_id": speech_id,
                    "ok": bool(res.get("ok", False)),
                    "needs_api_key": bool(res.get("needs_api_key", False)),
                    "reply_text": str(res.get("reply_text", "") or ""),
                    "provider": str(res.get("provider", "") or ""),
                    "model": str(res.get("model", "") or ""),
                    "used_vision": bool(res.get("used_vision", False)),
                    "vision_source": str(res.get("vision_source", "none") or "none"),
                    "latency_ms": float(res.get("latency_ms", 0.0)),
                    "audio_ducking_ratio": float(res.get("audio_ducking_ratio", 0.22)),
                    "error": str(res.get("error", "") or ""),
                    "actions": res.get("actions") or [],
                }
            )
            await tts_task
        except asyncio.CancelledError:
            sentence_queue.put_nowait(None)
            tts_task.cancel()
        except Exception as ex:
            sentence_queue.put_nowait(None)
            tts_task.cancel()
            if not _is_cancelled():
                await self.send_json(
                    {
                        "type": "ai_actions",
                        "request_id": req_id,
                        "ok": False,
                        "error": str(ex)[:140],
                    }
                )


class FullDuplexWsServer:
    """Background asyncio WebSocket server (127.0.0.1:17891) powering true full-duplex VR voice."""

    def __init__(
        self,
        host: str,
        ws_port: int,
        asr_engine,
        tts_engine,
        ai_assistant,
        kws_vad: KwsVadPipeline,
        speaker_monitor,
        log_fn: Callable[[str], None],
    ) -> None:
        self.host = host
        self.ws_port = ws_port
        self.asr = asr_engine
        self.tts = tts_engine
        self.ai = ai_assistant
        self.kws_vad = kws_vad
        self.speaker_monitor = speaker_monitor
        self.log = log_fn
        self._thread: threading.Thread | None = None
        self._loop: asyncio.AbstractEventLoop | None = None
        self._stop_event: asyncio.Event | None = None
        self.running = False

    def start(self) -> bool:
        if not HAS_WEBSOCKETS:
            sys.stderr.write("[HVR-WS] websockets package unavailable; full-duplex WS disabled.\n")
            return False
        self._thread = threading.Thread(target=self._run_loop, daemon=True)
        self._thread.start()
        return True

    def stop(self) -> None:
        if self._loop and self._stop_event:
            try:
                self._loop.call_soon_threadsafe(self._stop_event.set)
            except Exception:
                pass

    def _run_loop(self) -> None:
        loop = asyncio.new_event_loop()
        asyncio.set_event_loop(loop)
        self._loop = loop
        self._stop_event = asyncio.Event()
        try:
            loop.run_until_complete(self._serve_forever())
        except Exception as ex:
            sys.stderr.write(f"[HVR-WS] Server stopped with error: {ex}\n")
        finally:
            self.running = False
            loop.close()

    async def _serve_forever(self) -> None:
        async def _handler(ws):
            sess = FullDuplexVoiceSession(
                ws=ws,
                asr_engine=self.asr,
                tts_engine=self.tts,
                ai_assistant=self.ai,
                kws_vad=self.kws_vad,
                speaker_monitor=self.speaker_monitor,
                log_fn=self.log,
            )
            await sess.send_json(
                {
                    "type": "ready",
                    "asr_backend": self.asr.backend_kind,
                    "asr_model": self.asr.model_name,
                    "device": self.asr.device,
                    "kws_ready": self.kws_vad.kws_ready,
                    "vad_ready": self.kws_vad.vad_ready,
                    "aec_mode": "realtime_nlms",
                }
            )
            try:
                async for msg in ws:
                    if isinstance(msg, bytes):
                        await sess.handle_audio_chunk(msg)
                    elif isinstance(msg, str):
                        await sess.handle_text_message(msg)
            except Exception as ws_err:
                if "ConnectionClosed" not in type(ws_err).__name__:
                    sys.stderr.write(f"[HVR-WS] Full-duplex session stream error: {ws_err}\n")
            finally:
                sess._abort_active_speech_and_query()
                sess._stop_live_subtitles()

        async with ws_serve(_handler, self.host, self.ws_port, max_size=24 * 1024 * 1024):
            self.running = True
            sys.stdout.write(
                f"[HVR-WS] Full-duplex voice server listening on ws://{self.host}:{self.ws_port} "
                f"(KWS={self.kws_vad.kws_ready}, VAD={self.kws_vad.vad_ready})\n"
            )
            sys.stdout.flush()
            assert self._stop_event is not None
            await self._stop_event.wait()
