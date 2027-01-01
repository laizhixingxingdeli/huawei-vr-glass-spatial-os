"""Zero-app Android USB Camera capture via scrcpy-server raw H.264 stream + PyAV."""

from __future__ import annotations

import os
import random
import shutil
import socket
import subprocess
import threading
import time
import urllib.request
from pathlib import Path
from typing import Optional, Tuple

import numpy as np

SCRCPY_VERSION = "5.2"
SCRCPY_SERVER_URL = (
    f"https://github.com/Genymobile/scrcpy/releases/download/v{SCRCPY_VERSION}/scrcpy-server-v{SCRCPY_VERSION}"
)
DEFAULT_SERVER_PATH = Path(__file__).resolve().parent / "models" / f"scrcpy-server-v{SCRCPY_VERSION}"
REMOTE_JAR_PATH = "/data/local/tmp/scrcpy-server.jar"


def ensure_scrcpy_server(server_path: Path = DEFAULT_SERVER_PATH) -> Path:
    if server_path.exists() and server_path.stat().st_size > 100_000:
        return server_path
    server_path.parent.mkdir(parents=True, exist_ok=True)
    print(f"[AdbCamera] Downloading scrcpy-server v{SCRCPY_VERSION} to {server_path} ...")
    urllib.request.urlretrieve(SCRCPY_SERVER_URL, str(server_path))
    return server_path


def find_adb() -> Optional[str]:
    return shutil.which("adb")


def list_adb_devices() -> list[str]:
    adb = find_adb()
    if not adb:
        return []
    try:
        subprocess.run([adb, "start-server"], capture_output=True, text=True, timeout=15)
        for attempt in range(3):
            res = subprocess.run([adb, "devices"], capture_output=True, text=True, timeout=15)
            if res.returncode != 0:
                return []
            serials = []
            for line in res.stdout.splitlines():
                line = line.strip()
                if not line or line.startswith("List of devices") or line.startswith("*"):
                    continue
                parts = line.split()
                if len(parts) >= 2 and parts[1] == "device":
                    serials.append(parts[0])
            if serials:
                return serials
            if attempt < 2:
                time.sleep(0.4)
        return []
    except Exception as exc:
        print(f"[AdbCamera] adb devices error: {exc}")
        return []


