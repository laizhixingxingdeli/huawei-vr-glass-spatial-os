#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
Backward-compatible re-export entry point for HVR Full-Duplex Streaming Voice Engine.
Implementation lives in `services/hvr-voice/hvr_voice/`.
"""

from __future__ import annotations

import sys
from pathlib import Path

_SVC_DIR = str(Path(__file__).resolve().parent.parent / "services" / "hvr-voice")
if _SVC_DIR not in sys.path:
    sys.path.insert(0, _SVC_DIR)

from hvr_voice.env_config import (  # noqa: E402, F401
    DEFAULT_KWS_KEYWORDS_CONTENT,
    HVR_MODEL_CACHE_DIR,
    VR_HOTWORDS_LIST,
)
from hvr_voice.fd_aec_splitter import (  # noqa: E402, F401
    IncrementalJsonReplySentenceSplitter,
    RealtimeFrameAec,
)
from hvr_voice.fd_models import (  # noqa: E402, F401
    HAS_SHERPA_ONNX,
    FunAsrNanoOnnxWrapper,
    KwsVadPipeline,
    LiveSubtitleTranslator,
    LocalKokoroTtsWrapper,
    ensure_kws_keywords_file,
    normalize_text_for_local_tts,
    pack_pcm2_binary_frame,
    resolve_hvr_model_paths,
)
from hvr_voice.fd_session import (  # noqa: E402, F401
    HAS_WEBSOCKETS,
    FullDuplexVoiceSession,
    FullDuplexWsServer,
)
