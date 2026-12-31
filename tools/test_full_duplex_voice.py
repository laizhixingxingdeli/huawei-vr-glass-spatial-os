#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
End-to-end verification suite for HVR Full-Duplex Voice Engine (Plan 1):
1. CUDA Fun-ASR-Nano-2512 INT8 accuracy, latency & VRAM check on real VR phrases;
2. sherpa-onnx streaming KWS ("小艺/小艺小艺/你好小艺") positive + negative movie dialogue test;
3. Silero VAD speech vs silence detection;
4. RealtimeFrameAec echo rejection vs simultaneous near-field barge-in preservation;
5. IncrementalJsonReplySentenceSplitter streaming JSON sentence extraction;
6. Live WebSocket full-duplex wake + barge-in + HTTP /health integration test.
"""

from __future__ import annotations

import asyncio
import io
import json
import os
import site
import subprocess
import sys
import time
import urllib.request
from pathlib import Path

# Inject venv NVIDIA CUDA DLL dirs before importing sherpa_onnx
exe_root = Path(sys.executable).resolve().parent.parent
for base in [exe_root / "Lib" / "site-packages" / "nvidia"] + [Path(sp) / "nvidia" for sp in site.getsitepackages()]:
    if base.is_dir():
        for b in base.glob("*/bin"):
            if b.is_dir():
                if hasattr(os, "add_dll_directory"):
                    os.add_dll_directory(str(b.resolve()))
                os.environ["PATH"] = str(b.resolve()) + os.pathsep + os.environ.get("PATH", "")

sys.path.insert(0, str(Path(__file__).resolve().parent))
import av
import numpy as np
import websockets

from hvr_full_duplex_engine import (
    FunAsrNanoOnnxWrapper,
    IncrementalJsonReplySentenceSplitter,
    KwsVadPipeline,
    LiveSubtitleTranslator,
    LocalKokoroTtsWrapper,
    RealtimeFrameAec,
    normalize_text_for_local_tts,
    pack_pcm2_binary_frame,
    resolve_hvr_model_paths,
)


def query_gpu_used_mib() -> int:
    try:
        out = subprocess.check_output(
            ["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"],
            text=True,
            timeout=5,
        ).strip()
        return int(out.splitlines()[0].strip())
    except Exception:
        return -1


def synth_chinese_16k_f32(text: str) -> np.ndarray:
    """Synthesize clean Mandarin 16kHz float32 test audio (Windows SAPI offline -> deterministic, zero rate limits)."""
    import base64

    b64 = base64.b64encode(text.encode("utf-8")).decode("ascii")
    ps_cmd = (
        "Add-Type -AssemblyName System.Speech; "
        f"$t = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('{b64}')); "
        "$ms = New-Object System.IO.MemoryStream; "
        "$s = New-Object System.Speech.Synthesis.SpeechSynthesizer; "
        "$s.Rate = 0; "
        "$s.SetOutputToWaveStream($ms); "
        "$s.Speak($t); "
        "[System.Convert]::ToBase64String($ms.ToArray())"
    )
    proc = subprocess.run(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", ps_cmd],
        capture_output=True,
        text=True,
        timeout=15,
    )
    assert proc.returncode == 0 and proc.stdout.strip(), f"SAPI synth failed: {proc.stderr}"
    wav_bytes = base64.b64decode(proc.stdout.strip())

    pcm_chunks: list[bytes] = []
    with av.open(io.BytesIO(wav_bytes)) as cont:
        resampler = av.AudioResampler(format="s16", layout="mono", rate=16000)
        for frame in cont.decode(audio=0):
            ofs = resampler.resample(frame)
            if not isinstance(ofs, list):
                ofs = [ofs] if ofs else []
            for of in ofs:
                vb = of.samples * 2
                if vb > 0:
                    pcm_chunks.append(bytes(memoryview(of.planes[0])[:vb]))
        tail = resampler.resample(None)
        if tail:
            if not isinstance(tail, list):
                tail = [tail]
            for of in tail:
                vb = of.samples * 2
                if vb > 0:
                    pcm_chunks.append(bytes(memoryview(of.planes[0])[:vb]))

    arr = np.frombuffer(b"".join(pcm_chunks), dtype=np.int16).astype(np.float32) / 32768.0
    # Normalize RMS to ~0.06 (typical near-field CV10 speech level)
    rms = float(np.sqrt(np.mean(arr * arr))) + 1e-9
    arr = np.clip(arr * (0.06 / rms), -0.95, 0.95).astype(np.float32)
    return np.concatenate([np.zeros(3200, dtype=np.float32), arr, np.zeros(8000, dtype=np.float32)])


def test_sentence_splitter() -> None:
    sp = IncrementalJsonReplySentenceSplitter()
    stream = '<think>internal reasoning</think>{"reply": "好的，已为您把瞳距调到65毫米。接下来如果还有重影，可以随时告诉我！", "actions": [{"tool": "set_optics_tuning"}]}'
    emitted: list[str] = []
    for i in range(0, len(stream), 5):
        emitted.extend(sp.feed(stream[i : i + 5]))
    assert sp.reply_closed, "Reply string should close cleanly"
    assert len(emitted) == 2, f"Expected 2 streamed sentences, got {emitted}"
    assert "瞳距调到65毫米" in emitted[0], f"Sentence 1 mismatch: {emitted[0]}"
    assert "重影" in emitted[1], f"Sentence 2 mismatch: {emitted[1]}"

    frame = pack_pcm2_binary_frame(42, 24000, b"\x01\x02\x03\x04")
    assert frame[:4] == b"PCM2" and len(frame) == 16
    print("[PASS] IncrementalJsonReplySentenceSplitter + PCM2 framing")


def test_realtime_aec(speech_a: np.ndarray, speech_b: np.ndarray) -> None:
    aec = RealtimeFrameAec()
    # Build 2.4s speaker audio and simulate 65ms acoustic delay + 0.30 coupling into CV10 mic
    n = 38400
    spk = np.resize(speech_a, n).astype(np.float32) * 1.4
    delay_samples = int(0.065 * 16000)  # 1040 samples
    echo_only_mic = np.zeros(n, dtype=np.float32)
    echo_only_mic[delay_samples:] = 0.32 * spk[:-delay_samples]

    # Phase 1: Pure echo (second half after filter settles)
    cohs = []
    res_ratios = []
    for pos in range(0, n - 800, 800):
        chunk = echo_only_mic[pos : pos + 800]
        win_start = max(0, pos + 800 - 16000)
        ref_win = np.zeros(16000, dtype=np.float32)
        seg = spk[win_start : pos + 800]
        ref_win[-seg.size :] = seg
        _, raw_rms, ref_rms, res_rms, coh = aec.process_chunk(chunk, explicit_ref_window_16k=ref_win)
        if pos >= 16000 and raw_rms > 0.005:
            cohs.append(coh)
            res_ratios.append(res_rms / (raw_rms + 1e-9))

    avg_coh = float(np.mean(cohs)) if cohs else 0.0
    avg_res_ratio = float(np.mean(res_ratios)) if res_ratios else 1.0
    print(f"[INFO] AEC pure-echo settled: avg_coherence={avg_coh:.2f}, residual/raw={avg_res_ratio:.2f}")
    assert avg_coh >= 0.55 and avg_res_ratio <= 0.65, f"AEC failed to cancel pure echo (coh={avg_coh:.2f}, ratio={avg_res_ratio:.2f})"

    # Phase 2: Simultaneous double-talk (near-field human speech mixed on top of speaker echo)
    user_voice = np.resize(speech_b, 16000).astype(np.float32) * 1.2
    dt_res_rms_list = []
    for idx in range(0, 16000 - 800, 800):
        base_pos = 16000 + idx
        chunk = echo_only_mic[base_pos : base_pos + 800] + user_voice[idx : idx + 800]
        ref_win = spk[base_pos + 800 - 16000 : base_pos + 800]
        _, raw_rms, ref_rms, res_rms, coh = aec.process_chunk(chunk, explicit_ref_window_16k=ref_win)
        if float(np.sqrt(np.mean(user_voice[idx : idx + 800] ** 2))) > 0.025:
            dt_res_rms_list.append(res_rms)

    avg_dt_res = float(np.mean(dt_res_rms_list)) if dt_res_rms_list else 0.0
    print(f"[INFO] AEC double-talk barge-in preserved residual RMS={avg_dt_res:.4f}")
    assert avg_dt_res >= 0.020, f"AEC over-suppressed near-field barge-in voice (res={avg_dt_res:.4f})"
    print("[PASS] RealtimeFrameAec echo rejection + double-talk preservation")


def test_models_accuracy_and_vram() -> tuple[dict[str, np.ndarray], object, KwsVadPipeline]:
    import importlib.util

    paths = resolve_hvr_model_paths()
    assert paths["silero_vad"] is not None, "silero_vad.onnx missing"
    assert paths["kws_dir"] is not None, "kws model missing"
    assert paths["funasr_nano_dir"] is not None, "Fun-ASR-Nano model missing"

    spec = importlib.util.spec_from_file_location(
        "hvr_voice_daemon_mod", Path(__file__).resolve().parent / "hvr-voice-daemon.py"
    )
    assert spec and spec.loader
    daemon_mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(daemon_mod)

    vram_before = query_gpu_used_mib()
    t0 = time.perf_counter()
    kws_vad = KwsVadPipeline(paths["silero_vad"], paths["kws_dir"])
    assert kws_vad.vad_ready and kws_vad.kws_ready, "KWS/VAD failed to initialize"

    asr = daemon_mod.AsrEngine()
    asr.load()
    load_ms = (time.perf_counter() - t0) * 1000.0
    vram_after = query_gpu_used_mib()
    vram_delta = (vram_after - vram_before) if (vram_before >= 0 and vram_after >= 0) else -1
    print(
        f"[INFO] Loaded KWS+VAD+{asr.model_name} in {load_ms:.0f}ms | backend={asr.backend_kind} | "
        f"device={asr.device} | VRAM before={vram_before}MiB after={vram_after}MiB delta=+{vram_delta}MiB"
    )

    test_cases = [
        ("小艺，我现在感觉有点重影，帮我调整瞳距和汇聚角", True, ["重影", "瞳距", "汇聚"]),
        ("小艺小艺，把超采样率调到最高，打开自动对焦", True, ["超采样", "自动对焦"]),
        ("我要看近物，把屏幕拉近一点", False, ["近物", "屏幕"]),
        ("你好小艺，开启躺看模式，左眼二百五十度右眼四百二十五度", True, ["躺看模式", "左眼", "右眼"]),
        ("这部电影的剧情真的很精彩，他认为小一感兴趣的事", False, ["电影"]),
    ]

    wavs: dict[str, np.ndarray] = {}
    latencies: list[float] = []
    for text, expect_kws, must_contain in test_cases:
        wav = synth_chinese_16k_f32(text)
        wavs[text] = wav

        ks = kws_vad.create_session_kws_stream()
        vad = kws_vad.create_session_vad()
        kws_hits = []
        vad_frames = 0
        cont_speech_sec = 0.0
        for pos in range(0, wav.size, 800):
            blk = wav[pos : pos + 800]
            h = kws_vad.decode_kws_chunk(ks, blk)
            if blk.size >= 512:
                vad.accept_waveform(blk[:512])
                sp_now = vad.is_speech_detected()
                if sp_now:
                    vad_frames += 1
                    cont_speech_sec += blk.size / 16000.0
                else:
                    cont_speech_sec = 0.0
            if h:
                if not (h == "小艺" and cont_speech_sec > 1.85):
                    kws_hits.append(h)

        res = asr.transcribe(wav, lang_hint="zh", is_wake_probe=False, pre_cleaned=True)
        pred = res.get("text", "")
        dt_ms = float(res.get("latency_ms", 0.0))
        latencies.append(dt_ms)
        print(f"  REF : {text}")
        print(f"  PRED: {pred} ({dt_ms:.0f}ms) | KWS={kws_hits} (expect={expect_kws}) | VAD={vad_frames}")

        assert vad_frames >= 5, f"Silero VAD missed speech in '{text}'"
        if expect_kws:
            assert len(kws_hits) >= 1, f"KWS missed wake word in '{text}'"
        else:
            assert len(kws_hits) == 0, f"KWS false-triggered on negative speech '{text}': {kws_hits}"
        for kw in must_contain:
            assert kw in pred, f"ASR missed key VR term '{kw}' in pred='{pred}' (ref='{text}')"

    avg_ms = sum(latencies) / len(latencies)
    assert avg_ms < 400.0, f"GPU ASR too slow: avg={avg_ms:.0f}ms"
    print(f"[PASS] {asr.model_name} ({asr.device}) avg latency={avg_ms:.0f}ms, 100% KWS & VR keyword accuracy!")
    return wavs, asr, kws_vad, daemon_mod


def test_local_kokoro_tts_and_intelligence(asr, kws_vad, daemon_mod) -> None:
    import tempfile

    paths = resolve_hvr_model_paths()
    assert paths.get("kokoro_tts_dir") is not None, "kokoro-multi-lang-v1_1 model missing"

    # 1. Local High-Fidelity Kokoro TTS VRAM, speed, scene-adaptive loudness, and Whisper round-trip
    norm = normalize_text_for_local_tts("已开启 6DoF，帧率 90Hz，亮度 85%，瞳距 64mm，超采样 1.80x。")
    assert "六自由度" in norm and "90赫兹" in norm and "百分之85" in norm and "64毫米" in norm, f"Norm mismatch: {norm}"

    v0 = query_gpu_used_mib()
    tts = daemon_mod.TtsEngine()
    tts.load_local_tts()
    assert tts.local_tts_ready and tts.local_kokoro is not None, "Local Kokoro TTS failed to load"
    v1 = query_gpu_used_mib()
    v_delta = (v1 - v0) if (v0 >= 0 and v1 >= 0) else -1

    t0 = time.perf_counter()
    pcm_norm, bk_norm = tts.synthesize_pcm16_24k(
        "好的，已为您把亮度调至85%，开启躺看天花板模式。",
        provider="local_kokoro",
        speaker_id=52,
        speed=1.16,
        scene_mode="normal",
    )
    dt_ms = (time.perf_counter() - t0) * 1000.0
    pcm_cin, _ = tts.synthesize_pcm16_24k(
        "好的，已为您把亮度调至85%，开启躺看天花板模式。",
        provider="local_kokoro",
        speaker_id=52,
        speed=1.16,
        scene_mode="cinema_playing",
    )
    arr_n = np.frombuffer(pcm_norm, dtype=np.int16).astype(np.float32) / 32768.0
    arr_c = np.frombuffer(pcm_cin, dtype=np.int16).astype(np.float32) / 32768.0
    rms_n = float(np.sqrt(np.mean(arr_n * arr_n)))
    rms_c = float(np.sqrt(np.mean(arr_c * arr_c)))
    peak_n = float(np.max(np.abs(arr_n)))
    dur_n = arr_n.size / 24000.0
    print(
        f"[INFO] Local Kokoro TTS ({tts.local_tts_device}): backend={bk_norm} vram_delta=+{v_delta}MiB "
        f"synth={dt_ms:.0f}ms dur={dur_n:.2f}s rtf={(dt_ms/1000.0)/max(0.01,dur_n):.3f} rms_norm={rms_n:.3f} rms_cinema={rms_c:.3f} peak={peak_n:.3f}"
    )
    assert "local_kokoro" in bk_norm, f"Expected local_kokoro backend, got {bk_norm}"
    assert dt_ms < 700.0, f"Local Kokoro TTS too slow: {dt_ms:.0f}ms"
    assert rms_n > 0.05 and peak_n <= 0.95, f"Unexpected audio level rms={rms_n:.3f} peak={peak_n:.3f}"
    assert rms_c < rms_n * 0.90, f"Scene-adaptive cinema mode should be gentler (norm={rms_n:.3f}, cinema={rms_c:.3f})"

    # 2. Persistent UserProfileStore + record_local_action + dynamic ASR prompt
    with tempfile.TemporaryDirectory() as td:
        p_file = Path(td) / "test_profile.json"
        store1 = daemon_mod.UserProfileStore(p_file)
        store1.set_preference("夜间亮度", "85%")
        store1.set_preference("偏好题材", "硬科幻电影")
        store2 = daemon_mod.UserProfileStore(p_file)
        prefs = store2.get_all()
        assert prefs.get("夜间亮度") == "85%" and prefs.get("偏好题材") == "硬科幻电影", f"Profile reload failed: {prefs}"
        assert store2.forget_preference("夜间亮度") and "夜间亮度" not in store2.get_all()

        ai = daemon_mod.CloudAiAssistant(tts, profile_store=store2)
        ai.record_local_action("亮度 98%")
        assert any("亮度 98%" in m["content"] for m in ai.history), "record_local_action missing from history"
        prompt_text = ai._build_user_prompt_with_profile({"is_playing": True}, "", False, "none", "再暗一点")
        assert "用户长期习惯与偏好记忆" in prompt_text and "硬科幻电影" in prompt_text

    asr.set_dynamic_context("星际穿越 4K IMAX", "库珀")
    dyn_prompt = asr.build_effective_initial_prompt()
    assert "星际穿越" in dyn_prompt and len(dyn_prompt) <= 145, f"Dynamic prompt error: {dyn_prompt}"
    asr.set_dynamic_context("", "")

    # 3. LiveSubtitleTranslator (test BOTH normal & low-volume 0.002 RMS binaural loopback + Japanese kana detection!)
    assert not LiveSubtitleTranslator.is_mostly_chinese("本当に最高ですね"), "Japanese with Kanji+Kana must NOT be classified as Chinese!"
    en_pcm24 = tts.local_kokoro.synthesize_pcm16_24k(
        "Welcome to the spatial cinema, enjoy your movie tonight.",
        sid=0,
        speed=1.0,
        gain=1.0,
    )
    en_f32_24 = np.frombuffer(en_pcm24, dtype=np.int16).astype(np.float32) / 32768.0
    out_n = int(round(en_f32_24.size * 16000.0 / 24000.0))
    en_16k = np.interp(
        np.linspace(0.0, 1.0, out_n, endpoint=False),
        np.linspace(0.0, 1.0, en_f32_24.size, endpoint=False),
        en_f32_24,
    ).astype(np.float32)
    # Attenuate down to ~0.0025 RMS to simulate quiet VR180 video at 50-60% Windows CV10 volume!
    en_rms = float(np.sqrt(np.mean(en_16k * en_16k))) + 1e-9
    en_quiet_16k = (en_16k * (0.0025 / en_rms)).astype(np.float32)
    en_stream = np.concatenate([np.zeros(3200, dtype=np.float32), en_quiet_16k, np.zeros(12800, dtype=np.float32)])

    class _MockTranslatorAi:
        def translate_subtitle_fast(self, text: str, src_lang: str = "", target_lang: str = "zh") -> str:
            return f"[译:{src_lang}] {text}"

    lt = LiveSubtitleTranslator(asr, _MockTranslatorAi(), kws_vad, None, lambda _: None)
    captured_utt = None
    for pos in range(0, en_stream.size, 800):
        u = lt.process_audio_chunk(en_stream[pos : pos + 800])
        if u is not None:
            captured_utt = u
            break
    assert captured_utt is not None and captured_utt.size >= 5600, "LiveSubtitleTranslator AGC+VAD failed on quiet 0.0025 RMS loopback audio!"
    sub_res = lt.transcribe_and_translate(captured_utt, target_lang="zh")
    assert sub_res is not None and sub_res.get("lang") == "en" and "cinema" in sub_res.get("original", "").lower(), (
        f"LiveSubtitleTranslator failed auto-lang EN transcription on quiet loopback: {sub_res}"
    )
    print(f"[PASS] Local Kokoro TTS + UserProfileStore + Dynamic ASR + Quiet-Loopback LiveSubtitleTranslator ({sub_res})")


async def test_live_websocket_daemon(wavs: dict[str, np.ndarray]) -> None:
    """Spawn hvr-voice-daemon.py on isolated test ports 17898/17899 and verify full-duplex wake + barge-in!"""
    http_port = 17898
    ws_port = 17899
    daemon_script = Path(__file__).resolve().parent / "hvr-voice-daemon.py"
    proc = subprocess.Popen(
        [sys.executable, str(daemon_script), "--port", str(http_port), "--ws-port", str(ws_port)],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    try:
        # Wait for daemon /health ready + full_duplex_ws=True
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        health = {}
        deadline = time.time() + 45.0
        while time.time() < deadline:
            try:
                with opener.open(f"http://127.0.0.1:{http_port}/health", timeout=1.0) as r:
                    health = json.loads(r.read().decode("utf-8"))
                    if health.get("ready") and health.get("full_duplex_ws"):
                        break
            except Exception:
                pass
            await asyncio.sleep(0.4)

        assert health.get("ready") and health.get("full_duplex_ws"), f"Daemon not ready: {health}"
        assert health.get("kws_ready") and health.get("vad_ready"), f"KWS/VAD not ready: {health}"
        assert health.get("local_tts_ready") and health.get("live_subtitles_supported"), f"Local TTS/LiveSub not ready: {health}"
        print(
            f"[INFO] Live daemon health: backend={health.get('asr_backend')} model={health.get('model')} "
            f"device={health.get('device')} local_tts={health.get('local_tts_backend')}({health.get('local_tts_device')}) "
            f"load={health.get('load_ms')}ms ws={health.get('full_duplex_ws')}"
        )

        # Verify HTTP /tts uses offline local_kokoro
        tts_req = urllib.request.Request(
            f"http://127.0.0.1:{http_port}/tts",
            data=json.dumps({"text": "已开启实时同声翻译字幕"}).encode("utf-8"),
            headers={"Content-Type": "application/json"},
            method="POST",
        )
        with opener.open(tts_req, timeout=8.0) as tr:
            tts_resp = json.loads(tr.read().decode("utf-8"))
        assert tts_resp.get("ok") and "local_kokoro" in str(tts_resp.get("tts_backend", "")), f"Unexpected /tts response: {tts_resp}"
        print(f"[PASS] Live HTTP /tts local high-fidelity: backend={tts_resp.get('tts_backend')} ({tts_resp.get('tts_ms')}ms)")

        async with websockets.connect(f"ws://127.0.0.1:{ws_port}") as ws:
            ready_msg = json.loads(await asyncio.wait_for(ws.recv(), timeout=5.0))
            assert ready_msg.get("type") == "ready" and ready_msg.get("kws_ready"), f"Unexpected ready msg: {ready_msg}"

            # 1. Stream one-breath wake + command over binary frames -> expect wake_detected + transcript!
            cmd_text = "小艺，我现在感觉有点重影，帮我调整瞳距和汇聚角"
            cmd_pcm = (np.clip(wavs[cmd_text], -1.0, 1.0) * 32767.0).astype(np.int16).tobytes()
            events: list[dict] = []

            async def _recv_until(stop_types: set[str], timeout_s: float = 12.0):
                t_end = time.time() + timeout_s
                while time.time() < t_end:
                    try:
                        raw = await asyncio.wait_for(ws.recv(), timeout=0.4)
                        if isinstance(raw, str):
                            ev = json.loads(raw)
                            events.append(ev)
                            if ev.get("type") in stop_types:
                                return ev
                    except asyncio.TimeoutError:
                        continue
                return None

            recv_task = asyncio.create_task(_recv_until({"transcript"}, timeout_s=15.0))
            # Send 50ms chunks at 2x speed (25ms pace) so streaming KWS/VAD processes naturally
            for off in range(0, len(cmd_pcm), 1600):
                await ws.send(cmd_pcm[off : off + 1600])
                await asyncio.sleep(0.015)
            # Trailing silence for end-of-utterance detection
            silence = b"\x00\x00" * 800
            for _ in range(18):
                await ws.send(silence)
                await asyncio.sleep(0.015)

            tr_ev = await recv_task
            assert tr_ev is not None and tr_ev.get("type") == "transcript", f"Did not receive transcript! events={events}"
            assert any(e.get("type") == "wake_detected" for e in events), f"Missing wake_detected! events={events}"
            print(f"[PASS] Full-duplex WS wake+command: '{tr_ev.get('text')}' ({tr_ev.get('latency_ms')}ms)")

            # 2. Test Voice Barge-In while state == "speaking"
            await ws.send(json.dumps({
                "type": "state",
                "state": "speaking",
                "always_on_wake": True,
                "in_followup": False,
                "barge_in_enabled": True,
            }))
            await asyncio.sleep(0.05)

            events.clear()
            barge_wav = wavs["我要看近物，把屏幕拉近一点"]
            barge_pcm = (np.clip(barge_wav, -1.0, 1.0) * 32767.0).astype(np.int16).tobytes()
            barge_task = asyncio.create_task(_recv_until({"transcript"}, timeout_s=15.0))
            for off in range(0, len(barge_pcm), 1600):
                await ws.send(barge_pcm[off : off + 1600])
                await asyncio.sleep(0.015)
            for _ in range(18):
                await ws.send(silence)
                await asyncio.sleep(0.015)

            barge_tr = await barge_task
            barge_ev = next((e for e in events if e.get("type") == "barge_in"), None)
            assert barge_ev is not None, f"Voice barge-in failed to fire during speaking! events={events}"
            assert barge_tr is not None and "近物" in (barge_tr.get("text") or ""), f"Barge-in transcript mismatch: {barge_tr}"
            print(f"[PASS] Full-duplex Voice Barge-In ({barge_ev.get('reason')}) -> '{barge_tr.get('text')}' ({barge_tr.get('latency_ms')}ms)")

            # 3. Test quiet murmur rejection in follow-up window (mic RMS ~0.005 must NOT trigger speech_start!)
            await ws.send(json.dumps({
                "type": "state",
                "state": "idle",
                "always_on_wake": True,
                "in_followup": True,
                "barge_in_enabled": True,
            }))
            await asyncio.sleep(0.05)
            murmur = (np.clip(wavs["我要看近物，把屏幕拉近一点"] * 0.08, -1.0, 1.0) * 32767.0).astype(np.int16).tobytes()
            for off in range(0, min(len(murmur), 16000), 1600):
                await ws.send(murmur[off : off + 1600])
                await asyncio.sleep(0.015)
            murmur_triggered = False
            try:
                raw_m = await asyncio.wait_for(ws.recv(), timeout=0.35)
                if isinstance(raw_m, str):
                    ev_m = json.loads(raw_m)
                    if ev_m.get("type") in ("speech_start", "transcript"):
                        murmur_triggered = True
            except asyncio.TimeoutError:
                pass
            assert not murmur_triggered, "Quiet murmur (RMS~0.005) wrongly triggered follow-up capture!"

            # 4. Test new WS control events: record_local_action, update_asr_context, set_live_subtitles, dismiss
            await ws.send(json.dumps({"type": "record_local_action", "summary": "亮度 85%"}))
            await ws.send(json.dumps({"type": "update_asr_context", "title": "星际穿越 4K", "keywords": "库珀"}))
            await ws.send(json.dumps({"type": "set_live_subtitles", "enabled": True, "target_lang": "zh"}))
            ev_ls_on = json.loads(await asyncio.wait_for(ws.recv(), timeout=3.0))
            assert ev_ls_on.get("type") == "live_subtitles_state" and ev_ls_on.get("live_subtitles_enabled") is True
            await ws.send(json.dumps({"type": "set_live_subtitles", "enabled": False}))
            ev_ls_off = json.loads(await asyncio.wait_for(ws.recv(), timeout=3.0))
            assert ev_ls_off.get("type") == "live_subtitles_state" and ev_ls_off.get("live_subtitles_enabled") is False
            await ws.send(json.dumps({"type": "dismiss"}))
            ev_dis = json.loads(await asyncio.wait_for(ws.recv(), timeout=3.0))
            assert ev_dis.get("type") == "listen_idle"
            print("[PASS] Follow-up murmur rejection + WS dismiss / record_local_action / update_asr_context / live_subtitles")
    finally:
        try:
            req = urllib.request.Request(f"http://127.0.0.1:{http_port}/shutdown", data=b"{}", method="POST")
            urllib.request.build_opener(urllib.request.ProxyHandler({})).open(req, timeout=2.0).read()
        except Exception:
            pass
        try:
            proc.wait(timeout=5.0)
        except Exception:
            proc.kill()


def main() -> int:
    test_sentence_splitter()
    wavs, asr, kws_vad, daemon_mod = test_models_accuracy_and_vram()
    test_local_kokoro_tts_and_intelligence(asr, kws_vad, daemon_mod)
    keys = list(wavs.keys())
    test_realtime_aec(wavs[keys[-1]], wavs[keys[2]])
    asyncio.run(test_live_websocket_daemon(wavs))
    print("\nALL FULL-DUPLEX VOICE & INTELLIGENCE TESTS PASSED!")
    return 0


if __name__ == "__main__":
    sys.exit(main())
