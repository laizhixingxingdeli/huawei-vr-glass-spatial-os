"""Stage 1 Bare-Hand Piano Prototype using Android Phone Camera + Low-Latency Synth + UDP Bridge.

Supports:
  - Android 14+ native USB Webcam (UVC) via --source auto / 0 / 1 / 2
  - Android DroidCam over USB (adb forward tcp:4747) via --source droidcam-usb
  - Android IP Webcam over USB (adb forward tcp:8080) via --source ipwebcam-usb
  - Any HTTP MJPEG / RTSP / Wi-Fi stream via --source http://<ip>:<port>/video
"""

from __future__ import annotations

import argparse
import shutil
import subprocess
import sys
import time
from pathlib import Path
from typing import List, Optional, Tuple
from urllib.request import urlopen

import cv2
import numpy as np

from acoustic_gate import AcousticGateConfig, AcousticTapGate
from adb_camera import AdbScrcpyCamera, list_adb_devices
from hand_tracker import HAND_CONNECTIONS, MediaPipeHandTracker
from piano_layout import DeskCalibration, PianoLayout, midi_to_name
from piano_synth import PianoSynth
from tap_detector import BareHandTapDetector, FINGERTIP_INDICES, TapDetectorConfig
from udp_bridge import PianoUdpBridge

REPO_ROOT = Path(__file__).resolve().parents[2]
CALIB_PATH = REPO_ROOT / "config" / "piano_desk_calibration.json"


def _adb_forward(port: int) -> bool:
    adb = shutil.which("adb")
    if not adb:
        print("[ADB] adb.exe not found in PATH.")
        return False
    res = subprocess.run([adb, "forward", f"tcp:{port}", f"tcp:{port}"], capture_output=True, text=True)
    if res.returncode != 0:
        print(f"[ADB] forward tcp:{port} failed: {res.stderr.strip() or res.stdout.strip()}")
        return False
    print(f"[ADB] Forwarded USB tcp:{port} -> phone tcp:{port}")
    return True


def _probe_http_stream(url: str, timeout: float = 0.8) -> bool:
    try:
        with urlopen(url, timeout=timeout) as resp:
            return resp.status == 200
    except Exception:
        return False


def _open_uvc_camera(index: int, width: int, height: int, fps: int) -> Optional[cv2.VideoCapture]:
    cap = cv2.VideoCapture(index, cv2.CAP_DSHOW)
    if not cap.isOpened():
        cap.release()
        return None
    cap.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*"MJPG"))
    cap.set(cv2.CAP_PROP_FRAME_WIDTH, width)
    cap.set(cv2.CAP_PROP_FRAME_HEIGHT, height)
    cap.set(cv2.CAP_PROP_FPS, fps)
    cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)

    ok, frame = cap.read()
    if not ok or frame is None:
        cap.release()
        return None
    h, w = frame.shape[:2]
    # Skip HUAWEI Par-CG012 6DoF grayscale stereo fisheye (640x481) automatically
    if w == 640 and h == 481:
        print(f"[Camera] Skipping Par-CG012 VR tracking camera at index {index} (640x481).")
        cap.release()
        return None
    print(f"[Camera] Opened UVC index {index}: {w}x{h} @ {cap.get(cv2.CAP_PROP_FPS):.1f}fps")
    return cap


