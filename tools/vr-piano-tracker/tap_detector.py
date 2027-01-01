"""10-finger bare-hand desk tap detector for angled overhead monocular camera."""

from __future__ import annotations

import math
from dataclasses import dataclass, field
from typing import Dict, List, Optional, Sequence, Tuple

from piano_layout import DeskCalibration, PianoKey, PianoLayout

# MediaPipe hand landmark indices for the 5 fingertips and their corresponding MCP knuckles
FINGERTIP_INDICES = (4, 8, 12, 16, 20)
FINGER_MCP_INDICES = (2, 5, 9, 13, 17)
FINGER_NAMES = ("Thumb", "Index", "Middle", "Ring", "Pinky")


@dataclass
class HandObservation:
    """Single detected hand in pixel coordinates + optional MediaPipe 3D world landmarks."""

    handedness: str  # "Left" or "Right"
    landmarks_px: List[Tuple[float, float, float]]  # 21 items of (x_px, y_px, rel_z)
    world_landmarks: Optional[List[Tuple[float, float, float]]] = None  # 21 items in meters


@dataclass
class NoteEvent:
    event_type: str  # "note_on" or "note_off"
    midi_note: int
    velocity: int
    finger_id: str
    u: float
    v: float
    timestamp: float


@dataclass
class FingerDebugState:
    finger_id: str
    px: float
    py: float
    u: float
    v: float
    hover_midi: Optional[int]
    pressed_midi: Optional[int]
    down_vel_norm: float
    in_keyboard: bool


class _OneEuro1D:
    """Low-latency adaptive smoothing filter (fast when moving, steady when still)."""

    def __init__(self, min_cutoff: float = 1.8, beta: float = 0.08, d_cutoff: float = 1.0) -> None:
        self.min_cutoff = min_cutoff
        self.beta = beta
        self.d_cutoff = d_cutoff
        self._x_prev: Optional[float] = None
        self._dx_prev: float = 0.0
        self._t_prev: Optional[float] = None

    @staticmethod
    def _alpha(dt: float, cutoff: float) -> float:
        tau = 1.0 / (2.0 * math.pi * cutoff)
        return 1.0 / (1.0 + tau / max(dt, 1e-4))

    def filter(self, x: float, t: float) -> float:
        if self._x_prev is None or self._t_prev is None:
            self._x_prev = x
            self._t_prev = t
            self._dx_prev = 0.0
            return x
        dt = max(1e-4, t - self._t_prev)
        dx = (x - self._x_prev) / dt
        a_d = self._alpha(dt, self.d_cutoff)
        dx_hat = a_d * dx + (1.0 - a_d) * self._dx_prev
        cutoff = self.min_cutoff + self.beta * abs(dx_hat)
        a = self._alpha(dt, cutoff)
        x_hat = a * x + (1.0 - a) * self._x_prev
        self._x_prev = x_hat
        self._dx_prev = dx_hat
        self._t_prev = t
        return x_hat


@dataclass
class _FingerTracker:
    finger_id: str
    fx: _OneEuro1D = field(default_factory=lambda: _OneEuro1D(min_cutoff=2.2, beta=0.10))
    fy: _OneEuro1D = field(default_factory=lambda: _OneEuro1D(min_cutoff=2.2, beta=0.10))
    prev_py: Optional[float] = None
    prev_t: Optional[float] = None
    prev_down_vel: float = 0.0
    peak_down_vel: float = 0.0
    peak_down_time: float = -1.0
    pressed_midi: Optional[int] = None
    press_time: float = -1.0
    last_trigger_time: float = -1.0
    last_seen_time: float = -1.0


@dataclass
class TapDetectorConfig:
    # Peak downward strike speed (in hand-scale units per second) needed to arm a desk impact
    strike_vel_threshold: float = 1.15
    # Deceleration / stop speed below which the armed downward motion counts as desk contact
    impact_stop_ratio: float = 0.52
    # Maximum window (seconds) after peak downward speed to confirm desk impact
    impact_window_sec: float = 0.11
    # Upward lift speed (negative down_vel) to release a pressed key
    lift_vel_threshold: float = 0.65
    # Minimum time between two strikes on the same finger (prevents desk bounce double-triggers)
    debounce_sec: float = 0.085
    # Auto-release if finger stays still on key longer than this (seconds)
    max_hold_sec: float = 2.5
    # Auto-release if finger disappears from camera for longer than this
    lost_timeout_sec: float = 0.18


