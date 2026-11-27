"""실물 카메라 (USB UVC, OpenCV).

별도 스레드가 최신 영상을 갱신한다. R3에서는 판정 중 도착한 다음 프레임도 한 검사 분량 보관한다.
해상도·fps·MJPG·노출·게인은 설정에서. 실물 값은 A-4(카메라 설정 도구)에서 정한다.
"""
from __future__ import annotations

from collections import deque
from dataclasses import replace
from datetime import datetime, timedelta
import math
import threading
import time

import cv2
import numpy as np

from ..core.fiducials import find_fiducials, to_gray
from ..core.tracker import DiscTracker
from .base import CameraObservation, Frame, FrameSource, SourceError

_BACKENDS = {"dshow": cv2.CAP_DSHOW, "msmf": cv2.CAP_MSMF, "any": cv2.CAP_ANY}


class CameraSource(FrameSource):
    kind = "camera"

    def __init__(self, cfg: dict, index: int | None = None, *, pass_buffer: bool = False,
                 track_frames: bool = False):
        self._cfg = cfg
        self.track_frames = track_frames
        self._tracker: DiscTracker | None = None
        self._tracked_center: tuple[float, float] | None = None
        self._tracked_index: int | None = None
        self._tracked_at: float | None = None
        self._track_id = 0
        self._dropped_frames = 0
        self._background_run = 0
        self._background_keep = max(5, int(cfg.get("tracker", {}).get("lost_frames", 5)))
        self._pre_entry: deque[Frame] = deque(maxlen=self._background_keep)
        self._logged_track: int | None = None
        self._capture_log: deque[dict] = deque(maxlen=256)
        self._overflowing = False
        self.c = cfg["camera"]
        self.index = int(self.c.get("index", 0) if index is None else index)
        self.cap = None
        self._lock = threading.Lock()
        self._latest: Frame | None = None
        self._pending: deque[Frame] = deque()
        r3 = cfg.get("r3", {})
        self._capacity = int(r3.get("frames_per_pass", 7)) + max(0, int(r3.get("retry_frames", 0))) if pass_buffer else 0
        if track_frames:
            # 촬영과 판정 사이에 한 초 이상의 원본을 보관한다.
            self._capacity = max(self._capacity, math.ceil(float(self.c.get("fps") or 30)))
        self._returned = -1
        self._returned_drops = 0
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
        if fourcc and backend != cv2.CAP_DSHOW:
            cap.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*fourcc))
        for prop, key in ((cv2.CAP_PROP_FRAME_WIDTH, "width"), (cv2.CAP_PROP_FRAME_HEIGHT, "height"),
                          (cv2.CAP_PROP_FPS, "fps")):
            if self.c.get(key) is not None:
                cap.set(prop, float(self.c[key]))
        if fourcc and backend == cv2.CAP_DSHOW:
            # DirectShow can reset the format when the size or frame rate changes.
            cap.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*fourcc))
        if self.c.get("gain") is not None:
            cap.set(cv2.CAP_PROP_GAIN, float(self.c["gain"]))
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
        height, width = img.shape[:2]
        if self.c.get("require_resolution") and (width, height) != (self.c["width"], self.c["height"]):
            cap.release()
            raise SourceError(f"카메라 {self.index}번 해상도가 설정과 다릅니다. "
                              f"설정 {self.c['width']}×{self.c['height']}, 실제 {width}×{height}.")
        self.actual = {"width": width, "height": height,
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

    def _observe_disc(self, frame: Frame, gray: np.ndarray) -> CameraObservation:
        scale = float(self.c["mm_per_px"])
        tracker = self._tracker
        if tracker is None or (tracker.h, tracker.w) != gray.shape or tracker.mpp != scale:
            tracker = self._tracker = DiscTracker(self._cfg, gray.shape, mm_per_px=scale)
            self._tracked_center = None
        centers, edge = tracker.observe(gray)
        center = centers[0] if len(centers) == 1 else None
        if not centers:
            small = cv2.resize(gray, None, fx=0.5, fy=0.5, interpolation=cv2.INTER_AREA)
            matches = find_fiducials(small, self._cfg, mm_per_px=scale * 2)
            if len(matches) == 1:
                x, y = matches[0].center
                center = (2 * x + 0.5, 2 * y + 0.5)
        if center is not None:
            previous = self._tracked_center
            max_gap = 3 / float(self.c.get("fps") or 30)
            if (previous is None or self._tracked_index != frame.index - 1 or self._tracked_at is None
                    or not 0 < frame.t - self._tracked_at <= max_gap
                    or math.dist(previous, center) * scale > tracker.t["max_match_dist_mm"]):
                self._track_id += 1
        self._tracked_center, self._tracked_index, self._tracked_at = center, frame.index, frame.t
        return CameraObservation(tuple(centers), edge, scale, self._track_id if center is not None else None)

    def _store(self, frame: Frame) -> None:
        if self.track_frames:
            observation = self._observe_disc(frame, to_gray(frame.image))
            frame = replace(frame, camera_observation=observation)
        with self._lock:
            track = frame.camera_observation.track_id if frame.camera_observation is not None else None
            if self.track_frames:
                # 배경이 움직여도 원판 후보가 없는 영상은 이탈 확인에 필요한 장수만 보관한다.
                occupied = track is not None or bool(frame.camera_observation.centers)
                self._background_run = 0 if occupied else self._background_run + 1
                if occupied:
                    self._append_pre_entry()
                keep = self._background_run <= self._background_keep
            else:
                keep = True
            full = keep and self._capacity > 0 and len(self._pending) >= self._capacity
            if full:
                self._dropped_frames += 1
            frame = replace(frame, capture_drops=self._dropped_frames)
            self._latest = frame
            if not keep:
                self._pre_entry.append(frame)
            if track is not None and track != self._logged_track:
                self._logged_track = track
                self._log_capture("CAM1_TRACK_STARTED", frame, track)
            # 오래 걸리는 판정이 끝날 때까지 먼저 도착한 원본을 보존한다.
            if keep and len(self._pending) < self._capacity:
                self._pending.append(frame)
                if self._overflowing:
                    self._log_capture("CAM1_BUFFER_RESUMED", frame, track)
                    self._overflowing = False
            elif full and self.track_frames and not self._overflowing:
                self._log_capture("CAM1_BUFFER_FULL", frame, track)
                self._overflowing = True

    def _append_pre_entry(self) -> None:
        newest = self._pending[-1].index if self._pending else self._returned
        available = max(0, self._capacity - len(self._pending) - 1)
        frames = [frame for frame in self._pre_entry if frame.index > newest]
        if available:
            self._pending.extend(frames[-available:])
        self._pre_entry.clear()

    def _log_capture(self, kind: str, frame: Frame, track: int | None) -> None:
        captured_at = datetime.now().astimezone() - timedelta(seconds=max(0.0, time.monotonic() - frame.t))
        self._capture_log.append({"type": kind, "cameraIndex": self.index, "cameraFrame": frame.index,
                                  "trackId": track, "droppedFrames": self._dropped_frames,
                                  "capturedAt": captured_at.isoformat(timespec="milliseconds")})

    def drain_capture_log(self) -> list[dict]:
        with self._lock:
            records = list(self._capture_log)
            self._capture_log.clear()
            return records

    @property
    def latest_zone_observation(self) -> tuple[float, bool] | None:
        with self._lock:
            frame = self._latest
            if frame is not None and frame.camera_observation is not None:
                obs = frame.camera_observation
                return frame.t, bool(obs.centers or obs.edge or obs.track_id is not None)
        return None

    def set_measurement_scale(self, mm_per_px: float) -> None:
        self.c = {**self.c, "mm_per_px": mm_per_px}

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
                    dropped = not self.track_frames or f.capture_drops > self._returned_drops
                    if ordered and self._returned >= 0 and f.index != self._returned + 1 and dropped:
                        f = replace(f, sequence_gap=True)
                    self._returned, self._returned_drops = f.index, f.capture_drops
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
        with self._lock:
            return {"kind": self.kind, "index": self.index, "dropped_frames": self._dropped_frames, **self.actual}
