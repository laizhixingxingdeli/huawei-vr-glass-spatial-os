"""Piano keyboard geometry and 4-corner desk homography mapping."""

from __future__ import annotations

import json
from dataclasses import dataclass
from pathlib import Path
from typing import Dict, List, Optional, Sequence, Tuple

import numpy as np

NOTE_NAMES = ("C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B")
BLACK_SEMITONES = {1, 3, 6, 8, 10}


def midi_to_name(midi_note: int) -> str:
    octave = (midi_note // 12) - 1
    return f"{NOTE_NAMES[midi_note % 12]}{octave}"


@dataclass(frozen=True)
class PianoKey:
    midi_note: int
    name: str
    is_black: bool
    u0: float
    u1: float
    v0: float
    v1: float

    @property
    def u_center(self) -> float:
        return 0.5 * (self.u0 + self.u1)

    @property
    def v_center(self) -> float:
        return 0.5 * (self.v0 + self.v1)

    def contains(self, u: float, v: float) -> bool:
        return self.u0 <= u <= self.u1 and self.v0 <= v <= self.v1


class PianoLayout:
    """Normalized [0,1]x[0,1] piano keyboard layout (u=left->right, v=far->near)."""

    def __init__(
        self,
        start_midi: int = 60,  # C4
        num_octaves: int = 2,
        black_key_length: float = 0.60,
        black_key_width_ratio: float = 0.62,
    ) -> None:
        if num_octaves < 1 or num_octaves > 5:
            raise ValueError("num_octaves must be between 1 and 5")
        self.start_midi = start_midi
        self.num_octaves = num_octaves
        self.end_midi = start_midi + num_octaves * 12  # inclusive top C? No, exclusive by default +1 white C
        self.black_key_length = black_key_length
        self.black_key_width_ratio = black_key_width_ratio

        self.white_keys: List[PianoKey] = []
        self.black_keys: List[PianoKey] = []
        self.keys_by_midi: Dict[int, PianoKey] = {}
        self._build_keys()

    def _build_keys(self) -> None:
        # Include the top C (e.g. C4..C6 = 25 notes, 15 white keys) so 2-octave scales feel complete.
        midi_notes = list(range(self.start_midi, self.start_midi + self.num_octaves * 12 + 1))
        white_notes = [m for m in midi_notes if (m % 12) not in BLACK_SEMITONES]
        num_white = len(white_notes)
        white_w = 1.0 / num_white
        black_w = white_w * self.black_key_width_ratio

        white_index_by_midi: Dict[int, int] = {}
        for idx, m in enumerate(white_notes):
            u0 = idx * white_w
            u1 = (idx + 1) * white_w
            key = PianoKey(
                midi_note=m,
                name=midi_to_name(m),
                is_black=False,
                u0=u0,
                u1=u1,
                v0=0.0,
                v1=1.0,
            )
            self.white_keys.append(key)
            self.keys_by_midi[m] = key
            white_index_by_midi[m] = idx

        # Slight realistic offsets for black keys inside each octave group
        sharp_shift = {1: -0.05, 3: 0.05, 6: -0.06, 8: 0.0, 10: 0.06}
        for m in midi_notes:
            semi = m % 12
            if semi not in BLACK_SEMITONES:
                continue
            prev_white = m - 1
            if prev_white not in white_index_by_midi:
                continue
            boundary_u = (white_index_by_midi[prev_white] + 1) * white_w
            center_u = boundary_u + sharp_shift.get(semi, 0.0) * white_w
            key = PianoKey(
                midi_note=m,
                name=midi_to_name(m),
                is_black=True,
                u0=max(0.0, center_u - 0.5 * black_w),
                u1=min(1.0, center_u + 0.5 * black_w),
                v0=0.0,
                v1=self.black_key_length,
            )
            self.black_keys.append(key)
            self.keys_by_midi[m] = key

    @property
    def all_keys(self) -> List[PianoKey]:
        return self.white_keys + self.black_keys

    def hit_test(self, u: float, v: float) -> Optional[PianoKey]:
        """Map normalized desk coordinate (u, v) to the piano key (black keys have priority)."""
        if u < 0.0 or u > 1.0 or v < 0.0 or v > 1.0:
            return None
        for key in self.black_keys:
            if key.contains(u, v):
                return key
        for key in self.white_keys:
            if key.contains(u, v):
                return key
        return None


def compute_homography(
    src_pts: Sequence[Tuple[float, float]],
    dst_pts: Sequence[Tuple[float, float]],
) -> np.ndarray:
    """Compute 3x3 projective homography H such that dst ~ H @ src (DLT, no cv2 required)."""
    if len(src_pts) != 4 or len(dst_pts) != 4:
        raise ValueError("Exactly 4 point correspondences are required")

    rows = []
    for (x, y), (u, v) in zip(src_pts, dst_pts):
        rows.append([-x, -y, -1.0, 0.0, 0.0, 0.0, x * u, y * u, u])
        rows.append([0.0, 0.0, 0.0, -x, -y, -1.0, x * v, y * v, v])

    a = np.asarray(rows, dtype=np.float64)
    _, _, vt = np.linalg.svd(a)
    h = vt[-1].reshape(3, 3)
    if abs(h[2, 2]) > 1e-12:
        h = h / h[2, 2]
    return h


class DeskCalibration:
    """4-corner desk play-area calibration: image pixels <-> normalized keyboard (u, v)."""

    # Canonical unit rectangle: Top-Left, Top-Right, Bottom-Right, Bottom-Left
    UNIT_QUAD = ((0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0))

    def __init__(
        self,
        corners_px: Sequence[Tuple[float, float]],
        rotate_deg: int = 0,
        mirror: bool = False,
    ) -> None:
        if len(corners_px) != 4:
            raise ValueError("DeskCalibration requires 4 corners: TL, TR, BR, BL")
        self.corners_px: List[Tuple[float, float]] = [(float(x), float(y)) for x, y in corners_px]
        self.rotate_deg: int = int(rotate_deg) % 360
        self.mirror: bool = bool(mirror)
        self.h_img_to_kb = compute_homography(self.corners_px, self.UNIT_QUAD)
        self.h_kb_to_img = np.linalg.inv(self.h_img_to_kb)
        if abs(self.h_kb_to_img[2, 2]) > 1e-12:
            self.h_kb_to_img /= self.h_kb_to_img[2, 2]

    @classmethod
    def default_for_frame(cls, width: int, height: int) -> "DeskCalibration":
        """Sensible angled-camera trapezoid centered in the lower half of the frame."""
        return cls(
            [
                (width * 0.14, height * 0.42),  # TL (far-left)
                (width * 0.86, height * 0.42),  # TR (far-right)
                (width * 0.94, height * 0.86),  # BR (near-right)
                (width * 0.06, height * 0.86),  # BL (near-left)
            ]
        )

    def img_to_kb(self, x: float, y: float) -> Tuple[float, float]:
        vec = self.h_img_to_kb @ np.array([x, y, 1.0], dtype=np.float64)
        w = vec[2] if abs(vec[2]) > 1e-9 else 1e-9
        return float(vec[0] / w), float(vec[1] / w)

    def kb_to_img(self, u: float, v: float) -> Tuple[float, float]:
        vec = self.h_kb_to_img @ np.array([u, v, 1.0], dtype=np.float64)
        w = vec[2] if abs(vec[2]) > 1e-9 else 1e-9
        return float(vec[0] / w), float(vec[1] / w)

    def key_polygon_px(self, key: PianoKey) -> List[Tuple[int, int]]:
        pts = [
            self.kb_to_img(key.u0, key.v0),
            self.kb_to_img(key.u1, key.v0),
            self.kb_to_img(key.u1, key.v1),
            self.kb_to_img(key.u0, key.v1),
        ]
        return [(int(round(x)), int(round(y))) for x, y in pts]

    def save(self, path: Path) -> None:
        path.parent.mkdir(parents=True, exist_ok=True)
        payload = {
            "corners_px": self.corners_px,
            "rotate_deg": self.rotate_deg,
            "mirror": self.mirror,
        }
        path.write_text(json.dumps(payload, indent=2), encoding="utf-8")

    @classmethod
    def load(cls, path: Path) -> Optional["DeskCalibration"]:
        if not path.exists():
            return None
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
            corners = data.get("corners_px")
            if isinstance(corners, list) and len(corners) == 4:
                return cls(
                    [(float(p[0]), float(p[1])) for p in corners],
                    rotate_deg=int(data.get("rotate_deg", 0)),
                    mirror=bool(data.get("mirror", False)),
                )
        except Exception:
            return None
        return None
