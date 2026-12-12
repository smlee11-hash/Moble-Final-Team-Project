"""Mark recorded points or CAM2 defects, raise the pen, and park."""
from dataclasses import dataclass
from functools import partial
import math
import time
import cv2
import numpy as np

from contact_check import FiducialTracker, check_at_contact, contact_frame
from engine import check_status, fresh_frame, ready_session, work_xyz
from r5.defects import Inspection
from r5.geometry import DIES, pose_from_fids, targets_for, transform
from r5.plotter import MANUAL_JOG_MAX_MM, PEN_Z_FEED_MM_MIN, MotionError
from r5.vision import Detection, detect_near_calibration, verify_circles
from r5.workflow import stable_capture, stable_inspection


WAFER_MAP_POSITION_TOLERANCE_MM = .15
CIRCLE_DIAMETER_MM = 1.5
CIRCLE_SEGMENTS = 24
CIRCLE_FEED_MAX = 120.


@dataclass
class MarkResult:
    status: dict
    state: str
    dies: list
    reason: str = ''
    checks: list | None = None
    inspection: Inspection | None = None


@dataclass
class WaferMap:
    detection: Detection
    inspection: Inspection
    centres: list
    targets: list


def move_z(plotter, height, wco, *, before_send=None, expected_position=None):
    before = plotter.query()
    check_status(before, wco)
    current = work_xyz(before)
    if current is None:
        raise MotionError('현재 Z 높이를 읽을 수 없습니다.')
    if expected_position is not None:
        target, up = expected_position
        if math.dist(current[:2], target) > .15 or abs(current[2] - up) > .03:
            raise MotionError('펜 하강 전 목표 XY와 펜 올림 높이를 확인하지 못했습니다.')
    if abs(current[2] - height) <= .015:
        return before
    machine = height + wco[2]
    if not plotter.simulated:
        plotter.send('G21 G90 G94')
    if before_send:
        before_send()
    if plotter.simulated:
        return plotter.test_pen_z(machine)
    plotter.send(f'G53 G1 Z{machine:.3f} F{PEN_Z_FEED_MM_MIN}')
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


def circle_targets(calibration, detection, targets):
    work_to_image = np.linalg.inv(calibration.matrix)
    image_to_sticker = np.linalg.inv(detection.pose)
    angles = np.linspace(0., 2 * math.pi, CIRCLE_SEGMENTS + 1)
    offsets = np.column_stack((np.cos(angles), np.sin(angles))) * (CIRCLE_DIAMETER_MM / 2)
    for target in targets:
        work_ring = np.asarray(target['work_mm']) + offsets
        pixels = transform(work_to_image, work_ring)
        try:
            calibration.project(pixels)
        except ValueError as error:
            raise MotionError(f"{target['die']} 원 둘레가 보정 영역 밖입니다.") from error
        sticker_ring = transform(image_to_sticker, pixels)
        if np.max(np.abs(sticker_ring - DIES[target['die']])) > 4.25:
            raise MotionError(f"{target['die']} 원 둘레가 다이 경계를 벗어납니다.")
        target['circle_work_mm'] = work_ring.tolist()
        target['circle_sticker_mm'] = sticker_ring.tolist()


def work_ring_pixels(calibration, targets):
    work_to_pixel = np.linalg.inv(calibration.matrix)
    rings = []
    for target in targets:
        [center] = transform(work_to_pixel, [target['work_mm']])
        rim = transform(work_to_pixel, target['circle_work_mm'])
        rings.append((target['die'], tuple(center), tuple(map(tuple, rim))))
    return tuple(rings)


def draw_planned_rings(frame, rings, origin=(0, 0), scale=1.):
    color = (50, 245, 90)  # BGR
    for die, center, rim in rings:
        polygon = np.rint((np.asarray(rim) - origin) * scale).astype(np.int32)
        x, y = np.rint((np.asarray(center) - origin) * scale).astype(int)
        cv2.polylines(frame, [polygon], True, color, 2, cv2.LINE_AA)
        cv2.drawMarker(frame, (x, y), color, cv2.MARKER_CROSS, 7, 1, cv2.LINE_AA)
        cv2.putText(frame, f'{die} PLAN', (x+10, y-6),
                    cv2.FONT_HERSHEY_SIMPLEX, .45, color, 1, cv2.LINE_AA)


