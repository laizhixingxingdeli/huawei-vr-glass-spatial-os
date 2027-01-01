"""Low-latency acoustic desk-tap transient detector for zero-false-trigger bare-hand piano."""

from __future__ import annotations

import math
import threading
import time
from collections import deque
from dataclasses import dataclass
from typing import Deque, List, Optional, Tuple

import numpy as np

VIRTUAL_MIC_KEYWORDS = ("cable", "steam streaming", "voicemeeter", "stereo mix", "vb-audio", "virtual")


@dataclass
class AcousticTapEvent:
    timestamp: float
    strength: float  # >= 1.0 relative to threshold
    energy: float
    midi_velocity: int


@dataclass
class AcousticGateConfig:
    sample_rate: int = 44100
    block_size: int = 256  # ~5.8ms latency
    # Minimum high-pass RMS energy required to count as a physical desk tap
    abs_energy_threshold: float = 0.0032
    # Required ratio above adaptive background noise floor
    onset_ratio_threshold: float = 3.2
    # Minimum spacing between two acoustic tap triggers (prevents double-fire from desk resonance)
    refractory_sec: float = 0.070
    # After our own piano synth plays a note, raise threshold briefly to avoid speaker feedback
    echo_blank_sec: float = 0.095
    echo_ratio_multiplier: float = 2.0


def find_physical_mic_index() -> Tuple[Optional[int], str]:
    """Select the best real hardware microphone (skipping VB-Cable / Steam virtual inputs)."""
    import sounddevice as sd

    devices = sd.query_devices()
    default_api = sd.default.hostapi
    candidates: List[Tuple[int, int, str]] = []

    for idx, d in enumerate(devices):
        if d["max_input_channels"] <= 0 or d["hostapi"] != default_api:
            continue
        name = str(d["name"])
        low = name.lower()
        if any(k in low for k in VIRTUAL_MIC_KEYWORDS):
            continue
        if "声音映射器" in name or "sound mapper" in low:
            continue
        # Prefer desk/laptop array mic or USB/headset mic
        priority = 2 if ("阵列" in name or "array" in low or "realtek" in low or "amd" in low) else 1
        candidates.append((priority, idx, name))

    if candidates:
        candidates.sort(key=lambda item: (-item[0], item[1]))
        _, best_idx, best_name = candidates[0]
        return best_idx, best_name

    # Fallback to system default input
    try:
        d = sd.query_devices(kind="input")
        return None, str(d["name"])
    except Exception:
        return None, "none"


class AcousticTapGate:
    """Detects crisp wooden-desk finger taps (<6ms latency) using high-pass transient flux."""

    def __init__(
        self,
        config: Optional[AcousticGateConfig] = None,
        device_index: Optional[int] = None,
    ) -> None:
        self.config = config or AcousticGateConfig()
        self.device_index = device_index
        self.device_name = "uninitialized"

        self._lock = threading.Lock()
        self._events: Deque[AcousticTapEvent] = deque(maxlen=32)
        self._stream = None
        self._running = False

        # DSP state
        self._noise_floor = 0.0006
        self._prev_hp_rms = 0.0006
        self._last_tap_time = -1.0
        self._last_synth_note_time = -1.0
        self._live_meter = 0.0  # 0..2+ normalized ratio for HUD bar
        self._live_energy = 0.0

    @property
    def is_running(self) -> bool:
        return self._running

    @property
    def live_meter(self) -> float:
        return self._live_meter

    def notify_synth_note_on(self, timestamp: float) -> None:
        """Inform gate that our own speaker/synth just fired a note (for speaker echo guard)."""
        self._last_synth_note_time = timestamp

    def start(self) -> bool:
        if self._running:
            return True
        try:
            import sounddevice as sd

            idx = self.device_index
            if idx is None:
                idx, name = find_physical_mic_index()
                self.device_index = idx
                self.device_name = name
            else:
                self.device_name = str(sd.query_devices(idx)["name"])

            self._stream = sd.InputStream(
                device=self.device_index,
                samplerate=self.config.sample_rate,
                blocksize=self.config.block_size,
                channels=1,
                dtype="float32",
                latency="low",
                callback=self._audio_callback,
            )
            self._stream.start()
            self._running = True
            print(f"[AcousticGate] Listening on mic [{self.device_index}]: {self.device_name}")
            return True
        except Exception as exc:
            print(f"[AcousticGate] Microphone unavailable: {exc}")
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

    def process_samples(self, mono_samples: np.ndarray, timestamp: float) -> Optional[AcousticTapEvent]:
        """Pure DSP block processor (unit-testable offline without microphone hardware)."""
        x = np.asarray(mono_samples, dtype=np.float32).reshape(-1)
        if x.size < 4:
            return None

        # 2nd-order difference high-pass filter: strongly accentuates >3kHz wood-tap clicks
        # while suppressing low-frequency room hum and fundamental piano body resonance.
        hp = x[2:] - 2.0 * x[1:-1] + x[:-2]
        hp_rms = float(np.sqrt(np.mean(hp * hp)) + 1e-9)
        self._live_energy = hp_rms

        floor = max(0.00035, self._noise_floor)
        ratio = hp_rms / floor
        jump = hp_rms / max(self._prev_hp_rms, floor)

        cfg = self.config
        in_echo_guard = (timestamp - self._last_synth_note_time) < cfg.echo_blank_sec
        req_ratio = cfg.onset_ratio_threshold * (cfg.echo_ratio_multiplier if in_echo_guard else 1.0)
        req_energy = cfg.abs_energy_threshold * (1.45 if in_echo_guard else 1.0)

        # Normalized meter for HUD: 1.0 == right at trigger threshold
        self._live_meter = min(2.5, min(hp_rms / max(1e-6, req_energy), ratio / max(0.1, req_ratio)))

        event: Optional[AcousticTapEvent] = None
        refractory_ok = (timestamp - self._last_tap_time) >= cfg.refractory_sec
        if refractory_ok and hp_rms >= req_energy and ratio >= req_ratio and jump >= 1.55:
            self._last_tap_time = timestamp
            strength = min(4.0, hp_rms / max(1e-6, req_energy))
            vel_norm = math.log1p(max(0.0, strength - 1.0)) / math.log1p(3.0)
            midi_vel = int(round(60 + max(0.0, min(1.0, vel_norm)) * 67))
            event = AcousticTapEvent(
                timestamp=timestamp,
                strength=strength,
                energy=hp_rms,
                midi_velocity=midi_vel,
            )
            with self._lock:
                self._events.append(event)

        # Update adaptive noise floor slowly (don't let sharp taps pollute floor)
        if hp_rms < floor * 2.2:
            self._noise_floor = 0.96 * self._noise_floor + 0.04 * hp_rms
        else:
            self._noise_floor = 0.995 * self._noise_floor + 0.005 * hp_rms

        self._prev_hp_rms = hp_rms
        return event

    def pop_taps(self) -> List[AcousticTapEvent]:
        with self._lock:
            out = list(self._events)
            self._events.clear()
            return out

    def _audio_callback(self, indata, frames, time_info, status) -> None:  # noqa: ANN001
        now = time.perf_counter()
        self.process_samples(indata[:, 0], now)