def open_video_source(
    source: str,
    width: int,
    height: int,
    fps: int,
    high_speed: bool = True,
) -> Tuple[Optional[object], str]:
    src = source.strip()

    if src.lower().startswith("adb"):
        cam_id = "0"
        if ":" in src:
            cam_id = src.split(":", 1)[1].strip() or "0"
        cam = AdbScrcpyCamera(width=width, height=height, fps=fps, camera_id=cam_id, high_speed=high_speed)
        if cam.open():
            return cam, cam.mode_desc
        return None, "adb-failed"

    if src.lower() == "droidcam-usb":
        _adb_forward(4747)
        url = "http://127.0.0.1:4747/video"
        cap = cv2.VideoCapture(url)
        cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
        return (cap if cap.isOpened() else None), url

    if src.lower() == "ipwebcam-usb":
        _adb_forward(8080)
        url = "http://127.0.0.1:8080/video"
        cap = cv2.VideoCapture(url)
        cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
        return (cap if cap.isOpened() else None), url

    if src.startswith(("http://", "https://", "rtsp://")):
        cap = cv2.VideoCapture(src)
        cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
        return (cap if cap.isOpened() else None), src

    if src.isdigit():
        idx = int(src)
        cap = _open_uvc_camera(idx, width, height, fps)
        return cap, f"uvc:{idx}"

    # Auto mode:
    # 1) Zero-app Android USB camera via ADB + scrcpy-server (60fps RGB!)
    if list_adb_devices():
        cam = AdbScrcpyCamera(width=width, height=height, fps=fps, camera_id="0", high_speed=high_speed)
        if cam.open():
            print(f"[Camera] Auto-connected to Android USB camera: {cam.mode_desc}")
            return cam, cam.mode_desc

    # 2) Try local USB-forwarded DroidCam (4747) or IP Webcam (8080) if already running
    for port, label in ((4747, "DroidCam"), (8080, "IP Webcam")):
        url = f"http://127.0.0.1:{port}/video"
        if _probe_http_stream(url):
            cap = cv2.VideoCapture(url)
            cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
            if cap.isOpened():
                print(f"[Camera] Auto-connected to {label} at {url}")
                return cap, url

    # 3) Scan UVC cameras (prefer highest non-Par-CG012 index so external Android USB webcam beats built-in cam)
    candidates: List[int] = []
    for idx in range(5):
        cap = _open_uvc_camera(idx, width, height, fps)
        if cap is not None:
            cap.release()
            candidates.append(idx)

    if candidates:
        chosen = candidates[-1]
        cap = _open_uvc_camera(chosen, width, height, fps)
        return cap, f"uvc:{chosen}"

    return None, "none"


def draw_piano_overlay(
    frame: np.ndarray,
    layout: PianoLayout,
    calibration: DeskCalibration,
    active_notes: set[int],
    hovered_notes: set[int],
    calib_clicks: List[Tuple[int, int]],
) -> np.ndarray:
    overlay = frame.copy()

    # Draw white keys first
    for key in layout.white_keys:
        poly = np.array(calibration.key_polygon_px(key), dtype=np.int32)
        if key.midi_note in active_notes:
            color = (255, 220, 60)  # bright cyan-gold press
        elif key.midi_note in hovered_notes:
            color = (240, 210, 150)  # soft sky-blue hover
        else:
            color = (245, 245, 245)
        cv2.fillPoly(overlay, [poly], color)
        cv2.polylines(overlay, [poly], isClosed=True, color=(70, 70, 70), thickness=1, lineType=cv2.LINE_AA)

        # Label C notes so player immediately sees octaves
        if key.midi_note % 12 == 0:
            lx, ly = calibration.kb_to_img(key.u_center, 0.88)
            cv2.putText(
                overlay,
                key.name,
                (int(lx) - 10, int(ly) + 4),
                cv2.FONT_HERSHEY_SIMPLEX,
                0.45,
                (30, 30, 30),
                1,
                cv2.LINE_AA,
            )

    # Draw black keys on top
    for key in layout.black_keys:
        poly = np.array(calibration.key_polygon_px(key), dtype=np.int32)
        if key.midi_note in active_notes:
            color = (60, 200, 255)  # vivid amber-gold press
        elif key.midi_note in hovered_notes:
            color = (160, 120, 60)  # muted hover
        else:
            color = (30, 32, 38)
        cv2.fillPoly(overlay, [poly], color)
        cv2.polylines(overlay, [poly], isClosed=True, color=(120, 120, 130), thickness=1, lineType=cv2.LINE_AA)

    blended = cv2.addWeighted(overlay, 0.52, frame, 0.48, 0.0)

    # Crisp outer keyboard border
    outer = np.array(
        [
            calibration.kb_to_img(0.0, 0.0),
            calibration.kb_to_img(1.0, 0.0),
            calibration.kb_to_img(1.0, 1.0),
            calibration.kb_to_img(0.0, 1.0),
        ],
        dtype=np.int32,
    )
    cv2.polylines(blended, [outer], isClosed=True, color=(0, 220, 255), thickness=2, lineType=cv2.LINE_AA)

    # Draw in-progress 4-corner calibration clicks
    corner_labels = ("1:TL", "2:TR", "3:BR", "4:BL")
    for idx, (cx, cy) in enumerate(calib_clicks):
        cv2.circle(blended, (cx, cy), 8, (0, 80, 255), -1, cv2.LINE_AA)
        cv2.putText(
            blended,
            corner_labels[idx],
            (cx + 10, cy - 6),
            cv2.FONT_HERSHEY_SIMPLEX,
            0.55,
            (0, 255, 255),
            2,
            cv2.LINE_AA,
        )

    return blended


