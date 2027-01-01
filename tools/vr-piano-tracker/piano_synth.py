"""Low-latency real-time polyphonic piano synthesizer (numpy + sounddevice)."""

from __future__ import annotations

import math
import threading
from dataclasses import dataclass
from typing import Dict, Optional

import numpy as np


def midi_to_freq(midi_note: int) -> float:
    return 440.0 * (2.0 ** ((midi_note - 69) / 12.0))


@dataclass
class _Voice:
    midi_note: int
    freq: float
    velocity: float  # 0.0 .. 1.0
    sample_pos: int = 0
    released: bool = False
    release_pos: int = 0
    release_gain: float = 1.0


class PianoSynth:
    """Zero-dependency warm electric/acoustic piano synthesizer using PortAudio."""

    def __init__(
        self,
        sample_rate: int = 44100,
        block_size: int = 256,
        max_voices: int = 24,
        master_gain: float = 0.42,
    ) -> None:
        self.sample_rate = sample_rate
        self.block_size = block_size
        self.max_voices = max_voices
        self.master_gain = master_gain
        self._lock = threading.Lock()
        self._voices: Dict[int, _Voice] = {}
        self._stream = None
        self._running = False

    def start(self) -> bool:
        if self._running:
            return True
        try:
            import sounddevice as sd

            self._stream = sd.OutputStream(
                samplerate=self.sample_rate,
                blocksize=self.block_size,
                channels=2,
                dtype="float32",
                latency="low",
                callback=self._audio_callback,
            )
            self._stream.start()
            self._running = True
            return True
        except Exception as exc:
            print(f"[PianoSynth] Audio output unavailable: {exc}")
            self._stream = None
            self._running = False
            return False

    def stop(self) -> None:
        self._running = False
        if self._stream is not None:
            try:
                self._stream.stop()
                self._stream.close()
            except Exception:
                pass
            self._stream = None

    def note_on(self, midi_note: int, velocity: int = 100) -> None:
        vel = max(0.15, min(1.0, velocity / 127.0))
        with self._lock:
            if len(self._voices) >= self.max_voices and midi_note not in self._voices:
                # Steal the oldest voice
                oldest = max(self._voices.items(), key=lambda kv: kv[1].sample_pos)[0]
                del self._voices[oldest]
            self._voices[midi_note] = _Voice(
                midi_note=midi_note,
                freq=midi_to_freq(midi_note),
                velocity=vel,
            )

    def note_off(self, midi_note: int) -> None:
        with self._lock:
            voice = self._voices.get(midi_note)
            if voice is not None and not voice.released:
                voice.released = True
                voice.release_pos = 0

    def all_notes_off(self) -> None:
        with self._lock:
            for voice in self._voices.values():
                voice.released = True

    def render_block(self, frames: int) -> np.ndarray:
        """Render a stereo float32 audio block of shape (frames, 2). Unit-testable offline."""
        mix_l = np.zeros(frames, dtype=np.float32)
        mix_r = np.zeros(frames, dtype=np.float32)
        sr = float(self.sample_rate)
        idx = np.arange(frames, dtype=np.float32)
        two_pi = 2.0 * math.pi

        to_remove = []
        with self._lock:
            voices_snapshot = list(self._voices.items())

        for midi_note, v in voices_snapshot:
            t = (idx + v.sample_pos) / sr
            attack_time = 0.005
            attack = np.minimum(1.0, t / attack_time)

            # Higher notes decay faster like a real piano string
            pitch_factor = max(0.45, min(1.8, (v.midi_note - 36) / 36.0))
            decay_rate = 1.65 * pitch_factor
            body_env = np.exp(-decay_rate * t)
            bright_env = np.exp(-(decay_rate * 3.2) * t)

            w = two_pi * v.freq * t
            # Fundamental + subtle inharmonicity/detune + 2nd/3rd/4th harmonics + soft hammer transient
            wave = (
                1.00 * np.sin(w)
                + 0.42 * bright_env * np.sin(2.0 * w)
                + 0.18 * bright_env * np.sin(3.002 * w)
                + 0.07 * bright_env * np.sin(4.006 * w)
            ) * body_env * attack

            # Soft hammer click in first 12ms
            if v.sample_pos < int(0.015 * sr):
                hammer_env = np.exp(-t * 260.0)
                wave = wave + 0.12 * v.velocity * hammer_env * np.sin(two_pi * (v.freq * 7.1) * t)

            if v.released:
                rel_t = (idx + v.release_pos) / sr
                rel_env = np.exp(-16.0 * rel_t)
                wave = wave * rel_env
                v.release_pos += frames
                if float(rel_env[-1]) < 0.002:
                    to_remove.append(midi_note)
            elif float(body_env[-1]) < 0.002:
                to_remove.append(midi_note)

            v.sample_pos += frames

            # Gentle stereo spread from bass (left) to treble (right)
            pan = max(-0.55, min(0.55, (v.midi_note - 66) / 30.0))
            gain = v.velocity * self.master_gain
            gain_l = gain * math.sqrt(0.5 * (1.0 - pan))
            gain_r = gain * math.sqrt(0.5 * (1.0 + pan))

            mix_l += (wave * gain_l).astype(np.float32)
            mix_r += (wave * gain_r).astype(np.float32)

        if to_remove:
            with self._lock:
                for m in to_remove:
                    cur = self._voices.get(m)
                    if cur is not None and (cur.released or cur.sample_pos > int(0.2 * sr)):
                        self._voices.pop(m, None)

        # Soft limiter so chords never clip harshly
        stereo = np.stack([np.tanh(mix_l), np.tanh(mix_r)], axis=1)
        return stereo

    def _audio_callback(self, outdata, frames, time_info, status) -> None:  # noqa: ANN001
        outdata[:] = self.render_block(frames)
