"""Automated unit tests for Stage 1 VR Piano Bare-Hand Tracker."""

from __future__ import annotations

from pathlib import Path
from typing import List, Tuple

import numpy as np
import pytest

from acoustic_gate import AcousticGateConfig, AcousticTapEvent, AcousticTapGate
from hand_tracker import MediaPipeHandTracker
from piano_layout import DeskCalibration, PianoLayout, midi_to_name
from piano_synth import PianoSynth
from tap_detector import BareHandTapDetector, HandObservation, TapDetectorConfig


def _make_hand(
    index_tip_xy: Tuple[float, float],
    handedness: str = "Right",
    wrist_xy: Tuple[float, float] = (500.0, 620.0),
    mcp_xy: Tuple[float, float] = (500.0, 500.0),
    index_mcp_xy: Tuple[float, float] | None = None,
    other_tips_xy: Tuple[float, float] = (50.0, 50.0),
) -> HandObservation:
    """Build a valid 21-landmark synthetic hand with wrist->MCP scale = 120px."""
    pts: List[Tuple[float, float, float]] = [(other_tips_xy[0], other_tips_xy[1], 0.0) for _ in range(21)]
    pts[0] = (wrist_xy[0], wrist_xy[1], 0.0)
    pts[9] = (mcp_xy[0], mcp_xy[1], 0.0)
    imcp = index_mcp_xy or (index_tip_xy[0], mcp_xy[1])
    pts[5] = (imcp[0], imcp[1], 0.0)  # Index MCP knuckle
    pts[8] = (index_tip_xy[0], index_tip_xy[1], -0.05)  # Index fingertip
    return HandObservation(handedness=handedness, landmarks_px=pts)


def test_piano_layout_two_octaves_and_black_key_priority() -> None:
    layout = PianoLayout(start_midi=60, num_octaves=2)
    assert len(layout.white_keys) == 15  # C4..C6 inclusive
    assert len(layout.black_keys) == 10
    assert midi_to_name(60) == "C4"
    assert midi_to_name(61) == "C#4"
    assert midi_to_name(84) == "C6"

    # Near bottom edge (v=0.85) on first key -> C4 white key
    k_c4 = layout.hit_test(0.03, 0.85)
    assert k_c4 is not None and k_c4.midi_note == 60 and not k_c4.is_black

    # Near top edge (v=0.30) right on boundary between C4 and D4 -> C#4 black key takes priority
    boundary_u = 1.0 / 15.0
    k_cs4 = layout.hit_test(boundary_u, 0.30)
    assert k_cs4 is not None and k_cs4.midi_note == 61 and k_cs4.is_black

    # Outside bounds returns None
    assert layout.hit_test(-0.1, 0.5) is None
    assert layout.hit_test(0.5, 1.2) is None


def test_desk_calibration_homography_roundtrip_and_persistence(tmp_path: Path) -> None:
    corners = [(200.0, 300.0), (1080.0, 310.0), (1200.0, 650.0), (80.0, 640.0)]
    calib = DeskCalibration(corners)

    # Exact corner mapping
    expected_uv = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
    for (x, y), (eu, ev) in zip(corners, expected_uv):
        u, v = calib.img_to_kb(x, y)
        assert u == pytest.approx(eu, abs=1e-4)
        assert v == pytest.approx(ev, abs=1e-4)

    # Interior round-trip
    px, py = calib.kb_to_img(0.37, 0.72)
    u2, v2 = calib.img_to_kb(px, py)
    assert u2 == pytest.approx(0.37, abs=1e-4)
    assert v2 == pytest.approx(0.72, abs=1e-4)

    # Save & reload JSON
    save_file = tmp_path / "calib.json"
    calib.save(save_file)
    loaded = DeskCalibration.load(save_file)
    assert loaded is not None
    assert loaded.corners_px == corners