def draw_hands(frame: np.ndarray, hands, detector: BareHandTapDetector) -> None:  # noqa: ANN001
    for h in hands:
        pts = [(int(round(x)), int(round(y))) for x, y, _ in h.landmarks_px]
        for a, b in HAND_CONNECTIONS:
            cv2.line(frame, pts[a], pts[b], (140, 220, 140), 1, cv2.LINE_AA)
        for idx, (x, y) in enumerate(pts):
            if idx not in FINGERTIP_INDICES:
                cv2.circle(frame, (x, y), 2, (200, 255, 200), -1, cv2.LINE_AA)

    for st in detector.debug_states:
        p = (int(round(st.px)), int(round(st.py)))
        if st.pressed_midi is not None:
            cv2.circle(frame, p, 11, (0, 255, 255), -1, cv2.LINE_AA)
            cv2.circle(frame, p, 16, (0, 180, 255), 2, cv2.LINE_AA)
        elif st.in_keyboard:
            cv2.circle(frame, p, 7, (255, 200, 80), -1, cv2.LINE_AA)
            # Live strike-energy ring so user sees how close each tap is to triggering
            bar_h = int(min(1.2, st.strike_score) * 26)
            if bar_h > 3:
                bar_col = (0, 255, 160) if st.strike_score >= 1.0 else (80, 220, 255)
                cv2.line(frame, (p[0] + 12, p[1] + 10), (p[0] + 12, p[1] + 10 - bar_h), bar_col, 3, cv2.LINE_AA)
        else:
            cv2.circle(frame, p, 5, (140, 140, 160), -1, cv2.LINE_AA)


def play_demo_arpeggio(synth: PianoSynth) -> None:
    for midi in (60, 64, 67, 72):
        synth.note_on(midi, 96)
        time.sleep(0.08)
    time.sleep(0.15)
    for midi in (60, 64, 67, 72):
        synth.note_off(midi)


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="VR Piano Stage 1: Android Camera Bare-Hand Piano Prototype")
    parser.add_argument(
        "--source",
        default="auto",
        help="Camera source: auto | adb | adb:0 | adb:1 | 0 | 1 | droidcam-usb | ipwebcam-usb | http://<ip>:<port>/video",
    )
    parser.add_argument("--no-high-speed", action="store_true", help="Use standard 30fps instead of high-speed 60fps for ADB camera")
    parser.add_argument("--width", type=int, default=1280)
    parser.add_argument("--height", type=int, default=720)
    parser.add_argument("--fps", type=int, default=60)
    parser.add_argument("--octaves", type=int, default=2, choices=(1, 2, 3))
    parser.add_argument("--start-midi", type=int, default=60, help="Lowest MIDI note (60=C4, 48=C3)")
    parser.add_argument("--mirror", action="store_true", help="Mirror image horizontally")
    parser.add_argument("--flip180", action="store_true", help="Rotate image 180 degrees")
    parser.add_argument("--rotate", type=int, default=None, choices=(0, 90, 180, 270), help="Clockwise rotation in degrees")
    parser.add_argument("--udp-port", type=int, default=28765, help="Localhost UDP broadcast port for Unity")
    parser.add_argument("--no-audio", action="store_true", help="Disable local synthesizer output")
    parser.add_argument("--no-acoustic-gate", action="store_true", help="Start in pure-vision mode without mic desk-tap gate")
    parser.add_argument("--mic-index", type=int, default=None, help="Explicit sounddevice microphone index")
    return parser.parse_args()


def _apply_orientation(frame: np.ndarray, rotate_deg: int, mirror: bool) -> np.ndarray:
    deg = rotate_deg % 360
    if deg == 90:
        frame = cv2.rotate(frame, cv2.ROTATE_90_CLOCKWISE)
    elif deg == 180:
        frame = cv2.rotate(frame, cv2.ROTATE_180)
    elif deg == 270:
        frame = cv2.rotate(frame, cv2.ROTATE_90_COUNTERCLOCKWISE)
    if mirror:
        frame = cv2.flip(frame, 1)
    return frame