class BareHandTapDetector:
    """Converts 60fps hand landmarks into piano hover + note_on / note_off events."""

    def __init__(
        self,
        layout: PianoLayout,
        calibration: DeskCalibration,
        config: Optional[TapDetectorConfig] = None,
    ) -> None:
        self.layout = layout
        self.calibration = calibration
        self.config = config or TapDetectorConfig()
        self._fingers: Dict[str, _FingerTracker] = {}
        self.active_notes: Dict[int, int] = {}  # midi_note -> ref count of pressing fingers
        self.hovered_notes: set[int] = set()
        self.debug_states: List[FingerDebugState] = []

    def reset(self) -> List[NoteEvent]:
        events: List[NoteEvent] = []
        for midi_note in list(self.active_notes.keys()):
            events.append(NoteEvent("note_off", midi_note, 0, "reset", 0.0, 0.0, 0.0))
        self._fingers.clear()
        self.active_notes.clear()
        self.hovered_notes.clear()
        self.debug_states.clear()
        return events

    def _hand_scale_px(self, lm: Sequence[Tuple[float, float, float]]) -> float:
        # Distance from wrist (0) to middle MCP (9) gives stable camera-distance scale
        wx, wy, _ = lm[0]
        mx, my, _ = lm[9]
        return max(25.0, math.hypot(mx - wx, my - wy))

    def _release_finger(self, tr: _FingerTracker, timestamp: float, u: float, v: float, events: List[NoteEvent]) -> None:
        if tr.pressed_midi is None:
            return
        midi = tr.pressed_midi
        tr.pressed_midi = None
        count = self.active_notes.get(midi, 1) - 1
        if count <= 0:
            self.active_notes.pop(midi, None)
            events.append(NoteEvent("note_off", midi, 0, tr.finger_id, u, v, timestamp))
        else:
            self.active_notes[midi] = count

    def _press_finger(
        self,
        tr: _FingerTracker,
        key: PianoKey,
        peak_vel: float,
        timestamp: float,
        u: float,
        v: float,
        events: List[NoteEvent],
    ) -> None:
        tr.pressed_midi = key.midi_note
        tr.press_time = timestamp
        tr.last_trigger_time = timestamp
        tr.peak_down_vel = 0.0
        tr.peak_down_time = -1.0

        # Map strike velocity into expressive MIDI velocity [48..127]
        vel_norm = (peak_vel - self.config.strike_vel_threshold) / max(0.5, self.config.strike_vel_threshold * 2.5)
        midi_vel = int(round(58 + max(0.0, min(1.0, vel_norm)) * 69))

        prev_count = self.active_notes.get(key.midi_note, 0)
        self.active_notes[key.midi_note] = prev_count + 1
        # Always emit note_on on fresh strike so repeated taps re-trigger cleanly
        events.append(NoteEvent("note_on", key.midi_note, midi_vel, tr.finger_id, u, v, timestamp))

    def update(self, hands: Sequence[HandObservation], timestamp: float) -> List[NoteEvent]:
        events: List[NoteEvent] = []
        self.hovered_notes.clear()
        self.debug_states.clear()
        seen_ids: set[str] = set()

        for hand_idx, hand in enumerate(hands):
            if len(hand.landmarks_px) < 21:
                continue
            scale_px = self._hand_scale_px(hand.landmarks_px)
            side = hand.handedness if hand.handedness in ("Left", "Right") else f"H{hand_idx}"

            for f_i, tip_idx in enumerate(FINGERTIP_INDICES):
                fid = f"{side}_{FINGER_NAMES[f_i]}"
                # Handle duplicate handedness label if two hands have same label momentarily
                if fid in seen_ids:
                    fid = f"{side}{hand_idx}_{FINGER_NAMES[f_i]}"
                seen_ids.add(fid)

                tr = self._fingers.get(fid)
                if tr is None:
                    tr = _FingerTracker(finger_id=fid)
                    self._fingers[fid] = tr

                raw_x, raw_y, _ = hand.landmarks_px[tip_idx]
                px = tr.fx.filter(raw_x, timestamp)
                py = tr.fy.filter(raw_y, timestamp)
                u, v = self.calibration.img_to_kb(px, py)
                key = self.layout.hit_test(u, v)
                in_kb = key is not None

                down_vel_norm = 0.0
                if tr.prev_py is not None and tr.prev_t is not None:
                    dt = timestamp - tr.prev_t
                    if 0.002 <= dt <= 0.25:
                        # Positive down_vel means fingertip is moving downward in image (toward desk)
                        down_vel_norm = ((py - tr.prev_py) / scale_px) / dt

                tr.prev_py = py
                tr.prev_t = timestamp
                tr.last_seen_time = timestamp

                if key is not None:
                    self.hovered_notes.add(key.midi_note)

                # Track peak downward velocity for strike-impact detection
                if down_vel_norm >= self.config.strike_vel_threshold:
                    if down_vel_norm >= tr.peak_down_vel or (timestamp - tr.peak_down_time) > self.config.impact_window_sec:
                        tr.peak_down_vel = down_vel_norm
                        tr.peak_down_time = timestamp

                # 1. Release logic if currently pressed
                if tr.pressed_midi is not None:
                    lifted = down_vel_norm < -self.config.lift_vel_threshold
                    left_kb = key is None
                    moved_far = (key is not None) and (key.midi_note != tr.pressed_midi)
                    timed_out = (timestamp - tr.press_time) > self.config.max_hold_sec
                    if lifted or left_kb or moved_far or timed_out:
                        self._release_finger(tr, timestamp, u, v, events)

                # 2. Strike-impact trigger logic (armed by downward velocity, fires on desk deceleration)
                if tr.pressed_midi is None and key is not None:
                    armed = (
                        tr.peak_down_vel >= self.config.strike_vel_threshold
                        and tr.peak_down_time >= 0.0
                        and (timestamp - tr.peak_down_time) <= self.config.impact_window_sec
                    )
                    decelerated = down_vel_norm <= (tr.peak_down_vel * self.config.impact_stop_ratio)
                    debounced = (timestamp - tr.last_trigger_time) >= self.config.debounce_sec

                    if armed and decelerated and debounced:
                        self._press_finger(tr, key, tr.peak_down_vel, timestamp, u, v, events)

                tr.prev_down_vel = down_vel_norm
                self.debug_states.append(
                    FingerDebugState(
                        finger_id=fid,
                        px=px,
                        py=py,
                        u=u,
                        v=v,
                        hover_midi=key.midi_note if key else None,
                        pressed_midi=tr.pressed_midi,
                        down_vel_norm=down_vel_norm,
                        in_keyboard=in_kb,
                    )
                )

        # Expire fingers that disappeared from camera view
        stale = [
            fid
            for fid, tr in self._fingers.items()
            if fid not in seen_ids and (timestamp - tr.last_seen_time) > self.config.lost_timeout_sec
        ]
        for fid in stale:
            tr = self._fingers.pop(fid)
            self._release_finger(tr, timestamp, 0.0, 0.0, events)

        return events
