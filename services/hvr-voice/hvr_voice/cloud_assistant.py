#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Zero-VRAM Cloud Multimodal Vision + Persistent Memory + VR OS Agent Router."""

from __future__ import annotations

import base64
import json
import os
import re
import sys
import threading
import time

from .audio_endpoints import load_passthrough_pgm_as_jpeg_base64
from .env_config import AI_CONFIG_PATH, DEFAULT_PRESETS, VR_AGENT_SYSTEM_PROMPT
from .fd_aec_splitter import IncrementalJsonReplySentenceSplitter
from .openai_transport import OpenAiTransportMixin
from .profile_and_tts import TtsEngine, UserProfileStore

class CloudAiAssistant(OpenAiTransportMixin):
    """Zero-VRAM OpenAI-Compatible Cloud Chat + Multimodal Vision + Persistent Memory + VR OS Agent Router."""

    def __init__(self, tts: TtsEngine, profile_store: UserProfileStore | None = None) -> None:
        self.tts = tts
        self.profile_store = profile_store or UserProfileStore()
        self.lock = threading.Lock()
        self.history: list[dict[str, str]] = []

    def load_config(self) -> dict:
        cfg: dict = {}
        if AI_CONFIG_PATH.exists():
            try:
                cfg = json.loads(AI_CONFIG_PATH.read_text(encoding="utf-8-sig"))
            except Exception as ex:
                sys.stderr.write(f"[HVR-AI] Failed to parse {AI_CONFIG_PATH}: {ex}\n")
        return cfg

    def resolve_endpoints(self, cfg: dict | None = None) -> dict:
        cfg = cfg if cfg is not None else self.load_config()
        presets = dict(DEFAULT_PRESETS)
        if isinstance(cfg.get("presets"), dict):
            for k, v in cfg["presets"].items():
                if isinstance(v, dict):
                    merged = dict(presets.get(k, {}))
                    merged.update(v)
                    presets[k] = merged

        active_prov = str(cfg.get("active_provider", "auto") or "auto").strip().lower()
        explicit_key = str(cfg.get("api_key", "") or os.environ.get("HVR_AI_API_KEY", "")).strip()
        explicit_base = str(cfg.get("base_url", "") or os.environ.get("HVR_AI_BASE_URL", "")).strip()
        explicit_model = str(cfg.get("model", "") or os.environ.get("HVR_AI_MODEL", "")).strip()

        chosen_prov = active_prov
        api_key = explicit_key
        base_url = explicit_base
        model = explicit_model

        if chosen_prov == "auto":
            if explicit_key and explicit_base:
                chosen_prov = "custom"
            else:
                # Auto-detect by preset env vars, or if explicit_key matches prefix/default qwen/deepseek
                for pname in ("qwen", "gemini", "openai", "deepseek", "doubao"):
                    env_name = presets[pname].get("env_key", "")
                    env_val = os.environ.get(env_name, "").strip() if env_name else ""
                    if env_val:
                        chosen_prov = pname
                        api_key = env_val
                        break
                if chosen_prov == "auto" and explicit_key:
                    chosen_prov = "deepseek" if not explicit_base else "custom"

        if chosen_prov in presets:
            p = presets[chosen_prov]
            if not base_url:
                base_url = p.get("base_url", "")
            if not model:
                model = p.get("model", "")
            if not api_key and p.get("env_key"):
                api_key = os.environ.get(p["env_key"], "").strip()

        # Resolve Vision endpoint (can share main provider or use dedicated vision_provider!)
        vis_prov = str(cfg.get("vision_provider", "auto") or "auto").strip().lower()
        vis_key = str(cfg.get("vision_api_key", "") or "").strip()
        vis_base = str(cfg.get("vision_base_url", "") or "").strip()
        vis_model = str(cfg.get("vision_model", "") or os.environ.get("HVR_AI_VISION_MODEL", "")).strip()

        if vis_prov == "auto":
            if vis_model and (vis_base or base_url):
                vis_prov = chosen_prov
            elif chosen_prov in presets and presets[chosen_prov].get("vision_model"):
                vis_prov = chosen_prov
            else:
                for vcand in ("qwen", "gemini", "openai", "doubao"):
                    ek = presets[vcand].get("env_key", "")
                    ev = os.environ.get(ek, "").strip() if ek else ""
                    if ev:
                        vis_prov = vcand
                        vis_key = vis_key or ev
                        break

        if vis_prov in presets:
            vp = presets[vis_prov]
            vis_base = vis_base or vp.get("base_url", "")
            vis_model = vis_model or vp.get("vision_model", "")
            if not vis_key:
                if vis_prov == chosen_prov and api_key:
                    vis_key = api_key
                elif vp.get("env_key"):
                    vis_key = os.environ.get(vp["env_key"], "").strip()
        else:
            vis_base = vis_base or base_url
            vis_key = vis_key or api_key

        return {
            "configured": bool(api_key and base_url and model),
            "provider": chosen_prov if chosen_prov != "auto" else "unconfigured",
            "base_url": base_url.rstrip("/"),
            "api_key": api_key,
            "model": model,
            "vision_configured": bool(vis_key and vis_base and vis_model),
            "vision_provider": vis_prov,
            "vision_base_url": vis_base.rstrip("/"),
            "vision_api_key": vis_key,
            "vision_model": vis_model,
            "temperature": float(cfg.get("temperature", 0.35)),
            "max_tokens": int(cfg.get("max_tokens", 420)),
            "timeout_seconds": float(cfg.get("timeout_seconds", 22.0)),
            "max_history_turns": int(cfg.get("max_history_turns", 8)),
            "tts_enabled": bool(cfg.get("tts_enabled", True)),
            "tts_provider": str(cfg.get("tts_provider", "local_kokoro") or "local_kokoro"),
            "tts_speaker_id": int(cfg.get("tts_speaker_id", 52)),
            "tts_speed": float(cfg.get("tts_speed", 1.16)),
            "tts_voice": str(cfg.get("tts_voice", "zh-CN-XiaoxiaoNeural") or "zh-CN-XiaoxiaoNeural"),
            "tts_rate": str(cfg.get("tts_rate", "+10%") or "+10%"),
            "audio_ducking_ratio": float(cfg.get("audio_ducking_ratio", 0.22)),
            "always_on_wake_enabled": bool(cfg.get("always_on_wake_enabled", True)),
        }

    def clear_history(self) -> None:
        with self.lock:
            self.history.clear()

    def record_local_action(self, summary: str) -> None:
        """Record a <1ms local deterministic action into multi-turn dialogue memory so follow-ups ('再暗一点/再大一点') stay contextual!"""
        clean = (summary or "").strip()[:140]
        if not clean:
            return
        with self.lock:
            self.history.append({"role": "user", "content": f"[本地快捷执行] {clean}"})
            self.history.append({"role": "assistant", "content": f"已为您完成：{clean}"})
            if len(self.history) > 20:
                self.history = self.history[-20:]

    def _apply_daemon_side_effects(self, actions: list[dict]) -> None:
        """Execute persistent preference tools directly inside the daemon so user habits survive restarts."""
        if not actions:
            return
        for act in actions:
            if not isinstance(act, dict):
                continue
            tool = str(act.get("tool", "") or "").strip().lower()
            if tool == "save_user_preference":
                self.profile_store.set_preference(str(act.get("key", "")), str(act.get("value", "")))
            elif tool == "forget_user_preference":
                self.profile_store.forget_preference(str(act.get("key", "")))

    def _build_user_prompt_with_profile(self, app_ctx: dict, vision_note: str, use_vision: bool, visual_source: str, query: str) -> str:
        ctx_summary = json.dumps(app_ctx, ensure_ascii=False)
        out = f"【当前眼镜与画面状态】{ctx_summary}\n"
        prefs = self.profile_store.get_all()
        if prefs:
            out += f"【用户长期习惯与偏好记忆】{json.dumps(prefs, ensure_ascii=False)}\n"
        if vision_note:
            out += f"{vision_note}\n"
        if use_vision:
            out += f"【附带实时视觉帧来源】visual_source={visual_source}\n"
        out += f"【用户语音输入】{query}"
        return out

    def translate_subtitle_fast(self, text: str, src_lang: str = "", target_lang: str = "zh") -> str:
        """Lightweight low-latency movie dialogue translator for Real-Time AI Live Translation Subtitles."""
        clean = (text or "").strip()
        if not clean:
            return ""
        ep = self.resolve_endpoints()
        if not ep.get("configured"):
            return clean
        target_name = "简体中文" if target_lang == "zh" else target_lang
        sys_msg = (
            f"你是实时影视同声字幕翻译官。将输入的对白准确、自然、简短地翻译为口语化{target_name}。"
            "严格要求：只输出译文本身，禁止加引号、括号、解释或前缀。"
        )
        try:
            out = self._call_openai_compatible_chat(
                base_url=ep["base_url"],
                api_key=ep["api_key"],
                model=ep["model"],
                messages=[
                    {"role": "system", "content": sys_msg},
                    {"role": "user", "content": clean[:240]},
                ],
                temperature=0.1,
                max_tokens=110,
                timeout_sec=4.5,
            )
            out = re.sub(r"<think>[\s\S]*?</think>", "", out or "").strip()
            out = out.strip('"\'“”「」 ')
            return out[:140] if out else clean
        except Exception:
            return clean

    def handle_query_streaming(
        self,
        req_data: dict,
        on_sentence_ready=None,
        is_cancelled=None,
    ) -> dict:
        """
        True full-duplex streaming AI handler:
        - Emits each completed sentence inside JSON `"reply"` immediately via `on_sentence_ready(seq, sentence)`
          so sentence 1 plays out of CV10 speakers while sentences 2..N and `"actions"` are still streaming!
        - Checks `is_cancelled()` continuously so user voice barge-in aborts the upstream SSE request instantly.
        """
        t0 = time.perf_counter()
        query = str(req_data.get("query", "") or "").strip()
        if not query:
            return {"ok": False, "error": "Empty query"}

        ep = self.resolve_endpoints()
        want_tts = bool(req_data.get("tts_enabled", ep["tts_enabled"]))
        visual_source = str(req_data.get("visual_source", "none") or "none").strip().lower()
        image_b64 = str(req_data.get("image_jpeg_base64", "") or "").strip()
        app_ctx = req_data.get("app_context") if isinstance(req_data.get("app_context"), dict) else {}

        def _cancelled() -> bool:
            return bool(is_cancelled and is_cancelled())

        lower_q = query.lower()
        if any(k in lower_q for k in ("打开ai配置", "配置ai", "设置api", "填写密钥", "配置大模型")):
            reply = "已在电脑桌面为您打开 AI 助手配置文件，填入通义千问、DeepSeek、Gemini 或 OpenAI 的密钥保存即可立即生效。"
            if want_tts and on_sentence_ready and not _cancelled():
                on_sentence_ready(0, reply)
            return {
                "ok": True,
                "reply_text": reply,
                "actions": [{"tool": "open_ai_config"}],
                "provider": ep["provider"],
                "model": ep["model"],
                "used_vision": False,
                "vision_source": "none",
                "latency_ms": round((time.perf_counter() - t0) * 1000.0, 1),
                "audio_ducking_ratio": ep.get("audio_ducking_ratio", 0.22),
            }

        if any(k in lower_q for k in ("清空记忆", "清空对话", "忘掉刚才", "重置对话")):
            self.clear_history()
            reply = "好的，已清空刚才的多轮对话上下文记忆。"
            if want_tts and on_sentence_ready and not _cancelled():
                on_sentence_ready(0, reply)
            return {
                "ok": True,
                "reply_text": reply,
                "actions": [{"tool": "clear_memory"}],
                "provider": ep["provider"],
                "model": ep["model"],
                "used_vision": False,
                "vision_source": "none",
                "latency_ms": round((time.perf_counter() - t0) * 1000.0, 1),
                "audio_ducking_ratio": ep.get("audio_ducking_ratio", 0.22),
            }

        if not ep["configured"]:
            guide = (
                "云端 AI 助手尚未填入 API Key。请点击主桌面右上角 AI 配置，或编辑 config 目录下的 "
                "hvr_ai_assistant.json，填入通义千问、DeepSeek、Gemini 或 OpenAI 密钥即可立即对话与识图。"
            )
            if want_tts and on_sentence_ready and not _cancelled():
                on_sentence_ready(0, guide)
            return {
                "ok": True,
                "needs_api_key": True,
                "reply_text": guide,
                "actions": [],
                "provider": "unconfigured",
                "model": "none",
                "used_vision": False,
                "vision_source": "none",
                "latency_ms": round((time.perf_counter() - t0) * 1000.0, 1),
                "audio_ducking_ratio": ep.get("audio_ducking_ratio", 0.22),
            }

        vision_note = ""
        if visual_source == "passthrough" and not image_b64:
            pt_b64, pt_err = load_passthrough_pgm_as_jpeg_base64()
            if pt_b64:
                image_b64 = pt_b64
            else:
                vision_note = f"（系统提示：{pt_err}）"
                visual_source = "none"

        use_vision = bool(image_b64)
        active_base = ep["base_url"]
        active_key = ep["api_key"]
        active_model = ep["model"]
        active_prov = ep["provider"]

        if use_vision:
            if ep["vision_configured"]:
                active_base = ep["vision_base_url"]
                active_key = ep["vision_api_key"]
                active_model = ep["vision_model"]
                active_prov = ep["vision_provider"]
            else:
                use_vision = False
                vision_note = (
                    "（系统提示：当前仅配置了纯文本模型 "
                    f"{ep['model']}，未配置多模态视觉模型 vision_model，请根据当前页面标题/上下文尽力回答）"
                )

        user_prompt_text = self._build_user_prompt_with_profile(app_ctx, vision_note, use_vision, visual_source, query)

        messages: list[dict] = [{"role": "system", "content": VR_AGENT_SYSTEM_PROMPT}]
        with self.lock:
            for h in self.history[-(ep["max_history_turns"] * 2) :]:
                messages.append(dict(h))

        if use_vision:
            messages.append(
                {
                    "role": "user",
                    "content": [
                        {"type": "text", "text": user_prompt_text},
                        {"type": "image_url", "image_url": {"url": f"data:image/jpeg;base64,{image_b64}"}},
                    ],
                }
            )
        else:
            messages.append({"role": "user", "content": user_prompt_text})

        splitter = IncrementalJsonReplySentenceSplitter() if (want_tts and IncrementalJsonReplySentenceSplitter) else None
        emitted_count = 0

        def _on_piece(piece: str) -> None:
            nonlocal emitted_count
            if splitter is None or on_sentence_ready is None or _cancelled():
                return
            for sent in splitter.feed(piece):
                if _cancelled():
                    return
                on_sentence_ready(emitted_count, sent)
                emitted_count += 1

        try:
            raw_content = self._call_openai_compatible_chat_streaming(
                base_url=active_base,
                api_key=active_key,
                model=active_model,
                messages=messages,
                temperature=ep["temperature"],
                max_tokens=ep["max_tokens"],
                timeout_sec=ep["timeout_seconds"],
                on_reply_ready=None,
                on_text_piece=_on_piece if splitter is not None else None,
                is_cancelled=is_cancelled,
            )
            if _cancelled():
                return {"ok": False, "error": "cancelled"}

            reply_text, actions = self.parse_structured_agent_output(raw_content)
            has_explicit_search_intent = bool(
                re.search(
                    r"(搜索|搜一下|搜一搜|搜片|查找|查一下|(?:在|去|用)?(?:b站|哔哩哔哩|bilibili|youtube|油管)\s*(?:里|上)?\s*(?:搜|找|查)|(?:^|\s|帮我|请)搜\S)",
                    query,
                    re.IGNORECASE,
                )
            )
            if not has_explicit_search_intent and actions:
                actions = [
                    a for a in actions
                    if str(a.get("tool", "")).lower() not in ("search_bilibili", "search_youtube")
                ]

            self._apply_daemon_side_effects(actions)

            if want_tts and on_sentence_ready and emitted_count == 0 and reply_text and not _cancelled():
                on_sentence_ready(0, reply_text)
        except Exception as ex:
            err_reply = f"连接云端 AI 服务时遇到网络或密钥错误：{str(ex)[:90]}"
            if want_tts and on_sentence_ready and emitted_count == 0 and not _cancelled():
                on_sentence_ready(0, err_reply)
            return {
                "ok": True,
                "reply_text": err_reply,
                "actions": [],
                "provider": active_prov,
                "model": active_model,
                "used_vision": use_vision,
                "vision_source": visual_source if use_vision else "none",
                "latency_ms": round((time.perf_counter() - t0) * 1000.0, 1),
                "audio_ducking_ratio": ep.get("audio_ducking_ratio", 0.22),
            }

        if any(isinstance(a, dict) and a.get("tool") == "clear_memory" for a in actions):
            self.clear_history()
        else:
            with self.lock:
                self.history.append({"role": "user", "content": query})
                self.history.append({"role": "assistant", "content": reply_text})
                max_items = max(2, ep["max_history_turns"] * 2)
                if len(self.history) > max_items:
                    self.history = self.history[-max_items:]

        return {
            "ok": True,
            "reply_text": reply_text,
            "actions": actions,
            "provider": active_prov,
            "model": active_model,
            "used_vision": use_vision,
            "vision_source": visual_source if use_vision else "none",
            "latency_ms": round((time.perf_counter() - t0) * 1000.0, 1),
            "audio_ducking_ratio": ep.get("audio_ducking_ratio", 0.22),
        }

    def handle_query(self, req_data: dict) -> dict:
        t0 = time.perf_counter()
        query = str(req_data.get("query", "") or "").strip()
        if not query:
            return {"ok": False, "error": "Empty query"}

        ep = self.resolve_endpoints()
        want_tts = bool(req_data.get("tts_enabled", ep["tts_enabled"]))
        visual_source = str(req_data.get("visual_source", "none") or "none").strip().lower()
        image_b64 = str(req_data.get("image_jpeg_base64", "") or "").strip()
        app_ctx = req_data.get("app_context") if isinstance(req_data.get("app_context"), dict) else {}

        # Quick local AI meta-commands that work even before API key is filled
        lower_q = query.lower()
        if any(k in lower_q for k in ("打开ai配置", "配置ai", "设置api", "填写密钥", "配置大模型")):
            reply = "已在电脑桌面为您打开 AI 助手配置文件，填入通义千问、DeepSeek、Gemini 或 OpenAI 的密钥保存即可立即生效。"
            return self._finalize_response(
                reply_text=reply,
                actions=[{"tool": "open_ai_config"}],
                provider=ep["provider"],
                model=ep["model"],
                used_vision=False,
                vision_source="none",
                want_tts=want_tts,
                ep=ep,
                t0=t0,
            )

        if any(k in lower_q for k in ("清空记忆", "清空对话", "忘掉刚才", "重置对话")):
            self.clear_history()
            return self._finalize_response(
                reply_text="好的，已清空刚才的多轮对话上下文记忆。",
                actions=[{"tool": "clear_memory"}],
                provider=ep["provider"],
                model=ep["model"],
                used_vision=False,
                vision_source="none",
                want_tts=want_tts,
                ep=ep,
                t0=t0,
            )

        # If not configured yet, return clear spoken & HUD instructions instead of a raw error
        if not ep["configured"]:
            guide = (
                "云端 AI 助手尚未填入 API Key。请点击主桌面右上角 AI 配置，或编辑 config 目录下的 "
                "hvr_ai_assistant.json，填入通义千问、DeepSeek、Gemini 或 OpenAI 密钥即可立即对话与识图。"
            )
            res = self._finalize_response(
                reply_text=guide,
                actions=[],
                provider="unconfigured",
                model="none",
                used_vision=False,
                vision_source="none",
                want_tts=want_tts,
                ep=ep,
                t0=t0,
            )
            res["needs_api_key"] = True
            return res

        # Load physical passthrough camera snapshot if requested
        vision_note = ""
        if visual_source == "passthrough" and not image_b64:
            pt_b64, pt_err = load_passthrough_pgm_as_jpeg_base64()
            if pt_b64:
                image_b64 = pt_b64
            else:
                vision_note = f"（系统提示：{pt_err}）"
                visual_source = "none"

        use_vision = bool(image_b64)
        active_base = ep["base_url"]
        active_key = ep["api_key"]
        active_model = ep["model"]
        active_prov = ep["provider"]

        if use_vision:
            if ep["vision_configured"]:
                active_base = ep["vision_base_url"]
                active_key = ep["vision_api_key"]
                active_model = ep["vision_model"]
                active_prov = ep["vision_provider"]
            else:
                # Active text model does not have a vision model configured (e.g., DeepSeek text-only)
                use_vision = False
                vision_note = (
                    "（系统提示：当前仅配置了纯文本模型 "
                    f"{ep['model']}，未配置多模态视觉模型 vision_model，请根据当前页面标题/上下文尽力回答，并简短提醒用户可在配置中开启千问VL或Gemini视觉模型）"
                )

        user_prompt_text = self._build_user_prompt_with_profile(app_ctx, vision_note, use_vision, visual_source, query)
        scene_mode = "cinema_playing" if bool(app_ctx.get("is_playing", False)) else "normal"

        messages: list[dict] = [{"role": "system", "content": VR_AGENT_SYSTEM_PROMPT}]
        with self.lock:
            for h in self.history[-(ep["max_history_turns"] * 2) :]:
                messages.append(dict(h))

        if use_vision:
            messages.append(
                {
                    "role": "user",
                    "content": [
                        {"type": "text", "text": user_prompt_text},
                        {
                            "type": "image_url",
                            "image_url": {"url": f"data:image/jpeg;base64,{image_b64}"},
                        },
                    ],
                }
            )
        else:
            messages.append({"role": "user", "content": user_prompt_text})

        early_tts_holder: dict = {"text": "", "thread": None, "wav": b"", "backend": ""}

        def _on_early_reply_ready(early_reply: str) -> None:
            if not want_tts or not early_reply or early_tts_holder["thread"] is not None:
                return
            early_tts_holder["text"] = early_reply

            def _tts_worker() -> None:
                try:
                    wb, bk = self.tts.synthesize_wav(
                        early_reply,
                        voice=ep.get("tts_voice", "zh-CN-XiaoxiaoNeural"),
                        rate=ep.get("tts_rate", "+10%"),
                        provider=ep.get("tts_provider", "local_kokoro"),
                        speaker_id=int(ep.get("tts_speaker_id", 52)),
                        speed=float(ep.get("tts_speed", 1.16)),
                        scene_mode=scene_mode,
                    )
                    early_tts_holder["wav"] = wb
                    early_tts_holder["backend"] = bk
                except Exception as tts_err:
                    sys.stderr.write(f"[HVR-AI] Early TTS synthesis failed: {tts_err}\n")

            th = threading.Thread(target=_tts_worker, daemon=True)
            early_tts_holder["thread"] = th
            th.start()

        try:
            raw_content = self._call_openai_compatible_chat_streaming(
                base_url=active_base,
                api_key=active_key,
                model=active_model,
                messages=messages,
                temperature=ep["temperature"],
                max_tokens=ep["max_tokens"],
                timeout_sec=ep["timeout_seconds"],
                on_reply_ready=_on_early_reply_ready if want_tts else None,
            )
            reply_text, actions = self.parse_structured_agent_output(raw_content)
            # Hard Guard: NEVER execute search_bilibili / search_youtube unless user explicitly expressed search intent!
            has_explicit_search_intent = bool(
                re.search(
                    r"(搜索|搜一下|搜一搜|搜片|查找|查一下|(?:在|去|用)?(?:b站|哔哩哔哩|bilibili|youtube|油管)\s*(?:里|上)?\s*(?:搜|找|查)|(?:^|\s|帮我|请)搜\S)",
                    query,
                    re.IGNORECASE,
                )
            )
            if not has_explicit_search_intent and actions:
                actions = [
                    a for a in actions
                    if str(a.get("tool", "")).lower() not in ("search_bilibili", "search_youtube")
                ]
            self._apply_daemon_side_effects(actions)
        except Exception as ex:
            err_msg = f"云端大模型请求失败：{ex}"
            sys.stderr.write(f"[HVR-AI] {err_msg}\n")
            return self._finalize_response(
                reply_text=f"连接云端 AI 服务时遇到网络或密钥错误：{str(ex)[:90]}",
                actions=[],
                provider=active_prov,
                model=active_model,
                used_vision=use_vision,
                vision_source=visual_source if use_vision else "none",
                want_tts=want_tts,
                ep=ep,
                t0=t0,
            )

        # Save lightweight text turn in multi-turn memory
        if any(isinstance(a, dict) and a.get("tool") == "clear_memory" for a in actions):
            self.clear_history()
        else:
            with self.lock:
                self.history.append({"role": "user", "content": query})
                self.history.append({"role": "assistant", "content": reply_text})
                max_items = max(2, ep["max_history_turns"] * 2)
                if len(self.history) > max_items:
                    self.history = self.history[-max_items:]

        return self._finalize_response(
            reply_text=reply_text,
            actions=actions,
            provider=active_prov,
            model=active_model,
            used_vision=use_vision,
            vision_source=visual_source if use_vision else "none",
            want_tts=want_tts,
            ep=ep,
            t0=t0,
            early_tts_holder=early_tts_holder,
        )

    def _finalize_response(
        self,
        reply_text: str,
        actions: list[dict],
        provider: str,
        model: str,
        used_vision: bool,
        vision_source: str,
        want_tts: bool,
        ep: dict,
        t0: float,
        early_tts_holder: dict | None = None,
    ) -> dict:
        llm_ms = (time.perf_counter() - t0) * 1000.0
        tts_t0 = time.perf_counter()
        tts_b64 = ""
        tts_backend = "disabled"

        if want_tts and reply_text:
            reused_wav = b""
            reused_backend = ""
            if early_tts_holder and early_tts_holder.get("thread") is not None and early_tts_holder.get("text") == reply_text:
                early_tts_holder["thread"].join(timeout=8.0)
                reused_wav = early_tts_holder.get("wav") or b""
                reused_backend = early_tts_holder.get("backend") or ""

            if reused_wav:
                wav_bytes, tts_backend = reused_wav, f"{reused_backend}_stream_prewarm"
            else:
                wav_bytes, tts_backend = self.tts.synthesize_wav(
                    reply_text,
                    voice=ep.get("tts_voice", "zh-CN-XiaoxiaoNeural"),
                    rate=ep.get("tts_rate", "+10%"),
                    provider=ep.get("tts_provider", "local_kokoro"),
                    speaker_id=int(ep.get("tts_speaker_id", 52)),
                    speed=float(ep.get("tts_speed", 1.16)),
                )
            if wav_bytes:
                tts_b64 = base64.b64encode(wav_bytes).decode("ascii")

        tts_ms = (time.perf_counter() - tts_t0) * 1000.0
        return {
            "ok": True,
            "reply_text": reply_text,
            "actions_json": json.dumps(actions, ensure_ascii=False),
            "actions": actions,
            "provider": provider,
            "model": model,
            "used_vision": used_vision,
            "vision_source": vision_source,
            "latency_ms": round(llm_ms, 1),
            "tts_ms": round(tts_ms, 1),
            "tts_backend": tts_backend,
            "tts_wav_base64": tts_b64,
            "audio_ducking_ratio": ep.get("audio_ducking_ratio", 0.22),
        }

