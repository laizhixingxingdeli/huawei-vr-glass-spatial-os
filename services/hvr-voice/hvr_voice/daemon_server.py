#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""HTTP Daemon Server (127.0.0.1:17890) + Full-Duplex WS Coordinator (127.0.0.1:17891)."""

from __future__ import annotations

import argparse
import base64
import json
import sys
import threading
import time
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from .asr_loopback import AsrEngine, SPEAKER_MONITOR
from .audio_endpoints import decode_audio_bytes_to_16k_f32, ensure_glasses_audio_endpoints_optimal
from .cloud_assistant import CloudAiAssistant
from .env_config import _append_voice_log
from .profile_and_tts import HAS_EDGE_TTS, HAS_FULL_DUPLEX_ENGINE, TtsEngine

try:
    from .fd_models import KwsVadPipeline, resolve_hvr_model_paths
    from .fd_session import FullDuplexWsServer
except Exception:
    KwsVadPipeline = None  # type: ignore
    FullDuplexWsServer = None  # type: ignore
    resolve_hvr_model_paths = None  # type: ignore

ENGINE = AsrEngine()
TTS_ENGINE = TtsEngine()
AI_ASSISTANT = CloudAiAssistant(TTS_ENGINE)
KWS_VAD: KwsVadPipeline | None = None
WS_SERVER: FullDuplexWsServer | None = None
WS_PORT_ACTIVE = 17891
SERVER_REF: ThreadingHTTPServer | None = None


