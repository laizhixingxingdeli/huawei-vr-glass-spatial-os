#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""CV10 audio endpoint tuning, Whisper model discovery, PyAV audio transcoding & PGM passthrough encoding."""

from __future__ import annotations

import base64
import io
import json
import os
import re
import subprocess
import sys
import time
import wave
from pathlib import Path

from .env_config import PASSTHROUGH_PGM_PATH

import av
import numpy as np

def ensure_glasses_audio_endpoints_optimal() -> dict:
    """
    Windows USB Audio Class defaults '麦克风 (HUAWEI GLASS CV10)' to ~53% scalar (-44 dB logarithmic attenuation!),
    which makes normal speech 150x quieter (RMS ~0.00002) and causes '未听到说话声'.
    Automatically unmute and set CV10 Mic to 100% (0 dB full sensitivity) and ensure CV10 Speakers are unmuted.
    """
    result = {"mic_boosted": False, "speaker_checked": False}
    if os.name != "nt":
        return result

    try:
        import ctypes
        import uuid
        from ctypes import wintypes

        ole32 = ctypes.oledll.ole32
        ole32.CoInitialize(None)

        class GUID(ctypes.Structure):
            _fields_ = [
                ("Data1", wintypes.DWORD),
                ("Data2", wintypes.WORD),
                ("Data3", wintypes.WORD),
                ("Data4", wintypes.BYTE * 8),
            ]

            def __init__(self, s: str) -> None:
                ctypes.memmove(ctypes.byref(self), uuid.UUID(s).bytes_le, 16)

        class PROPERTYKEY(ctypes.Structure):
            _fields_ = [("fmtid", GUID), ("pid", wintypes.DWORD)]

        class PROPVARIANT(ctypes.Structure):
            _fields_ = [
                ("vt", wintypes.WORD),
                ("r1", wintypes.WORD),
                ("r2", wintypes.WORD),
                ("r3", wintypes.WORD),
                ("p", ctypes.c_wchar_p),
                ("p2", ctypes.c_void_p),
            ]

        clsid_enum = GUID("{BCDE0395-E52F-467C-8E3D-C4579291692E}")
        iid_enum = GUID("{A95664D2-9614-4F35-A746-DE8DB63617E6}")
        iid_epv = GUID("{5CDF2C82-841E-4546-9722-0CF74078229A}")
        pkey_name = PROPERTYKEY(GUID("{A45C254E-DF1C-4EFD-8020-67D146A850E0}"), 14)

        enum_ptr = ctypes.c_void_p()
        ole32.CoCreateInstance(
            ctypes.byref(clsid_enum), None, 23, ctypes.byref(iid_enum), ctypes.byref(enum_ptr)
        )
        vtbl_enum = ctypes.cast(
            ctypes.cast(enum_ptr, ctypes.POINTER(ctypes.c_void_p))[0], ctypes.POINTER(ctypes.c_void_p)
        )
        enum_endpoints = ctypes.WINFUNCTYPE(
            ctypes.HRESULT, ctypes.c_void_p, ctypes.c_int, wintypes.DWORD, ctypes.POINTER(ctypes.c_void_p)
        )(vtbl_enum[3])

        for flow_id, is_capture in ((1, True), (0, False)):
            coll_ptr = ctypes.c_void_p()
            enum_endpoints(enum_ptr, flow_id, 1, ctypes.byref(coll_ptr))
            vtbl_coll = ctypes.cast(
                ctypes.cast(coll_ptr, ctypes.POINTER(ctypes.c_void_p))[0], ctypes.POINTER(ctypes.c_void_p)
            )
            get_count = ctypes.WINFUNCTYPE(
                ctypes.HRESULT, ctypes.c_void_p, ctypes.POINTER(wintypes.UINT)
            )(vtbl_coll[3])
            get_item = ctypes.WINFUNCTYPE(
                ctypes.HRESULT, ctypes.c_void_p, wintypes.UINT, ctypes.POINTER(ctypes.c_void_p)
            )(vtbl_coll[4])

            cnt = wintypes.UINT()
            get_count(coll_ptr, ctypes.byref(cnt))
            for idx in range(cnt.value):
                dev = ctypes.c_void_p()
                get_item(coll_ptr, idx, ctypes.byref(dev))
                vtbl_dev = ctypes.cast(
                    ctypes.cast(dev, ctypes.POINTER(ctypes.c_void_p))[0], ctypes.POINTER(ctypes.c_void_p)
                )
                activate = ctypes.WINFUNCTYPE(
                    ctypes.HRESULT,
                    ctypes.c_void_p,
                    ctypes.POINTER(GUID),
                    wintypes.DWORD,
                    ctypes.c_void_p,
                    ctypes.POINTER(ctypes.c_void_p),
                )(vtbl_dev[3])
                open_store = ctypes.WINFUNCTYPE(
                    ctypes.HRESULT, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(ctypes.c_void_p)
                )(vtbl_dev[4])

                store = ctypes.c_void_p()
                open_store(dev, 0, ctypes.byref(store))
                vtbl_store = ctypes.cast(
                    ctypes.cast(store, ctypes.POINTER(ctypes.c_void_p))[0], ctypes.POINTER(ctypes.c_void_p)
                )
                get_val = ctypes.WINFUNCTYPE(
                    ctypes.HRESULT,
                    ctypes.c_void_p,
                    ctypes.POINTER(PROPERTYKEY),
                    ctypes.POINTER(PROPVARIANT),
                )(vtbl_store[5])
                pv = PROPVARIANT()
                get_val(store, ctypes.byref(pkey_name), ctypes.byref(pv))
                fname = (pv.p or "").upper()
                if ("HUAWEI" not in fname) and ("CV10" not in fname) and ("GLASS" not in fname):
                    continue

                epv = ctypes.c_void_p()
                activate(dev, ctypes.byref(iid_epv), 23, None, ctypes.byref(epv))
                vtbl_epv = ctypes.cast(
                    ctypes.cast(epv, ctypes.POINTER(ctypes.c_void_p))[0], ctypes.POINTER(ctypes.c_void_p)
                )
                set_vol = ctypes.WINFUNCTYPE(
                    ctypes.HRESULT, ctypes.c_void_p, ctypes.c_float, ctypes.c_void_p
                )(vtbl_epv[7])
                get_vol = ctypes.WINFUNCTYPE(
                    ctypes.HRESULT, ctypes.c_void_p, ctypes.POINTER(ctypes.c_float)
                )(vtbl_epv[9])
                set_mute = ctypes.WINFUNCTYPE(
                    ctypes.HRESULT, ctypes.c_void_p, wintypes.BOOL, ctypes.c_void_p
                )(vtbl_epv[14])

                cur_vol = ctypes.c_float()
                get_vol(epv, ctypes.byref(cur_vol))
                set_mute(epv, 0, None)
                if is_capture:
                    if cur_vol.value < 0.98:
                        set_vol(epv, 1.0, None)
                    result["mic_boosted"] = True
                else:
                    if cur_vol.value < 0.45:
                        set_vol(epv, 0.80, None)
                    result["speaker_checked"] = True
    except Exception as ex:
        sys.stderr.write(f"[HVR-AUDIO] CoreAudio CV10 gain check warning: {ex}\n")

    return result


