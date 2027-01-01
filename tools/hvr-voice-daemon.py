#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
Backward-compatible CLI & module entry point for HVR Voice + Multimodal AI Daemon.
Modular implementation lives in `services/hvr-voice/hvr_voice/`.
Strictly binds to 127.0.0.1:17890 (HTTP) and 127.0.0.1:17891 (Full-Duplex WS).
"""

from __future__ import annotations

import sys
from pathlib import Path

_SVC_DIR = str(Path(__file__).resolve().parent.parent / "services" / "hvr-voice")
if _SVC_DIR not in sys.path:
    sys.path.insert(0, _SVC_DIR)

from hvr_voice.asr_loopback import (  # noqa: E402, F401
    AsrEngine,
    SPEAKER_MONITOR,
    SpeakerLoopbackMonitor,
    cancel_speaker_echo_16k,
    highpass_and_normalize_speech_16k,
    highpass_speech_band_16k,
    normalize_vr_mandarin_homophones,
)
from hvr_voice.audio_endpoints import (  # noqa: E402, F401
    clean_text_for_speech,
    decode_audio_bytes_to_16k_f32,
    decode_compressed_audio_to_wav_24k,
    ensure_glasses_audio_endpoints_optimal,
    load_passthrough_pgm_as_jpeg_base64,
    resolve_local_whisper_model,
    wrap_pcm16_mono_to_wav,
)
from hvr_voice.cloud_assistant import CloudAiAssistant  # noqa: E402, F401
from hvr_voice.daemon_server import (  # noqa: E402, F401
    AI_ASSISTANT,
    ENGINE,
    TTS_ENGINE,
    AsrRequestHandler,
    is_already_running,
    main,
    stop_stale_daemon_if_needed,
)
from hvr_voice.env_config import WORKSPACE_ROOT  # noqa: E402, F401
from hvr_voice.profile_and_tts import TtsEngine, UserProfileStore  # noqa: E402, F401

if __name__ == "__main__":
    raise SystemExit(main())