class AsrRequestHandler(BaseHTTPRequestHandler):
    def log_message(self, fmt: str, *args) -> None:
        return

    def _send_json(self, code: int, payload: dict) -> None:
        body = json.dumps(payload, ensure_ascii=True).encode("ascii")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self) -> None:
        if self.path.startswith("/health"):
            ep = AI_ASSISTANT.resolve_endpoints()
            self._send_json(
                200,
                {
                    "ok": True,
                    "ready": ENGINE.ready,
                    "device": ENGINE.device,
                    "compute_type": ENGINE.compute_type,
                    "model": ENGINE.model_name,
                    "load_ms": round(ENGINE.load_ms, 1),
                    "error": ENGINE.error,
                    "ai_configured": ep["configured"],
                    "ai_provider": ep["provider"],
                    "ai_model": ep["model"],
                    "ai_vision_configured": ep["vision_configured"],
                    "ai_vision_model": ep["vision_model"],
                    "tts_enabled": ep["tts_enabled"],
                    "tts_provider": ep["tts_provider"],
                    "tts_speaker_id": ep["tts_speaker_id"],
                    "tts_voice": ep["tts_voice"],
                    "local_tts_ready": TTS_ENGINE.local_tts_ready,
                    "local_tts_backend": TTS_ENGINE.local_tts_backend,
                    "local_tts_device": TTS_ENGINE.local_tts_device,
                    "edge_tts_available": HAS_EDGE_TTS,
                    "always_on_wake_enabled": ep["always_on_wake_enabled"],
                    "asr_backend": ENGINE.backend_kind,
                    "aec_loopback_active": SPEAKER_MONITOR.active,
                    "aec_active_device": SPEAKER_MONITOR.active_device_name,
                    "aec_recent_rms": round(float(SPEAKER_MONITOR.recent_peak_rms), 5),
                    "full_duplex_ws": bool(WS_SERVER is not None and WS_SERVER.running),
                    "ws_port": WS_PORT_ACTIVE,
                    "kws_ready": bool(KWS_VAD is not None and KWS_VAD.kws_ready),
                    "vad_ready": bool(KWS_VAD is not None and KWS_VAD.vad_ready),
                    "aec_mode": "realtime_nlms",
                    "live_subtitles_supported": True,
                    "user_profile_count": len(AI_ASSISTANT.profile_store.get_all()),
                },
            )
            return
        if self.path.startswith("/user_profile"):
            self._send_json(200, {"ok": True, "preferences": AI_ASSISTANT.profile_store.get_all()})
            return
        self._send_json(404, {"ok": False, "error": "Not found"})

    def do_POST(self) -> None:
        if self.path.startswith("/shutdown"):
            self._send_json(200, {"ok": True, "shutting_down": True})
            if WS_SERVER is not None:
                WS_SERVER.stop()
            if SERVER_REF is not None:
                threading.Thread(target=SERVER_REF.shutdown, daemon=True).start()
            return

        if self.path.startswith("/transcribe"):
            try:
                length = int(self.headers.get("Content-Length", "0"))
                if length <= 0 or length > 25 * 1024 * 1024:
                    self._send_json(400, {"ok": False, "error": "Invalid audio payload size"})
                    return
                raw = self.rfile.read(length)
                fmt_hdr = self.headers.get("X-Audio-Format", "wav").strip().lower()
                lang_hdr = self.headers.get("X-Language", "").strip().lower() or None
                wake_hdr = self.headers.get("X-Wake-Probe", "0").strip() == "1"
                audio_f32 = decode_audio_bytes_to_16k_f32(raw, fmt_hdr)
                res = ENGINE.transcribe(audio_f32, lang_hdr, is_wake_probe=wake_hdr)
                self._send_json(200, res)
            except Exception as ex:
                self._send_json(500, {"ok": False, "error": str(ex)})
            return

        if self.path.startswith("/assistant/clear_memory"):
            AI_ASSISTANT.clear_history()
            self._send_json(200, {"ok": True, "cleared": True})
            return

        if self.path.startswith("/assistant/record_action"):
            try:
                length = int(self.headers.get("Content-Length", "0"))
                req_data = json.loads(self.rfile.read(length).decode("utf-8")) if length > 0 else {}
                AI_ASSISTANT.record_local_action(str(req_data.get("summary", "") or ""))
                self._send_json(200, {"ok": True})
            except Exception as ex:
                self._send_json(500, {"ok": False, "error": str(ex)})
            return

        if self.path.startswith("/asr_context"):
            try:
                length = int(self.headers.get("Content-Length", "0"))
                req_data = json.loads(self.rfile.read(length).decode("utf-8")) if length > 0 else {}
                ENGINE.set_dynamic_context(
                    str(req_data.get("title", "") or ""),
                    str(req_data.get("keywords", "") or ""),
                )
                self._send_json(200, {"ok": True, "prompt": ENGINE.build_effective_initial_prompt()})
            except Exception as ex:
                self._send_json(500, {"ok": False, "error": str(ex)})
            return

        if self.path.startswith("/user_profile"):
            try:
                length = int(self.headers.get("Content-Length", "0"))
                req_data = json.loads(self.rfile.read(length).decode("utf-8")) if length > 0 else {}
                op = str(req_data.get("op", "set") or "set").strip().lower()
                if op == "forget":
                    AI_ASSISTANT.profile_store.forget_preference(str(req_data.get("key", "")))
                else:
                    AI_ASSISTANT.profile_store.set_preference(str(req_data.get("key", "")), str(req_data.get("value", "")))
                self._send_json(200, {"ok": True, "preferences": AI_ASSISTANT.profile_store.get_all()})
            except Exception as ex:
                self._send_json(500, {"ok": False, "error": str(ex)})
            return

        if self.path.startswith("/assistant"):
            try:
                length = int(self.headers.get("Content-Length", "0"))
                if length <= 0 or length > 20 * 1024 * 1024:
                    self._send_json(400, {"ok": False, "error": "Invalid JSON payload size"})
                    return
                raw = self.rfile.read(length).decode("utf-8")
                req_data = json.loads(raw)
                res = AI_ASSISTANT.handle_query(req_data)
                self._send_json(200, res)
            except Exception as ex:
                self._send_json(500, {"ok": False, "error": str(ex)})
            return

        if self.path.startswith("/tts"):
            try:
                length = int(self.headers.get("Content-Length", "0"))
                if length <= 0 or length > 512 * 1024:
                    self._send_json(400, {"ok": False, "error": "Invalid payload size"})
                    return
                req_data = json.loads(self.rfile.read(length).decode("utf-8"))
                ep = AI_ASSISTANT.resolve_endpoints()
                text = str(req_data.get("text", "") or "").strip()
                voice = str(req_data.get("voice", "") or ep["tts_voice"])
                rate = str(req_data.get("rate", "") or ep["tts_rate"])
                provider = str(req_data.get("provider", "") or ep["tts_provider"])
                speaker_id = int(req_data.get("speaker_id", ep["tts_speaker_id"]))
                speed = float(req_data.get("speed", ep["tts_speed"]))
                scene_mode = str(req_data.get("scene_mode", "normal") or "normal")
                t0 = time.perf_counter()
                wav_bytes, backend = TTS_ENGINE.synthesize_wav(
                    text,
                    voice=voice,
                    rate=rate,
                    provider=provider,
                    speaker_id=speaker_id,
                    speed=speed,
                    scene_mode=scene_mode,
                )
                dt_ms = (time.perf_counter() - t0) * 1000.0
                self._send_json(
                    200,
                    {
                        "ok": bool(wav_bytes),
                        "tts_backend": backend,
                        "tts_ms": round(dt_ms, 1),
                        "tts_wav_base64": base64.b64encode(wav_bytes).decode("ascii") if wav_bytes else "",
                    },
                )
            except Exception as ex:
                self._send_json(500, {"ok": False, "error": str(ex)})
            return

        self._send_json(404, {"ok": False, "error": "Not found"})