def resolve_local_whisper_model() -> tuple[str, str]:
    """Locate pre-cached faster-whisper-large-v3-turbo on disk first for instant offline startup."""
    env_override = os.environ.get("HVR_WHISPER_MODEL_PATH", "").strip()
    if env_override and Path(env_override).exists():
        return env_override, Path(env_override).name

    hf_hub = Path.home() / ".cache" / "huggingface" / "hub"
    preferred = [
        ("models--mobiuslabsgmbh--faster-whisper-large-v3-turbo", "faster-whisper-large-v3-turbo"),
        ("models--Systran--faster-whisper-tiny", "faster-whisper-tiny"),
    ]
    for repo_dir_name, friendly_name in preferred:
        snaps_dir = hf_hub / repo_dir_name / "snapshots"
        if snaps_dir.is_dir():
            for snap in sorted(snaps_dir.iterdir(), reverse=True):
                if (snap / "model.bin").exists() and (snap / "config.json").exists():
                    return str(snap), friendly_name

    return "mobiuslabsgmbh/faster-whisper-large-v3-turbo", "faster-whisper-large-v3-turbo"


def decode_audio_bytes_to_16k_f32(raw_bytes: bytes, fmt_header: str) -> np.ndarray:
    """Decode WAV or raw 16kHz mono PCM16 bytes into normalized 16kHz mono float32 [-1, 1]."""
    if not raw_bytes:
        return np.zeros(0, dtype=np.float32)

    if fmt_header == "pcm16_16k" or raw_bytes[:4] != b"RIFF":
        pcm = np.frombuffer(raw_bytes, dtype=np.int16).astype(np.float32) / 32768.0
        return pcm

    with wave.open(io.BytesIO(raw_bytes), "rb") as wf:
        channels = wf.getnchannels()
        sampwidth = wf.getsampwidth()
        framerate = wf.getframerate()
        nframes = wf.getnframes()
        frames = wf.readframes(nframes)

    if sampwidth == 2:
        audio = np.frombuffer(frames, dtype=np.int16).astype(np.float32) / 32768.0
    elif sampwidth == 4:
        audio = np.frombuffer(frames, dtype=np.int32).astype(np.float32) / 2147483648.0
    elif sampwidth == 1:
        audio = (np.frombuffer(frames, dtype=np.uint8).astype(np.float32) - 128.0) / 128.0
    else:
        raise ValueError(f"Unsupported WAV sample width: {sampwidth}")

    if channels > 1:
        audio = audio.reshape(-1, channels).mean(axis=1)

    if framerate != 16000 and audio.size > 0:
        target_len = max(1, int(round(audio.size * 16000.0 / float(framerate))))
        x_old = np.linspace(0.0, 1.0, num=audio.size, endpoint=False)
        x_new = np.linspace(0.0, 1.0, num=target_len, endpoint=False)
        audio = np.interp(x_new, x_old, audio).astype(np.float32)

    return audio


