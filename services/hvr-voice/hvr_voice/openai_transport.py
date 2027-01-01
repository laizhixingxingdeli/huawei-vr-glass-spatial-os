#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""OpenAI-compatible REST & SSE Streaming Transport + Structured VR OS Agent JSON Output Parser."""

from __future__ import annotations

import json
import re
import ssl
import time
import urllib.error
import urllib.parse
import urllib.request

from .env_config import SSL_CAFILE


class OpenAiTransportMixin:
    """Transport & streaming structured JSON parser mixin for CloudAiAssistant."""

    @staticmethod
    def _call_openai_compatible_chat(
        base_url: str,
        api_key: str,
        model: str,
        messages: list[dict],
        temperature: float,
        max_tokens: int,
        timeout_sec: float,
    ) -> str:
        url = base_url.rstrip("/")
        if not url.endswith("/chat/completions"):
            url += "/chat/completions"

        payload = {
            "model": model,
            "messages": messages,
            "temperature": temperature,
            "max_tokens": max_tokens,
        }
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        req = urllib.request.Request(
            url,
            data=body,
            method="POST",
            headers={
                "Content-Type": "application/json; charset=utf-8",
                "Authorization": f"Bearer {api_key}",
                "User-Agent": "HvrGlassAiAssistant/1.0",
            },
        )

        parsed_url = urllib.parse.urlparse(url)
        host_lower = (parsed_url.hostname or "").lower()
        is_loopback = host_lower in ("127.0.0.1", "localhost", "::1")

        try:
            if is_loopback:
                # Bypass Windows system HTTP proxy (e.g. Clash 127.0.0.1:7890 'all' proxy) for local gateways like 127.0.0.1:8045
                handlers: list = [urllib.request.ProxyHandler({})]
                if parsed_url.scheme == "https":
                    ctx = ssl.create_default_context(cafile=SSL_CAFILE) if SSL_CAFILE else ssl.create_default_context()
                    handlers.append(urllib.request.HTTPSHandler(context=ctx))
                opener = urllib.request.build_opener(*handlers)
                with opener.open(req, timeout=timeout_sec) as resp:
                    resp_json = json.loads(resp.read().decode("utf-8"))
            else:
                ctx = ssl.create_default_context(cafile=SSL_CAFILE) if SSL_CAFILE else ssl.create_default_context()
                with urllib.request.urlopen(req, timeout=timeout_sec, context=ctx) as resp:
                    resp_json = json.loads(resp.read().decode("utf-8"))
        except urllib.error.HTTPError as http_err:
            detail = ""
            try:
                detail = http_err.read().decode("utf-8", errors="replace")[:240]
            except Exception:
                pass
            raise RuntimeError(f"HTTP {http_err.code}: {detail or http_err.reason}") from http_err

        choices = resp_json.get("choices") or []
        if not choices:
            raise RuntimeError("API 返回 choices 为空")
        msg = choices[0].get("message") or {}
        content = msg.get("content", "")
        if isinstance(content, list):
            parts = [str(p.get("text", "")) for p in content if isinstance(p, dict)]
            content = "".join(parts)
        return str(content or "").strip()

    @staticmethod
    def extract_completed_json_reply(partial_text: str) -> str | None:
        """
        Incrementally extract a completed `"reply": "..."` JSON string while SSE tokens are still streaming,
        allowing Edge-TTS synthesis to start in parallel while `"actions": [...]` is still generating.
        """
        if not partial_text:
            return None
        cleaned = re.sub(r"<think>[\s\S]*?</think>", "", partial_text)
        if "<think>" in cleaned and "</think>" not in cleaned:
            return None

        match = re.search(r'"(?:reply|reply_text|answer)"\s*:\s*"', cleaned)
        if not match:
            return None

        i = match.end()
        n = len(cleaned)
        escaped = False
        while i < n:
            ch = cleaned[i]
            if escaped:
                escaped = False
            elif ch == "\\":
                escaped = True
            elif ch == '"':
                raw_json_str = cleaned[match.end() - 1 : i + 1]
                try:
                    decoded = json.loads(raw_json_str)
                    if isinstance(decoded, str) and decoded.strip():
                        return decoded.strip()
                except Exception:
                    return None
                return None
            i += 1
        return None

    @classmethod
    def _call_openai_compatible_chat_streaming(
        cls,
        base_url: str,
        api_key: str,
        model: str,
        messages: list[dict],
        temperature: float,
        max_tokens: int,
        timeout_sec: float,
        on_reply_ready=None,
        on_text_piece=None,
        is_cancelled=None,
    ) -> str:
        """SSE streaming chat completion with parallel early/sentence TTS callbacks, cancellation, and non-stream fallback."""
        url = base_url.rstrip("/")
        if not url.endswith("/chat/completions"):
            url += "/chat/completions"

        payload = {
            "model": model,
            "messages": messages,
            "temperature": temperature,
            "max_tokens": max_tokens,
            "stream": True,
        }
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        req = urllib.request.Request(
            url,
            data=body,
            method="POST",
            headers={
                "Content-Type": "application/json; charset=utf-8",
                "Accept": "text/event-stream, application/json",
                "Authorization": f"Bearer {api_key}",
                "User-Agent": "HvrGlassAiAssistant/1.0",
            },
        )

        parsed_url = urllib.parse.urlparse(url)
        host_lower = (parsed_url.hostname or "").lower()
        is_loopback = host_lower in ("127.0.0.1", "localhost", "::1")

        def _open_req():
            if is_loopback:
                handlers: list = [urllib.request.ProxyHandler({})]
                if parsed_url.scheme == "https":
                    ctx = ssl.create_default_context(cafile=SSL_CAFILE) if SSL_CAFILE else ssl.create_default_context()
                    handlers.append(urllib.request.HTTPSHandler(context=ctx))
                opener = urllib.request.build_opener(*handlers)
                return opener.open(req, timeout=timeout_sec)
            ctx = ssl.create_default_context(cafile=SSL_CAFILE) if SSL_CAFILE else ssl.create_default_context()
            return urllib.request.urlopen(req, timeout=timeout_sec, context=ctx)

        try:
            with _open_req() as resp:
                ctype = (resp.headers.get("Content-Type") or "").lower()
                if "application/json" in ctype and "text/event-stream" not in ctype:
                    resp_json = json.loads(resp.read().decode("utf-8"))
                    choices = resp_json.get("choices") or []
                    if not choices:
                        raise RuntimeError("API 返回 choices 为空")
                    msg = choices[0].get("message") or {}
                    content = msg.get("content", "")
                    if isinstance(content, list):
                        content = "".join(str(p.get("text", "")) for p in content if isinstance(p, dict))
                    return str(content or "").strip()

                chunks: list[str] = []
                fired_early = False
                for raw_line in resp:
                    if is_cancelled is not None and is_cancelled():
                        return ""
                    line = raw_line.decode("utf-8", errors="replace").strip()
                    if not line or not line.startswith("data:"):
                        continue
                    data_str = line[5:].strip()
                    if data_str == "[DONE]":
                        break
                    try:
                        evt = json.loads(data_str)
                    except Exception:
                        continue
                    choices = evt.get("choices") or []
                    if not choices:
                        continue
                    delta = choices[0].get("delta") or choices[0].get("message") or {}
                    piece = delta.get("content")
                    if isinstance(piece, list):
                        piece = "".join(str(p.get("text", "")) for p in piece if isinstance(p, dict))
                    if piece:
                        piece_str = str(piece)
                        chunks.append(piece_str)
                        if on_text_piece is not None:
                            on_text_piece(piece_str)
                        if on_reply_ready is not None and not fired_early:
                            joined = "".join(chunks)
                            early_reply = cls.extract_completed_json_reply(joined)
                            if early_reply:
                                fired_early = True
                                on_reply_ready(early_reply)

                full_text = "".join(chunks).strip()
                if full_text:
                    return full_text
        except urllib.error.HTTPError as http_err:
            if http_err.code in (400, 422, 501):
                # Provider rejected stream=true; fall back cleanly to standard non-streaming call
                return cls._call_openai_compatible_chat(
                    base_url=base_url,
                    api_key=api_key,
                    model=model,
                    messages=messages,
                    temperature=temperature,
                    max_tokens=max_tokens,
                    timeout_sec=timeout_sec,
                )
            detail = ""
            try:
                detail = http_err.read().decode("utf-8", errors="replace")[:240]
            except Exception:
                pass
            raise RuntimeError(f"HTTP {http_err.code}: {detail or http_err.reason}") from http_err

        return cls._call_openai_compatible_chat(
            base_url=base_url,
            api_key=api_key,
            model=model,
            messages=messages,
            temperature=temperature,
            max_tokens=max_tokens,
            timeout_sec=timeout_sec,
        )

    @staticmethod
    def parse_structured_agent_output(raw_text: str) -> tuple[str, list[dict]]:
        """Extract {"reply": "...", "actions": [...]} reliably even if wrapped in ```json fences or plain text."""
        if not raw_text:
            return "抱歉，我没有听清或云端未返回内容。", []

        cleaned = raw_text.strip()
        # Strip <think>...</think> blocks if user connected a reasoning model like deepseek-reasoner
        cleaned = re.sub(r"<think>[\s\S]*?</think>", "", cleaned).strip()

        candidates: list[str] = [cleaned]
        fence_match = re.search(r"```(?:json)?\s*(\{[\s\S]*?\})\s*```", cleaned, re.IGNORECASE)
        if fence_match:
            candidates.insert(0, fence_match.group(1).strip())
        else:
            first_brace = cleaned.find("{")
            last_brace = cleaned.rfind("}")
            if 0 <= first_brace < last_brace:
                candidates.append(cleaned[first_brace : last_brace + 1])

        for cand in candidates:
            try:
                obj = json.loads(cand)
                if isinstance(obj, dict):
                    reply = str(obj.get("reply") or obj.get("reply_text") or obj.get("answer") or "").strip()
                    raw_actions = obj.get("actions")
                    valid_actions: list[dict] = []
                    if isinstance(raw_actions, list):
                        for item in raw_actions:
                            if isinstance(item, dict) and isinstance(item.get("tool"), str) and item["tool"].strip():
                                valid_actions.append(item)
                    if reply or valid_actions:
                        return reply or "好的，已为您执行操作。", valid_actions
            except Exception:
                continue

        # Plain-text graceful fallback
        return cleaned[:360], []