def mark_route(camera, plotter, before, detection, targets, park, up, down, origin, feed,
               report=lambda _: None, *, calibration, interlock=None, check_target=None,
               verify_before_approach=False, return_between_targets=False, record_frame=None,
               outside_margin_mm=0., fixed_coordinates=False):
    if not all(map(math.isfinite, (up, down, *park))) or abs(up - down) < .05:
        raise MotionError('올림과 접촉 Z를 실제로 구분해 기록하세요.')
    circle_targets(calibration, detection, targets)
    x_offset = getattr(plotter, 'mark_x_offset_mm', 0.)
    y_offset = getattr(plotter, 'mark_y_offset_mm', 0.)
    command_rings = [target['circle_work_mm'] for target in targets]
    if x_offset or y_offset:
        # Keep the intended rings for the camera overlay and mark verification.
        work_to_image = np.linalg.inv(calibration.matrix)
        command_rings = [[(x + x_offset, y + y_offset) for x, y in ring] for ring in command_rings]
        for target, ring in zip(targets, command_rings):
            try:
                calibration.project(transform(work_to_image, ring))
            except ValueError as error:
                raise MotionError(f"{target['die']} XY 보정 후 원 둘레가 보정 영역 밖입니다.") from error
    detector = partial(detect_near_calibration, calibration=calibration)

    def before_contact():
        contact_frame(camera)
        if interlock:
            interlock()

    with ready_session(plotter, origin) as (start, (_, wco)):
        bounds = plotter.servo_z_range()
        initial_z = work_xyz(start)
        if initial_z is None or not all(bounds[0] <= height + wco[2] <= bounds[1]
                                       for height in (initial_z[2], up, down)):
            raise MotionError('현재 또는 기록한 Z가 서보 기계 이동 범위를 벗어났습니다.')
        route = []
        for rim in command_rings:
            route.append(rim[0])
            if return_between_targets:
                route.append(park)
        if not return_between_targets:
            route.append(park)
        previous = start['xy']
        for xy in route:
            if (not all(map(math.isfinite, xy)) or
                    max(abs(a-b) for a,b in zip(xy,previous)) > MANUAL_JOG_MAX_MM):
                raise MotionError('마킹점 또는 대기점이 한 번의 안전 이동 범위를 벗어났습니다.')
            previous = xy
        parked = math.dist(initial_z[:2], park) <= .15 and abs(initial_z[2] - up) <= .03
        try:
            fresh_frame(camera, plotter)
            if interlock:
                interlock()
            parked = False
            status = move_z(plotter, up, wco)
            parked = math.dist(work_xyz(status)[:2], park) <= .15
            for index, (target, rim) in enumerate(zip(targets, command_rings)):
                if interlock:
                    interlock()
                if index and return_between_targets:
                    above_point(plotter, park, up, feed, wco)
                    parked = True
                approach_frame = before
                if verify_before_approach and not fixed_coordinates and (index == 0 or return_between_targets):
                    # Confirm the fiducials at park, where the holder leaves them visible.
                    approach_frame, _, approach = stable_capture(
                        camera, reference=detection.pose, stop=plotter.cancel,
                        newer_than=time.monotonic(), detector=detector,
                    )
                    if check_target:
                        check_target(target, approach.pose)
                    tracker = FiducialTracker(approach_frame, approach)
                if index == 0 and record_frame:
                    record_frame('planned', approach_frame, targets)
                report(f"{target['die']} 위치로 이동")
                parked = False
                above_point(plotter, rim[0], up, feed, wco)
                if fixed_coordinates:
                    fresh_frame(camera, plotter, newer_than=time.monotonic())
                elif verify_before_approach:
                    points = check_at_contact(camera, plotter, tracker, interlock)
                    if check_target and np.isfinite(points).all():
                        check_target(target, pose_from_fids(points))
                elif interlock:
                    stable_capture(camera, reference=detection.pose, stop=plotter.cancel,
                                   newer_than=time.monotonic(), detector=detector)
                else:
                    fresh_frame(camera, plotter)
                move_z(plotter, down, wco, before_send=before_contact, expected_position=(rim[0], up))
                for xy in rim[1:]:
                    if interlock:
                        interlock()
                    status = plotter.trace_xy(xy, min(feed, CIRCLE_FEED_MAX), wco)
                    check_status(status, wco)
                    xyz = work_xyz(status)
                    if xyz is None or math.dist(xyz[:2], xy) > .14 or abs(xyz[2]-down) > .03:
                        raise MotionError('원형 이동 중 XY 또는 펜 높이를 확인하지 못했습니다.')
                move_z(plotter, up, wco)
                if plotter.simulated:
                    camera.add_circle(target['circle_sticker_mm'])
            report('펜 올림 확인 · 대기 위치 복귀 중')
            if interlock:
                interlock()
            result = above_point(plotter, park, up, feed, wco)
        except Exception:
            if not parked and not plotter.cancel.is_set():
                # R5-07: remember which stop this MARK error issued; only that one may be recovered.
                plotter.mark_error_stop = plotter.stop()
            raise
        dies = [target['die'] for target in targets]
        try:
            after, _, verified_pose = stable_capture(camera, timeout=2, reference=detection.pose,
                                                    stop=plotter.cancel, newer_than=time.monotonic(),
                                                    detector=detector)
            if camera.error or not calibration.usable(camera.binding(), wco):
                raise MotionError('카메라 또는 보정이 바뀌어 원형 마킹을 확인할 수 없습니다.')
            if record_frame:
                record_frame('after', after)
            checks = verify_circles(before, detection.pose, after, verified_pose.pose, targets,
                                   calibration=calibration, outside_margin_mm=outside_margin_mm)
        except (MotionError, ValueError) as error:
            return MarkResult(result, 'VERIFY_FAILED', dies, str(error))
        return MarkResult(result, 'VERIFIED' if all(check['verified'] for check in checks)
                          else 'VERIFY_FAILED', dies, checks=checks)