def _open_local_no_proxy(req_or_url, timeout: float = 0.6):
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    return opener.open(req_or_url, timeout=timeout)


def is_already_running(host: str, port: int) -> bool:
    try:
        with _open_local_no_proxy(f"http://{host}:{port}/health", timeout=0.6) as resp:
            if resp.status == 200:
                data = json.loads(resp.read().decode("utf-8"))
                return bool(data.get("ok")) and ("aec_active_device" in data) and ("live_subtitles_supported" in data)
    except Exception:
        pass
    return False


def stop_stale_daemon_if_needed(host: str, port: int) -> None:
    """If an older daemon without v3.1 AGC live-subtitle loopback is bound on 17890, ask it to /shutdown cleanly."""
    try:
        with _open_local_no_proxy(f"http://{host}:{port}/health", timeout=0.5) as resp:
            data = json.loads(resp.read().decode("utf-8"))
            if data.get("ok") and (("aec_active_device" not in data) or ("live_subtitles_supported" not in data)):
                req = urllib.request.Request(f"http://{host}:{port}/shutdown", data=b"{}", method="POST")
                _open_local_no_proxy(req, timeout=0.8).read()
                time.sleep(0.35)
    except Exception:
        pass


def main() -> int:
    global SERVER_REF, KWS_VAD, WS_SERVER, WS_PORT_ACTIVE
    parser = argparse.ArgumentParser(description="HVR Glasses Full-Duplex KWS/VAD + Fun-ASR-Nano GPU + Real-Time AEC + Streaming TTS Daemon")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=17890)
    parser.add_argument("--ws-port", type=int, default=17891)
    args = parser.parse_args()
    WS_PORT_ACTIVE = args.ws_port

    stop_stale_daemon_if_needed(args.host, args.port)
    if is_already_running(args.host, args.port):
        sys.stdout.write(f"[HVR-AI] Full-duplex daemon already active at http://{args.host}:{args.port} (ws:{args.ws_port})\n")
        return 0

    try:
        SERVER_REF = ThreadingHTTPServer((args.host, args.port), AsrRequestHandler)
    except OSError as bind_err:
        if is_already_running(args.host, args.port):
            return 0
        sys.stderr.write(f"[HVR-AI] Failed to bind {args.host}:{args.port}: {bind_err}\n")
        return 1

    def _loader():
        global KWS_VAD, WS_SERVER
        try:
            ensure_glasses_audio_endpoints_optimal()
            SPEAKER_MONITOR.start()
            if HAS_FULL_DUPLEX_ENGINE and KwsVadPipeline is not None and resolve_hvr_model_paths is not None:
                mpaths = resolve_hvr_model_paths()
                KWS_VAD = KwsVadPipeline(mpaths.get("silero_vad"), mpaths.get("kws_dir"))
                sys.stdout.write(
                    f"[HVR-FD] KWS/VAD ready: kws={KWS_VAD.kws_ready}, vad={KWS_VAD.vad_ready}\n"
                )
                sys.stdout.flush()
            ENGINE.load()
            TTS_ENGINE.load_local_tts()
            if HAS_FULL_DUPLEX_ENGINE and FullDuplexWsServer is not None and KWS_VAD is not None:
                WS_SERVER = FullDuplexWsServer(
                    host=args.host,
                    ws_port=args.ws_port,
                    asr_engine=ENGINE,
                    tts_engine=TTS_ENGINE,
                    ai_assistant=AI_ASSISTANT,
                    kws_vad=KWS_VAD,
                    speaker_monitor=SPEAKER_MONITOR,
                    log_fn=_append_voice_log,
                )
                WS_SERVER.start()
        except Exception as e:
            ENGINE.error = str(e)
            sys.stderr.write(f"[HVR-ASR] Fatal load error: {e}\n")

    threading.Thread(target=_loader, daemon=True).start()
    try:
        SERVER_REF.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        if WS_SERVER is not None:
            WS_SERVER.stop()
        SERVER_REF.server_close()
    return 0


