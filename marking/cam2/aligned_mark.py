"""Mark recorded points or CAM2 defects, raise the pen, and park."""
from dataclasses import dataclass
import math
import time

from engine import check_status, fresh_frame, ready_session, work_xyz
from r5.geometry import targets_for
from r5.plotter import MANUAL_JOG_MAX_MM, MotionError
from r5.vision import verify_marks
from r5.workflow import stable_capture, stable_inspection


@dataclass
class MarkResult:
    status: dict
    state: str
    dies: list
    reason: str = ''
    checks: list | None = None


def move_z(plotter, height, wco):
    before = plotter.query()
    check_status(before, wco)
    current = work_xyz(before)
    if current is None:
        raise MotionError('현재 Z 높이를 읽을 수 없습니다.')
    if abs(current[2] - height) <= .015:
        return before
    machine = height + wco[2]
    if plotter.simulated:
        return plotter.test_pen_z(machine)
    plotter.send('G21 G90 G94')
    plotter.send(f'G53 G1 Z{machine:.3f} F60')
    deadline = time.monotonic() + abs(current[2] - height) + 4
    while time.monotonic() < deadline:
        status = plotter.query(timeout=.65)
        check_status(status, wco, require_idle=False)
        xyz = work_xyz(status)
        if status['state'] == 'Idle' and xyz is not None and abs(xyz[2] - height) <= .02:
            return status
        if status['state'] not in ('Idle', 'Run', 'Jog'):
            raise MotionError('Z 이동 중 제어기가 멈췄습니다.')
        plotter.pause(.04)
    raise MotionError(f'Z {height:.3f} 도착을 확인하지 못했습니다.')


def above_point(plotter, target, up, feed, wco):
    status = plotter.query()
    check_status(status, wco)
    position = work_xyz(status)
    if position is None or abs(position[2] - up) > .03:
        raise MotionError('펜 올림을 확인하지 못해 XY 이동을 중단했습니다.')
    dx, dy = (value - current for value, current in zip(target, position))
    if max(abs(dx), abs(dy)) >= .1:
        status = plotter.jog_xy(dx, dy, feed)
    position = work_xyz(status)
    if position is None or abs(position[2] - up) > .03 or math.dist(position[:2], target) > .15:
        raise MotionError('이동 후 목표 XY 또는 펜 올림 높이를 확인하지 못했습니다.')
    return status


def mark_route(camera, plotter, before, detection, targets, park, up, down, origin, feed,
               report=lambda _: None, *, interlock=None):
    if not all(map(math.isfinite, (up, down, *park))) or abs(up - down) < .05:
        raise MotionError('올림과 접촉 Z를 실제로 구분해 기록하세요.')
    with ready_session(plotter, origin) as (start, (_, wco)):
        bounds = plotter.servo_z_range()
        initial_z = work_xyz(start)
        if initial_z is None or not all(bounds[0] <= height + wco[2] <= bounds[1]
                                       for height in (initial_z[2], up, down)):
            raise MotionError('현재 또는 기록한 Z가 서보 기계 이동 범위를 벗어났습니다.')
        previous = start['xy']
        for xy in [target['work_mm'] for target in targets] + [park]:
            if (not all(map(math.isfinite, xy)) or
                    max(abs(a-b) for a,b in zip(xy,previous)) > MANUAL_JOG_MAX_MM):
                raise MotionError('마킹점 또는 대기점이 한 번의 안전 이동 범위를 벗어났습니다.')
            previous = xy
        try:
            fresh_frame(camera, plotter)
            if interlock:
                interlock()
            move_z(plotter, up, wco)
            for target in targets:
                if interlock:
                    interlock()
                report(f"{target['die']} 위치로 이동")
                above_point(plotter, target['work_mm'], up, feed, wco)
                if interlock:
                    stable_capture(camera, reference=detection.pose, stop=plotter.cancel,
                                   newer_than=time.monotonic())
                    interlock()
                else:
                    fresh_frame(camera, plotter)
                move_z(plotter, down, wco)
                plotter.pause(.15)
                move_z(plotter, up, wco)
                if plotter.simulated:
                    camera.add_ink(target['sticker_mm'])
            report('펜 올림 확인 · 대기 위치 복귀 중')
            if interlock:
                interlock()
            result = above_point(plotter, park, up, feed, wco)
        except Exception:
            if not plotter.cancel.is_set():
                plotter.stop()
            raise
        dies = [target['die'] for target in targets]
        try:
            after, _, verified_pose = stable_capture(camera, timeout=2, reference=detection.pose,
                                                    stop=plotter.cancel, newer_than=time.monotonic())
            checks = verify_marks(before, detection.pose, after, verified_pose.pose, targets,
                                  within_die=interlock is not None)
        except MotionError as error:
            return MarkResult(result, 'VERIFY_FAILED', dies, str(error))
        return MarkResult(result, 'VERIFIED' if all(check['verified'] for check in checks)
                          else 'VERIFY_FAILED', dies, checks=checks)


def mark_point(camera, plotter, reference, die, xy, park, up, down, origin, feed, report):
    if camera.binding() != reference.binding:
        raise MotionError('카메라 설정이 바뀌었습니다. 중심점을 다시 측정하세요.')
    before, _, detection = stable_capture(camera, timeout=3, reference=reference.pose,
                                          stop=plotter.cancel, newer_than=time.monotonic())
    targets = targets_for(detection.pose, [die])
    targets[0]['work_mm'] = xy
    return mark_route(camera, plotter, before, detection, targets, park, up, down, origin, feed, report)


def mark_defects(camera, plotter, calibration, park, up, down, origin, feed, report):
    if not calibration.usable(camera.binding(), origin[1]):
        raise MotionError('카메라 보정과 중앙 확인점 오차를 확인하세요.')
    report('CAM2 원판 감지 대기 · 30초')
    before, stamp, detection = stable_capture(camera, timeout=30, stop=plotter.cancel)
    inspection, before, detection = stable_inspection(camera,before,stamp,detection,plotter.cancel)
    if inspection.state != 'NG':
        return MarkResult(plotter.query(), inspection.state, [], inspection.reason)
    return mark_detected(camera, plotter, calibration, park, up, down, origin, feed, report,
                         before, detection, inspection.targets)


def mark_detected(camera, plotter, calibration, park, up, down, origin, feed, report,
                  before, detection, points, *, interlock=None):
    if not calibration.usable(camera.binding(), origin[1]):
        raise MotionError('카메라 보정과 중앙 확인점 오차를 확인하세요.')
    targets = targets_for(detection.pose, list(points), points)
    try:
        coordinates = calibration.project([target['pixel'] for target in targets]).tolist()
    except ValueError as error:
        raise MotionError('불량점이 보정 영역 밖입니다. 바깥 모서리 네 점을 기록하고 다시 시도하세요.') from error
    for target,xy in zip(targets,coordinates):
        target['work_mm'] = xy
    return mark_route(camera, plotter, before, detection, targets, park, up, down, origin, feed, report,
                      interlock=interlock)
