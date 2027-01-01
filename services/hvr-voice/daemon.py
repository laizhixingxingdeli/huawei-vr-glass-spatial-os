#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Standalone CLI entry point for services/hvr-voice (127.0.0.1:17890 HTTP + 17891 WS)."""

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from hvr_voice.daemon_server import main  # noqa: E402

if __name__ == "__main__":
    raise SystemExit(main())