def mark_point(camera, plotter, calibration, reference, die, xy, park, up, down, origin, feed, report):
    if camera.binding() != reference.binding:
        raise MotionError('카메라 설정이 바뀌었습니다. 중심점을 다시 측정하세요.')
    if not calibration.usable(camera.binding(), origin[1]):
        raise MotionError('카메라 보정과 중앙 확인점 오차를 확인하세요.')
    detector = partial(detect_near_calibration, calibration=calibration)
    before, _, detection = stable_capture(camera, timeout=3, reference=reference.pose,
                                          stop=plotter.cancel, newer_than=time.monotonic(), detector=detector)
    targets = targets_for(detection.pose, [die])
    targets[0]['work_mm'] = xy
    targets[0]['sticker_mm'] = transform(
        np.linalg.inv(detection.pose) @ np.linalg.inv(calibration.matrix), [xy]
    )[0].tolist()
    return mark_route(camera, plotter, before, detection, targets, park, up, down, origin, feed, report,
                      calibration=calibration, verify_before_approach=True)


def mark_defects(camera, plotter, calibration, park, up, down, origin, feed, report, *,
                 reference=None, newer_than=0., interlock=None, verify_before_approach=False):
    if not calibration.usable(camera.binding(), origin[1]):
        raise MotionError('카메라 보정과 중앙 확인점 오차를 확인하세요.')
    report('CAM2 원판 감지 대기 · 30초' if reference is None else '정지한 원판의 불량을 판정 중입니다.')
    detector = partial(detect_near_calibration, calibration=calibration)
    before, stamp, detection = stable_capture(camera, timeout=30 if reference is None else 3,
                                              reference=reference, stop=plotter.cancel, newer_than=newer_than,
                                              detector=detector)
    inspection, before, detection = stable_inspection(camera, before, stamp, detection, plotter.cancel,
                                                      detector=detector)
    if inspection.state != 'NG':
        return MarkResult(plotter.query(), inspection.state, [], inspection.reason, inspection=inspection)
    if interlock:
        interlock()
    result = mark_detected(camera, plotter, calibration, park, up, down, origin, feed, report,
                           before, detection, inspection.targets, interlock=interlock,
                           verify_before_approach=verify_before_approach)
    result.inspection = inspection
    return result


def mark_detected(camera, plotter, calibration, park, up, down, origin, feed, report,
                  before, detection, points, *, interlock=None, verify_before_approach=False, record_frame=None,
                  outside_margin_mm=0., fixed_coordinates=False):
    if not calibration.usable(camera.binding(), origin[1]):
        raise MotionError('카메라 보정과 중앙 확인점 오차를 확인하세요.')
    targets = work_targets(calibration, detection, points)
    return mark_route(camera, plotter, before, detection, targets, park, up, down, origin, feed, report,
                      calibration=calibration, interlock=interlock,
                      verify_before_approach=verify_before_approach, record_frame=record_frame,
                      outside_margin_mm=outside_margin_mm, fixed_coordinates=fixed_coordinates)


