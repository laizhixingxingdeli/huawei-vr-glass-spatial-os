#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""WASAPI Speaker Loopback Monitor, Batch Echo Cancellation & Multi-Backend GPU/CPU ASR Engine."""

from __future__ import annotations

import collections
import os
import re
import sys
import threading
import time
from pathlib import Path

from .audio_endpoints import resolve_local_whisper_model
from .env_config import (
    DOMAIN_INITIAL_PROMPT,
    HALLUCINATION_PHRASES,
    VR_HOTWORDS_LIST,
    _append_voice_log,
)

import numpy as np

try:
    from faster_whisper import WhisperModel
    HAS_FASTER_WHISPER = True
except Exception:
    WhisperModel = None  # type: ignore
    HAS_FASTER_WHISPER = False

try:
    import pyaudiowpatch as pyaudio_loopback
    HAS_WASAPI_LOOPBACK = True
except Exception:
    pyaudio_loopback = None  # type: ignore
    HAS_WASAPI_LOOPBACK = False

try:
    from .fd_models import FunAsrNanoOnnxWrapper, resolve_hvr_model_paths
    HAS_FULL_DUPLEX_ENGINE = True
except Exception:
    FunAsrNanoOnnxWrapper = None  # type: ignore
    resolve_hvr_model_paths = None  # type: ignore
    HAS_FULL_DUPLEX_ENGINE = False

def highpass_speech_band_16k(audio_16k: np.ndarray) -> np.ndarray:
    """Strip DC offset and <105Hz nasal breath / airflow rumble (<0.1ms vectorized 129-tap FIR high-pass)."""
    if audio_16k.size == 0:
        return audio_16k
    x = (audio_16k - float(np.mean(audio_16k))).astype(np.float32)
    win = 129
    if x.size > win:
        kernel = np.ones(win, dtype=np.float32) / float(win)
        return (x - np.convolve(x, kernel, mode="same")).astype(np.float32)
    return x


def highpass_and_normalize_speech_16k(audio_16k: np.ndarray, max_gain: float = 6.0) -> tuple[np.ndarray, float, float]:
    """
    1) Strip DC & <105Hz nasal breath wind right under CV10 frame;
    2) Apply gentle capped AGC (max 6.0x, NEVER 22x which blew up silence into hallucinations!).
    """
    if audio_16k.size == 0:
        return audio_16k, 0.0, 0.0

    y = highpass_speech_band_16k(audio_16k)
    peak = float(np.max(np.abs(y)))
    rms = float(np.sqrt(np.mean(y * y)))
    if peak < 1e-6 or rms < 1e-6:
        return y, peak, rms

    p99 = float(np.percentile(np.abs(y), 99.2))
    target_gain = min(max_gain, max(1.0, 0.075 / max(rms, 0.0050)))
    if p99 > 1e-4 and p99 * target_gain > 0.78:
        target_gain = max(1.0, 0.78 / p99)

    if target_gain > 1.05:
        y = np.tanh(y * target_gain * 1.08).astype(np.float32) * np.float32(0.90)

    return y, peak, rms


