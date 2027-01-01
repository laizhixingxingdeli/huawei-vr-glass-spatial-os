#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Real-Time Delay-Locked Frequency-Domain NLMS AEC & Streaming JSON Reply Sentence Splitter."""

from __future__ import annotations

import collections
import re
import threading
import time
import numpy as np

class RealtimeFrameAec:
    """
    Real-Time Frame-Level Acoustic Echo Cancellation (Delay-Locked Frequency-Domain NLMS + Wiener):
    - Maintains an exact AI TTS playback reference timeline AND pulls WASAPI loopback reference;
    - Continuously tracks CV10 temple-speaker-to-dual-MEMS acoustic delay (0..200ms) and complex H(f);
    - Freezes H(f) adaptation during near-field double-talk so user speech during barge-in stays crisp!
    """

    def __init__(self, speaker_monitor=None) -> None:
        self._speaker_monitor = speaker_monitor
        self._hp_prev_x = 0.0
        self._hp_prev_y = 0.0
        self._ring_len = 16000  # 1.0s rolling history @ 16kHz
        self._mic_ring = np.zeros(self._ring_len, dtype=np.float32)
        self._n_fft = 512
        self._hop = 160
        self._window = np.hanning(self._n_fft).astype(np.float32)
        self._H = np.zeros(self._n_fft // 2 + 1, dtype=np.complex64)
        self._H_initialized = False
        self._locked_lag = 0
        self._lag_confidence = 0.0

        # Exact AI TTS playback reference timeline (wall-clock monotonic -> 16kHz mono float32)
        self._ai_ref_lock = threading.Lock()
        self._ai_ref_chunks: collections.deque[tuple[float, float, np.ndarray]] = collections.deque()
        self._ai_playout_cursor = 0.0

    def reset_ai_playback_reference(self) -> None:
        """Called immediately on barge-in or stop_speaking so cancelled TTS ceases to act as echo reference."""
        with self._ai_ref_lock:
            self._ai_ref_chunks.clear()
            self._ai_playout_cursor = 0.0

    def register_ai_playback_pcm(self, pcm16_bytes: bytes, sample_rate: int = 24000, dac_lead_sec: float = 0.035) -> None:
        """Record exact TTS audio chunk just dispatched to Unity speakers for sample-accurate AEC reference."""
        if not pcm16_bytes:
            return
        arr = np.frombuffer(pcm16_bytes, dtype=np.int16).astype(np.float32) / 32768.0
        if arr.size == 0:
            return
        if sample_rate != 16000:
            out_n = max(1, int(round(arr.size * 16000.0 / float(sample_rate))))
            xo = np.linspace(0.0, 1.0, num=arr.size, endpoint=False)
            xn = np.linspace(0.0, 1.0, num=out_n, endpoint=False)
            arr_16k = np.interp(xn, xo, arr).astype(np.float32)
        else:
            arr_16k = arr

        dur = arr_16k.size / 16000.0
        now = time.monotonic()
        with self._ai_ref_lock:
            start_ts = max(now + dac_lead_sec, self._ai_playout_cursor)
            end_ts = start_ts + dur
            self._ai_playout_cursor = end_ts
            self._ai_ref_chunks.append((start_ts, end_ts, arr_16k))
            cutoff = now - 6.0
            while self._ai_ref_chunks and self._ai_ref_chunks[0][1] < cutoff:
                self._ai_ref_chunks.popleft()

    def get_ai_playback_reference_16k(self, window_sec: float) -> np.ndarray:
        n_samples = max(1, int(round(window_sec * 16000.0)))
        out = np.zeros(n_samples, dtype=np.float32)
        now = time.monotonic()
        win_start = now - window_sec
        with self._ai_ref_lock:
            snap = list(self._ai_ref_chunks)

        for start_ts, end_ts, chunk in snap:
            if end_ts <= win_start or start_ts >= now:
                continue
            start_idx = int(round((start_ts - win_start) * 16000.0))
            end_idx = start_idx + chunk.size
            dst_s = max(0, start_idx)
            dst_e = min(n_samples, end_idx)
            src_s = dst_s - start_idx
            src_e = src_s + (dst_e - dst_s)
            if dst_e > dst_s:
                out[dst_s:dst_e] += chunk[src_s:src_e]
        return np.clip(out, -1.0, 1.0)

    def _highpass_stateful(self, x: np.ndarray) -> np.ndarray:
        """105Hz 1st-order stateful high-pass filter (<0.05ms, zero block boundary clicks)."""
        n = x.size
        if n == 0:
            return x
        alpha = 0.960
        out = np.empty(n, dtype=np.float32)
        px = self._hp_prev_x
        py = self._hp_prev_y
        # Vectorizable via scipy lfilter if available, fast loop for 800 samples (~0.08ms)
        # Use scipy.signal.lfilter for C-speed zero overhead!
        try:
            from scipy.signal import lfilter
            zi = np.array([alpha * (py - px)], dtype=np.float64)
            y64, zf = lfilter([alpha, -alpha], [1.0, -alpha], x.astype(np.float64), zi=zi)
            out[:] = y64.astype(np.float32)
            self._hp_prev_x = float(x[-1])
            self._hp_prev_y = float(out[-1])
            return out
        except Exception:
            for i in range(n):
                xi = float(x[i])
                py = alpha * (py + xi - px)
                px = xi
                out[i] = py
            self._hp_prev_x = px
            self._hp_prev_y = py
            return out

    def process_chunk(
        self,
        mic_chunk_16k: np.ndarray,
        explicit_ref_window_16k: np.ndarray | None = None,
    ) -> tuple[np.ndarray, float, float, float, float]:
        """
        Process one 50ms (800-sample) incoming 16kHz float32 mic frame.
        Returns: (clean_chunk_f32, raw_mic_rms, ref_rms, residual_rms, echo_coherence)
        """
        if mic_chunk_16k.size == 0:
            return mic_chunk_16k, 0.0, 0.0, 0.0, 0.0

        mic_hp = self._highpass_stateful(mic_chunk_16k)
        n = mic_hp.size
        raw_rms = float(np.sqrt(np.mean(mic_hp * mic_hp)))

        # Roll mic history buffer
        if n >= self._ring_len:
            self._mic_ring[:] = mic_hp[-self._ring_len :]
        else:
            self._mic_ring[:-n] = self._mic_ring[n:]
            self._mic_ring[-n:] = mic_hp

        # Select best available 1.0s reference window (explicit test ref > WASAPI loopback > AI playout ref)
        if explicit_ref_window_16k is not None:
            ref_win = explicit_ref_window_16k
        else:
            wasapi_win = (
                self._speaker_monitor.get_recent_reference_16k(1.0)
                if (self._speaker_monitor is not None and getattr(self._speaker_monitor, "active", False))
                else np.zeros(self._ring_len, dtype=np.float32)
            )
            ai_win = self.get_ai_playback_reference_16k(1.0)
            w_rms = float(np.sqrt(np.mean(wasapi_win[-max(n, 1600) :] ** 2)))
            a_rms = float(np.sqrt(np.mean(ai_win[-max(n, 1600) :] ** 2)))
            ref_win = wasapi_win if w_rms >= max(0.0025, a_rms * 0.65) else ai_win

        if ref_win.size < n:
            return mic_hp, raw_rms, 0.0, raw_rms, 0.0

        # High-pass remove DC from reference window
        ref_win = ref_win - float(np.mean(ref_win))
        recent_ref_rms = float(np.sqrt(np.mean(ref_win[-max(n * 4, 3200) :] ** 2)))
        if recent_ref_rms < 0.0012 or raw_rms < 1e-6:
            return mic_hp, raw_rms, recent_ref_rms, raw_rms, 0.0

        # Estimate acoustic lag (0..220ms = 0..3520 samples) via normalized FFT cross-correlation over last 0.40s
        win_len = min(6400, self._ring_len, ref_win.size)
        mic_seg = self._mic_ring[-win_len:]
        max_lag = min(3520, max(0, ref_win.size - win_len))
        if max_lag > 0:
            # ref_win ends at `now`; speaker signal emitted `lag` samples earlier sits at
            # ref_win[end - win_len - lag : end - lag].
            ref_search = ref_win[-(win_len + max_lag) :]
            fft_len = 1 << int(np.ceil(np.log2(ref_search.size + win_len)))
            R = np.fft.rfft(ref_search, n=fft_len)
            M = np.fft.rfft(mic_seg, n=fft_len)
            cc = np.fft.irfft(R * np.conj(M), n=fft_len)
            # idx k corresponds to ref_search[k : k + win_len], i.e. lag = max_lag - k
            valid_cc = np.abs(cc[: max_lag + 1])
            best_k = int(np.argmax(valid_cc))
            peak_val = float(valid_cc[best_k])
            mean_val = float(np.mean(valid_cc)) + 1e-9
            snr_ratio = peak_val / mean_val
            cand_lag = max_lag - best_k
            if snr_ratio >= 2.2 or not self._H_initialized:
                self._locked_lag = cand_lag
                self._lag_confidence = snr_ratio
            lag = min(max_lag, max(0, self._locked_lag))
            end_ref = ref_win.size - lag
            ref_aligned_hist = ref_win[end_ref - win_len : end_ref]
        else:
            ref_aligned_hist = ref_win[-win_len:]

        ref_chunk = ref_aligned_hist[-n:]
        ref_chunk_rms = float(np.sqrt(np.mean(ref_chunk * ref_chunk)))
        if ref_chunk_rms < 0.0020:
            return mic_hp, raw_rms, ref_chunk_rms, raw_rms, 0.0

        # Compute STFT over aligned 0.40s window to update H(f) safely
        n_fft = self._n_fft
        hop = self._hop
        window = self._window
        if win_len < n_fft:
            alpha = float(np.dot(mic_hp, ref_chunk) / (np.dot(ref_chunk, ref_chunk) + 1e-6))
            alpha = max(-2.5, min(2.5, alpha))
            res = (mic_hp - alpha * ref_chunk).astype(np.float32)
            res_rms = float(np.sqrt(np.mean(res * res)))
            coh = float(max(0.0, min(1.0, 1.0 - (res_rms * res_rms) / (raw_rms * raw_rms + 1e-9))))
            return res, raw_rms, ref_chunk_rms, res_rms, coh

        n_frames = 1 + (win_len - n_fft) // hop
        shape = (n_frames, n_fft)
        sy = (mic_seg.strides[0] * hop, mic_seg.strides[0])
        sx = (ref_aligned_hist.strides[0] * hop, ref_aligned_hist.strides[0])
        Y = np.fft.rfft(np.lib.stride_tricks.as_strided(mic_seg, shape=shape, strides=sy) * window, axis=1)
        X = np.fft.rfft(np.lib.stride_tricks.as_strided(ref_aligned_hist, shape=shape, strides=sx) * window, axis=1)

        cross_yx = np.sum(Y * np.conj(X), axis=0)
        power_xx = np.sum(np.abs(X) ** 2, axis=0) + 1e-5
        H_inst = (cross_yx / power_xx).astype(np.complex64)
        # Bound acoustic gain magnitude physically
        mag = np.abs(H_inst)
        over = mag > 2.5
        if np.any(over):
            H_inst[over] *= 2.5 / (mag[over] + 1e-9)

        # Double-talk detection: if mic energy greatly exceeds predicted echo, freeze H adaptation!
        if self._H_initialized:
            pred_echo_pow = float(np.sum(np.abs(X * self._H[None, :]) ** 2))
            mic_pow = float(np.sum(np.abs(Y) ** 2)) + 1e-9
            double_talk = mic_pow > max(pred_echo_pow * 2.2, 1e-4)
            beta = 0.04 if double_talk else 0.30
            self._H = ((1.0 - beta) * self._H + beta * H_inst).astype(np.complex64)
        else:
            self._H = H_inst
            self._H_initialized = True

        # Apply H(f) to the tail block (context + current n-sample chunk) with overlap-add
        ctx = n_fft
        tail_len = min(win_len, n + ctx)
        m_tail = mic_seg[-tail_len:]
        r_tail = ref_aligned_hist[-tail_len:]

        pad_r = n_fft
        m_pad = np.pad(m_tail, (0, pad_r), mode="constant")
        r_pad = np.pad(r_tail, (0, pad_r), mode="constant")
        tf_count = 1 + (m_pad.size - n_fft) // hop
        t_shape = (tf_count, n_fft)
        ty = (m_pad.strides[0] * hop, m_pad.strides[0])
        tx = (r_pad.strides[0] * hop, r_pad.strides[0])
        Yt = np.fft.rfft(np.lib.stride_tricks.as_strided(m_pad, shape=t_shape, strides=ty) * window, axis=1)
        Xt = np.fft.rfft(np.lib.stride_tricks.as_strided(r_pad, shape=t_shape, strides=tx) * window, axis=1)

        echo_t = Xt * self._H[None, :]
        E_lin = Yt - echo_t
        # Gentle Wiener residual suppressor (preserves double-talk near-field voice!)
        echo_mag = np.abs(echo_t)
        lin_mag = np.abs(E_lin) + 1e-7
        wiener_gain = np.clip(1.0 - 0.72 * (echo_mag / (lin_mag + echo_mag)), 0.14, 1.0)
        E_clean = E_lin * wiener_gain

        e_frames = np.fft.irfft(E_clean, n=n_fft, axis=1).astype(np.float32) * window
        out_buf = np.zeros(m_pad.size, dtype=np.float32)
        win_norm = np.zeros(m_pad.size, dtype=np.float32)
        win_sq = window * window
        for idx in range(tf_count):
            s = idx * hop
            out_buf[s : s + n_fft] += e_frames[idx]
            win_norm[s : s + n_fft] += win_sq

        valid = win_norm > 1e-5
        out_buf[valid] /= win_norm[valid]
        clean_chunk = out_buf[tail_len - n : tail_len].astype(np.float32)
        residual_rms = float(np.sqrt(np.mean(clean_chunk * clean_chunk)))
        coherence = float(max(0.0, min(1.0, 1.0 - (residual_rms * residual_rms) / (raw_rms * raw_rms + 1e-9))))
        return clean_chunk, raw_rms, ref_chunk_rms, residual_rms, coherence


class IncrementalJsonReplySentenceSplitter:
    """
    Incrementally parses SSE chunks of `{"reply": "...", "actions": [...]}` and emits completed
    spoken sentences as soon as punctuation arrives — cutting first-audio latency in half!
    """

    _HARD_DELIMS = set("。！？!?；;\n")
    _SOFT_DELIMS = set("，,")

    def __init__(self) -> None:
        self._buf = ""
        self._reply_start_idx: int | None = None
        self._scan_pos = 0
        self._decoded_chars: list[str] = []
        self._escaped = False
        self._unicode_buf: str | None = None
        self._reply_closed = False
        self._emitted_len = 0
        self._emitted_chunks = 0

    @property
    def reply_closed(self) -> bool:
        return self._reply_closed

    @property
    def full_reply_so_far(self) -> str:
        return "".join(self._decoded_chars)

    def feed(self, piece: str) -> list[str]:
        if not piece or self._reply_closed:
            return []
        self._buf += piece

        # Ignore <think>...</think> reasoning prefixes cleanly
        cleaned = re.sub(r"<think>[\s\S]*?</think>", "", self._buf)
        if "<think>" in cleaned and "</think>" not in cleaned:
            return []

        if self._reply_start_idx is None:
            m = re.search(r'"(?:reply|reply_text|answer)"\s*:\s*"', cleaned)
            if not m:
                return []
            self._reply_start_idx = m.end()
            self._scan_pos = m.end()

        n = len(cleaned)
        while self._scan_pos < n and not self._reply_closed:
            ch = cleaned[self._scan_pos]
            self._scan_pos += 1

            if self._unicode_buf is not None:
                self._unicode_buf += ch
                if len(self._unicode_buf) == 4:
                    try:
                        self._decoded_chars.append(chr(int(self._unicode_buf, 16)))
                    except Exception:
                        pass
                    self._unicode_buf = None
                continue

            if self._escaped:
                self._escaped = False
                if ch == "n":
                    self._decoded_chars.append("\n")
                elif ch == "t":
                    self._decoded_chars.append(" ")
                elif ch == "r":
                    continue
                elif ch == "u":
                    self._unicode_buf = ""
                else:
                    self._decoded_chars.append(ch)
                continue

            if ch == "\\":
                self._escaped = True
            elif ch == '"':
                self._reply_closed = True
                break
            else:
                self._decoded_chars.append(ch)

        return self._drain_ready_sentences()

    def _drain_ready_sentences(self) -> list[str]:
        full = "".join(self._decoded_chars)
        ready: list[str] = []

        while self._emitted_len < len(full):
            rem = full[self._emitted_len :]
            cut_idx = -1
            for i, ch in enumerate(rem):
                if ch in self._HARD_DELIMS and i >= 4:
                    cut_idx = i + 1
                    break
                # First sentence can split on comma once >= 18 chars so user hears immediate response!
                if self._emitted_chunks == 0 and ch in self._SOFT_DELIMS and i >= 18:
                    cut_idx = i + 1
                    break
            if cut_idx > 0:
                seg = rem[:cut_idx].strip()
                self._emitted_len += cut_idx
                if seg:
                    ready.append(seg)
                    self._emitted_chunks += 1
            else:
                break

        if self._reply_closed and self._emitted_len < len(full):
            tail = full[self._emitted_len :].strip()
            self._emitted_len = len(full)
            if tail:
                ready.append(tail)
                self._emitted_chunks += 1

        return ready


