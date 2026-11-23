"""실물 카메라 (USB UVC, OpenCV).

별도 스레드가 최신 영상을 갱신한다. R3에서는 판정 중 도착한 다음 프레임도 한 검사 분량 보관한다.
해상도·fps·MJPG·노출·게인은 설정에서. 실물 값은 A-4(카메라 설정 도구)에서 정한다.
"""
from __future__ import annotations

from collections import deque
from dataclasses import replace
import math
import threading
import time

import cv2

from .base import Frame, FrameSource, SourceError

_BACKENDS = {"dshow": cv2.CAP_DSHOW, "msmf": cv2.CAP_MSMF, "any": cv2.CAP_ANY}


class CameraSource(FrameSource):
    kind = "camera"

    def __init__(self, cfg: dict, index: int | None = None, *, pass_buffer: bool = False):
        self.c = cfg["camera"]
        self.index = int(self.c.get("index", 0) if index is None else index)
        self.cap = None
        self._lock = threading.Lock()
        self._latest: Frame | None = None
        self._pending: deque[Frame] = deque()
        r3 = cfg.get("r3", {})
        self._capacity = int(r3.get("frames_per_pass", 7)) + max(0, int(r3.get("retry_frames", 0))) if pass_buffer else 0
        self._returned = -1
        self._stop = threading.Event()
        self._thread = None
        self._count = 0
        self.actual = {}

    def open(self):
        backend = _BACKENDS.get(str(self.c.get("backend", "dshow")).lower(), cv2.CAP_ANY)
        cap = cv2.VideoCapture(self.index, backend)
        if not cap.isOpened():
            raise SourceError(f"카메라 {self.index}번을 열 수 없습니다. USB 연결과 카메라 번호(config camera.index 또는 "
                              f"--camera 번호)를 확인하세요. 다른 프로그램이 카메라를 쓰고 있어도 열리지 않습니다.")
        fourcc = self.c.get("fourcc")
        if fourcc:
            cap.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*fourcc))
        for prop, key in ((cv2.CAP_PROP_FRAME_WIDTH, "width"), (cv2.CAP_PROP_FRAME_HEIGHT, "height"),
                          (cv2.CAP_PROP_FPS, "fps"), (cv2.CAP_PROP_GAIN, "gain")):
            if self.c.get(key) is not None:
                cap.set(prop, float(self.c[key]))
        backend_name = cap.getBackendName()
        exposure = self.c.get("exposure")
        exposure_set = False
        if exposure is not None:
            # DirectShow는 수동 모드에 0을 사용하며 노출 단위는 log2(초)다.
            cap.set(cv2.CAP_PROP_AUTO_EXPOSURE, 0.0 if backend_name == "DSHOW" else 0.25)
            exposure_set = cap.set(cv2.CAP_PROP_EXPOSURE, float(exposure))
        ok, img = cap.read()
        if not ok or img is None:
            cap.release()
            raise SourceError(f"카메라 {self.index}번이 열렸지만 영상이 들어오지 않습니다. 해상도·fps 설정을 낮추거나 "
                              f"backend 를 msmf 로 바꿔 보세요.")
        self.actual = {"width": int(cap.get(cv2.CAP_PROP_FRAME_WIDTH)), "height": int(cap.get(cv2.CAP_PROP_FRAME_HEIGHT)),
                       "fps": round(cap.get(cv2.CAP_PROP_FPS), 1), "backend": backend_name}
        if exposure is not None:
            reported = cap.get(cv2.CAP_PROP_EXPOSURE)
            applied = exposure_set and math.isclose(reported, float(exposure), abs_tol=1e-3)
            self.actual.update(exposure_requested=exposure, exposure_reported=reported, exposure_applied=applied)
            if applied and backend_name == "DSHOW":
                self.actual["exposure_ms"] = 1000 * 2.0 ** reported
        self.cap = cap
        self._stop.clear()
        self._thread = threading.Thread(target=self._grab_loop, name="camera-grab", daemon=True)
        self._thread.start()

    def _grab_loop(self):
        while not self._stop.is_set():
            ok, img = self.cap.read()
            if not ok or img is None:
                time.sleep(0.01)  # 영상이 끊김 → 새 프레임이 안 생김 → 위에서 CAM1_STALE 판단
                continue
            self._store(Frame(img, time.monotonic(), self._count))
            self._count += 1

    def _store(self, frame: Frame) -> None:
        with self._lock:
            self._latest = frame
            # 오래 걸리는 판정이 끝날 때까지 먼저 도착한 영상을 덮어쓰지 않는다.
            if len(self._pending) < self._capacity:
                self._pending.append(frame)

    @property
    def latest_time(self) -> float | None:
        with self._lock:
            return self._latest.t if self._latest is not None else None

    def read(self, *, ordered: bool = False) -> Frame | None:
        end = time.monotonic() + 0.1
        while time.monotonic() < end:
            with self._lock:
                if ordered and self._pending:
                    f = self._pending.popleft()
                else:
                    f = self._latest
                    self._pending.clear()
                if f is not None and f.index != self._returned:
                    if ordered and self._returned >= 0 and f.index != self._returned + 1:
                        f = replace(f, sequence_gap=True)
                    self._returned = f.index
                    return f
            time.sleep(0.003)
        return None

    def close(self):
        self._stop.set()
        if self._thread:
            self._thread.join(timeout=1.0)
        if self.cap is not None:
            self.cap.release()
            self.cap = None

    def info(self):
        return {"kind": self.kind, "index": self.index, **self.actual}