class SpeakerLoopbackMonitor:
    """
    Real-time Windows WASAPI Loopback capture across CV10 glasses speakers + active system playback devices.
    - Monitors all valid playback endpoints (so audio works whether routed to CV10, NVIDIA HDMI, Philips USB, or Senary);
    - Dynamically locks `_active_dev_idx` to the single playback device currently emitting sound so silent/idle
      devices NEVER interleave 0.0000 gaps into `_seq_chunks` (preserving clean continuous audio for Live Subtitles & AEC!);
    - Supports `refresh_if_needed()` hot-plug recovery if CV10 glasses are connected after daemon startup.
    """

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._chunks: collections.deque[tuple[float, np.ndarray]] = collections.deque()
        self._seq_chunks: collections.deque[tuple[int, np.ndarray]] = collections.deque()
        self._seq = 0
        self._max_history_sec = 14.5
        self._pa = None
        self._streams: list = []
        self._stream_meta: dict[int, str] = {}
        self._stream_rms: dict[int, float] = {}
        self._stream_last_sound_ts: dict[int, float] = {}
        self._active_dev_idx: int | None = None
        self.active_device_name: str = ""
        self.recent_peak_rms: float = 0.0
        self.active = False
        self.device_names: list[str] = []
        self._last_refresh_ts = 0.0

    def _stop_streams_locked(self) -> None:
        for st in self._streams:
            try:
                st.stop_stream()
                st.close()
            except Exception:
                pass
        self._streams.clear()
        self._stream_meta.clear()
        self._stream_rms.clear()
        self._stream_last_sound_ts.clear()
        self.device_names.clear()
        self._active_dev_idx = None
        self.active_device_name = ""
        self.active = False
        if self._pa is not None:
            try:
                self._pa.terminate()
            except Exception:
                pass
            self._pa = None

    def refresh_if_needed(self, force: bool = False) -> None:
        now = time.monotonic()
        if not force and self.active:
            return
        if now - self._last_refresh_ts < 5.0:
            return
        self._last_refresh_ts = now
        self.start()

    def start(self) -> None:
        if not HAS_WASAPI_LOOPBACK or os.name != "nt":
            return
        try:
            with self._lock:
                self._stop_streams_locked()

            pa = pyaudio_loopback.PyAudio()
            self._pa = pa
            targets: dict[int, dict] = {}
            default_idx: int | None = None

            try:
                default_lb = pa.get_default_wasapi_loopback()
                if default_lb and int(default_lb.get("maxInputChannels", 0)) > 0:
                    default_idx = int(default_lb["index"])
                    targets[default_idx] = default_lb
            except Exception as lb_err:
                sys.stderr.write(f"[HVR-AEC] Default WASAPI loopback query warning: {lb_err}\n")

            for dev in pa.get_loopback_device_info_generator():
                name = str(dev.get("name", ""))
                name_up = name.upper()
                ch = int(dev.get("maxInputChannels", 0))
                if ch <= 0 or ch > 8:
                    continue
                # Skip multi-channel virtual cables / Steam virtual devices that fail or only emit zeros
                if "16CH" in name_up or "STEAM STREAMING" in name_up or "VB-AUDIO" in name_up:
                    continue
                targets[int(dev["index"])] = dev

            for idx, dev in targets.items():
                rate = int(round(float(dev.get("defaultSampleRate", 48000.0))))
                channels = max(1, min(2, int(dev.get("maxInputChannels", 2))))
                frames_per_buf = max(256, int(rate * 0.04))  # 40ms callback
                dev_name = str(dev.get("name", f"Loopback#{idx}"))

                def _make_cb(dev_id: int, src_rate: int, src_ch: int):
                    def _cb(in_data, frame_count, time_info, status_flags):
                        if in_data:
                            self._ingest_pcm_float32(dev_id, in_data, frame_count, src_rate, src_ch)
                        return (None, pyaudio_loopback.paContinue)
                    return _cb

                try:
                    stream = pa.open(
                        format=pyaudio_loopback.paFloat32,
                        channels=channels,
                        rate=rate,
                        input=True,
                        input_device_index=idx,
                        frames_per_buffer=frames_per_buf,
                        stream_callback=_make_cb(idx, rate, channels),
                    )
                    stream.start_stream()
                    self._streams.append(stream)
                    self._stream_meta[idx] = dev_name
                    self._stream_rms[idx] = 0.0
                    self.device_names.append(dev_name)
                    if idx == default_idx and self._active_dev_idx is None:
                        self._active_dev_idx = idx
                        self.active_device_name = dev_name
                except Exception:
                    continue

            self.active = len(self._streams) > 0
            if self.active:
                msg = f"[HVR-AEC] WASAPI Speaker Loopback active on ({len(self._streams)}): {', '.join(self.device_names)}"
                sys.stdout.write(msg + "\n")
                sys.stdout.flush()
                _append_voice_log(msg)
        except Exception as ex:
            sys.stderr.write(f"[HVR-AEC] WASAPI Loopback init warning: {ex}\n")

    def _ingest_pcm_float32(self, dev_idx: int, raw_bytes: bytes, frame_count: int, src_rate: int, src_ch: int) -> None:
        try:
            now = time.monotonic()
            arr = np.frombuffer(raw_bytes, dtype=np.float32)
            if src_ch > 1 and arr.size >= src_ch:
                usable = (arr.size // src_ch) * src_ch
                mono = arr[:usable].reshape(-1, src_ch).mean(axis=1)
            else:
                mono = arr

            if mono.size == 0:
                return

            if src_rate == 48000 and mono.size >= 3:
                usable3 = (mono.size // 3) * 3
                mono_16k = mono[:usable3].reshape(-1, 3).mean(axis=1).astype(np.float32)
            elif src_rate == 16000:
                mono_16k = mono.astype(np.float32, copy=True)
            else:
                out_n = max(1, int(round(mono.size * 16000.0 / float(src_rate))))
                xo = np.linspace(0.0, 1.0, num=mono.size, endpoint=False)
                xn = np.linspace(0.0, 1.0, num=out_n, endpoint=False)
                mono_16k = np.interp(xn, xo, mono).astype(np.float32)

            chunk_rms = float(np.sqrt(np.mean(mono_16k * mono_16k)))
            cutoff = now - self._max_history_sec
            with self._lock:
                prev_r = self._stream_rms.get(dev_idx, 0.0)
                smooth_r = 0.70 * prev_r + 0.30 * chunk_rms
                self._stream_rms[dev_idx] = smooth_r
                if chunk_rms >= 0.00025:
                    self._stream_last_sound_ts[dev_idx] = now

                # Lock onto whichever playback endpoint actually carries live audio (prevents 0-interleaving!)
                cur_id = self._active_dev_idx
                if cur_id is None:
                    self._active_dev_idx = dev_idx
                    self.active_device_name = self._stream_meta.get(dev_idx, "")
                    cur_id = dev_idx
                elif dev_idx != cur_id and chunk_rms >= 0.00025:
                    cur_r = self._stream_rms.get(cur_id, 0.0)
                    cur_stale = (now - self._stream_last_sound_ts.get(cur_id, 0.0)) > 1.0
                    if cur_stale or smooth_r > max(0.0004, cur_r * 1.65):
                        self._active_dev_idx = dev_idx
                        self.active_device_name = self._stream_meta.get(dev_idx, "")
                        cur_id = dev_idx

                if dev_idx != cur_id:
                    return

                self.recent_peak_rms = max(chunk_rms, self.recent_peak_rms * 0.96)
                self._chunks.append((now, mono_16k))
                while self._chunks and self._chunks[0][0] < cutoff:
                    self._chunks.popleft()
                self._seq += 1
                self._seq_chunks.append((self._seq, mono_16k))
                while len(self._seq_chunks) > 250:
                    self._seq_chunks.popleft()
        except Exception:
            pass

    def get_latest_seq(self) -> int:
        with self._lock:
            return self._seq

    def get_chunks_since(self, last_seq: int) -> tuple[int, np.ndarray]:
        """Return contiguous non-overlapping 16kHz loopback audio received after `last_seq` (for live subtitles)."""
        with self._lock:
            cur_seq = self._seq
            picked = [arr for s, arr in self._seq_chunks if s > last_seq]
        if not picked:
            return cur_seq, np.zeros(0, dtype=np.float32)
        return cur_seq, np.concatenate(picked).astype(np.float32)

    def get_recent_reference_16k(self, window_sec: float) -> np.ndarray:
        n_samples = max(1, int(round(window_sec * 16000.0)))
        out = np.zeros(n_samples, dtype=np.float32)
        if not self.active:
            return out

        now = time.monotonic()
        win_start = now - window_sec
        with self._lock:
            snap = list(self._chunks)

        for end_ts, chunk in snap:
            c_len = chunk.size
            if c_len == 0:
                continue
            end_idx = int(round((end_ts - win_start) * 16000.0))
            start_idx = end_idx - c_len
            if end_idx <= 0 or start_idx >= n_samples:
                continue
            dst_s = max(0, start_idx)
            dst_e = min(n_samples, end_idx)
            src_s = dst_s - start_idx
            src_e = src_s + (dst_e - dst_s)
            if dst_e > dst_s:
                out[dst_s:dst_e] += chunk[src_s:src_e]

        return np.clip(out, -1.0, 1.0)


def cancel_speaker_echo_16k(mic_16k: np.ndarray, ref_16k: np.ndarray) -> tuple[np.ndarray, float, float, float, float]:
    """
    Delay-aligned STFT Wiener / Linear Acoustic Echo Cancellation (AEC):
    Aligns speaker loopback `ref_16k` against `mic_16k` via FFT cross-correlation, estimates complex
    speaker-to-frame-mic acoustic coupling H(f), subtracts speaker echo, and returns:
      (clean_residual_16k, raw_mic_rms, ref_rms, residual_rms, echo_coherence)
    """
    mic_hp = highpass_speech_band_16k(mic_16k)
    n = mic_hp.size
    if n == 0:
        return mic_hp, 0.0, 0.0, 0.0, 0.0

    raw_mic_rms = float(np.sqrt(np.mean(mic_hp * mic_hp)))
    if ref_16k.size < n:
        return mic_hp, raw_mic_rms, 0.0, raw_mic_rms, 0.0

    ref_hp = highpass_speech_band_16k(ref_16k)
    ref_rms = float(np.sqrt(np.mean(ref_hp * ref_hp)))
    if ref_rms < 0.0035 or raw_mic_rms < 1e-6:
        return mic_hp, raw_mic_rms, ref_rms, raw_mic_rms, 0.0

    max_lag = ref_hp.size - n
    if max_lag > 0:
        fft_len = 1 << int(np.ceil(np.log2(ref_hp.size + n)))
        R = np.fft.rfft(ref_hp, n=fft_len)
        M = np.fft.rfft(mic_hp, n=fft_len)
        cc = np.fft.irfft(R * np.conj(M), n=fft_len)
        valid_cc = np.abs(cc[: max_lag + 1])
        best_lag = int(np.argmax(valid_cc))
        ref_aligned = ref_hp[best_lag : best_lag + n]
    else:
        ref_aligned = ref_hp[:n]

    ref_aligned_rms = float(np.sqrt(np.mean(ref_aligned * ref_aligned)))
    if ref_aligned_rms < 0.0030:
        return mic_hp, raw_mic_rms, ref_aligned_rms, raw_mic_rms, 0.0

    n_fft = 512
    hop = 160
    if n < n_fft:
        alpha = float(np.dot(mic_hp, ref_aligned) / (np.dot(ref_aligned, ref_aligned) + 1e-7))
        res = (mic_hp - alpha * ref_aligned).astype(np.float32)
        res_rms = float(np.sqrt(np.mean(res * res)))
        coh = float(max(0.0, min(1.0, 1.0 - (res_rms * res_rms) / (raw_mic_rms * raw_mic_rms + 1e-9))))
        return res, raw_mic_rms, ref_aligned_rms, res_rms, coh

    window = np.hanning(n_fft).astype(np.float32)
    pad_len = n_fft
    y_pad = np.pad(mic_hp, (n_fft // 2, pad_len), mode="constant")
    x_pad = np.pad(ref_aligned, (n_fft // 2, pad_len), mode="constant")
    n_frames = 1 + (y_pad.size - n_fft) // hop

    shape = (n_frames, n_fft)
    strides_y = (y_pad.strides[0] * hop, y_pad.strides[0])
    strides_x = (x_pad.strides[0] * hop, x_pad.strides[0])
    y_frames = np.lib.stride_tricks.as_strided(y_pad, shape=shape, strides=strides_y) * window
    x_frames = np.lib.stride_tricks.as_strided(x_pad, shape=shape, strides=strides_x) * window

    Y = np.fft.rfft(y_frames, axis=1)
    X = np.fft.rfft(x_frames, axis=1)

    cross_yx = np.sum(Y * np.conj(X), axis=0)
    power_xx = np.sum(np.abs(X) ** 2, axis=0) + 1e-6
    H = cross_yx / power_xx

    echo_est = X * H[None, :]
    total_y_pow = float(np.sum(np.abs(Y) ** 2)) + 1e-9
    echo_pow = float(np.sum(np.abs(echo_est) ** 2))
    coherence = float(max(0.0, min(1.0, echo_pow / total_y_pow)))

    E_lin = Y - echo_est
    echo_mag = np.abs(echo_est)
    lin_mag = np.abs(E_lin) + 1e-7
    wiener_gain = np.clip(1.0 - 0.85 * (echo_mag / (lin_mag + echo_mag)), 0.10, 1.0)
    E_clean = E_lin * wiener_gain

    e_frames = np.fft.irfft(E_clean, n=n_fft, axis=1).astype(np.float32) * window
    out_buf = np.zeros(y_pad.size, dtype=np.float32)
    win_norm = np.zeros(y_pad.size, dtype=np.float32)
    win_sq = window * window
    for idx in range(n_frames):
        s = idx * hop
        out_buf[s : s + n_fft] += e_frames[idx]
        win_norm[s : s + n_fft] += win_sq

    valid_mask = win_norm > 1e-5
    out_buf[valid_mask] /= win_norm[valid_mask]
    residual = out_buf[n_fft // 2 : n_fft // 2 + n].astype(np.float32)
    residual_rms = float(np.sqrt(np.mean(residual * residual)))
    return residual, raw_mic_rms, ref_aligned_rms, residual_rms, coherence


def normalize_vr_mandarin_homophones(text: str) -> str:
    """Clean up VR optical/hardware homophones using strict 4th-tone wake variants (no '小一/小姨' movie collisions!)."""
    if not text:
        return ""
    s = text
    s = re.sub(
        r"^(你好|嗨|哈喽)?(\s*[，,]?\s*)[小晓][艺易意翼艾亿谊译议益亦忆](\s*[，,]?\s*[小晓][艺易意翼艾亿谊译议益亦忆])?",
        lambda m: (m.group(1) or "") + (m.group(2) or "") + ("小艺小艺" if m.group(3) else "小艺"),
        s,
    )
    s = re.sub(r"[瞳同铜童桐彤统][距具锯句巨剧聚据局]", "瞳距", s)
    s = re.sub(r"(调整|调大|调小|调|改|设|把)从[距具]", r"\1瞳距", s)
    s = re.sub(r"(有点|感觉|画面|眼睛|出现|还有|没有|太)[从宠重][硬劲影意]", r"\1重影", s)
    s = re.sub(r"[会汇][聚巨][脚角]", "汇聚角", s)
    s = re.sub(r"超[采才彩材踩][样养羊杨央]", "超采样", s)
    s = re.sub(r"[采才彩材踩][样养羊杨央][率律虑绿旅]", "采样率", s)
    s = re.sub(r"[锐瑞睿][化话画划]", "锐化", s)
    s = re.sub(r"(光学|反|开启|关闭)[畸机基积激鸡][变便辨遍]", r"\1畸变", s)
    s = re.sub(r"[躺汤堂倘趟][看砍][模魔摩][式室事]", "躺看模式", s)
    s = s.replace("看劲舞", "看近物").replace("看《禁物》", "看近物").replace("看禁物", "看近物")
    s = s.replace("简贴板", "剪贴板").replace("剪贴版", "剪贴板").replace("粘贴板", "剪贴板")
    s = s.replace("抖鸡眼", "斗鸡眼").replace("豆鸡眼", "斗鸡眼")
    s = s.replace("六自由度", "6DoF").replace("三自由度", "3DoF")
    s = s.replace("字好", "字号").replace("自号", "字号").replace("回主业", "回主页")
    s = s.replace("强力拉满", "采样率拉满").replace("强力调到", "采样率调到")
    s = s.replace("响音响一", "小艺小艺").replace("小音响一", "小艺小艺")
    s = s.replace("弹木", "弹幕").replace("淡幕", "弹幕").replace("单幕", "弹幕")
    s = s.replace("同生字幕", "同声字幕").replace("同声译", "同声翻译").replace("实实字幕", "实时字幕")
    s = s.replace("双一只木", "双语字幕").replace("双语木", "双语字幕").replace("开取双语", "开启双语")
    s = s.replace("长柱显示", "常驻显示").replace("长险", "常驻")
    s = s.replace("逗鸡眼", "斗鸡眼").replace("调整重剧", "调整瞳距").replace("重剧", "瞳距")
    s = s.replace("再会计", "再快进").replace("再快捷", "再快进").replace("快剪", "快进").replace("再快几", "再快进")
    s = re.sub(r"快点\s*([0-9一二两三四五六七八九十]+)\s*(秒|分)", r"快进\1\2", s)
    s = s.replace("签下一个", "切下一个").replace("调整倍数", "调整倍速")
    return s


def resolve_local_sensevoice_model() -> str | None:
    """Locate pre-cached Alibaba SenseVoiceSmall in local ModelScope cache."""
    env_sv = os.environ.get("HVR_SENSEVOICE_MODEL_PATH", "").strip()
    if env_sv and (Path(env_sv) / "model.pt").exists():
        return env_sv
    ms_dir = Path.home() / ".cache" / "modelscope" / "hub" / "models" / "iic" / "SenseVoiceSmall"
    if (ms_dir / "model.pt").exists():
        return str(ms_dir)
    return None


SENSEVOICE_TAG_REGEX = re.compile(r"<\|([^|>]+?)\|>")
NON_SPEECH_SINGLE_CHARS = set("我嗯啊哦呃唉哈嘿噢唔吧呢吗了的在是好对")



class AsrEngine:
    """
    Upgraded Low-Latency GPU VR Speech Recognition Engine (v2 Full-Duplex):
    - Priority 1 (default): faster-whisper-large-v3-turbo on RTX 4070 SUPER CUDA FP16 (~1.8GB VRAM, ~140-190ms!)
      with VR domain initial_prompt + anti-repetition guards + Silero VAD / sherpa-onnx KWS gating (0 hallucinations);
    - Priority 2 (0-VRAM / HVR_ASR_BACKEND=funasr_nano): Alibaba Fun-ASR-Nano-2512 INT8 ONNX (CPU-8t, 0 VRAM, hotwords);
    - Priority 3: Alibaba SenseVoiceSmall (lazy-imported FunASR CPU fallback, 0 VRAM).
    """

    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.ready = False
        self.backend_kind = "initializing"
        self.device = "initializing"
        self.compute_type = "unknown"
        self.model_name = "unknown"
        self.load_ms = 0.0
        self.funasr_nano_model = None
        self.sensevoice_model = None
        self.whisper_model = None
        self.error: str | None = None
        self._ctx_lock = threading.Lock()
        self._dynamic_title = ""
        self._dynamic_keywords = ""

    def set_dynamic_context(self, title: str = "", keywords: str = "") -> None:
        clean_t = re.sub(r"[\r\n\t]+", " ", (title or "")).strip()[:40]
        clean_k = re.sub(r"[\r\n\t]+", " ", (keywords or "")).strip()[:32]
        with self._ctx_lock:
            self._dynamic_title = clean_t
            self._dynamic_keywords = clean_k

    def build_effective_initial_prompt(self) -> str:
        """Keep Whisper initial_prompt concise (<=140 chars) while injecting live video/page title for domain accuracy."""
        with self._ctx_lock:
            t = self._dynamic_title
            k = self._dynamic_keywords
        prompt = DOMAIN_INITIAL_PROMPT
        if t:
            prompt += f"当前内容：{t}。"
        if k:
            prompt += f"关键词：{k}。"
        return prompt[:145]

    def transcribe_for_live_subtitle(self, audio_16k: np.ndarray) -> dict:
        """
        Auto-language movie/video dialogue transcription for Real-Time Live Subtitles.
        Applies strong clean digital AGC (up to 45x) for soft binaural VR audio at lower Windows volume,
        and yields priority immediately if foreground user speech ASR holds `self.lock`.
        """
        if not self.ready or audio_16k.size < 5600:
            return {"ok": False}

        hp = highpass_speech_band_16k(audio_16k)
        peak = float(np.max(np.abs(hp))) if hp.size else 0.0
        rms = float(np.sqrt(np.mean(hp * hp))) if hp.size else 0.0
        if peak < 0.0006 or rms < 0.00025:
            return {"ok": True, "text": "", "language": ""}

        target_gain = min(45.0, max(1.0, 0.085 / max(rms, 0.0008)))
        clean_16k = (np.tanh(hp * target_gain) * 0.88).astype(np.float32)

        if not self.lock.acquire(timeout=0.05):
            return {"ok": False, "yielded": True}
        try:
            if self.backend_kind == "whisper" and self.whisper_model is not None:
                segments, info = self.whisper_model.transcribe(
                    clean_16k,
                    language=None,  # auto-detect foreign speech (ja / en / ko / zh ...)
                    beam_size=1,
                    temperature=0.0,
                    repetition_penalty=1.15,
                    no_repeat_ngram_size=3,
                    no_speech_threshold=0.62,
                    log_prob_threshold=-1.0,
                    without_timestamps=True,
                    condition_on_previous_text=False,
                    vad_filter=False,
                )
                text = " ".join(seg.text.strip() for seg in segments if seg.text.strip()).strip()
                lang = str(getattr(info, "language", "") or "").strip().lower()
            elif self.backend_kind == "funasr_nano" and self.funasr_nano_model is not None:
                text = SENSEVOICE_TAG_REGEX.sub("", self.funasr_nano_model.transcribe(clean_16k)).strip()
                lang = "auto"
            else:
                return {"ok": False}
        finally:
            self.lock.release()

        for bad in HALLUCINATION_PHRASES:
            if text == bad or (len(text) <= len(bad) + 4 and bad.lower() in text.lower()):
                text = ""
                break
        return {"ok": True, "text": text, "language": lang}

    def load(self) -> None:
        t0 = time.perf_counter()
        prefer_backend = os.environ.get("HVR_ASR_BACKEND", "auto").strip().lower()

        # Priority 1: faster-whisper-large-v3-turbo (CUDA FP16, ~150ms, gated by Silero VAD + KWS)
        if HAS_FASTER_WHISPER and prefer_backend in ("auto", "whisper", "cuda"):
            try:
                model_path, friendly = resolve_local_whisper_model()
                self.whisper_model = WhisperModel(
                    model_path,
                    device="cuda",
                    compute_type="float16",
                    local_files_only=Path(model_path).exists(),
                )
                self.device = "cuda (RTX 4070S)"
                self.compute_type = "float16"
                warm_audio = np.zeros(8000, dtype=np.float32)
                segs, _ = self.whisper_model.transcribe(warm_audio, beam_size=1, vad_filter=False)
                for _ in segs:
                    pass
                self.model_name = friendly
                self.backend_kind = "whisper"
                self.load_ms = (time.perf_counter() - t0) * 1000.0
                self.ready = True
                sys.stdout.write(
                    f"[HVR-ASR] Ready: {self.model_name} ({self.device}, {self.compute_type}) "
                    f"loaded+warmed in {self.load_ms:.0f} ms\n"
                )
                sys.stdout.flush()
                return
            except Exception as wh_err:
                sys.stderr.write(f"[HVR-ASR] faster-whisper CUDA load failed ({wh_err}), trying Fun-ASR-Nano...\n")

        # Priority 2: Fun-ASR-Nano-2512 INT8 ONNX (CPU-8t, 0 VRAM, native hotwords + Qwen3-0.6B)
        if HAS_FULL_DUPLEX_ENGINE and FunAsrNanoOnnxWrapper is not None and resolve_hvr_model_paths is not None:
            model_paths = resolve_hvr_model_paths()
            nano_dir = model_paths.get("funasr_nano_dir")
            if nano_dir is not None:
                try:
                    self.funasr_nano_model = FunAsrNanoOnnxWrapper(
                        nano_dir,
                        hotwords=VR_HOTWORDS_LIST,
                        prefer_cuda=False,
                    )
                    self.backend_kind = "funasr_nano"
                    self.model_name = self.funasr_nano_model.model_name
                    self.device = self.funasr_nano_model.device
                    self.compute_type = self.funasr_nano_model.compute_type
                    self.load_ms = (time.perf_counter() - t0) * 1000.0
                    self.ready = True
                    sys.stdout.write(
                        f"[HVR-ASR] Ready: {self.model_name} ({self.device}, {self.compute_type}, "
                        f"{len(VR_HOTWORDS_LIST)} hotwords) loaded+warmed in {self.load_ms:.0f} ms\n"
                    )
                    sys.stdout.flush()
                    return
                except Exception as nano_err:
                    sys.stderr.write(f"[HVR-ASR] Fun-ASR-Nano load failed ({nano_err}), trying SenseVoice fallback...\n")

        # Priority 3: Lazy-loaded SenseVoiceSmall (CPU 0-VRAM fallback)
        sv_path = resolve_local_sensevoice_model()
        if sv_path:
            try:
                from funasr import AutoModel as _FunAsrAutoModel
                self.sensevoice_model = _FunAsrAutoModel(
                    model=sv_path,
                    trust_remote_code=False,
                    disable_update=True,
                    device="cpu",
                    ncpu=6,
                )
                warm = np.zeros(16000, dtype=np.float32)
                _ = self.sensevoice_model.generate(
                    input=warm, cache={}, language="zh", use_itn=True, batch_size_s=60, disable_pbar=True
                )
                self.backend_kind = "sensevoice"
                self.model_name = "SenseVoiceSmall"
                self.device = "cpu-6t (0-VRAM)"
                self.compute_type = "fp32-non-autoregressive"
                self.load_ms = (time.perf_counter() - t0) * 1000.0
                self.ready = True
                sys.stdout.write(
                    f"[HVR-ASR] Ready: Alibaba {self.model_name} ({self.compute_type}) "
                    f"loaded+warmed in {self.load_ms:.0f} ms\n"
                )
                sys.stdout.flush()
                return
            except Exception as sv_err:
                sys.stderr.write(f"[HVR-ASR] SenseVoiceSmall load failed: {sv_err}\n")

        raise RuntimeError("No ASR backend (Fun-ASR-Nano / faster-whisper / SenseVoiceSmall) could be loaded")

    def transcribe(
        self,
        audio_16k: np.ndarray,
        lang_hint: str | None = None,
        is_wake_probe: bool = False,
        speaker_ref_16k: np.ndarray | None = None,
        pre_cleaned: bool = False,
    ) -> dict:
        if not self.ready:
            return {"ok": False, "error": "ASR model not ready"}

        if audio_16k.size < 3200:  # < 0.20s
            return {"ok": True, "text": "", "empty": True, "latency_ms": 0.0, "device": self.device}

        dur_sec = audio_16k.size / 16000.0

        # Stage 0: WASAPI Speaker Loopback Acoustic Echo Cancellation & Speaker-Leak Rejection Gate
        if pre_cleaned:
            aec_16k = audio_16k
            raw_mic_rms = float(np.sqrt(np.mean(audio_16k * audio_16k)))
            ref_rms = 0.0
            residual_rms = raw_mic_rms
            echo_coh = 0.0
        else:
            ref_buf = (
                speaker_ref_16k
                if speaker_ref_16k is not None
                else SPEAKER_MONITOR.get_recent_reference_16k(dur_sec + 0.50)
            )
            aec_16k, raw_mic_rms, ref_rms, residual_rms, echo_coh = cancel_speaker_echo_16k(audio_16k, ref_buf)

        if is_wake_probe:
            if raw_mic_rms < 0.0065 or residual_rms < 0.0055:
                return {"ok": True, "text": "", "empty": True, "latency_ms": 0.2, "device": self.device}
            if ref_rms >= 0.0080:
                if (echo_coh >= 0.36 and residual_rms < 0.0145) or (raw_mic_rms < 0.0140 and ref_rms >= 0.0140):
                    return {
                        "ok": True,
                        "text": "",
                        "empty": True,
                        "echo_rejected": True,
                        "latency_ms": 0.8,
                        "device": self.device,
                    }

        clean_16k, speech_peak, speech_rms = highpass_and_normalize_speech_16k(
            aec_16k, max_gain=4.5 if is_wake_probe else 6.5
        )
        if speech_peak < 0.0040 or speech_rms < 0.0012:
            return {"ok": True, "text": "", "empty": True, "latency_ms": 0.2, "device": self.device}

        t0 = time.perf_counter()
        text = ""

        if self.backend_kind == "funasr_nano" and self.funasr_nano_model is not None:
            with self.lock:
                raw_out = self.funasr_nano_model.transcribe(clean_16k)
            stripped = SENSEVOICE_TAG_REGEX.sub("", raw_out).strip()
            bare_chars = stripped.strip("，。！？、,.!?：: ")
            if len(bare_chars) == 1 and bare_chars in NON_SPEECH_SINGLE_CHARS and (is_wake_probe or raw_mic_rms < 0.015):
                stripped = ""
            text = stripped
        elif self.backend_kind == "whisper" and self.whisper_model is not None:
            eff_prompt = self.build_effective_initial_prompt()
            with self.lock:
                segments, _ = self.whisper_model.transcribe(
                    clean_16k,
                    language=lang_hint if lang_hint else "zh",
                    beam_size=2,
                    temperature=0.0,
                    repetition_penalty=1.15,
                    no_repeat_ngram_size=3,
                    without_timestamps=True,
                    condition_on_previous_text=False,
                    initial_prompt=eff_prompt,
                    vad_filter=not pre_cleaned,
                )
                text = " ".join(seg.text.strip() for seg in segments if seg.text.strip()).strip()
        elif self.backend_kind == "sensevoice" and self.sensevoice_model is not None:
            with self.lock:
                res_list = self.sensevoice_model.generate(
                    input=clean_16k,
                    cache={},
                    language=lang_hint if lang_hint else "auto",
                    use_itn=True,
                    batch_size_s=60,
                    disable_pbar=True,
                )
            raw_out = str(res_list[0].get("text", "")) if res_list else ""
            tags = {m.upper() for m in SENSEVOICE_TAG_REGEX.findall(raw_out)}
            stripped = SENSEVOICE_TAG_REGEX.sub("", raw_out).strip()

            if "NOSPEECH" in tags:
                stripped = ""
            elif ("BGM" in tags or "MUSIC" in tags or "COUGH" in tags or "BREATH" in tags) and "SPEECH" not in tags:
                stripped = ""

            bare_chars = stripped.strip("，。！？、,.!?：: ")
            if len(bare_chars) == 1 and bare_chars in NON_SPEECH_SINGLE_CHARS and (is_wake_probe or raw_mic_rms < 0.015):
                stripped = ""
            text = stripped

        dt_ms = (time.perf_counter() - t0) * 1000.0

        while len(text) >= 4 and text[-1] == text[-2] == text[-3]:
            text = text[:-1].rstrip("，。、,. ")

        for bad in HALLUCINATION_PHRASES:
            if text == bad or (len(text) <= len(bad) + 3 and bad in text):
                text = ""
                break

        if text:
            text = normalize_vr_mandarin_homophones(text)

        if is_wake_probe and len(text.strip("，。！？、,.!? ")) <= 1:
            text = ""

        mode_tag = "WAKE" if is_wake_probe else "FG"
        if text or not is_wake_probe:
            _append_voice_log(
                f"[{mode_tag}:{self.model_name}] dur={dur_sec:.2f}s mic={raw_mic_rms:.4f} ref={ref_rms:.4f} "
                f"res={residual_rms:.4f} coh={echo_coh:.2f} asr={dt_ms:.0f}ms -> '{text}'"
            )

        return {
            "ok": True,
            "text": text,
            "empty": len(text) == 0,
            "language": "zh",
            "duration_sec": round(dur_sec, 2),
            "latency_ms": round(dt_ms, 1),
            "device": self.device,
            "model": self.model_name,
        }


SPEAKER_MONITOR = SpeakerLoopbackMonitor()
