"""MediaPipe 1.5+ Tasks API HandLandmarker wrapper for 60fps dual-hand tracking."""

from __future__ import annotations

import urllib.request
from pathlib import Path
from typing import List, Optional

import cv2
import mediapipe as mp
from mediapipe.tasks import python as mp_python
from mediapipe.tasks.python import vision as mp_vision

from tap_detector import HandObservation

DEFAULT_MODEL_URL = (
    "https://storage.googleapis.com/mediapipe-models/"
    "hand_landmarker/hand_landmarker/float16/latest/hand_landmarker.task"
)
DEFAULT_MODEL_PATH = Path(__file__).resolve().parent / "models" / "hand_landmarker.task"

# Hand skeleton edges for clean visualization
HAND_CONNECTIONS = (
    (0, 1), (1, 2), (2, 3), (3, 4),
    (0, 5), (5, 6), (6, 7), (7, 8),
    (5, 9), (9, 10), (10, 11), (11, 12),
    (9, 13), (13, 14), (14, 15), (15, 16),
    (13, 17), (0, 17), (17, 18), (18, 19), (19, 20),
)


def ensure_model_file(model_path: Path = DEFAULT_MODEL_PATH) -> Path:
    if model_path.exists() and model_path.stat().st_size > 1_000_000:
        return model_path
    model_path.parent.mkdir(parents=True, exist_ok=True)
    print(f"[HandTracker] Downloading hand_landmarker.task to {model_path} ...")
    urllib.request.urlretrieve(DEFAULT_MODEL_URL, str(model_path))
    return model_path


class MediaPipeHandTracker:
    """Runs MediaPipe HandLandmarker in VIDEO mode for low-latency tracking."""

    def __init__(
        self,
        model_path: Optional[Path] = None,
        num_hands: int = 2,
        min_detection_confidence: float = 0.45,
        min_presence_confidence: float = 0.45,
        min_tracking_confidence: float = 0.45,
    ) -> None:
        resolved_model = ensure_model_file(model_path or DEFAULT_MODEL_PATH)
        base_options = mp_python.BaseOptions(model_asset_path=str(resolved_model))
        options = mp_vision.HandLandmarkerOptions(
            base_options=base_options,
            running_mode=mp_vision.RunningMode.VIDEO,
            num_hands=num_hands,
            min_hand_detection_confidence=min_detection_confidence,
            min_hand_presence_confidence=min_presence_confidence,
            min_tracking_confidence=min_tracking_confidence,
        )
        self._landmarker = mp_vision.HandLandmarker.create_from_options(options)
        self._last_ts_ms = -1

    def close(self) -> None:
        try:
            self._landmarker.close()
        except Exception:
            pass

    def process_bgr(self, frame_bgr, timestamp_sec: float, max_infer_dim: int = 640) -> List[HandObservation]:  # noqa: ANN001
        h, w = frame_bgr.shape[:2]
        long_side = max(w, h)
        if long_side > max_infer_dim:
            scale = max_infer_dim / float(long_side)
            small = cv2.resize(
                frame_bgr,
                (max(64, int(round(w * scale))), max(64, int(round(h * scale)))),
                interpolation=cv2.INTER_LINEAR,
            )
            rgb = cv2.cvtColor(small, cv2.COLOR_BGR2RGB)
        else:
            rgb = cv2.cvtColor(frame_bgr, cv2.COLOR_BGR2RGB)
        mp_image = mp.Image(image_format=mp.ImageFormat.SRGB, data=rgb)

        ts_ms = int(round(timestamp_sec * 1000.0))
        if ts_ms <= self._last_ts_ms:
            ts_ms = self._last_ts_ms + 1
        self._last_ts_ms = ts_ms

        result = self._landmarker.detect_for_video(mp_image, ts_ms)
        observations: List[HandObservation] = []
        if not result.hand_landmarks:
            return observations

        for idx, hand_lms in enumerate(result.hand_landmarks):
            handedness = "Right"
            if result.handedness and idx < len(result.handedness) and result.handedness[idx]:
                handedness = result.handedness[idx][0].category_name

            pts_px = [(lm.x * w, lm.y * h, lm.z) for lm in hand_lms]
            world_pts = None
            if result.hand_world_landmarks and idx < len(result.hand_world_landmarks):
                world_pts = [(lm.x, lm.y, lm.z) for lm in result.hand_world_landmarks[idx]]

            observations.append(
                HandObservation(
                    handedness=handedness,
                    landmarks_px=pts_px,
                    world_landmarks=world_pts,
                )
            )
        return observations
