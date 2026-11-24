"""CAM1에서 원판을 확인하고 화면을 나갈 때까지 검사 건을 한 번만 연다."""
from __future__ import annotations

import math
import time

from ..core.align import RECT_HALF_MM, mm_to_image_affine, project_mm
from ..core.fiducials import find_fiducials, to_gray
from ..core.geometry import DISC_D
from ..core.pipeline import InspectionResult, Inspector
from ..core.tracker import DiscTracker, Track
from ..settings import with_overrides
from ..sources.base import Frame
from .cpp_pass import CppPassController, DiscView, PassDecision
from .service import R3Coordinator


class CameraInspection:
    def __init__(self, cfg: dict, coordinator: R3Coordinator, *, inspector: Inspector | None = None,
                 cpp_pass: bool = False):
        self.cfg = cfg
        self.coordinator = coordinator
        self.inspector = inspector or Inspector(cfg)
        self.capture_timeout_s = float(cfg.get("r3", {}).get("capture_timeout_s", 2.0))
        if not math.isfinite(self.capture_timeout_s) or self.capture_timeout_s <= 0:
            raise ValueError("r3.capture_timeout_s는 0보다 큰 값이어야 합니다")
        self.exit_frames = max(1, int(cfg["tracker"]["lost_frames"]))
        self.target_frames = coordinator.aggregator.frames_per_pass
        self.max_frames = self.target_frames + max(0, int(cfg.get("r3", {}).get("retry_frames", 0)))
        self._cpp_pass = CppPassController(self.max_frames, self.exit_frames,
                                           self.capture_timeout_s, coordinator.stale_timeout_s) if cpp_pass else None
        self.coordinator.pass_engine = "cpp" if self._cpp_pass is not None else "python"
        self._tracker: DiscTracker | None = None
        self._capture_started: float | None = None
        self._last_index: int | None = None
        self._missing = 0
        self._capture_gap = False
        self.handled = False
        self.manual_pending = False

    def request_manual(self) -> bool:
        if self.handled or self.manual_pending:
            return False
        self.manual_pending = True
        return True

    def apply_judge_settings(self, settings: dict) -> None:
        """다음 검사에 사용할 검사기를 준비한 뒤 교체한다."""
        cfg = with_overrides(self.cfg, judge=settings)
        inspector = Inspector(cfg)
        self.cfg, self.inspector = cfg, inspector

    def reset_source(self) -> None:
        if self.coordinator.aggregator.active:
            self._fail("CAPTURE_TIMEOUT")
        if self._cpp_pass is not None:
            self._cpp_pass.reset()
        self._last_index = None
        self._tracker = None
        self._missing = 0
        self.handled = self.manual_pending = False
        self.coordinator.reset_zone()

    def on_frame(self, frame: Frame, *, auto: bool = True, inspected: InspectionResult | None = None,
                 mm_per_px: float | None = None) -> dict | None:
        if self._last_index is not None and frame.index <= self._last_index:
            return None
        self._last_index = frame.index
        self.coordinator.observe_frame(now=frame.t)
        agg = self.coordinator.aggregator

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
                elif agg.active and agg.progress[0] >= self.target_frames:
                    # 이탈 중에도 정렬에 필요한 스티커 영역이 다 보이면 추가로 판정한다.
                    edge_mm = RECT_HALF_MM
                    corners = project_mm(mm_to_image_affine(fiducial), [
                        (-edge_mm, edge_mm), (edge_mm, edge_mm), (edge_mm, -edge_mm), (-edge_mm, -edge_mm),
                    ])
                    if all(0 <= u < tracker.w and 0 <= v < tracker.h for u, v in corners):
                        center = (x, y)

        # 건너뛴 구간에서 다른 원판이 들어왔을 수 있다. 기존 검사에는 이후 영상을 섞지 않는다.
        if agg.active and frame.sequence_gap:
            self._capture_gap = True
        if agg.active and self._capture_gap:
            center = None

        # 수신 시각만 갱신된 영상과 점유를 판별한 영상을 구분한다.
        self.coordinator.observe_zone(captured_at=frame.t)
        complete = None
        if self._cpp_pass is not None:
            view = DiscView.FULL if center is not None else DiscView.PARTIAL if visible else DiscView.EMPTY
            decision = self._cpp_pass.on_frame(frame.index, frame.t, view, allow_start=auto or self.manual_pending)
            failure = self._apply_cpp_status(decision)
            if failure is not None or not (decision & PassDecision.COLLECT):
                return failure
            if decision & PassDecision.STARTED:
                self._start_pass()
            complete = bool(decision & PassDecision.READY)
        else:
            if visible:
                self._missing = 0
                self.coordinator.zone_occupied = True
            elif self.coordinator.zone_occupied:
                self._missing += 1
                if self._missing >= self.exit_frames:
                    self.coordinator.zone_occupied = self.handled = False
                    if agg.active:
                        return self._finish_capture()

            expired = self.expire(now=frame.t)
            if expired is not None or center is None:
                return expired
            if not agg.active:
                if self.handled or not (auto or self.manual_pending):
                    return None
                self._start_pass()
                self._capture_started = frame.t
                self.handled = True
            complete = agg.progress[0] + 1 >= self.max_frames

        x, y = center
        result = inspected if inspected is not None else self.inspector.inspect(gray, roi=tracker.roi(Track(0, x, y)))
        event = self.coordinator.on_inspection_frame(result, now=frame.t, complete=complete, retry=True,
                                                     capture_index=frame.index)
        if event is not None:
            self._capture_started = None
            if self._cpp_pass is not None and not complete:
                self._cpp_pass.complete()
        return event

    def expire(self, *, now: float | None = None) -> dict | None:
        if self._cpp_pass is not None:
            now = time.monotonic() if now is None else now
            return self._apply_cpp_status(self._cpp_pass.on_tick(now))
        if self._capture_started is None:
            return None
        now = time.monotonic() if now is None else now
        if not self.coordinator.camera_fresh(now=now):
            return self._fail("CAM1_STALE")
        if now > self._capture_started + self.capture_timeout_s:
            return self._finish_capture()
        return None

    def _start_pass(self) -> None:
        self.coordinator.start_pass(source="manual" if self.manual_pending else "camera")
        self._capture_gap = False
        self.manual_pending = False

    def _apply_cpp_status(self, decision: PassDecision) -> dict | None:
        self.coordinator.zone_occupied = bool(decision & PassDecision.OCCUPIED)
        self.handled = bool(decision & PassDecision.HANDLED)
        if decision & PassDecision.CAMERA_STALE:
            return self._fail("CAM1_STALE")
        if decision & PassDecision.CAPTURE_TIMEOUT:
            return self._finish_capture()
        return None

    def _finish_capture(self) -> dict:
        self._capture_started = None
        if not self._capture_gap and self.coordinator.aggregator.progress[0] >= self.target_frames:
            return self.coordinator.finalize_pass()
        return self.coordinator.finalize_pass("CAPTURE_TIMEOUT")

    def _fail(self, reason: str) -> dict:
        self._capture_started = None
        return self.coordinator.finalize_pass(reason)
