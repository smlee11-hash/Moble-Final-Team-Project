"""Handle one stationary wafer at a time using CAM2 and the plotter."""
from __future__ import annotations

import threading
import time

from aligned_mark import mark_defects
from engine import ready_session
from r1_link import MarkSetup
from r5.geometry import transform
from r5.plotter import MotionError
from r5.vision import EmptyStationView, detect_near_calibration, pose_drift_mm


class StandaloneMarker:
    def __init__(self, setup: MarkSetup):
        self.setup = setup
        self.stop_requested = threading.Event()
        self.processing = threading.Event()

    def stop(self):
        self.stop_requested.set()
        if self.processing.is_set() and not self.setup.plotter.cancel.is_set():
            self.setup.plotter.stop()

    def guard(self):
        setup = self.setup
        if self.stop_requested.is_set():
            raise MotionError('CAM2 단독 자동 마킹 종료 요청')
        if (setup.plotter.cancel.is_set() or setup.plotter.fault or
                setup.plotter.epoch != setup.origin[0]):
            raise MotionError('플로터 상태가 바뀌어 CAM2 단독 자동 마킹을 종료했습니다.')
        frame, stamp = setup.camera.snapshot(False)
        if setup.camera.error or frame is None or time.monotonic() - stamp > .65:
            raise MotionError('최신 CAM2 영상이 없어 단독 자동 마킹을 종료했습니다.')
        if not setup.calibration.usable(setup.camera.binding(), setup.origin[1]):
            raise MotionError('카메라 보정 상태가 바뀌어 단독 자동 마킹을 종료했습니다.')
        return frame, stamp

    def frames(self):
        last_stamp = 0.
        while not self.stop_requested.is_set():
            frame, stamp = self.guard()
            if stamp - last_stamp >= .06:
                last_stamp = stamp
                yield frame, stamp
            self.stop_requested.wait(.04)

    def run(self, report):
        try:
            return self.run_session(report)
        except MotionError:
            if not self.stop_requested.is_set():
                raise
            return ('정지를 요청했습니다. 펜과 플로터 상태를 확인하세요.'
                    if self.setup.plotter.cancel.is_set() else 'CAM2 단독 자동 마킹 종료')

    def run_session(self, report):
        setup = self.setup
        with ready_session(setup.plotter, setup.origin) as (status, _):
            if not setup.parked(status):
                raise MotionError('펜을 올리고 기록된 대기 위치로 이동한 뒤 시작하세요.')

        empty_view = None
        empty_since = None
        pose = first_seen = None
        stable_frames = 0
        waiting_clear = False
        armed_at = time.monotonic()
        for frame, stamp in self.frames():
            if stamp <= armed_at:
                continue
            found = detect_near_calibration(frame, setup.calibration)
            if empty_view is None:
                if found is not None:
                    raise MotionError('원판을 빼고 빈 작업대에서 다시 시작하세요.')
                empty_view = EmptyStationView(frame, setup.calibration.pixel_points)
                waiting_clear = True
            if waiting_clear:
                if found is not None or not empty_view.matches(frame):
                    empty_since = None
                    continue
                if empty_since is None:
                    empty_since = stamp
                if stamp - empty_since >= .75:
                    waiting_clear = False
                    empty_since = None
                    report('빈 작업대 확인 · 정지한 원판을 기다립니다.')
                continue
            if found is None or empty_view.matches(frame):
                pose, stable_frames = None, 0
                continue
            try:
                setup.calibration.project(transform(found.pose, [(0, 0)]))
            except ValueError:
                pose, stable_frames = None, 0
                continue
            if pose is None or pose_drift_mm(pose, found.pose) > .2:
                pose, first_seen, stable_frames = found.pose, stamp, 1
                continue
            stable_frames += 1
            if stable_frames < 4 or stamp - first_seen < .30:
                continue

            self.processing.set()
            try:
                self.guard()
                with ready_session(setup.plotter, setup.origin) as (status, _):
                    if not setup.parked(status):
                        raise MotionError('펜 높이 또는 대기 위치가 바뀌었습니다.')
                result = mark_defects(setup.camera, setup.plotter, setup.calibration, setup.park,
                                      setup.up, setup.down, setup.origin, setup.feed, report,
                                      reference=pose, newer_than=stamp, interlock=self.guard,
                                      verify_before_approach=True)
            finally:
                self.processing.clear()
            if result.state == 'REVIEW_REQUIRED':
                raise MotionError(f'판정 보류 · {result.reason}')
            if result.state == 'VERIFY_FAILED':
                raise MotionError('새 원형 자국을 확인하지 못했습니다. 원판을 확인하세요.')
            if result.state == 'NO_DEFECT':
                report('정상 원판 · 마킹 생략 · 원판을 제거하세요.')
            else:
                defects = ' · '.join(f"{row['id']} {row['label']}" for row in result.inspection.rows
                                     if row['id'] in result.dies)
                report(f'{defects} 마킹 확인 · 펜 상승 및 대기 위치 복귀 · 원판을 제거하세요.')
            waiting_clear = True
            pose, stable_frames = None, 0
            armed_at = time.monotonic()
        return ('정지를 요청했습니다. 펜과 플로터 상태를 확인하세요.'
                if setup.plotter.cancel.is_set() else 'CAM2 단독 자동 마킹 종료')