def _fit_window_size(fw: int, fh: int, max_w: int = 1280, max_h: int = 860) -> Tuple[int, int]:
    scale = min(1.0, max_w / max(1, fw), max_h / max(1, fh))
    return max(320, int(round(fw * scale))), max(240, int(round(fh * scale)))


def main() -> int:
    args = parse_args()
    cap, source_desc = open_video_source(
        args.source,
        args.width,
        args.height,
        args.fps,
        high_speed=not args.no_high_speed,
    )
    if cap is None:
        print(
            "\n[ERROR] No usable camera found.\n"
            "  - Android USB (zero-app): enable USB Debugging and plug USB -> run with '--source adb'\n"
            "  - Android 14+ Webcam: plug USB -> switch USB mode to 'Webcam', then run again.\n"
            "  - DroidCam USB: open DroidCam on phone + USB Debugging -> run with '--source droidcam-usb'\n"
            "  - IP Webcam USB: open IP Webcam on phone + USB Debugging -> run with '--source ipwebcam-usb'\n"
            "  - Wi-Fi stream: run with '--source http://<phone-ip>:4747/video'\n"
        )
        return 1

    ok, first_frame = cap.read()
    if not ok or first_frame is None:
        print("[ERROR] Failed to grab initial frame from camera.")
        cap.release()
        return 1

    loaded_calib = DeskCalibration.load(CALIB_PATH)
    if args.rotate is not None:
        rotate_deg = args.rotate
    elif args.flip180:
        rotate_deg = 180
    elif loaded_calib is not None:
        rotate_deg = loaded_calib.rotate_deg
    else:
        rotate_deg = 0

    mirror = True if args.mirror else (loaded_calib.mirror if loaded_calib is not None else False)

    oriented_first = _apply_orientation(first_frame, rotate_deg, mirror)
    fh, fw = oriented_first.shape[:2]

    layout = PianoLayout(start_midi=args.start_midi, num_octaves=args.octaves)
    calibration = loaded_calib or DeskCalibration.default_for_frame(fw, fh)
    calibration.rotate_deg = rotate_deg
    calibration.mirror = mirror

    tap_cfg = TapDetectorConfig()
    detector = BareHandTapDetector(layout, calibration, tap_cfg)
    tracker = MediaPipeHandTracker(num_hands=2)
    udp = PianoUdpBridge(port=args.udp_port)
    synth = PianoSynth()
    if not args.no_audio:
        synth.start()

    acoustic_cfg = AcousticGateConfig()
    acoustic_gate = AcousticTapGate(acoustic_cfg, device_index=args.mic_index)
    acoustic_enabled = (not args.no_acoustic_gate) and acoustic_gate.start()
    last_tap_flash_t = -1.0

    calibrating = False
    calib_clicks: List[Tuple[int, int]] = []

    win_name = "VR Piano Stage 1 - Bare-Hand Desk Tracker (C:Calibrate T:Rotate90 M:Mirror Space:TestAudio Q:Quit)"
    cv2.namedWindow(win_name, cv2.WINDOW_NORMAL)
    ww, wh = _fit_window_size(fw, fh)
    cv2.resizeWindow(win_name, ww, wh)

    def on_mouse(event, x, y, flags, param) -> None:  # noqa: ANN001
        nonlocal calibrating, calibration, calib_clicks
        if event != cv2.EVENT_LBUTTONDOWN or not calibrating:
            return
        calib_clicks.append((x, y))
        print(f"[Calib] Corner {len(calib_clicks)}/4: ({x}, {y})")
        if len(calib_clicks) == 4:
            calibration = DeskCalibration(calib_clicks, rotate_deg=rotate_deg, mirror=mirror)
            calibration.save(CALIB_PATH)
            detector.calibration = calibration
            detector.reset()
            calib_clicks = []
            calibrating = False
            print(f"[Calib] Saved 4-corner desk calibration to {CALIB_PATH}")

    cv2.setMouseCallback(win_name, on_mouse)

    print(
        f"\n[VR Piano Stage 1] Running on {source_desc} ({fw}x{fh} rot={rotate_deg}) | UDP 127.0.0.1:{args.udp_port}\n"
        "  Keys: [C] 4-point Desk Calibrate | [T] Rotate 90 | [M] Mirror | [F] Flip 180 | "
        "[ / ] Sensitivity | [1/2/3] Octaves | [Space] Audio Test | [R] Reset Calib | [Q] Quit\n"
    )

    fps_ema = 0.0
    t_prev = time.perf_counter()
    consecutive_misses = 0

    try:
        while True:
            ok, frame = cap.read()
            if not ok or frame is None:
                consecutive_misses += 1
                # Keep OpenCV window responsive so pressing Q / Esc always works even if USB hiccups
                key_wait = cv2.waitKey(10) & 0xFF
                if key_wait in (ord("q"), ord("Q"), 27):
                    break
                if consecutive_misses >= 15 and hasattr(cap, "reconnect"):
                    consecutive_misses = 0
                    cap.reconnect()
                continue
            consecutive_misses = 0

            frame = _apply_orientation(frame, rotate_deg, mirror)

            now = time.perf_counter()
            dt = max(1e-4, now - t_prev)
            t_prev = now
            fps_ema = (0.9 * fps_ema + 0.1 * (1.0 / dt)) if fps_ema > 0 else (1.0 / dt)

            hands = tracker.process_bgr(frame, now)
            taps = acoustic_gate.pop_taps() if acoustic_enabled else []
            if taps:
                last_tap_flash_t = now
            events = detector.update(
                hands,
                now,
                acoustic_taps=taps,
                acoustic_gate_enabled=acoustic_enabled,
            )

            if not args.no_audio:
                for ev in events:
                    if ev.event_type == "note_on":
                        if acoustic_enabled:
                            acoustic_gate.notify_synth_note_on(now)
                        synth.note_on(ev.midi_note, ev.velocity)
                    elif ev.event_type == "note_off":
                        synth.note_off(ev.midi_note)

            udp.send_frame(now, calibration, hands, detector.active_notes.keys(), detector.hovered_notes, events)

            vis = draw_piano_overlay(
                frame,
                layout,
                calibration,
                set(detector.active_notes.keys()),
                detector.hovered_notes,
                calib_clicks,
            )
            draw_hands(vis, hands, detector)

            # Top status bar
            cv2.rectangle(vis, (0, 0), (vis.shape[1], 60), (18, 20, 26), -1)
            active_str = " ".join(midi_to_name(m) for m in sorted(detector.active_notes.keys())) or "-"
            mode_tag = f"MIC:{acoustic_cfg.abs_energy_threshold*1000:.1f}" if acoustic_enabled else f"VIS:{tap_cfg.strike_vel_threshold:.2f}"
            status_line1 = (
                f"FPS:{fps_ema:4.1f} | Hands:{len(hands)} | Oct:{layout.num_octaves} | {mode_tag} | Notes:{active_str}"
            )
            if calibrating:
                prompts = ("1/4 Top-Left", "2/4 Top-Right", "3/4 Bottom-Right", "4/4 Bottom-Left")
                status_line2 = f"CALIBRATING -> Click desk corner {prompts[len(calib_clicks)]} (Esc to cancel)"
                line2_color = (0, 230, 255)
            else:
                status_line2 = "A:MicGate  [/]:Sens  1/2/3:Oct  C:Calib  T:Rot90  M:Mirror  Space:Sound  Q:Quit"
                line2_color = (185, 195, 210)

            cv2.putText(vis, status_line1, (10, 22), cv2.FONT_HERSHEY_SIMPLEX, 0.52, (240, 245, 255), 1, cv2.LINE_AA)
            cv2.putText(vis, status_line2, (10, 48), cv2.FONT_HERSHEY_SIMPLEX, 0.44, line2_color, 1, cv2.LINE_AA)

            # Live acoustic tap transient meter at top-right
            if acoustic_enabled:
                bar_w = 130
                bar_x0 = vis.shape[1] - bar_w - 14
                bar_y0, bar_y1 = 8, 24
                cv2.rectangle(vis, (bar_x0, bar_y0), (bar_x0 + bar_w, bar_y1), (45, 50, 62), -1)
                fill_frac = min(1.0, acoustic_gate.live_meter / 1.5)
                fill_w = int(round(fill_frac * bar_w))
                tap_flash = (now - last_tap_flash_t) < 0.12
                bar_col = (0, 255, 255) if tap_flash else ((0, 230, 120) if acoustic_gate.live_meter >= 1.0 else (90, 180, 240))
                if fill_w > 0:
                    cv2.rectangle(vis, (bar_x0, bar_y0), (bar_x0 + fill_w, bar_y1), bar_col, -1)
                # Threshold marker at meter == 1.0 (2/3 of bar width)
                thresh_x = bar_x0 + int(round((1.0 / 1.5) * bar_w))
                cv2.line(vis, (thresh_x, bar_y0 - 2), (thresh_x, bar_y1 + 2), (255, 255, 255), 2)
                if tap_flash:
                    cv2.putText(vis, "TAP!", (bar_x0 - 46, 22), cv2.FONT_HERSHEY_SIMPLEX, 0.52, (0, 255, 255), 2, cv2.LINE_AA)

            cv2.imshow(win_name, vis)
            key = cv2.waitKey(1) & 0xFF
            if key in (ord("q"), ord("Q")):
                break
            elif key == 27:  # Esc
                if calibrating:
                    calibrating = False
                    calib_clicks = []
                else:
                    break
            elif key in (ord("c"), ord("C")):
                calibrating = True
                calib_clicks = []
                print("[Calib] Click 4 corners on desk: Top-Left -> Top-Right -> Bottom-Right -> Bottom-Left")
            elif key in (ord("r"), ord("R")):
                calibration = DeskCalibration.default_for_frame(vis.shape[1], vis.shape[0])
                calibration.rotate_deg = rotate_deg
                calibration.mirror = mirror
                detector.calibration = calibration
                detector.reset()
                print("[Calib] Reset to default trapezoid.")
            elif key in (ord("m"), ord("M")):
                mirror = not mirror
                calibration.mirror = mirror
            elif key in (ord("t"), ord("T")):
                rotate_deg = (rotate_deg + 90) % 360
                next_frame = _apply_orientation(first_frame, rotate_deg, mirror)
                nh, nw = next_frame.shape[:2]
                calibration = DeskCalibration.default_for_frame(nw, nh)
                calibration.rotate_deg = rotate_deg
                calibration.mirror = mirror
                detector.calibration = calibration
                detector.reset()
                ww, wh = _fit_window_size(nw, nh)
                cv2.resizeWindow(win_name, ww, wh)
            elif key in (ord("f"), ord("F")):
                rotate_deg = (rotate_deg + 180) % 360
                calibration.rotate_deg = rotate_deg
            elif key in (ord("a"), ord("A")):
                if acoustic_enabled:
                    acoustic_enabled = False
                    acoustic_gate.stop()
                    print("[Mode] Switched to Pure-Vision Tap Mode.")
                else:
                    acoustic_enabled = acoustic_gate.start()
                    print(f"[Mode] Acoustic Desk-Tap Gate: {'ON' if acoustic_enabled else 'UNAVAILABLE'}")
            elif key == ord("["):
                if acoustic_enabled:
                    acoustic_cfg.abs_energy_threshold = max(0.0008, round(acoustic_cfg.abs_energy_threshold * 0.80, 5))
                else:
                    tap_cfg.strike_vel_threshold = max(0.45, round(tap_cfg.strike_vel_threshold - 0.12, 2))
                    tap_cfg.min_drop_delta = max(0.035, round(tap_cfg.min_drop_delta - 0.008, 3))
            elif key == ord("]"):
                if acoustic_enabled:
                    acoustic_cfg.abs_energy_threshold = min(0.0500, round(acoustic_cfg.abs_energy_threshold * 1.25, 5))
                else:
                    tap_cfg.strike_vel_threshold = min(3.50, round(tap_cfg.strike_vel_threshold + 0.12, 2))
                    tap_cfg.min_drop_delta = min(0.220, round(tap_cfg.min_drop_delta + 0.008, 3))
            elif key in (ord("1"), ord("2"), ord("3")):
                octaves = int(chr(key))
                start_midi = 48 if octaves == 3 else 60
                layout = PianoLayout(start_midi=start_midi, num_octaves=octaves)
                detector.layout = layout
                detector.reset()
            elif key == ord(" "):
                if not args.no_audio:
                    play_demo_arpeggio(synth)
    finally:
        acoustic_gate.stop()
        synth.stop()
        tracker.close()
        udp.close()
        cap.release()
        cv2.destroyAllWindows()

    return 0


if __name__ == "__main__":
    sys.exit(main())
