from __future__ import annotations

from contextlib import contextmanager
from pathlib import Path
import sys
import threading
import time

import cv2
import numpy as np

from r5.camera import Camera
from r5.plotter import PEN_Z_FEED_MM_MIN, FakePlotter, MotionError, SerialPlotter
from r5.vision import detect


BENCH_START_XY = (5.000, 100.010)


def sample_specimen():
    root = Path(getattr(sys, '_MEIPASS', Path(__file__).resolve().parents[1]))
    image = cv2.imdecode(np.fromfile(root / 'samples' / 'sticker_v02_2_sample06.png', np.uint8), cv2.IMREAD_COLOR)
    detection = detect(image)
    if detection is None:
        raise RuntimeError('가상 시험용 시편의 기준점을 찾지 못했습니다.')
    return image, detection.pose


class BenchCamera:
    """Show the sample wafer and any marks made by the virtual plotter."""

    source = 'simulated'

    def __init__(self):
        self.camera = Camera()
        self.camera.start(specimen=sample_specimen())

    @property
    def error(self):
        return self.camera.error

    def snapshot(self, copy_frame=True):
        return self.camera.snapshot(copy_frame)

    def binding(self):
        return self.camera.binding()

    @property
    def frame_observer(self):
        return self.camera.frame_observer

    @frame_observer.setter
    def frame_observer(self, observer):
        self.camera.frame_observer = observer

    def add_ink(self, xy):
        self.camera.add_ink(xy)

    def add_circle(self, path):
        self.camera.add_circle(path)

    def toggle_virtual_wafer(self):
        return self.camera.toggle_virtual_wafer()

    def close(self):
        self.camera.close()


class BenchPlotter(FakePlotter):
    def __init__(self):
        super().__init__()
        self.xy = list(BENCH_START_XY)
        self.z = 0.

    def read_status(self, timeout=2):
        return {**super().read_status(timeout), 'MPos': [*self.xy, self.z]}

    def jog_xy(self, dx, dy, feed):
        self.send(f'$J=G91 G21 X{dx:.3f} Y{dy:.3f} F{feed:.2f}')
        self.xy = [self.xy[0] + dx, self.xy[1] + dy]
        return self.query()

    def test_pen_z(self, target):
        self.send(f'G53 G1 Z{target:.3f} F{PEN_Z_FEED_MM_MIN}')
        self.z = target
        return self.query()

    def trace_xy(self, xy, feed, wco):
        self.send(circle_segment(xy, feed, wco))
        self.xy = list(xy)
        return self.query()

    def servo_z_range(self):
        return (-5., 0.)


class G54Plotter(SerialPlotter):
    """Check all work offsets and limit inputs while a physical job is active."""

    motion_wco = None

    def __init__(self, *args, **kwargs):
        self.position_query_lock = threading.Lock()
        super().__init__(*args, **kwargs)

    def _query_status(self, timeout, check):
        with self.position_query_lock:
            return super()._query_status(timeout, check)

    def reports_g54_mm(self):
        units = self.settings.get('$13')
        is_mm = (units in ('0', '0.0') if units is not None else
                 self.settings.get('$/report_inches') == 'false')
        return 'G54' in self.modal and is_mm

    def query(self, timeout=2):
        status = super().query(timeout)
        if self.motion_wco is not None:
            check_status(status, self.motion_wco, require_idle=False)
        return status

    def trace_xy(self, xy, feed, wco):
        self.send(circle_segment(xy, feed, wco))
        return self.idle(timeout=4, expected=xy, reject_active_pins=True)


def circle_segment(xy, feed, wco):
    return f'G53 G1 X{xy[0]+wco[0]:.3f} Y{xy[1]+wco[1]:.3f} F{feed:.2f}'

def check_status(status, expected_wco=None, require_idle=True):
    if (require_idle and status.get('state') != 'Idle') or status.get('pins'):
        raise MotionError('리미트 입력이 없는 Idle 상태를 확인하세요.')
    wco = status.get('wco', [])
    if len(wco) < 3 or (expected_wco is not None and
                        not np.allclose(wco[:3], expected_wco, atol=.02, rtol=0)):
        raise MotionError('G54 작업 오프셋(X/Y/Z)이 없거나 바뀌었습니다.')


def work_xyz(status):
    xy, work = status.get('xy', []), status.get('WPos', [])
    machine, wco = status.get('MPos', []), status.get('wco', [])
    z = work[2] if len(work) >= 3 else machine[2] - wco[2] if len(machine) >= 3 and len(wco) >= 3 else None
    return [*xy, z] if len(xy) == 2 and z is not None else None


@contextmanager
def ready_session(plotter, expected_origin=None):
    epoch = plotter.epoch
    status = plotter.ready()
    wco = list(status.get('wco', [])[:3])
    if plotter.epoch != epoch or (expected_origin is not None and epoch != expected_origin[0]):
        raise MotionError('플로터 연결이 바뀌었습니다. 설정에 쓸 좌표를 다시 기록하세요.')
    check_status(status, expected_origin[1] if expected_origin is not None else None)
    if not plotter.simulated:
        plotter.expected_epoch = epoch
        plotter.motion_wco = wco
    try:
        yield status, (epoch, wco)
    finally:
        if not plotter.simulated:
            plotter.motion_wco = None


def manual_step(plotter, axis, delta, dy=0., feed=60.):
    with ready_session(plotter) as (status, origin):
        if axis == 'xy':
            return plotter.jog_xy(delta, dy, feed)
        xyz = work_xyz(status)
        if xyz is None or not .01 <= abs(delta) <= 1.:
            raise MotionError('현재 G54 Z를 확인하고 0.01~1 mm로 Z 이동량을 입력하세요.')
        return plotter.test_pen_z(xyz[2] + origin[1][2] + delta)


def fresh_frame(camera, plotter, *, newer_than=0.):
    deadline = time.monotonic() + 1.8
    while time.monotonic() < deadline:
        plotter.check()
        frame, stamp = camera.snapshot()
        if camera.error:
            raise MotionError(camera.error)
        if frame is not None and stamp > newer_than and time.monotonic() - stamp < .65:
            return frame
        plotter.pause(.03)
    raise MotionError('카메라의 최신 영상을 받지 못했습니다.')
