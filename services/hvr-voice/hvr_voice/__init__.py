#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""HUAWEI VR Glass Voice & Multimodal AI Service Package."""

from .env_config import (
    AI_CONFIG_PATH,
    DEFAULT_KWS_KEYWORDS_CONTENT,
    HVR_MODEL_CACHE_DIR,
    PASSTHROUGH_PGM_PATH,
    USER_PROFILE_PATH,
    VR_HOTWORDS_LIST,
    WORKSPACE_ROOT,
)
from .fd_aec_splitter import IncrementalJsonReplySentenceSplitter, RealtimeFrameAec
from .fd_models import (
    FunAsrNanoOnnxWrapper,
    KwsVadPipeline,
    LiveSubtitleTranslator,
    LocalKokoroTtsWrapper,
    ensure_kws_keywords_file,
    normalize_text_for_local_tts,
    pack_pcm2_binary_frame,
    resolve_hvr_model_paths,
)
from .fd_session import FullDuplexVoiceSession, FullDuplexWsServer