def wrap_pcm16_mono_to_wav(pcm16_bytes: bytes, sample_rate: int = 24000, pad_lead_ms: int = 65) -> bytes:
    """Wrap raw signed 16-bit little-endian mono PCM bytes into a RIFF WAVE container with soft DAC wake lead-in."""
    lead_samples = max(0, int(sample_rate * pad_lead_ms / 1000))
    lead_silence = b"\x00\x00" * lead_samples
    tail_silence = b"\x00\x00" * int(sample_rate * 0.04)
    buf = io.BytesIO()
    with wave.open(buf, "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(sample_rate)
        wf.writeframes(lead_silence + pcm16_bytes + tail_silence)
    return buf.getvalue()


def decode_compressed_audio_to_wav_24k(audio_bytes: bytes, target_rate: int = 24000) -> bytes:
    """
    Decode MP3/Opus/AAC/WAV bytes in-memory via PyAV into gapless 24kHz 16-bit Mono PCM WAV.
    IMPORTANT: Slice exact `of.samples * 2` bytes (never `bytes(of.planes[0])`, which includes
    FFmpeg's 64-byte SIMD alignment padding at the end of every 24ms MP3 frame and causes 41Hz stutter!).
    """
    if not audio_bytes:
        return b""
    if audio_bytes[:4] == b"RIFF" and b"WAVE" in audio_bytes[:16]:
        return audio_bytes

    pcm_chunks: list[bytes] = []
    with av.open(io.BytesIO(audio_bytes)) as container:
        resampler = av.AudioResampler(format="s16", layout="mono", rate=target_rate)
        for frame in container.decode(audio=0):
            out_frames = resampler.resample(frame)
            if not isinstance(out_frames, list):
                out_frames = [out_frames] if out_frames is not None else []
            for of in out_frames:
                valid_bytes = of.samples * 2
                if valid_bytes > 0:
                    pcm_chunks.append(bytes(memoryview(of.planes[0])[:valid_bytes]))
        tail = resampler.resample(None)
        if tail:
            if not isinstance(tail, list):
                tail = [tail]
            for of in tail:
                valid_bytes = of.samples * 2
                if valid_bytes > 0:
                    pcm_chunks.append(bytes(memoryview(of.planes[0])[:valid_bytes]))

    raw_pcm = b"".join(pcm_chunks)
    return wrap_pcm16_mono_to_wav(raw_pcm, target_rate) if raw_pcm else b""


def load_passthrough_pgm_as_jpeg_base64(pgm_path: Path | None = None, max_age_sec: float = 20.0) -> tuple[str, str]:
    """Read latest 640x480 P5 PGM exported by C++ OpenXR runtime and encode to JPEG base64 via PyAV."""
    target = pgm_path or PASSTHROUGH_PGM_PATH
    if not target.exists():
        return "", "未找到前置透视相机快照（当前可能处于 166g 裸镜无摄像头模式）"

    try:
        age = time.time() - target.stat().st_mtime
        if age > max_age_sec:
            return "", f"透视相机快照已过期 ({age:.0f}s 前)，请确认 6DoF 摄像头已插好"

        raw = target.read_bytes()
        if not raw.startswith(b"P5"):
            return "", "透视快照格式无效"

        # Parse P5 header: P5 <width> <height> <maxval>\n<binary>
        idx = 0
        tokens: list[bytes] = []
        n = len(raw)
        while len(tokens) < 4 and idx < n:
            while idx < n and raw[idx] in b" \t\r\n":
                idx += 1
            if idx < n and raw[idx] == ord("#"):
                while idx < n and raw[idx] != ord("\n"):
                    idx += 1
                continue
            start = idx
            while idx < n and raw[idx] not in b" \t\r\n":
                idx += 1
            if idx > start:
                tokens.append(raw[start:idx])

        if len(tokens) < 4:
            return "", "PGM 头解析失败"

        # Skip single whitespace byte before raster
        if idx < n and raw[idx] in b" \t\r\n":
            idx += 1

        w = int(tokens[1])
        h = int(tokens[2])
        pixels = raw[idx : idx + w * h]
        if len(pixels) < w * h:
            return "", "PGM 像素长度不足"

        gray = np.frombuffer(pixels, dtype=np.uint8).reshape((h, w))
        rgb = np.stack([gray, gray, gray], axis=-1)

        out_buf = io.BytesIO()
        with av.open(out_buf, mode="w", format="mjpeg") as container:
            stream = container.add_stream("mjpeg", rate=1)
            if hasattr(stream, "codec_context") and stream.codec_context is not None:
                stream.codec_context.width = w
                stream.codec_context.height = h
                stream.codec_context.pix_fmt = "yuvj420p"
            else:
                stream.width = w
                stream.height = h
                stream.pix_fmt = "yuvj420p"
            vframe = av.VideoFrame.from_ndarray(rgb, format="rgb24")
            for packet in stream.encode(vframe):
                container.mux(packet)
            for packet in stream.encode(None):
                container.mux(packet)

        jpg_bytes = out_buf.getvalue()
        if not jpg_bytes:
            return "", "JPEG 编码为空"
        return base64.b64encode(jpg_bytes).decode("ascii"), ""
    except Exception as ex:
        return "", f"读取透视画面失败: {ex}"


def clean_text_for_speech(text: str) -> str:
    """Strip markdown symbols, URLs, and code fences so TTS sounds natural in the glasses."""
    if not text:
        return ""
    s = re.sub(r"https?://\S+", "", text)
    s = re.sub(r"[*_`#~>]+", "", s)
    s = re.sub(r"\s+", " ", s).strip()
    return s[:360]