class AdbScrcpyCamera:
    """Drop-in VideoCapture-like reader for Android rear/front camera over USB via scrcpy-server."""

    def __init__(
        self,
        width: int = 1280,
        height: int = 720,
        fps: int = 60,
        camera_id: str = "0",
        high_speed: bool = True,
        bit_rate: int = 8_000_000,
        port: int = 27189,
        serial: Optional[str] = None,
    ) -> None:
        self.width = width
        self.height = height
        self.fps = fps
        self.camera_id = camera_id
        self.high_speed = high_speed
        self.bit_rate = bit_rate
        self.port = port
        self.serial = serial

        self._adb = find_adb()
        self._proc: Optional[subprocess.Popen] = None
        self._sock: Optional[socket.socket] = None
        self._thread: Optional[threading.Thread] = None
        self._stop_event = threading.Event()
        self._cond = threading.Condition()
        self._latest_frame: Optional[np.ndarray] = None
        self._frame_seq = 0
        self._last_returned_seq = 0
        self._last_frame_time = 0.0
        self._opened = False
        self._actual_mode = ""

    @property
    def mode_desc(self) -> str:
        return self._actual_mode or f"adb-cam:{self.camera_id}"

    def _adb_cmd(self, *args: str) -> list[str]:
        assert self._adb is not None
        cmd = [self._adb]
        if self.serial:
            cmd.extend(["-s", self.serial])
        cmd.extend(args)
        return cmd

    def open(self) -> bool:
        if not self._adb:
            print("[AdbCamera] adb.exe not found in PATH.")
            return False
        devices = list_adb_devices()
        if not devices:
            print("[AdbCamera] No authorized Android device connected over USB.")
            return False
        if not self.serial:
            self.serial = devices[0]

        server_path = ensure_scrcpy_server()
        push = subprocess.run(
            self._adb_cmd("push", str(server_path), REMOTE_JAR_PATH),
            capture_output=True,
            text=True,
            timeout=15,
        )
        if push.returncode != 0:
            print(f"[AdbCamera] adb push failed: {push.stderr.strip() or push.stdout.strip()}")
            return False

        # Try high-speed 120->60fps first if requested; fall back cleanly to standard 30fps
        attempts = []
        if self.high_speed and self.fps > 30:
            attempts.append((True, 120, self.fps))
        attempts.append((False, min(30, self.fps), min(30, self.fps)))

        for use_hs, cam_fps, max_fps in attempts:
            if self._start_stream(use_hs, cam_fps, max_fps):
                self._actual_mode = (
                    f"adb-cam{self.camera_id}({'HS-' if use_hs else ''}{max_fps}fps)"
                )
                return True
            self.release()

        return False

    def _start_stream(self, use_high_speed: bool, cam_fps: int, max_fps: int) -> bool:
        self._stop_event.clear()
        self._latest_frame = None
        self._frame_seq = 0
        self._last_returned_seq = 0

        scid = f"{random.randint(0x10000000, 0x7FFFFFFF):08x}"
        fwd = subprocess.run(
            self._adb_cmd("forward", f"tcp:{self.port}", f"localabstract:scrcpy_{scid}"),
            capture_output=True,
            text=True,
            timeout=15,
        )
        if fwd.returncode != 0:
            print(f"[AdbCamera] adb forward failed: {fwd.stderr.strip()}")
            return False

        server_args = [
            f"CLASSPATH={REMOTE_JAR_PATH}",
            "app_process",
            "/",
            "com.genymobile.scrcpy.Server",
            SCRCPY_VERSION,
            f"scid={scid}",
            "cleanup=false",
            "tunnel_forward=true",
            "video_source=camera",
            f"camera_id={self.camera_id}",
            f"camera_size={self.width}x{self.height}",
            f"camera_fps={cam_fps}",
            f"max_fps={max_fps}",
            "audio=false",
            "control=false",
            "raw_stream=true",
            f"video_bit_rate={self.bit_rate}",
        ]
        if use_high_speed:
            server_args.append("camera_high_speed=true")

        creation_flags = subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0
        self._proc = subprocess.Popen(
            self._adb_cmd("shell", " ".join(server_args)),
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            creationflags=creation_flags,
        )

        # Wait for socket to produce first H.264 bytes
        sock = None
        deadline = time.perf_counter() + 4.5
        while time.perf_counter() < deadline:
            if self._proc.poll() is not None:
                break
            try:
                s = socket.create_connection(("127.0.0.1", self.port), timeout=0.5)
                s.settimeout(1.2)
                peek = s.recv(1, socket.MSG_PEEK)
                if peek:
                    sock = s
                    break
                s.close()
            except OSError:
                time.sleep(0.08)

        if sock is None:
            return False

        self._sock = sock
        self._opened = True
        self._thread = threading.Thread(target=self._reader_loop, name="AdbScrcpyCameraReader", daemon=True)
        self._thread.start()

        # Wait up to 2.5s for first decoded BGR frame
        with self._cond:
            if self._latest_frame is None:
                self._cond.wait(timeout=2.5)
            return self._latest_frame is not None

    def _reader_loop(self) -> None:
        import av

        codec = av.CodecContext.create("h264", "r")
        codec.thread_type = "SLICE"
        sock = self._sock
        if sock is None:
            return
        sock.settimeout(0.5)

        try:
            while not self._stop_event.is_set():
                try:
                    chunk = sock.recv(65536)
                except socket.timeout:
                    continue
                except OSError:
                    break
                if not chunk:
                    break

                for packet in codec.parse(chunk):
                    try:
                        frames = codec.decode(packet)
                    except Exception:
                        continue
                    if not frames:
                        continue
                    # Always keep only the newest decoded frame to minimize end-to-end latency
                    bgr = frames[-1].to_ndarray(format="bgr24")
                    with self._cond:
                        self._latest_frame = bgr
                        self._frame_seq += 1
                        self._last_frame_time = time.perf_counter()
                        self._cond.notify_all()
        finally:
            self._opened = False
            with self._cond:
                self._cond.notify_all()

    def isOpened(self) -> bool:
        return self._opened

    def read(self, timeout: float = 0.15) -> Tuple[bool, Optional[np.ndarray]]:
        with self._cond:
            if self._frame_seq == self._last_returned_seq and self._opened:
                self._cond.wait(timeout=timeout)
            if self._latest_frame is None:
                return False, None
            # Detect dropped stream or frozen frames (>2.0s without a new frame)
            stalled = (not self._opened) or (
                self._last_frame_time > 0.0 and (time.perf_counter() - self._last_frame_time) > 2.0
            )
            if stalled:
                return False, None
            if self._frame_seq == self._last_returned_seq:
                return False, None
            self._last_returned_seq = self._frame_seq
            return True, self._latest_frame.copy()

    def reconnect(self) -> bool:
        print("[AdbCamera] Stream stalled/dropped, reconnecting to Android camera...")
        self.release()
        time.sleep(0.25)
        return self.open()

    def release(self) -> None:
        self._stop_event.set()
        self._opened = False
        if self._sock is not None:
            try:
                self._sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            try:
                self._sock.close()
            except OSError:
                pass
            self._sock = None
        if self._thread is not None and self._thread.is_alive():
            self._thread.join(timeout=1.0)
        self._thread = None
        if self._proc is not None:
            try:
                self._proc.terminate()
                self._proc.wait(timeout=1.0)
            except Exception:
                try:
                    self._proc.kill()
                except Exception:
                    pass
            self._proc = None
        if self._adb is not None:
            try:
                subprocess.run(
                    self._adb_cmd("forward", "--remove", f"tcp:{self.port}"),
                    capture_output=True,
                    timeout=2,
                )
            except Exception:
                pass