def work_targets(calibration, detection, points):
    targets = targets_for(detection.pose, list(points), points)
    try:
        coordinates = calibration.project([target['pixel'] for target in targets]).tolist()
    except ValueError as error:
        raise MotionError('불량점이 보정 영역 밖입니다. 바깥 모서리 네 점을 기록하고 다시 시도하세요.') from error
    for target,xy in zip(targets,coordinates):
        target['work_mm'] = xy
    return targets


def scan_wafer_map(setup, reference=None):
    with ready_session(setup.plotter, setup.origin) as (status, _):
        if not setup.parked(status):
            raise MotionError('펜을 올리고 플로터를 기록된 대기 위치에 놓으세요.')
    if not setup.calibration.usable(setup.camera.binding(), setup.origin[1]):
        raise MotionError('카메라 보정과 중앙 확인점 오차를 확인하세요.')
    detector = partial(detect_near_calibration, calibration=setup.calibration)
    before, stamp, detection = stable_capture(setup.camera, timeout=4, reference=reference,
                                              stop=setup.plotter.cancel, newer_than=time.monotonic(),
                                              detector=detector)
    inspection, before, detection = stable_inspection(setup.camera, before, stamp, detection,
                                                      setup.plotter.cancel, detector=detector)
    if inspection.state == 'REVIEW_REQUIRED':
        raise MotionError(f'판정 보류 · {inspection.reason}')
    try:
        centres = setup.calibration.project(transform(detection.pose, list(DIES.values()))).tolist()
    except ValueError as error:
        raise MotionError('원판을 보정 영역 안에 놓고 좌표를 다시 계산하세요.') from error
    targets = work_targets(setup.calibration, detection, inspection.targets) if inspection.targets else []
    return WaferMap(detection, inspection, centres, targets), before


def mark_wafer_map(setup, plan, report):
    def guard():
        setup.plotter.check()
        frame, stamp = setup.camera.snapshot(False)
        if not setup.calibration.usable(setup.camera.binding(), setup.origin[1]):
            raise MotionError('카메라 또는 보정이 바뀌었습니다. 웨이퍼맵을 다시 계산하세요.')
        if setup.camera.error or frame is None or time.monotonic() - stamp > .65:
            raise MotionError('CAM2 오류 또는 최신 영상 없음으로 마킹을 중단했습니다.')

    guard()
    current, before = scan_wafer_map(setup, reference=plan.detection.pose)
    planned_dies = [(row['id'], row['state']) for row in plan.inspection.rows]
    current_dies = [(row['id'], row['state']) for row in current.inspection.rows]
    current_targets = {target['die']: target for target in current.targets}
    if current_dies != planned_dies or current_targets.keys() != {target['die'] for target in plan.targets}:
        raise MotionError('원판의 판정 또는 G54 마킹 좌표가 바뀌었습니다. 웨이퍼맵을 다시 계산하세요.')
    for target in plan.targets:
        drift = math.dist(target['work_mm'], current_targets[target['die']]['work_mm'])
        if drift > WAFER_MAP_POSITION_TOLERANCE_MM:
            raise MotionError(f'G54 마킹 좌표가 바뀌었습니다. 이동량 {drift:.3f} mm · 웨이퍼맵을 다시 계산하세요.')

    def check_target(target, pose):
        observed = current_targets[target['die']]['sticker_mm']
        try:
            [work_xy] = setup.calibration.project(transform(pose, [observed]))
        except ValueError as error:
            raise MotionError('불량점이 보정 영역 밖으로 이동했습니다. 웨이퍼맵을 다시 계산하세요.') from error
        drift = math.dist(target['work_mm'], work_xy)
        if drift > WAFER_MAP_POSITION_TOLERANCE_MM:
            raise MotionError(f'G54 마킹 좌표가 바뀌었습니다. 이동량 {drift:.3f} mm · 웨이퍼맵을 다시 계산하세요.')

    return mark_route(setup.camera, setup.plotter, before, current.detection, plan.targets,
                      setup.park, setup.up, setup.down, setup.origin, setup.feed, report,
                      interlock=guard, check_target=check_target, calibration=setup.calibration,
                      verify_before_approach=True, return_between_targets=True)
