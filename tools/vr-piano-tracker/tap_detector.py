"""V2 10-finger bare-hand desk tap detector (palm-relative drop + sideways veto + leading-edge trigger)."""

from __future__ import annotations

import math
from collections import deque
from dataclasses import dataclass, field
from typing import Deque, Dict, List, Optional, Sequence, Tuple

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
    strike_score: float  # >= 1.0 means threshold crossed
    in_keyboard: bool


class _OneEuro1D:
    """Low-latency adaptive smoothing filter (fast when moving, steady when still)."""

    def __init__(self, min_cutoff: float = 3.5, beta: float = 0.18, d_cutoff: float = 1.5) -> None:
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
    fx: _OneEuro1D = field(default_factory=lambda: _OneEuro1D(min_cutoff=3.0, beta=0.14))
    fy: _OneEuro1D = field(default_factory=lambda: _OneEuro1D(min_cutoff=3.0, beta=0.14))
    f_rel: _OneEuro1D = field(default_factory=lambda: _OneEuro1D(min_cutoff=2.2, beta=0.08))
    prev_px: Optional[float] = None
    prev_py: Optional[float] = None
    prev_rel_drop: Optional[float] = None
    prev_t: Optional[float] = None
    # Tracks the recent highest (most raised / smallest drop) rest posture for this finger
    rest_rel_drop: Optional[float] = None
    down_streak: int = 0
    # Recent (timestamp, strike_vel, drop_delta) history for acoustic-tap finger selection
    recent_motion: Deque[Tuple[float, float, float]] = field(default_factory=lambda: deque(maxlen=12))
    pressed_midi: Optional[int] = None
    press_rel_drop: float = 0.0
    press_time: float = -1.0
    last_trigger_time: float = -1.0
    last_seen_time: float = -1.0


@dataclass
class TapDetectorConfig:
    # Combined downward strike speed threshold (hand-scale units / sec). Higher = less hover false trigger.
    strike_vel_threshold: float = 1.25
    # Minimum actual finger dip below its recent raised baseline (hand-scale units)
    min_drop_delta: float = 0.080
    # Consecutive frames of downward motion required (kills 1-frame MediaPipe jitter)
    min_down_frames: int = 2
    # Relative weight of finger-vs-knuckle dip (vs absolute fingertip image Y motion)
    palm_relative_weight: float = 0.80
    # Conservative weight for MediaPipe 3D world-Z depth push (too high amplifies monocular Z noise)
    overhead_z_weight: float = 2.2
    # Veto triggers when finger is sliding horizontally faster than moving down
    max_sideways_ratio: float = 1.20
    # Upward lift speed or upward travel to release a pressed key
    lift_vel_threshold: float = 0.45
    lift_drop_hysteresis: float = 0.035
    # Minimum time between two strikes on the same finger (prevents desk bounce double-triggers)
    debounce_sec: float = 0.11
    # Auto-release if finger stays still on key longer than this (seconds)
    max_hold_sec: float = 2.2
    # Auto-release if finger disappears from camera for longer than this
    lost_timeout_sec: float = 0.16


