"""라인 실행부: 입력(FrameSource) → 추적 → 판정 → 저장·통계·경보.

화면(ui)과 화면 없는 실행(--headless)이 같은 이 코드를 쓴다.
"""
from __future__ import annotations

import time
from dataclasses import dataclass, field
from datetime import datetime

import cv2
import numpy as np

from .core.align import overlay_shapes
from .core.fiducials import to_gray
from .core.pipeline import InspectionResult, Inspector, debug_image
from .core.tracker import DiscTracker, Track
from .output.events import to_event
from .output.stats import Stats
from .output.writer import ResultWriter
from .sources.base import Frame, FrameSource


@dataclass
class StepResult:
    frame: Frame | None
    tracks: list = field(default_factory=list)     # [(id, x, y, done, offset_mm, overlay_abs|None, result|None)]
    events: list = field(default_factory=list)     # 이번 프레임에 생긴 이벤트
    proc_ms: float = 0.0
    camera_ok: bool = True
    finished: bool = False


def _now():
    return datetime.now().isoformat(timespec="milliseconds")


class LineRunner:
    def __init__(self, cfg: dict, source: FrameSource, save: bool = True):
        self.cfg = cfg
        self.source = source
        self.inspector = Inspector(cfg)
        self.writer = ResultWriter(cfg, enabled=save)
        self.stats = Stats(int(cfg["health"]["spc_consecutive"]), int(cfg["ui"].get("recent_rows", 50)))
        self.tracker: DiscTracker | None = None
        self.seq = 0
        self.stale_timeout = float(cfg["health"]["stale_timeout_s"])
        self.last_new_t = time.monotonic()
        self.last_sig = None
        self.camera_ok = True
        self.last_frame: Frame | None = None
        self.last_result = None
        self.mpp = float(cfg["camera"]["mm_per_px"])

    def reset_tracking(self):
        """다시 판정 (멈춰 있는 원판을 다시 검사하고 싶을 때)"""
        if self.tracker:
            self.tracker.reset()

    def resume_clock(self):
        """일시정지 뒤 다시 시작할 때 끊김으로 오인하지 않게"""
        self.last_new_t = time.monotonic()

    # ---- 카메라 끊김 (신호표 8-4) ----
    def _health(self, frame: Frame | None) -> list[dict]:
        now = time.monotonic()
        evs = []
        fresh = False
        if frame is not None:
            sig = int(frame.image[::97, ::89].sum())  # 같은 영상 반복 감지용 간단한 지문
            fresh = sig != self.last_sig
            self.last_sig = sig
        if fresh:
            self.last_new_t = now
            if not self.camera_ok:
                self.camera_ok = True
                evs.append({"event": "CAM1_RECOVERED", "time": _now(), "level": "info", "message": "카메라1 영상 복구"})
        elif self.camera_ok and now - self.last_new_t > self.stale_timeout:
            self.camera_ok = False
            evs.append({"event": "CAM1_STALE", "time": _now(), "level": "alarm",
                        "message": f"카메라1 영상이 {self.stale_timeout:g}초 넘게 없음 — 지나간 원판은 UNKNOWN"})
        return evs

    def _emit(self, ev: dict, out: list):
        self.writer.write(ev)
        out.append(ev)
        for a in self.stats.add(ev):
            self.writer.write(a)
            out.append(a)

    def _finish(self, res, frame: Frame, roi, out: list, extra: dict) -> dict:
        self.seq += 1
        ev = to_event(res, self.seq, extra)
        img = frame.image
        if roi is not None:
            x0, y0, x1, y1 = max(0, roi[0]), max(0, roi[1]), min(img.shape[1], roi[2]), min(img.shape[0], roi[3])
            crop = img[y0:y1, x0:x1]
        else:
            crop = img
        path = self.writer.save_capture(ev, crop, debug_image(res) if res.ok else None)
        if path:
            ev["image"] = path
        self._emit(ev, out)
        return ev

    def step(self) -> StepResult:
        t0 = time.perf_counter()
        frame = self.source.read()
        out: list[dict] = []
        for ev in self._health(frame):
            self._emit(ev, out)
        if frame is None:
            fin = getattr(self.source, "finished", lambda: False)()
            return StepResult(None, self._track_view(), out, 0.0, self.camera_ok, fin)
        self.last_frame = frame

        if self.source.independent_frames:
            # 사진 폴더: 사진 한 장 = 판정 한 번
            res = self.inspector.inspect(frame.image, keep_debug=True)
            self.last_result = res
            ev = self._finish(res, frame, None, out, {"frame": frame.index, "file": frame.name})
            view = []
            if res.ok:
                view = [(0, *res.fiducial.center, True, 0.0, overlay_shapes(res.fiducial), ev)]
            return StepResult(frame, view, out, (time.perf_counter() - t0) * 1000, self.camera_ok)

        if self.tracker is None or self.tracker.w != frame.image.shape[1] or self.tracker.h != frame.image.shape[0]:
            self.tracker = DiscTracker(self.cfg, frame.image.shape)
        gray = to_gray(frame.image)
        to_inspect, to_fail = self.tracker.update(gray)
        retry = int(self.cfg["tracker"]["retry_frames"])
        for tr in to_inspect:
            roi = self.tracker.roi(tr)
            res = self.inspector.inspect(gray, keep_debug=True, roi=roi)
            tr.attempts += 1
            if res.ok or tr.attempts >= retry:
                if not res.ok:
                    res.reason = f"기준 마크를 {tr.attempts}프레임 연속 찾지 못함"
                ev = self._finish(res, frame, roi, out, {"frame": frame.index, "track_id": tr.id,
                                                         "attempts": tr.attempts})
                tr.done, tr.result, tr.event = True, res, ev
                if res.ok:
                    shapes = overlay_shapes(res.fiducial)
                    tr.overlay_rel = _relative(shapes, tr.x, tr.y)
        for tr in to_fail:
            if tr.done:
                continue
            reason = ("판정 위치를 지나는 동안 기준 마크를 찾지 못함" if tr.attempts
                      else "판정 위치를 지나는 동안 한 번도 판정하지 못함 (처리 지연 또는 너무 빠름)")
            res = InspectionResult(False, "UNKNOWN", reason)
            ev = self._finish(res, frame, self.tracker.roi(tr), out, {"frame": frame.index, "track_id": tr.id,
                                                                      "attempts": tr.attempts})
            tr.done, tr.result, tr.event = True, res, ev
        return StepResult(frame, self._track_view(), out, (time.perf_counter() - t0) * 1000, self.camera_ok)

    def _track_view(self):
        if not self.tracker:
            return []
        v = []
        for t in self.tracker.tracks:
            ov = _absolute(t.overlay_rel, t.x, t.y) if t.overlay_rel else None
            v.append((t.id, t.x, t.y, t.done, t.offset_mm, ov, t.event))
        return v

    def close(self):
        self.writer.close()


def _map(shapes: dict, fn) -> dict:
    return {
        "sticker": [fn(p) for p in shapes["sticker"]],
        "dies": {k: [fn(p) for p in v] for k, v in shapes["dies"].items()},
        "fiducials": [fn(p) for p in shapes["fiducials"]],
        "id_band": fn(shapes["id_band"]),
    }


def _relative(shapes, x, y):
    return _map(shapes, lambda p: (p[0] - x, p[1] - y))


def _absolute(shapes, x, y):
    return _map(shapes, lambda p: (p[0] + x, p[1] + y))