def test_tap_detector_strike_impact_and_lift_release() -> None:
    layout = PianoLayout(start_midi=60, num_octaves=2)
    calib = DeskCalibration([(100.0, 300.0), (1100.0, 300.0), (1100.0, 600.0), (100.0, 600.0)])
    detector = BareHandTapDetector(layout, calib, TapDetectorConfig())

    # Target middle of C4 white key (u = 0.5/15, v = 0.80 -> x = 133.3, y = 540)
    target_x, target_y = calib.kb_to_img(0.5 / 15.0, 0.80)

    # Simulate 60fps sequence: hover above -> rapid downward strike -> desk impact stop -> hold -> upward lift
    ys = [
        target_y - 55,
        target_y - 55,  # hover
        target_y - 38,
        target_y - 16,
        target_y - 2,   # fast downward strike
        target_y,
        target_y,       # impact stop on desk -> note_on!
        target_y,
        target_y,       # brief hold
        target_y - 22,
        target_y - 45,  # upward lift -> note_off!
    ]
    all_events = []
    for i, y in enumerate(ys):
        t = i / 60.0
        events = detector.update([_make_hand((target_x, y))], t)
        all_events.extend(events)

    on_events = [e for e in all_events if e.event_type == "note_on"]
    off_events = [e for e in all_events if e.event_type == "note_off"]
    assert len(on_events) == 1
    assert on_events[0].midi_note == 60
    assert 48 <= on_events[0].velocity <= 127
    assert len(off_events) == 1
    assert off_events[0].midi_note == 60
    assert len(detector.active_notes) == 0


def test_tap_detector_hand_disappearance_auto_releases() -> None:
    layout = PianoLayout(start_midi=60, num_octaves=2)
    calib = DeskCalibration([(100.0, 300.0), (1100.0, 300.0), (1100.0, 600.0), (100.0, 600.0)])
    detector = BareHandTapDetector(layout, calib, TapDetectorConfig(lost_timeout_sec=0.10))

    tx, ty = calib.kb_to_img(0.5 / 15.0, 0.80)
    for i, y in enumerate([ty - 50, ty - 25, ty - 2, ty, ty]):
        detector.update([_make_hand((tx, y))], i / 60.0)
    assert 60 in detector.active_notes

    # Hand leaves camera view for > lost_timeout_sec
    events = detector.update([], 0.50)
    assert any(e.event_type == "note_off" and e.midi_note == 60 for e in events)
    assert 60 not in detector.active_notes


def test_tap_detector_sideways_hand_slide_does_not_false_trigger() -> None:
    layout = PianoLayout(start_midi=60, num_octaves=2)
    calib = DeskCalibration([(100.0, 300.0), (1100.0, 300.0), (1100.0, 600.0), (100.0, 600.0)])
    detector = BareHandTapDetector(layout, calib, TapDetectorConfig())

    # Slide entire hand horizontally (with slight downward drift) across several keys
    all_events = []
    for i in range(15):
        t = i / 60.0
        x = 200.0 + i * 35.0
        y = 480.0 + i * 4.0
        # Knuckle moves with the fingertip -> palm-relative drop stays constant
        hand = _make_hand((x, y), wrist_xy=(x, y + 120.0), mcp_xy=(x, y - 40.0), index_mcp_xy=(x, y - 40.0))
        all_events.extend(detector.update([hand], t))

    assert not any(e.event_type == "note_on" for e in all_events)


def test_tap_detector_hover_with_z_jitter_does_not_false_trigger() -> None:
    layout = PianoLayout(start_midi=60, num_octaves=1)
    calib = DeskCalibration([(20.0, 480.0), (700.0, 480.0), (700.0, 865.0), (20.0, 865.0)])
    detector = BareHandTapDetector(layout, calib, TapDetectorConfig())

    rng = np.random.default_rng(42)
    tx, ty = calib.kb_to_img(0.25, 0.70)
    all_events = []
    for i in range(90):
        t = i / 60.0
        jx = float(rng.normal(0.0, 2.2))
        jy = float(rng.normal(0.0, 2.2))
        jz = float(rng.normal(0.0, 0.012))  # typical monocular MediaPipe world-Z noise
        hand = _make_hand((tx + jx, ty + jy), wrist_xy=(tx, ty + 140.0), mcp_xy=(tx, ty + 55.0), index_mcp_xy=(tx, ty + 55.0))
        wpts = [(0.0, 0.0, 0.0) for _ in range(21)]
        wpts[8] = (0.0, 0.0, jz)
        hand.world_landmarks = wpts
        all_events.extend(detector.update([hand], t))

    assert not any(e.event_type == "note_on" for e in all_events)


