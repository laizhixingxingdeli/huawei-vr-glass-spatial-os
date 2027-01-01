#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Full-Duplex Voice Session State Machine & WebSocket Server (ws://127.0.0.1:17891)."""

from __future__ import annotations

import asyncio
import collections
import concurrent.futures
import json
import re
import sys
import threading
import time
from typing import Callable

import numpy as np

try:
    import websockets
    from websockets.asyncio.server import serve as ws_serve
    HAS_WEBSOCKETS = True
except Exception:
    websockets = None  # type: ignore
    ws_serve = None  # type: ignore
    HAS_WEBSOCKETS = False

from .fd_aec_splitter import IncrementalJsonReplySentenceSplitter, RealtimeFrameAec
from .fd_models import KwsVadPipeline, LiveSubtitleTranslator, pack_pcm2_binary_frame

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
