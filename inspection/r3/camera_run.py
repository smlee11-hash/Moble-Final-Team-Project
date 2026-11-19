"""CAM1에서 원판을 확인하고 화면을 나갈 때까지 검사 건을 한 번만 연다."""
from __future__ import annotations

import math
import time

from ..core.fiducials import find_fiducials, to_gray
from ..core.geometry import DISC_D
from ..core.pipeline import InspectionResult, Inspector
from ..core.tracker import DiscTracker, Track
from ..sources.base import Frame
from .service import R3Coordinator


class CameraInspection:
    def __init__(self, cfg: dict, coordinator: R3Coordinator, *, inspector: Inspector | None = None):
        self.cfg = cfg
        self.coordinator = coordinator
        self.inspector = inspector or Inspector(cfg)
        self.capture_timeout_s = float(cfg.get("r3", {}).get("capture_timeout_s", 2.0))
        if not math.isfinite(self.capture_timeout_s) or self.capture_timeout_s <= 0:
            raise ValueError("r3.capture_timeout_s는 0보다 큰 값이어야 합니다")
        self.exit_frames = max(1, int(cfg["tracker"]["lost_frames"]))
        self._tracker: DiscTracker | None = None
        self._capture_started: float | None = None
        self._last_index: int | None = None
        self._missing = 0
        self.handled = False
        self.manual_pending = False

    def request_manual(self) -> bool:
        if self.handled or self.manual_pending:
            return False
        self.manual_pending = True
        return True

    def reset_source(self) -> None:
        if self.coordinator.aggregator.active:
            self._fail("CAPTURE_TIMEOUT")
        self._last_index = None
        self._tracker = None
        self._missing = 0
        self.handled = self.manual_pending = self.coordinator.zone_occupied = False

    def on_frame(self, frame: Frame, *, auto: bool = True, inspected: InspectionResult | None = None,
                 mm_per_px: float | None = None) -> dict | None:
        if self._last_index is not None and frame.index <= self._last_index:
            return None
        self._last_index = frame.index
        self.coordinator.observe_frame(now=frame.t)

        gray = to_gray(frame.image)
        scale = mm_per_px if mm_per_px is not None else self.cfg["camera"]["mm_per_px"]
        tracker = self._tracker
        if tracker is None or (tracker.h, tracker.w) != gray.shape or tracker.mpp != scale:
            tracker = self._tracker = DiscTracker(self.cfg, gray.shape, mm_per_px=scale)
        centers, edge = tracker.observe(gray)
        center = centers[0] if len(centers) == 1 else None
        visible = bool(centers) or edge
        if not centers:
            # 반사·배경 때문에 원판 외곽을 놓쳤을 때 스티커 기준 마크로 범위를 추정한다.
            if inspected is None:
                matches = find_fiducials(gray, self.cfg, mm_per_px=scale)
            else:
                matches = [inspected.fiducial] if inspected.fiducial is not None else []
            visible = visible or bool(matches)
            if len(matches) == 1:
                fiducial = matches[0]
                x, y = fiducial.center
                radius = (DISC_D / 2 + 1.0) * fiducial.px_per_mm
                if min(x, y, tracker.w - x, tracker.h - y) >= radius:
                    center = (x, y)

        if visible:
            self._missing = 0
            self.coordinator.zone_occupied = True
        elif self.coordinator.zone_occupied:
            self._missing += 1
            if self._missing >= self.exit_frames:
                self.coordinator.zone_occupied = self.handled = False
                if self.coordinator.aggregator.active:
                    return self._fail("CAPTURE_TIMEOUT")

        expired = self.expire(now=frame.t)
        if expired is not None or center is None:
            return expired
        if not self.coordinator.aggregator.active:
            if self.handled or not (auto or self.manual_pending):
                return None
            self.coordinator.start_pass(source="manual" if self.manual_pending else "camera")
            self._capture_started = frame.t
            self.handled = True
            self.manual_pending = False

        x, y = center
        result = inspected if inspected is not None else self.inspector.inspect(gray, roi=tracker.roi(Track(0, x, y)))
        event = self.coordinator.on_inspection_frame(result, now=frame.t)
        if event is not None:
            self._capture_started = None
        return event

    def expire(self, *, now: float | None = None) -> dict | None:
        if self._capture_started is None:
            return None
        now = time.monotonic() if now is None else now
        if not self.coordinator.camera_fresh(now=now):
            return self._fail("CAM1_STALE")
        if now > self._capture_started + self.capture_timeout_s:
            return self._fail("CAPTURE_TIMEOUT")
        return None

    def _fail(self, reason: str) -> dict:
        self._capture_started = None
        return self.coordinator.fail_active_pass(reason)