def test_acoustic_gate_detects_wood_tap_and_ignores_ambient() -> None:
    gate = AcousticTapGate(AcousticGateConfig(abs_energy_threshold=0.003))
    rng = np.random.default_rng(7)

    # 20 frames of quiet ambient noise -> zero triggers
    for i in range(20):
        ambient = rng.normal(0.0, 0.0004, size=256).astype(np.float32)
        ev = gate.process_samples(ambient, i * 0.006)
        assert ev is None

    # Crisp wooden-desk transient click -> triggers immediately
    click = rng.normal(0.0, 0.0004, size=256).astype(np.float32)
    click[40:56] += np.array([0.04, -0.05, 0.06, -0.045, 0.035, -0.03, 0.02, -0.015] * 2, dtype=np.float32)
    ev = gate.process_samples(click, 0.20)
    assert ev is not None
    assert 60 <= ev.midi_velocity <= 127


def test_acoustic_gated_fusion_zero_hover_and_exact_finger_pick() -> None:
    layout = PianoLayout(start_midi=60, num_octaves=1)
    calib = DeskCalibration([(20.0, 480.0), (700.0, 480.0), (700.0, 865.0), (20.0, 865.0)])
    detector = BareHandTapDetector(layout, calib, TapDetectorConfig())

    c4_x, c4_y = calib.kb_to_img(0.5 / 8.0, 0.75)
    e4_x, e4_y = calib.kb_to_img(2.5 / 8.0, 0.75)

    # Even with huge visual dip, ZERO notes fire when no acoustic tap occurs
    for i in range(10):
        hand = _make_hand((c4_x, c4_y - 30 + i * 5), wrist_xy=(c4_x, c4_y + 130), mcp_xy=(c4_x, c4_y + 40), index_mcp_xy=(c4_x, c4_y + 40))
        hand.landmarks_px[12] = (e4_x, e4_y, 0.0)  # Middle finger resting still over E4
        hand.landmarks_px[9] = (e4_x, e4_y + 40, 0.0)
        evs = detector.update([hand], i / 60.0, acoustic_taps=[], acoustic_gate_enabled=True)
        assert not any(e.event_type == "note_on" for e in evs)

    # Now acoustic tap arrives while index finger dipped on C4 -> fires ONLY C4 with tap loudness
    tap = AcousticTapEvent(timestamp=10 / 60.0, strength=2.0, energy=0.012, midi_velocity=104)
    hand = _make_hand((c4_x, c4_y + 20), wrist_xy=(c4_x, c4_y + 130), mcp_xy=(c4_x, c4_y + 40), index_mcp_xy=(c4_x, c4_y + 40))
    hand.landmarks_px[12] = (e4_x, e4_y, 0.0)
    hand.landmarks_px[9] = (e4_x, e4_y + 40, 0.0)
    evs = detector.update([hand], 10 / 60.0, acoustic_taps=[tap], acoustic_gate_enabled=True)
    on_evs = [e for e in evs if e.event_type == "note_on"]
    assert len(on_evs) == 1
    assert on_evs[0].midi_note == 60
    assert on_evs[0].velocity == 104


def test_piano_synth_offline_polyphony_and_release() -> None:
    synth = PianoSynth(sample_rate=44100, block_size=256)
    synth.note_on(60, 110)
    synth.note_on(64, 100)
    synth.note_on(67, 105)

    block = synth.render_block(512)
    assert block.shape == (512, 2)
    assert block.dtype == np.float32
    assert np.max(np.abs(block)) > 0.05
    assert np.max(np.abs(block)) <= 1.0  # soft-limited, never clips

    synth.all_notes_off()
    # Advance ~0.6s so damper release fades voices cleanly to silence
    for _ in range(55):
        block = synth.render_block(512)
    assert np.max(np.abs(block)) < 0.01


def test_mediapipe_hand_landmarker_loads_and_runs() -> None:
    tracker = MediaPipeHandTracker(num_hands=2)
    try:
        blank = np.zeros((360, 640, 3), dtype=np.uint8)
        obs = tracker.process_bgr(blank, 0.016)
        assert isinstance(obs, list)
        assert len(obs) == 0
    finally:
        tracker.close()
