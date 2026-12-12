"""CAM1에서 원판을 확인하고 화면을 나갈 때까지 검사 건을 한 번만 연다."""
from __future__ import annotations

import math
import time
from collections import Counter
from collections.abc import Callable
from dataclasses import replace

from ..core.align import sticker_fits
from ..core.fiducials import find_fiducials, to_gray
from ..core.pipeline import InspectionResult, Inspector
from ..core.tracker import DiscTracker, Track
from ..settings import with_overrides
from ..sources.base import Frame
from .cpp_pass import CppPassController, DiscView, PassDecision
from .pass_aggregator import MIN_PATTERN_SCORE, score_frame
from .service import R3Coordinator


class CameraInspection:
    def __init__(self, cfg: dict, coordinator: R3Coordinator, *, inspector: Inspector | None = None,
                 cpp_pass: bool = False):
        self.cfg = cfg
        self.coordinator = coordinator
        self.inspector = inspector or Inspector(cfg, parallel_dies=True)
        self.on_collected_frame: Callable[[Frame, InspectionResult], None] | None = None
        self.capture_timeout_s = float(cfg.get("r3", {}).get("capture_timeout_s", 2.0))
        if not math.isfinite(self.capture_timeout_s) or self.capture_timeout_s <= 0:
            raise ValueError("r3.capture_timeout_s는 0보다 큰 값이어야 합니다")
        self.exit_frames = max(1, int(cfg["tracker"]["lost_frames"]))
        self.max_frames = coordinator.aggregator.frames_per_pass + max(0, int(cfg.get("r3", {}).get("retry_frames", 0)))
        self._cpp_pass = CppPassController(self.max_frames, self.exit_frames,
                                           self.capture_timeout_s, coordinator.stale_timeout_s) if cpp_pass else None
        self.coordinator.pass_engine = "cpp" if self._cpp_pass is not None else "python"
        self._tracker: DiscTracker | None = None
        self._capture_started: float | None = None
        self._last_index: int | None = None
        self._missing = 0
        self._capture_gap = False
        self._last_collected_track: int | None = None
        self._disc_no: int | None = None
        self._number_votes: Counter[int] = Counter()
        self._pending_disc_frames: list[tuple[Frame, DiscView, InspectionResult]] = []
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
        inspector = Inspector(cfg, parallel_dies=True)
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
        self._clear_disc()
        self.coordinator.reset_zone()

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
        observation = frame.camera_observation
        if observation is not None and observation.mm_per_px == scale:
            centers, edge = observation.centers, observation.edge
        else:
            centers, edge = tracker.observe(gray)
        center = centers[0] if len(centers) == 1 else None
        visible = bool(centers) or edge
        sticker_center = None
        if not centers:
            # 반사·배경 때문에 원판 외곽을 놓쳤을 때 스티커 기준 마크로 범위를 추정한다.
            if inspected is None:
                matches = find_fiducials(gray, self.cfg, mm_per_px=scale)
            else:
                matches = [inspected.fiducial] if inspected.fiducial is not None else []
            visible = visible or bool(matches)
            if len(matches) == 1:
                fiducial = matches[0]
                sticker_center = fiducial.center
                # 원판 테두리가 잘려도 실제 판정 대상인 스티커가 모두 보이면 수집한다.
                if sticker_fits(fiducial, gray.shape):
                    center = fiducial.center

        view = DiscView.FULL if center is not None else DiscView.PARTIAL if visible else DiscView.EMPTY
        result = inspected
        ref_center = center if center is not None else sticker_center
        if result is None and ref_center is not None:
            x, y = ref_center
            result = self.inspector.inspect(gray, mm_per_px=scale, roi=tracker.roi(Track(0, x, y)))
        if view == DiscView.FULL and result is not None and result.fiducial is not None:
            if not sticker_fits(result.fiducial, gray.shape):
                view = DiscView.PARTIAL
            elif not centers and score_frame(result, self.coordinator.aggregator.id_threshold).pattern < MIN_PATTERN_SCORE:
                # 외곽이 없는 프레임은 배경의 점이 기준 마크로 오인되지 않았는지 확인한다.
                view = DiscView.PARTIAL
        # 여러 원판 외곽이 잡히면 중앙의 한 스티커만으로 회차를 넘기지 않는다.
        number = self._reliable_number(result) if ref_center is not None else None
        replacing = self.handled and self._disc_no is not None and number != self._disc_no
        clipped_entry = not self.handled and view == DiscView.PARTIAL
        self.coordinator.observe_zone(captured_at=frame.t)
        track = self._track(frame, scale)
        if number is not None and (auto or self.manual_pending) and (replacing or clipped_entry):
            if self._pending_disc_frames:
                previous, _, previous_result = self._pending_disc_frames[-1]
                gap = frame.sequence_gap or frame.index != previous.index + 1
                same_track = track is not None and track == self._track(previous, scale)
                if (gap and not same_track) or previous_result.disc_no != number:
                    self._pending_disc_frames.clear()
            self._pending_disc_frames.append((frame, view, result))
            if len(self._pending_disc_frames) >= max(3, self.coordinator.aggregator.min_consensus_frames):
                return self._start_confirmed_disc(number, auto=auto, scale=scale)
            # 새 원판 후보 영상은 앞 원판의 판정에 넣지 않는다.
            return self._feed(frame, DiscView.PARTIAL, None, auto=auto, track=track)
        self._pending_disc_frames.clear()
        return self._feed(frame, view, result, auto=auto, track=track)

    @staticmethod
    def _track(frame: Frame, scale: float) -> int | None:
        observation = frame.camera_observation
        return observation.track_id if observation is not None and observation.mm_per_px == scale else None

    def _reliable_number(self, result: InspectionResult | None) -> int | None:
        if result is None or not result.ok or result.disc_no is None:
            return None
        agg = self.coordinator.aggregator
        quality = score_frame(result, agg.id_threshold)
        if quality.pattern >= MIN_PATTERN_SCORE and quality.score >= agg.min_frame_quality:
            return result.disc_no
        return None

    def _clear_disc(self) -> None:
        self._disc_no = None
        self._number_votes.clear()
        self._pending_disc_frames.clear()

    def _start_confirmed_disc(self, number: int, *, auto: bool, scale: float) -> dict | None:
        # 빈 영상이 없어도 다른 번호를 연속 확인하면 앞 검사와 분리한다.
        event = self._finish_capture() if self.coordinator.aggregator.active else None
        pending = self._pending_disc_frames[:]
        self._clear_disc()
        self._disc_no = number
        if self._cpp_pass is not None:
            self._cpp_pass.reset()
        self.handled = False
        self._missing = 0
        for frame, view, result in pending:
            if view == DiscView.PARTIAL:
                # 진입은 기록하되, 잘린 스티커에서 얻은 판정은 투표에 쓰지 않는다.
                result = replace(result, ok=False, result="UNKNOWN", reason="STICKER_CLIPPED")
            event = self._feed(frame, DiscView.FULL, result, auto=auto, track=self._track(frame, scale)) or event
        return event

    def _feed(self, frame: Frame, view: DiscView, result: InspectionResult | None,
              *, auto: bool, track: int | None) -> dict | None:
        agg = self.coordinator.aggregator
        if agg.active and frame.sequence_gap and (track is None or track != self._last_collected_track):
            self._capture_gap = True
        if agg.active and self._capture_gap and view == DiscView.FULL:
            self._remember_observed_number()
            number = self._reliable_number(result)
            if track is not None and number is not None and number == self._disc_no:
                agg.restart_capture()
                if self._cpp_pass is not None:
                    self._cpp_pass.reset()
                self._capture_gap = False
                self._capture_started = frame.t
            else:
                view = DiscView.PARTIAL
        complete = None
        if self._cpp_pass is not None:
            decision = self._cpp_pass.on_frame(frame.index, frame.t, view,
                                               allow_start=auto or self.manual_pending or agg.active)
            failure = self._apply_cpp_status(decision)
            if failure is not None or not (decision & PassDecision.COLLECT):
                return failure
            if decision & PassDecision.STARTED and not agg.active:
                self._start_pass()
            complete = bool(decision & PassDecision.READY)
        else:
            if view != DiscView.EMPTY:
                self._missing = 0
                self.coordinator.zone_occupied = True
            elif self.coordinator.zone_occupied:
                self._missing += 1
                if self._missing >= self.exit_frames:
                    self.coordinator.zone_occupied = self.handled = False
                    self._clear_disc()
                    if agg.active:
                        return self._finish_capture()

            expired = self.expire(now=frame.t)
            if expired is not None or view != DiscView.FULL:
                return expired
            if not agg.active:
                if self.handled or not (auto or self.manual_pending):
                    return None
                self._start_pass()
                self._capture_started = frame.t
                self.handled = True
            complete = agg.progress[0] + 1 >= self.max_frames

        assert result is not None
        self._last_collected_track = track
        number = self._reliable_number(result) if self._disc_no is None else None
        if number is not None:
            self._number_votes[number] += 1
            if self._number_votes[number] >= agg.min_consensus_frames:
                self._disc_no = number
        if self.on_collected_frame is not None:
            self.on_collected_frame(frame, result)
        event = self.coordinator.on_inspection_frame(result, now=frame.t, complete=complete, retry=True,
                                                     capture_index=frame.index, camera_track=track,
                                                     input_gap=frame.sequence_gap)
        if event is not None:
            self._capture_started = None
            if event["discNo"] is not None:
                self._disc_no = event["discNo"]
            self._remember_observed_number()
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
        self._last_collected_track = None
        self.manual_pending = False
        self._number_votes.clear()

    def _apply_cpp_status(self, decision: PassDecision) -> dict | None:
        self.coordinator.zone_occupied = bool(decision & PassDecision.OCCUPIED)
        self.handled = bool(decision & PassDecision.HANDLED)
        if not self.coordinator.zone_occupied:
            self._clear_disc()
        if decision & PassDecision.CAMERA_STALE:
            return self._fail("CAM1_STALE")
        if decision & PassDecision.CAPTURE_TIMEOUT:
            return self._finish_capture()
        return None

    def _remember_observed_number(self) -> None:
        if self.handled and self._disc_no is None and len(self._number_votes) == 1:
            self._disc_no = next(iter(self._number_votes))

    def _finish_capture(self) -> dict:
        self._capture_started = None
        self._remember_observed_number()
        agg = self.coordinator.aggregator
        if agg.progress[0] >= agg.min_consensus_frames:
            return self.coordinator.finalize_pass()
        return self.coordinator.finalize_pass("CAPTURE_TIMEOUT")

    def _fail(self, reason: str) -> dict:
        self._capture_started = None
        self._remember_observed_number()
        return self.coordinator.finalize_pass(reason)