class BareHandTapDetector:
    """Converts 60fps hand landmarks into low-latency piano hover + note_on / note_off events."""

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
        wx, wy, _ = lm[0]
        mx, my, _ = lm[9]
        return max(28.0, math.hypot(mx - wx, my - wy))

    def _release_finger(
        self,
        tr: _FingerTracker,
        timestamp: float,
        u: float,
        v: float,
        events: List[NoteEvent],
    ) -> None:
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
        strike_vel: float,
        rel_drop: float,
        timestamp: float,
        u: float,
        v: float,
        events: List[NoteEvent],
    ) -> None:
        tr.pressed_midi = key.midi_note
        tr.press_time = timestamp
        tr.press_rel_drop = rel_drop
        tr.last_trigger_time = timestamp
        # Reset baseline to current pressed level so holding still doesn't re-trigger
        tr.rest_rel_drop = rel_drop

        vel_norm = (strike_vel - self.config.strike_vel_threshold) / max(
            0.4, self.config.strike_vel_threshold * 2.2
        )
        midi_vel = int(round(62 + max(0.0, min(1.0, vel_norm)) * 65))

        prev_count = self.active_notes.get(key.midi_note, 0)
        self.active_notes[key.midi_note] = prev_count + 1
        events.append(NoteEvent("note_on", key.midi_note, midi_vel, tr.finger_id, u, v, timestamp))

    def _recent_tap_score(self, tr: _FingerTracker, now: float, window_sec: float = 0.12) -> float:
        best_vel = 0.0
        best_drop = 0.0
        for ts, vel, drop in tr.recent_motion:
            if (now - ts) <= window_sec:
                if vel > best_vel:
                    best_vel = vel
                if drop > best_drop:
                    best_drop = drop
        return best_vel + 4.5 * best_drop

    def update(
        self,
        hands: Sequence[HandObservation],
        timestamp: float,
        acoustic_taps: Optional[Sequence[object]] = None,
        acoustic_gate_enabled: bool = False,
    ) -> List[NoteEvent]:
        events: List[NoteEvent] = []
        self.hovered_notes.clear()
        self.debug_states.clear()
        seen_ids: set[str] = set()
        candidates_for_acoustic: List[Tuple[float, _FingerTracker, PianoKey, float, float, float]] = []

        w_rel = self.config.palm_relative_weight
        w_abs = 1.0 - w_rel

        for hand_idx, hand in enumerate(hands):
            if len(hand.landmarks_px) < 21:
                continue
            lm = hand.landmarks_px
            scale_px = self._hand_scale_px(lm)
            side = hand.handedness if hand.handedness in ("Left", "Right") else f"H{hand_idx}"

            for f_i, (tip_idx, mcp_idx) in enumerate(zip(FINGERTIP_INDICES, FINGER_MCP_INDICES)):
                fid = f"{side}_{FINGER_NAMES[f_i]}"
                if fid in seen_ids:
                    fid = f"{side}{hand_idx}_{FINGER_NAMES[f_i]}"
                seen_ids.add(fid)

                tr = self._fingers.get(fid)
                if tr is None:
                    tr = _FingerTracker(finger_id=fid)
                    self._fingers[fid] = tr

                raw_x, raw_y, _ = lm[tip_idx]
                _, mcp_y, _ = lm[mcp_idx]
                px = tr.fx.filter(raw_x, timestamp)
                py = tr.fy.filter(raw_y, timestamp)
                # Normalized 2D finger drop below knuckle + 3D depth push away from overhead camera
                raw_rel_drop = (raw_y - mcp_y) / scale_px
                if hand.world_landmarks and len(hand.world_landmarks) >= 21:
                    w_tip_z = hand.world_landmarks[tip_idx][2]
                    w_mcp_z = hand.world_landmarks[mcp_idx][2]
                    raw_rel_drop += (w_tip_z - w_mcp_z) * self.config.overhead_z_weight
                rel_drop = tr.f_rel.filter(raw_rel_drop, timestamp)

                u, v = self.calibration.img_to_kb(px, py)
                key = self.layout.hit_test(u, v)
                in_kb = key is not None

                v_abs_down = 0.0
                v_rel_down = 0.0
                v_horiz = 0.0
                dt = 0.0
                if tr.prev_py is not None and tr.prev_px is not None and tr.prev_rel_drop is not None and tr.prev_t is not None:
                    dt = timestamp - tr.prev_t
                    if 0.002 <= dt <= 0.25:
                        v_abs_down = ((py - tr.prev_py) / scale_px) / dt
                        v_rel_down = (rel_drop - tr.prev_rel_drop) / dt
                        v_horiz = abs((px - tr.prev_px) / scale_px) / dt

                # Blended downward velocity: heavily favors independent finger dip over whole-hand movement
                strike_vel = w_rel * v_rel_down + w_abs * v_abs_down

                # Maintain adaptive raised baseline (tracks upward finger lifts instantly, relaxes slowly downward)
                if tr.rest_rel_drop is None:
                    tr.rest_rel_drop = rel_drop
                elif rel_drop < tr.rest_rel_drop:
                    tr.rest_rel_drop = rel_drop
                elif dt > 0.0:
                    # Relax baseline faster during idle hover so slight drift never accumulates into a false tap
                    alpha = min(1.0, dt / 0.25)
                    tr.rest_rel_drop += alpha * (rel_drop - tr.rest_rel_drop)

                drop_delta = rel_drop - tr.rest_rel_drop

                # Count consecutive downward-moving frames to kill 1-frame MediaPipe jitter
                if strike_vel >= self.config.strike_vel_threshold * 0.45:
                    tr.down_streak += 1
                else:
                    tr.down_streak = 0

                tr.recent_motion.append((timestamp, max(0.0, strike_vel), max(0.0, drop_delta)))
                tr.prev_px = px
                tr.prev_py = py
                tr.prev_rel_drop = rel_drop
                tr.prev_t = timestamp
                tr.last_seen_time = timestamp

                if key is not None:
                    self.hovered_notes.add(key.midi_note)

                # 1. Release logic if currently pressed
                max_hold = 0.75 if acoustic_gate_enabled else self.config.max_hold_sec
                if tr.pressed_midi is not None:
                    lifted_vel = strike_vel < -self.config.lift_vel_threshold
                    lifted_pos = (tr.press_rel_drop - rel_drop) >= self.config.lift_drop_hysteresis
                    left_kb = key is None
                    changed_key = (key is not None) and (key.midi_note != tr.pressed_midi)
                    timed_out = (timestamp - tr.press_time) > max_hold
                    if lifted_vel or lifted_pos or left_kb or changed_key or timed_out:
                        self._release_finger(tr, timestamp, u, v, events)

                # 2. Trigger logic: Acoustic-gated (zero hover false trigger) OR pure-vision fallback
                sideways_veto = strike_vel > 0.0 and v_horiz > (strike_vel * self.config.max_sideways_ratio + 0.30)
                if acoustic_gate_enabled:
                    if key is not None:
                        sel_score = self._recent_tap_score(tr, timestamp)
                        if sideways_veto:
                            sel_score *= 0.25
                        candidates_for_acoustic.append((sel_score, tr, key, rel_drop, u, v))
                elif tr.pressed_midi is None and key is not None and not sideways_veto:
                    fast_enough = strike_vel >= self.config.strike_vel_threshold
                    dipped_enough = drop_delta >= self.config.min_drop_delta
                    consistent = tr.down_streak >= self.config.min_down_frames
                    debounced = (timestamp - tr.last_trigger_time) >= self.config.debounce_sec
                    if fast_enough and dipped_enough and consistent and debounced:
                        self._press_finger(tr, key, strike_vel, rel_drop, timestamp, u, v, events)
                        tr.down_streak = 0

                score = max(0.0, strike_vel / max(0.1, self.config.strike_vel_threshold))
                if sideways_veto:
                    score = 0.0
                self.debug_states.append(
                    FingerDebugState(
                        finger_id=fid,
                        px=px,
                        py=py,
                        u=u,
                        v=v,
                        hover_midi=key.midi_note if key else None,
                        pressed_midi=tr.pressed_midi,
                        strike_score=score,
                        in_keyboard=in_kb,
                    )
                )

        # Acoustic-gated fusion: only fire when microphone confirms physical wood desk tap!
        if acoustic_gate_enabled and acoustic_taps and candidates_for_acoustic:
            candidates_for_acoustic.sort(key=lambda item: item[0], reverse=True)
            tap = acoustic_taps[-1]
            tap_vel = int(getattr(tap, "midi_velocity", 96))
            top_score = candidates_for_acoustic[0][0]
            fired_notes: set[int] = set()

            for idx, (score, tr, key, rel_drop, u, v) in enumerate(candidates_for_acoustic):
                if key.midi_note in fired_notes:
                    continue
                if (timestamp - tr.last_trigger_time) < 0.065:
                    continue
                # Always fire the highest-scoring finger; allow 2-3 finger chords if simultaneous dip is strong
                if idx == 0 or (top_score >= 0.40 and score >= top_score * 0.58 and idx < 3):
                    if tr.pressed_midi is not None:
                        self._release_finger(tr, timestamp, u, v, events)
                    tr.pressed_midi = key.midi_note
                    tr.press_time = timestamp
                    tr.press_rel_drop = rel_drop
                    tr.last_trigger_time = timestamp
                    tr.rest_rel_drop = rel_drop
                    self.active_notes[key.midi_note] = self.active_notes.get(key.midi_note, 0) + 1
                    events.append(NoteEvent("note_on", key.midi_note, tap_vel, tr.finger_id, u, v, timestamp))
                    fired_notes.add(key.midi_note)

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
