"""60Hz localhost UDP broadcaster for Stage 2 Unity VR Piano integration."""

from __future__ import annotations

import json
import socket
from typing import Iterable, List, Sequence

from piano_layout import DeskCalibration
from tap_detector import HandObservation, NoteEvent


class PianoUdpBridge:
    """Streams hand landmarks (normalized to keyboard plane) and note events over UDP."""

    def __init__(self, host: str = "127.0.0.1", port: int = 28765) -> None:
        self.host = host
        self.port = port
        self._sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self._seq = 0

    def close(self) -> None:
        try:
            self._sock.close()
        except Exception:
            pass

    def send_frame(
        self,
        timestamp: float,
        calibration: DeskCalibration,
        hands: Sequence[HandObservation],
        active_notes: Iterable[int],
        hovered_notes: Iterable[int],
        events: Sequence[NoteEvent],
    ) -> None:
        self._seq += 1
        hands_payload: List[dict] = []
        for h in hands:
            pts_uvz = []
            for x_px, y_px, rel_z in h.landmarks_px:
                u, v = calibration.img_to_kb(x_px, y_px)
                pts_uvz.append([round(u, 4), round(v, 4), round(rel_z, 4)])
            hands_payload.append({"handedness": h.handedness, "landmarks_uvz": pts_uvz})

        payload = {
            "v": 1,
            "seq": self._seq,
            "t": round(timestamp, 4),
            "active_notes": sorted(int(n) for n in active_notes),
            "hovered_notes": sorted(int(n) for n in hovered_notes),
            "events": [
                {
                    "type": e.event_type,
                    "midi": e.midi_note,
                    "vel": e.velocity,
                    "finger": e.finger_id,
                    "u": round(e.u, 4),
                    "v": round(e.v, 4),
                }
                for e in events
            ],
            "hands": hands_payload,
        }
        data = json.dumps(payload, separators=(",", ":")).encode("utf-8")
        try:
            self._sock.sendto(data, (self.host, self.port))
        except OSError:
            pass
