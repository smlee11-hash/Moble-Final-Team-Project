"""Receive R1 commands without tying up the GUI or the MQTT network loop."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import nullcontext
from dataclasses import dataclass
from datetime import datetime
from functools import partial
import hashlib
import json
import math
from pathlib import Path
import queue
import sqlite3
from tempfile import TemporaryDirectory
import threading
import time
import uuid

import cv2
import numpy as np

from aligned_mark import above_point, draw_planned_rings, mark_detected, move_z, work_ring_pixels
from arrival_diagnostic import ArrivalDiagnostic
from disc_arrival import DiscArrivalDetector, DiscOutline
from engine import check_status, ready_session, work_xyz
from r5.geometry import DIES, transform, validate_target
from r5.plotter import Cancelled, MotionError
from r5.preview import PreviewDetector
from r5.vision import Detection, calibration_search_bounds, detect, detect_near_calibration, pose_drift_mm
from r5.workflow import REFERENCE_DRIFT_LIMIT_MM, stable_capture, write_image
from software_stop import SoftwareStop


COMMAND, REPLY, EVENT = ('line/r5/' + suffix for suffix in ('cmd', 'reply', 'event'))
MARKING_MODE = 'CIRCLE'
MARK_OUTSIDE_MARGIN_MM = 1.5
POSITION_INTERVAL = .5
STOP_LEASE = 12.
AUX_EMPTY_FRESH_S = 1.  # R1-41: an empty CAM2 view older than this is reported as unknown (null).
STOPPED_RECHECK_S = .3  # R5-07: gap between the two controller reads after a MARK stop.
STOP_CHECK_TIMEOUT_S = 3.
CLAMPED_STOP_STABLE_S = 1.5
CLAMPED_STOP_SUFFIX = '-disc-stop-clamped'
EMPTY_DWELL_S = .7
MANUAL_COMMANDS = ('PLOTTER_HOME', 'PLOTTER_PARK', 'PEN_SET', 'PLOTTER_TEST_DOT')
R1_MANUAL_LIMIT_S = 20.  # R1 IntegratedManualDevices ManualDeviceTimeout; logged against HOME time.
BUSY_TASKS = ('check', 'mark', 'manual', 'recover', 'recover-stopped', 'recover-manual')


def valid_id(value):
    return isinstance(value, str) and bool(value.strip()) and len(value) <= 192


def mark_points(body):
    targets = body.get('targets')
    if body.get('markFrame') != 'sticker-v0.2' or not isinstance(targets, list) or not 1 <= len(targets) <= 4:
        raise ValueError('sticker-v0.2와 대상 다이 1~4개가 필요합니다.')
    disc = body.get('discNo')
    if disc is not None and (type(disc) is not int or disc < 0):
        raise ValueError('discNo는 정수 또는 null이어야 합니다.')
    points = {}
    for target in targets:
        if not isinstance(target, dict):
            raise ValueError('대상에 die와 markMm이 필요합니다.')
        die, mm = target.get('die'), target.get('markMm')
        if not isinstance(die, str) or die not in DIES or die in points or not isinstance(mm, dict):
            raise ValueError('다이 번호와 중복 여부, markMm을 확인하세요.')
        point = [mm.get('x'), mm.get('y')]
        if any(type(value) not in (int, float) or not -20 <= value <= 20 for value in point):
            raise ValueError('markMm.x/y는 스티커 좌표의 유한한 숫자여야 합니다.')
        validate_target(die, point)
        points[die] = point
    return points


@dataclass
class MarkSetup:
    camera: object
    plotter: object
    calibration: object
    origin: tuple
    park: tuple
    up: float
    down: float
    feed: float
    test_dot: tuple | None = None  # saved G54 XY for PLOTTER_TEST_DOT; None = not configured

    def parked(self, status):
        check_status(status, self.origin[1])
        xyz = work_xyz(status)
        return xyz is not None and math.dist(xyz[:2], self.park) <= .15 and abs(xyz[2] - self.up) <= .03


@dataclass
class Arrival:
    id: str
    last_sent: float = 0.
    stop_pose: object = None
    stop_until: float = 0.
    stop_id: str | None = None
    attempts: int = 0
    requested: dict | None = None
    missing: dict | None = None
    disc: int | None = None
    stop_drift_mm: float | None = None
    stop_capture: tuple[np.ndarray, float, Detection] | None = None


class R1Link:
    def __init__(self, folder, log, show_state, position, progress, get_plotter=None, simulated=False,
                 *, disc_entry_inset_px=None):
        self.folder = folder
        self.photo_root = folder / 'r1-evidence' if folder is not None else None
        self.planned_rings = ()
        self.photo_messages = queue.SimpleQueue()
        self.arrival_diagnostic = None
        self.disc_entry_inset_px = disc_entry_inset_px
        self.disc_detector = None
        self.photo_worker = ThreadPoolExecutor(max_workers=1, thread_name_prefix='R1-photos')
        self.log, self.show_state, self.position, self.progress = log, show_state, position, progress
        self.client = self.db = self.setup = self.detector = None
        self.online = False
        self.connected = threading.Event()
        self.permit = threading.Event()
        self.incoming = queue.Queue(maxsize=256)
        self.worker = ThreadPoolExecutor(max_workers=1, thread_name_prefix='R1-mark')
        self.task = self.arrival = self.last_position = None
        self.last_poll = self.last_submit = self.last_detection = self.last_false = 0.
        self.aux_empty_at = 0.   # last time CAM2 confirmed an empty mark zone (EMPTY_DWELL_S continuous)
        self.outside_calibration = False
        self.away_from_park = False  # a manual command left the plotter off park: armed but not ready
        self.recipe_connection = None
        self.applied_recipe = dict(lotNo=None, recipeId=None, recipeVersion=None)
        self.recipe_replies = {}
        self.software_stop = SoftwareStop(self.stop_folder(simulated))
        self.last_plotter = None
        self.get_plotter = get_plotter or (lambda: self.setup.plotter if self.setup else self.last_plotter)

    @property
    def armed(self):
        return self.setup is not None or self.task is not None

    def stop_folder(self, simulated):
        return self.folder / 'virtual' if simulated and self.folder is not None else self.folder

    def set_stop_mode(self, simulated):
        self.software_stop.close()
        self.software_stop = SoftwareStop(self.stop_folder(simulated))

    def connect(self, host, port, simulated):
        from paho.mqtt import client as mqtt

        if simulated and host not in ('127.0.0.1', 'localhost', '::1'):
            raise ValueError('가상 장치는 로컬 MQTT 브로커에 연결하세요.')
        self.folder.mkdir(parents=True, exist_ok=True)
        key = hashlib.sha256(f'{host.lower()}:{port}:{simulated}'.encode()).hexdigest()[:16]
        db = sqlite3.connect(self.folder / f'r1-mark-{key}.sqlite3')
        try:
            db.execute('CREATE TABLE IF NOT EXISTS jobs (id TEXT PRIMARY KEY, request TEXT, result TEXT)')
            client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id='cam2-r5-' + uuid.uuid4().hex[:12])
            client.on_connect = self.on_connect
            client.on_subscribe = self.on_subscribe
            client.on_disconnect = self.on_disconnect
            client.on_message = self.on_message
            client.reconnect_delay_set(min_delay=1, max_delay=8)
            client.connect_async(host, port, keepalive=10)
            self.db, self.client, self.mqtt = db, client, mqtt
            client.loop_start()
        except Exception:
            self.db = self.client = None
            db.close()
            raise
        if self.recipe_connection != key:
            self.recipe_connection = key
            self.applied_recipe = dict(lotNo=None, recipeId=None, recipeVersion=None)
            self.recipe_replies.clear()
        self.show_state(f'MQTT 연결 중 · {host}:{port}')

    def on_connect(self, client, _userdata, _flags, reason, _properties):
        if not reason.is_failure:
            client.subscribe(COMMAND, qos=1)

    def on_subscribe(self, _client, _userdata, _mid, reasons, _properties):
        if reasons and all(not reason.is_failure for reason in reasons):
            self.connected.set()
            self.enqueue('online', None)

    def on_disconnect(self, _client, _userdata, _flags, reason, _properties):
        self.connected.clear()
        self.permit.clear()
        self.enqueue('offline', str(reason))

    def on_message(self, _client, _userdata, message):
        if message.retain or message.topic != COMMAND or len(message.payload) > 16384:
            return
        try:
            body = json.loads(message.payload)
        except (UnicodeDecodeError, ValueError, RecursionError):
            return
        if isinstance(body, dict) and not self.software_stop.offer(body):
            self.enqueue(COMMAND, body)

    def enqueue(self, kind, body):
        try:
            self.incoming.put_nowait((kind, body))
        except queue.Full:
            self.permit.clear()

    def publish(self, topic, body):
        if not self.connected.is_set() or self.client is None:
            return False
        return self.client.publish(topic, json.dumps(body, ensure_ascii=False), qos=1).rc == self.mqtt.MQTT_ERR_SUCCESS

    def arm(self, setup):
        if self.software_stop.locked.is_set():
            raise MotionError('소프트웨어 운전 정지 잠금 중입니다.')
        if self.software_stop.needs_recovery:
            raise MotionError('플로터 정지 복구에서 원점 복귀를 먼저 완료하세요.')
        if not self.online or not self.connected.is_set() or self.task:
            raise MotionError('MQTT 연결과 기존 작업 상태를 확인하세요.')
        disc_detector = None
        if self.disc_entry_inset_px is not None:
            frame, _ = setup.camera.snapshot(False)
            if frame is None or setup.camera.error:
                raise MotionError('최신 CAM2 영상이 없습니다.')
            disc_detector = DiscArrivalDetector(frame.shape, setup.calibration, self.disc_entry_inset_px)
        self.last_plotter = setup.plotter
        setup.plotter.motion_locked = self.software_stop.locked
        self.setup = setup
        self.arrival = self.last_position = None
        self.last_submit = self.last_detection = self.last_false = 0.
        self.aux_empty_at = 0.
        self.outside_calibration = False
        self.away_from_park = False
        self.disc_detector = disc_detector

        def detector(frame):
            if disc_detector is None:
                return detect_near_calibration(frame, setup.calibration)
            arrival = self.arrival
            if arrival and arrival.stop_pose is not None:
                found = detect_near_calibration(frame, setup.calibration)
                if found is not None:
                    return found
            return disc_detector(frame)

        self.detector = PreviewDetector(detector=detector)
        self.permit.set()
        self.show_state('플로터 대기 좌표와 CAM2 확인 중')
        self.launch('poll', {}, self.read_position, setup)

    def disarm(self, message, *, stop=True):
        self.permit.clear()
        self.stop_arrival_diagnostic(message)
        self.planned_rings = ()
        if stop and self.setup and self.task and self.task[0] in ('mark', 'manual'):
            plotter = self.setup.plotter
            if not plotter.cancel.is_set():
                threading.Thread(target=plotter.stop, daemon=True).start()
        self.setup = self.arrival = self.last_position = None
        self.disc_detector = None
        if self.detector:
            self.detector.close()
            self.detector = None
        self.show_state(message)

    def disconnect(self):
        self.disarm('MQTT 연결 해제')
        self.online = False
        if self.client:
            self.client.disconnect()
            self.client.loop_stop()
            self.client = None
        self.connected.clear()
        self.incoming = queue.Queue(maxsize=256)
        if self.db:
            self.db.close()
            self.db = None

    def close(self):
        self.disconnect()
        self.software_stop.close()
        self.worker.shutdown(wait=False)
        self.photo_worker.shutdown(wait=False)

    def start_arrival_diagnostic(self):
        if self.arrival_diagnostic is not None:
            return
        if (self.photo_root is None or not self.healthy() or self.detector is None
                or self.arrival is not None or (self.task and self.task[0] != 'poll')):
            raise MotionError('R1 자동 운전을 준비하고 원판이 도착하기 전에 진단을 시작하세요.')
        frame, _ = self.camera_frame()
        if frame is None:
            raise MotionError('최신 CAM2 영상이 없습니다.')
        setup = self.setup
        bounds = (self.disc_detector.bounds if self.disc_detector else
                  calibration_search_bounds(frame.shape, setup.calibration))
        now = datetime.now()
        mode = 'virtual' if setup.plotter.simulated else 'field'
        folder = (self.photo_root / 'arrival-diagnostics' / mode / now.strftime('%Y-%m-%d')
                  / (now.strftime('%H%M%S') + '_' + uuid.uuid4().hex[:8]))
        metadata = {'camera': setup.camera.binding(), 'source_shape': list(frame.shape),
                    'calibration_polygon_px': setup.calibration.pixel_points,
                    'mark_x_offset_mm': getattr(setup.plotter, 'mark_x_offset_mm', 0.),
                    'disc_entry_inset_px': self.disc_entry_inset_px}
        diagnostic = ArrivalDiagnostic(folder, bounds, metadata, self.photo_messages)
        self.arrival_diagnostic = diagnostic
        setup.camera.frame_observer = diagnostic.captured
        self.detector.result_observer = diagnostic.detected
        self.log(f'도착 진단 시작 · 원판 한 장을 통과시키세요 · 최대 {diagnostic.duration}초')

    def stop_arrival_diagnostic(self, reason='사용자 저장'):
        diagnostic = self.arrival_diagnostic
        if diagnostic is None:
            return
        self.arrival_diagnostic = None
        if self.setup:
            self.setup.camera.frame_observer = None
        if self.detector:
            self.detector.result_observer = None
        diagnostic.stop(reason)

    def arrival_note(self, event, stamp=None, **fields):
        if self.arrival_diagnostic is not None:
            self.arrival_diagnostic.note(event, stamp, **fields)

    def guard(self):
        if self.software_stop.locked.is_set():
            raise Cancelled('소프트웨어 운전 정지 잠금 중입니다.')
        if not self.permit.is_set() or not self.connected.is_set():
            raise MotionError('R1 연동이 해제되었거나 MQTT 연결이 끊겼습니다.')

    def launch(self, action, body, function, *args):
        self.task = (action, body, self.worker.submit(function, *args))

    def read_position(self, setup, verify_configuration=True, *, timeout=1.):
        if not verify_configuration:
            status = setup.plotter.query(timeout=timeout)
            if not setup.parked(status):
                raise MotionError('대기 XY 또는 펜 올림 상태가 바뀌었습니다.')
            return status
        with ready_session(setup.plotter, setup.origin) as (status, _):
            if not setup.parked(status):
                raise MotionError('기록한 대기 XY와 펜 올림 Z에 맞춘 후 R1 자동 운전을 켜세요.')
            limits = setup.plotter.servo_z_range()
            if not all(limits[0] <= z + setup.origin[1][2] <= limits[1] for z in (setup.up, setup.down)):
                raise MotionError('기록한 Z가 서보 범위를 벗어났습니다.')
            return status

    def stopped_by_mark_error(self, error):
        """Only a stop issued by the failed MARK itself may be re-read for recovery."""
        setup = self.setup
        plotter = setup.plotter if setup else None
        mark_stop = getattr(plotter, 'mark_error_stop', None)
        # The latest stop must be the one the failed MARK issued: no stop before it was skipped,
        # and no operator or other stop came after it.
        return bool(setup and not isinstance(error, Cancelled)
                    and mark_stop is not None and mark_stop == getattr(plotter, 'stop_count', None)
                    and self.permit.is_set() and self.connected.is_set() and not self.software_stop.locked.is_set()
                    and setup.plotter.cancel.is_set() and not setup.plotter.fault
                    and not getattr(setup.plotter, 'link_error', '')
                    and setup.plotter.epoch == setup.origin[0]
                    and callable(getattr(setup.plotter, 'read_status', None))
                    and self.camera_frame()[0] is not None)

    def confirm_stopped_at_park(self, setup, mark_stop, settle=STOPPED_RECHECK_S, *,
                                stop_attr='mark_error_stop', require_park=True, label='마킹'):
        """R5-07: after MARK ERR stopped the plotter, re-read it before deciding.

        Recover only when two fresh controller reads show Idle with no limit input,
        pen-up Z and the recorded park XY, and nothing moved between them.
        Otherwise raise, and the caller keeps today's disarm.
        A failed manual command (stop_attr='manual_error_stop') uses the same checks
        without requiring park: the link stays armed but not ready until PLOTTER_PARK.
        """
        plotter = setup.plotter
        first = plotter.read_status(timeout=1.)
        time.sleep(settle)
        second = plotter.read_status(timeout=1.)
        for status in (first, second):
            if status.get('state') != 'Idle':
                raise MotionError(f'{label} ERR 뒤 플로터가 Idle 정지 상태가 아닙니다. 펜과 축을 확인하세요.')
            if require_park:
                if not setup.parked(status):
                    raise MotionError(f'{label} ERR 뒤 펜 올림 Z 또는 대기 XY가 아닙니다. 펜과 원판을 확인하세요.')
            else:
                try:
                    check_status(status, setup.origin[1])
                except MotionError as error:
                    raise MotionError(f'{label} ERR 뒤 리미트 입력 또는 작업 오프셋을 확인하세요. · {error}') from error
        a, b = work_xyz(first), work_xyz(second)
        if a is None or b is None or math.dist(a, b) > .02:
            raise MotionError(f'{label} ERR 뒤 플로터 위치가 바뀌었습니다. 펜과 축을 확인하세요.')
        if not self.permit.is_set() or not self.connected.is_set():
            raise MotionError('R1 연동이 해제되었거나 MQTT 연결이 끊겼습니다.')
        # Compare and release under the same lock stop() takes, so no stop can slip in between.
        with getattr(plotter, 'home_lock', None) or nullcontext():
            if (getattr(plotter, 'stop_count', None) != mark_stop
                    or getattr(plotter, stop_attr, None) != mark_stop):
                raise MotionError(f'{label} ERR 뒤 정지가 다시 요청됐습니다. 작업자 확인 뒤 자동 운전을 켜세요.')
            if plotter.fault or getattr(plotter, 'link_error', '') or plotter.epoch != setup.origin[0]:
                raise MotionError(f'{label} ERR 뒤 플로터 연결 또는 상태가 바뀌었습니다.')
            # An operator stop disarms R1 before it stops the plotter; check permit inside the same lock.
            if (not self.permit.is_set() or not self.connected.is_set() or self.setup is not setup
                    or self.software_stop.locked.is_set()):
                raise MotionError('R1 연동이 해제되었거나 MQTT 연결이 끊겼습니다.')
            # The command's own stop is now proven harmless: the controller is idle and still.
            setattr(plotter, stop_attr, None)
            plotter.cancel.clear()
        return self.read_position(setup) if require_park else second

    def camera_frame(self):
        if not self.setup:
            return None, 0.
        camera = self.setup.camera
        frame, stamp = camera.snapshot(False)
        if camera.error or time.monotonic() - stamp > .65:
            return None, stamp
        return frame, stamp

    def healthy(self):
        setup = self.setup
        return bool(setup and self.permit.is_set() and self.connected.is_set() and not self.software_stop.locked.is_set()
                    and not setup.plotter.fault and not setup.plotter.cancel.is_set()
                    and setup.plotter.epoch == setup.origin[0]
                    and self.camera_frame()[0] is not None)

    def tick(self):
        self.software_stop.tick(self.get_plotter(), partial(self.publish, REPLY),
                                lambda: self.disarm('소프트웨어 운전 정지 · R1 자동 운전 해제', stop=False))
        for _ in range(40):
            try:
                kind, body = self.incoming.get_nowait()
            except queue.Empty:
                break
            if kind == 'online':
                self.online = True
                self.show_state('MQTT 수신 중 · R1 자동 운전 대기')
            elif kind == 'offline':
                self.online = False
                self.disarm('MQTT 끊김 · 재연결 후 R1 자동 운전을 다시 켜세요.')
            elif self.online and self.connected.is_set():
                self.handle(body)
        if self.setup and not self.permit.is_set():
            self.disarm('R1 명령 수신이 중단됐습니다. 상태를 확인하세요.')
        if self.task and self.task[2].done():
            self.finish()
        diagnostic = self.arrival_diagnostic
        if diagnostic is not None and (not diagnostic.active or time.monotonic() >= diagnostic.deadline):
            self.stop_arrival_diagnostic('녹화 시간 종료')
        if not self.photo_messages.empty():
            self.log(self.photo_messages.get_nowait())
        if not self.setup:
            return
        if self.task and self.task[0] in ('recover-stopped', 'recover-manual'):
            # R5-07: the stopped plotter is being re-read. Its own result decides recover or disarm.
            return
        if not self.healthy():
            self.disarm('CAM2 또는 플로터 상태가 바뀌었습니다. R1 자동 운전 해제')
            return
        if self.task and self.task[0] in ('check', 'mark', 'recover', 'manual'):
            return
        self.observe()
        if self.task is None and time.monotonic() - self.last_poll >= POSITION_INTERVAL:
            self.start_poll()

    def start_poll(self):
        self.launch('poll', {}, self.poll_position, self.setup)

    def poll_position(self, setup):
        if not self.away_from_park:
            return self.read_position(setup, False)
        # After a manual HOME or PEN_SET DOWN the plotter is not at park: keep checking it, report not ready.
        status = setup.plotter.query(timeout=1.)
        check_status(status, setup.origin[1])
        return status

    def observe(self):
        frame, stamp = self.camera_frame()
        if frame is None:
            return
        if self.disc_detector is not None and (self.arrival is None or self.arrival.stop_pose is None):
            if stamp <= self.last_detection:
                return
            self.last_submit = stamp
            self.arrival_note('submitted', stamp)
            started = time.monotonic()
            try:
                found, error = self.disc_detector(frame), ''
            except (ValueError, cv2.error) as exc:
                found, error = None, str(exc)
            latest = (stamp, found, (time.monotonic() - started) * 1000, error, 0)
            if self.arrival_diagnostic is not None:
                self.arrival_diagnostic.detected(latest)
        else:
            if stamp - self.last_submit >= .08:
                self.last_submit = stamp
                self.arrival_note('submitted', stamp)
                self.detector.submit(frame, stamp)
            latest = self.detector.latest()
        if not latest or time.monotonic() - latest[0] > .65:
            if latest:
                self.arrival_note('stale_result', latest[0])
            self.last_false = self.aux_empty_at = 0.
            return
        if latest[0] <= self.last_detection:
            return
        self.last_detection, found, _, error, _ = latest
        self.arrival_note('result_used', latest[0])
        if error:
            self.last_false = self.aux_empty_at = 0.
            if self.arrival:
                self.arrival.stop_pose = None
                self.arrival.stop_capture = None
            return
        now = time.monotonic()
        if found is None:
            if not self.last_false:
                self.last_false = now
            if now - self.last_false >= EMPTY_DWELL_S:
                self.aux_empty_at = now
                if self.arrival and self.arrival.last_sent:
                    arrival_id = self.arrival.id
                    if not self.publish(EVENT, {'type': 'AUX_EMPTY', 'arrivalId': arrival_id}):
                        return
                    self.log(f'CAM2 원판 제거 확인 · AUX_EMPTY · {arrival_id}')
                self.arrival = None
                self.outside_calibration = False
            return
        self.last_false = self.aux_empty_at = 0.
        if self.arrival:
            if self.arrival.stop_pose is not None and not isinstance(found, DiscOutline):
                drift = pose_drift_mm(self.arrival.stop_pose, found.pose)
                if drift > .35:
                    self.arrival.stop_pose = None
                    self.arrival.stop_capture = None
                    self.arrival.stop_drift_mm = drift
        else:
            try:
                [center] = transform(found.pose, [(0, 0)])
                self.setup.calibration.project([center])
            except ValueError:
                self.arrival_note('outside_calibration', latest[0])
                if not self.outside_calibration:
                    self.log('CAM2 원판 감지 · 보정 범위 밖 · AUX_AT_MARK 미발행')
                    self.outside_calibration = True
                return
            if self.disc_detector is not None and not self.disc_detector.at_mark(center):
                self.arrival_note('before_disc_stop_boundary', latest[0], center_px=center.tolist())
                return
            self.outside_calibration = False
            self.arrival = Arrival('cam2-' + uuid.uuid4().hex)
            self.arrival_note('inside_calibration', latest[0], arrival_id=self.arrival.id)
        if self.last_position and not self.arrival.attempts and now - self.arrival.last_sent >= 1:
            sent = self.publish(EVENT, {'type': 'AUX_AT_MARK', 'arrivalId': self.arrival.id, 'discNo': None})
            self.arrival_note('AUX_AT_MARK', latest[0], queued=sent, arrival_id=self.arrival.id)
            if sent:
                if not self.arrival.last_sent:
                    self.log(f'CAM2 원판 도착 · {self.arrival.id}')
                self.arrival.last_sent = now
        elif not self.arrival.last_sent:
            self.arrival_note('publish_wait', latest[0], plotter_position_ready=bool(self.last_position),
                              arrival_id=self.arrival.id)

    def aux_occupied(self, healthy):
        """R1-41: true = a disc is seen (or not yet confirmed removed), false = empty confirmed
        continuously and recently, null = unknown (before first detection, detection error,
        expired view, unhealthy CAM2). Never guess false."""
        if not healthy:
            return None
        if self.arrival is not None:
            return True
        if self.aux_empty_at and time.monotonic() - self.aux_empty_at <= AUX_EMPTY_FRESH_S:
            return False
        return None

    def handle(self, body):
        cmd_id, action = body.get('cmdId'), body.get('cmd')
        if not valid_id(cmd_id):
            return
        if self.software_stop.offer(body):
            return
        active = self.task and self.task[0] in ('mark', 'manual')
        if action == 'STATE?':
            stop_state = self.software_stop.snapshot(self.get_plotter())
            healthy = not stop_state['stopLocked'] and self.healthy()
            idle_parked = bool(healthy and not active and self.last_position
                               and time.monotonic() - self.last_poll <= 2.5)
            self.publish(REPLY, {'cmdId': cmd_id, 'healthy': healthy, 'ready': idle_parked,
                                 **self.applied_recipe,
                                 **stop_state,
                                 'acceptsMark': idle_parked and self.applied_recipe['lotNo'] is not None and
                                 not (self.task and self.task[0] == 'check') and
                                 bool(self.arrival and self.arrival.stop_pose is not None
                                                                    and time.monotonic() <= self.arrival.stop_until),
                                 'activeCmdId': self.task[1]['cmdId'] if active else None, 'penClear': idle_parked,
                                 # R1-41: current CAM2 occupancy so R1 can use a fresh observation after its restart.
                                 # null when CAM2 is not healthy (no fresh frame), never a guess.
                                 'auxOccupied': self.aux_occupied(healthy),
                                 'auxArrivalId': self.arrival.id if healthy and self.arrival else None,
                                 'loadPositionClear': bool(idle_parked and self.setup.plotter.simulated
                                                           and not self.arrival and self.last_false
                                                           and time.monotonic() - self.last_false >= EMPTY_DWELL_S)})
        elif self.software_stop.locked.is_set():
            if action == 'CHECK_DISC_STOP':
                self.stop_reply(body, False, 'STOP_LOCKED')
            elif action == 'MARK':
                self.error(body, 'STOP_LOCKED')
            elif action == 'APPLY_RECIPE':
                self.publish(REPLY, {'cmdId': cmd_id, 'status': 'ERR', 'reason': 'STOP_LOCKED'})
            elif action in MANUAL_COMMANDS:
                self.manual_error(cmd_id, action, 'STOP_LOCKED')
        elif action == 'CHECK_DISC_STOP':
            self.check_stop(body)
        elif action == 'MARK':
            self.accept_mark(body)
        elif action == 'APPLY_RECIPE':
            self.handle_recipe(cmd_id, body)
        elif action in MANUAL_COMMANDS:
            self.accept_manual(body)

    def handle_recipe(self, cmd_id, body):
        try:
            signature = json.dumps(body, sort_keys=True, allow_nan=False)
        except (ValueError, RecursionError):
            self.publish(REPLY, {'cmdId': cmd_id, 'status': 'ERR', 'reason': 'INVALID_RECIPE'})
            return
        previous = self.recipe_replies.get(cmd_id)
        if previous is None:
            reply = self.apply_recipe(cmd_id, body)
            self.recipe_replies[cmd_id] = (signature, reply)
        elif signature == previous[0]:
            reply = previous[1]
        else:
            reply = {'cmdId': cmd_id, 'status': 'ERR', 'reason': 'CMD_ID_CONFLICT'}
        self.publish(REPLY, reply)
        detail = reply.get('reason') or reply['lotNo']
        self.log(f"응답 · APPLY_RECIPE {reply['status']} · {cmd_id} · {detail}")

    def apply_recipe(self, cmd_id, body):
        identity = {key: body.get(key) for key in ('lotNo', 'recipeId', 'recipeVersion')}
        params = body.get('params')
        if (not valid_id(identity['lotNo']) or
                any(type(identity[key]) is not int or not 0 < identity[key] <= 2_147_483_647
                    for key in ('recipeId', 'recipeVersion')) or not isinstance(params, dict)):
            reason = 'INVALID_RECIPE'
        elif params.get('marking') != MARKING_MODE:
            reason = 'UNSUPPORTED_MARKING'
        elif self.arrival is not None or (self.task and self.task[0] in ('check', 'mark')):
            reason = 'ZONE_BUSY'
        elif not self.available():
            reason = 'PLOTTER_NOT_READY'
        else:
            reason = self.recipe_zone_error()
            if reason is None:
                self.applied_recipe = identity
                return {'cmdId': cmd_id, 'status': 'DONE', **identity}
        return {'cmdId': cmd_id, 'status': 'ERR', 'reason': reason}

    def recipe_zone_error(self):
        # MQTT commands are drained before observe() handles pending camera results.
        frame, stamp = self.camera_frame()
        if frame is None:
            return 'ZONE_UNCONFIRMED'
        try:
            if ((self.disc_detector is not None and self.disc_detector(frame) is not None)
                    or (self.setup and detect_near_calibration(frame, self.setup.calibration) is not None)
                    or detect(frame) is not None):
                return 'ZONE_BUSY'
        except Exception:
            return 'ZONE_UNCONFIRMED'

        latest = self.detector.latest() if self.detector else None
        now = time.monotonic()
        if latest and now - latest[0] <= .65 and latest[1] is not None:
            return 'ZONE_BUSY'
        if now - stamp > .65 or self.camera_frame()[0] is None:
            return 'ZONE_UNCONFIRMED'
        return None

    # R1 manual inspection (docs/협의/2026-11-24_수동점검/회신_R5.md) -------------------------
    def manual_error(self, cmd_id, action, reason):
        self.publish(REPLY, {'cmdId': cmd_id, 'status': 'ERR', 'reason': reason})
        self.log(f'ERR · {action} · {cmd_id} · {reason}')

    def accept_manual(self, body):
        cmd_id, action = body['cmdId'], body['cmd']
        args = body.get('args')
        target = args.get('target') if isinstance(args, dict) else None
        if action == 'PEN_SET' and target not in ('UP', 'DOWN'):
            self.manual_error(cmd_id, action, 'INVALID_TARGET')
            return
        signature = json.dumps([action, target if action == 'PEN_SET' else None])
        if self.db is None:
            self.manual_error(cmd_id, action, 'PLOTTER_NOT_READY')
            return
        try:
            row = self.db.execute('SELECT request, result FROM jobs WHERE id = ?', (cmd_id,)).fetchone()
        except sqlite3.Error as error:
            self.manual_error(cmd_id, action, f'수동 명령 기록을 확인하지 못했습니다 · {error}')
            return
        if row:
            self.replay_manual(cmd_id, action, signature, row)
            return
        setup = self.setup
        if self.task and self.task[0] in BUSY_TASKS:
            reason = 'BUSY'
        elif setup is None or not self.healthy():
            reason = 'PLOTTER_NOT_READY'
        elif action == 'PLOTTER_TEST_DOT' and setup.test_dot is None:
            reason = 'TEST_DOT_NOT_CONFIGURED'
        else:
            reason = None
        if reason:
            self.manual_error(cmd_id, action, reason)
            return
        try:
            with self.db:
                self.db.execute('INSERT INTO jobs VALUES (?, ?, NULL)', (cmd_id, signature))
        except sqlite3.Error as error:
            self.manual_error(cmd_id, action, f'수동 명령을 기록하지 못했습니다 · {error}')
            return
        if not self.publish(REPLY, {'cmdId': cmd_id, 'status': 'ACK'}):
            self.complete(body, [(REPLY, {'cmdId': cmd_id, 'status': 'ERR',
                                          'reason': 'MQTT 접수 응답을 보내지 못했습니다.'})])
            return
        # Not ready while the plotter moves; STATE? judges ready/penClear again after it ends.
        self.last_position = None
        self.manual_elapsed = None
        self.log(f'수신 · {action}' + (f' {target}' if target else '') + f' · {cmd_id}')
        self.show_state(f'R1 수동 점검 · {action} 진행 중')
        self.launch('manual', body, self.run_manual, setup, action, target)

    def replay_manual(self, cmd_id, action, signature, row):
        if signature != row[0]:
            self.manual_error(cmd_id, action, 'CMD_ID_CONFLICT')
            return
        if row[1]:
            for topic, message in json.loads(row[1]):
                self.publish(topic, message)
        elif self.task and self.task[0] == 'manual' and self.task[1]['cmdId'] == cmd_id:
            self.publish(REPLY, {'cmdId': cmd_id, 'status': 'ACK'})
        else:
            self.manual_error(cmd_id, action, '이전 실행 결과를 확인할 수 없습니다. 플로터와 펜을 확인하세요.')
        self.log(f'중복 {action} · 이전 응답 사용 · {cmd_id}')

    def run_manual(self, setup, action, target):
        self.guard()
        plotter = setup.plotter
        started = time.monotonic()
        stops_before = getattr(plotter, 'stop_count', 0)
        moving = False
        try:
            if action == 'PLOTTER_HOME':
                status = plotter.home_xyz()
                check_status(status, setup.origin[1])
                return status
            with ready_session(plotter, setup.origin) as (_, (_, wco)):
                limits = plotter.servo_z_range()
                if not all(limits[0] <= z + wco[2] <= limits[1] for z in (setup.up, setup.down)):
                    raise MotionError('기록한 Z가 서보 범위를 벗어났습니다.')
                self.guard()
                moving = True
                if action == 'PEN_SET':
                    return move_z(plotter, setup.up if target == 'UP' else setup.down, wco)
                move_z(plotter, setup.up, wco)
                if action == 'PLOTTER_TEST_DOT':
                    dot = [float(value) for value in setup.test_dot]
                    above_point(plotter, dot, setup.up, setup.feed, wco)
                    self.guard()
                    move_z(plotter, setup.down, wco, expected_position=(dot, setup.up))
                    move_z(plotter, setup.up, wco)
                    self.guard()
                status = above_point(plotter, setup.park, setup.up, setup.feed, wco)
                if not setup.parked(status):
                    raise MotionError('대기 XY와 펜 올림 Z 도착을 확인하지 못했습니다.')
                return status
        except Exception:
            if action == 'PLOTTER_HOME':
                # home_xyz stops the controller itself when homing fails; remember that stop.
                if plotter.cancel.is_set() and getattr(plotter, 'stop_count', 0) == stops_before + 1:
                    plotter.manual_error_stop = plotter.stop_count
            elif moving and not plotter.cancel.is_set():
                plotter.manual_error_stop = plotter.stop()
            raise
        finally:
            self.manual_elapsed = time.monotonic() - started

    def log_manual_time(self, body):
        elapsed = getattr(self, 'manual_elapsed', None)
        if body.get('cmd') == 'PLOTTER_HOME' and elapsed is not None:
            over = ' · 초과' if elapsed >= R1_MANUAL_LIMIT_S else ''
            self.log(f'원점 복귀 소요 {elapsed:.1f}초 · R1 제한 {R1_MANUAL_LIMIT_S:.0f}초{over} · {body["cmdId"]}')

    def note_position(self, status):
        """Record a controller read: ready only when it is at park with the pen up."""
        try:
            parked = self.setup.parked(status)
        except MotionError:
            parked = False
        self.away_from_park = not parked
        self.last_position = status if parked else None
        self.last_poll = time.monotonic()
        self.position(status)

    def finish_manual(self, body, status):
        self.log_manual_time(body)
        if self.setup:
            self.note_position(status)
        self.complete(body, [(REPLY, {'cmdId': body['cmdId'], 'status': 'DONE'})])
        if self.setup:
            self.show_state('R1 수동 점검 완료 · ' + ('대기 위치 아님 · 대기 복귀 전까지 R1 준비 아님'
                                                   if self.away_from_park else '대기 위치'))

    def stopped_by_manual_error(self, error):
        setup = self.setup
        plotter = setup.plotter if setup else None
        manual_stop = getattr(plotter, 'manual_error_stop', None)
        return bool(setup and not isinstance(error, Cancelled)
                    and manual_stop is not None and manual_stop == getattr(plotter, 'stop_count', None)
                    and self.permit.is_set() and self.connected.is_set() and not self.software_stop.locked.is_set()
                    and plotter.cancel.is_set() and not plotter.fault
                    and not getattr(plotter, 'link_error', '')
                    and plotter.epoch == setup.origin[0]
                    and callable(getattr(plotter, 'read_status', None)))

    def finish_manual_error(self, body, error):
        self.log_manual_time(body)
        self.away_from_park = True
        self.last_position = None
        self.complete(body, [(REPLY, {'cmdId': body['cmdId'], 'status': 'ERR',
                                      'reason': str(error) or type(error).__name__})])
        if not self.setup:
            return
        # A manual failure keeps the R1 link (R5-07 style): re-read a plotter this command stopped.
        if self.stopped_by_manual_error(error):
            self.show_state('수동 점검 ERR · 플로터 정지 · 상태 재조회 중')
            self.launch('recover-manual', {}, partial(self.confirm_stopped_at_park, stop_attr='manual_error_stop',
                                                      require_park=False, label='수동 동작'),
                        self.setup, self.setup.plotter.manual_error_stop)
        elif not self.setup.plotter.cancel.is_set():
            self.show_state('수동 점검 ERR · R1 연동 유지 · 플로터 상태를 확인하세요.')
            self.start_poll()

    def check_stop(self, body):
        request_time = time.monotonic()
        self.arrival_note('CHECK_DISC_STOP', arrival_id=body.get('arrivalId'))
        arrival = self.arrival
        if not arrival or not arrival.last_sent or body.get('arrivalId') != arrival.id:
            self.stop_reply(body, False, '카메라 도착 ID 또는 준비 상태를 확인하세요.')
            return
        if self.task and self.task[0] == 'check' and self.task[1]['cmdId'] == body['cmdId']:
            return
        before_clamp = self.disc_detector is not None and not body['cmdId'].endswith(CLAMPED_STOP_SUFFIX)
        if (self.healthy() and arrival.stop_id == body['cmdId'] and (before_clamp or arrival.stop_pose is not None)
                and time.monotonic() <= arrival.stop_until):
            self.stop_reply(body, True)
            return
        if not self.available():
            self.stop_reply(body, False, '플로터 대기 상태를 확인하세요.')
            return
        arrival.stop_pose = None
        arrival.stop_capture = None
        arrival.stop_id = None
        arrival.stop_drift_mm = None
        self.last_false = 0.
        self.log(f"수신 · CHECK_DISC_STOP · {arrival.id}")
        # R1 gives the post-clamp check its own command ID for the same arrival.
        min_stable_s = CLAMPED_STOP_STABLE_S if body['cmdId'].endswith(CLAMPED_STOP_SUFFIX) else 0.
        self.launch('check', body, self.check_position_and_stop, self.setup, request_time, min_stable_s)

    def check_position_and_stop(self, setup, request_time, min_stable_s=0.):
        self.guard()
        if not min_stable_s:
            status = self.read_position(setup)
            status_stamp = time.monotonic()
        deadline = (request_time if min_stable_s else time.monotonic()) + STOP_CHECK_TIMEOUT_S
        disc_detector = self.disc_detector
        if disc_detector is not None and not min_stable_s:
            def detector(frame):
                found = disc_detector(frame)
                return found if found is not None and disc_detector.inside(found.pose[:2, 2]) else None
        else:
            detector = partial(detect_near_calibration, calibration=setup.calibration)
        try:
            capture = stable_capture(setup.camera, timeout=deadline - time.monotonic(), stop=setup.plotter.cancel,
                                     newer_than=request_time, detector=detector, min_stable_s=min_stable_s)
        except MotionError as error:
            if disc_detector is not None and not min_stable_s:
                raise MotionError(f'원판 외곽의 정지 상태를 확인하지 못했습니다. · {error}') from error
            raise
        if min_stable_s:
            # Refresh park status before R1 is allowed to send MARK.
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise MotionError('고정부 닫힘 이후 원판 정지 확인 시간을 초과했습니다.')
            status = self.read_position(setup, verify_configuration=False, timeout=min(1., remaining))
            status_stamp = time.monotonic()
        return capture, status, status_stamp, deadline if min_stable_s else None

    def stop_reply(self, body, stopped, reason=''):
        arrival_id = body.get('arrivalId')
        self.publish(REPLY, {'cmdId': body['cmdId'], 'type': 'AUX_DISC_STOPPED',
                             'arrivalId': arrival_id if valid_id(arrival_id) else None,
                             'stopped': stopped, 'reason': reason})
        self.log('CAM2 원판 정지 확인' if stopped else f'CAM2 정지 미확인 · {reason}')

    def available(self):
        return (self.healthy() and self.last_position and time.monotonic() - self.last_poll <= 2.5
                and (self.task is None or self.task[0] == 'poll'))

    def accept_mark(self, body):
        cmd_id = body['cmdId']
        arrival = self.arrival
        try:
            points = mark_points(body)
            if not valid_id(body.get('arrivalId')):
                raise ValueError('arrivalId가 필요합니다.')
            signature = json.dumps([body['arrivalId'], body.get('discNo'), points, MARKING_MODE],
                                   sort_keys=True, allow_nan=False)
            row = self.db.execute('SELECT request, result FROM jobs WHERE id = ?', (cmd_id,)).fetchone()
            if row:
                self.replay(cmd_id, signature, row)
                return
            if self.applied_recipe['lotNo'] is None:
                raise MotionError('CIRCLE 레시피 적용을 확인하세요.')
            if arrival and body['arrivalId'] == arrival.id and arrival.stop_drift_mm is not None:
                raise MotionError(f'원판이 이동했습니다. 기준점 이동 {arrival.stop_drift_mm:.3f} mm '
                                  '(허용 0.35 mm 초과).')
            if (not self.available() or not arrival or body['arrivalId'] != arrival.id
                    or arrival.stop_pose is None or time.monotonic() > arrival.stop_until):
                raise MotionError('같은 원판의 도착과 CAM2 정지 확인이 필요합니다.')
            if arrival.attempts and (arrival.attempts != 1 or arrival.missing != points or
                                     arrival.disc != body.get('discNo')):
                raise MotionError('새 작업 ID 재요청은 같은 원판의 MISSING 다이에 한 번만 가능합니다.')
            with self.db:
                self.db.execute('INSERT INTO jobs VALUES (?, ?, NULL)', (cmd_id, signature))
        except (ValueError, MotionError, sqlite3.Error) as error:
            self.error(body, str(error))
            return
        if not self.publish(REPLY, {'cmdId': cmd_id, 'status': 'ACK'}):
            self.complete(body, self.error_messages(body, 'MQTT 접수 응답을 보내지 못했습니다.'))
            return
        arrival.attempts += 1
        self.last_false = 0.
        arrival.requested = points
        arrival.disc = body.get('discNo')
        targets = ', '.join(f'{die} ({x:.3f}, {y:.3f})' for die, (x, y) in points.items())
        self.log(f'수신 · MARK · 원판 {arrival.disc} · {targets} mm · {cmd_id}')
        fixed_coordinates = bool(arrival.stop_id and arrival.stop_id.endswith(CLAMPED_STOP_SUFFIX))
        self.launch('mark', body, self.run_mark, self.setup, arrival.stop_pose, points, body,
                    fixed_coordinates, arrival.stop_capture)

    def replay(self, cmd_id, signature, row):
        if signature != row[0]:
            self.error({'cmdId': cmd_id}, '같은 cmdId의 작업 내용이 바뀌었습니다.')
            return
        if row[1]:
            for topic, message in json.loads(row[1]):
                self.publish(topic, message)
        elif self.task and self.task[0] == 'mark' and self.task[1]['cmdId'] == cmd_id:
            self.publish(REPLY, {'cmdId': cmd_id, 'status': 'ACK'})
        else:
            self.error({'cmdId': cmd_id}, '이전 실행 결과를 확인할 수 없습니다. 원판과 펜을 확인하세요.')
        self.log(f'중복 MARK · 이전 응답 사용 · {cmd_id}')

    def run_mark(self, setup, stop_pose, points, body=None, fixed_coordinates=False, stop_capture=None):
        self.guard()
        self.read_position(setup)
        detector = partial(detect_near_calibration, calibration=setup.calibration)

        def record_drift(frame, stamp, detection, drift):
            if self.photo_root is None or body is None or stop_capture is None:
                return
            try:
                self.photo_worker.submit(self.save_drift_evidence, body, setup.plotter.simulated,
                                         stop_capture, (frame, stamp, detection), drift)
            except RuntimeError as error:
                self.photo_messages.put(f"CAM2 오류 영상 저장 실패 · {body['cmdId']} · {error}")

        frame, _, detection = stable_capture(setup.camera, reference=stop_pose, stop=setup.plotter.cancel,
                                              newer_than=time.monotonic(), detector=detector,
                                              on_reference_drift=record_drift)
        self.guard()

        def guard_marking():
            self.guard()
            if self.camera_frame()[0] is None:
                raise MotionError('CAM2 오류 또는 최신 영상 없음으로 R1 마킹을 중단했습니다.')
            if not setup.calibration.usable(setup.camera.binding(), setup.origin[1]):
                raise MotionError('카메라 보정 상태가 바뀌어 R1 마킹을 중단했습니다.')

        pictures = {}

        def record_frame(name, image, targets=()):
            rings = ()
            if targets:
                try:
                    rings = work_ring_pixels(setup.calibration, targets)
                except (ValueError, np.linalg.LinAlgError) as error:
                    self.photo_messages.put(f"예정 원 표시 실패 · {body['cmdId']} · {error}")
                    return
                self.planned_rings = rings
            pictures[name] = (image, rings)

        try:
            return mark_detected(
                setup.camera, setup.plotter, setup.calibration, setup.park, setup.up, setup.down,
                setup.origin, setup.feed, self.progress, frame, detection, points,
                interlock=guard_marking, verify_before_approach=True,
                record_frame=record_frame if body is not None else None,
                outside_margin_mm=MARK_OUTSIDE_MARGIN_MM, fixed_coordinates=fixed_coordinates,
            )
        finally:
            if pictures and self.photo_root is not None:
                self.photo_worker.submit(self.save_mark_photos, body, pictures, setup.plotter.simulated)

    def evidence_path(self, body, simulated):
        now = datetime.now()
        disc = body.get('discNo')
        disc_label = str(disc) if type(disc) is int else 'unknown'
        mode = 'virtual' if simulated else 'field'
        return self.photo_root / mode / now.strftime('%Y-%m-%d') / (
            now.strftime('%H%M%S') + f'_disc-{disc_label}_{uuid.uuid4().hex[:8]}'
        )

    def save_drift_evidence(self, body, simulated, stop_capture, failure_capture, drift):
        path = self.evidence_path(body, simulated)
        captures = {'stop': stop_capture, 'failure': failure_capture}
        diagnostic = {
            'cmdId': body['cmdId'], 'arrivalId': body['arrivalId'], 'discNo': body.get('discNo'),
            'stage': 'pre_mark', 'driftMm': drift, 'limitMm': REFERENCE_DRIFT_LIMIT_MM,
        }
        try:
            path.parent.mkdir(parents=True, exist_ok=True)
            with TemporaryDirectory(dir=path.parent, prefix='.cam2-diagnostic-') as staging:
                pending = Path(staging) / 'evidence'
                pending.mkdir()
                for name, (frame, stamp, detection) in captures.items():
                    write_image(pending / f'{name}.png', frame)
                    diagnostic[name] = {
                        'capturedMonotonicS': stamp, 'fiducialsPx': detection.fiducials.tolist(),
                        'pose': detection.pose.tolist(), 'score': float(detection.score),
                    }
                (pending / 'diagnostic.json').write_text(
                    json.dumps(diagnostic, ensure_ascii=False, allow_nan=False, indent=2), encoding='utf-8',
                )
                pending.rename(path)
        except (OSError, RuntimeError, cv2.error, ValueError) as error:
            self.photo_messages.put(f"CAM2 오류 영상 저장 실패 · {body['cmdId']} · {error}")
            return
        self.photo_messages.put(f"CAM2 오류 영상 저장 · {body['cmdId']} · {path}")

    def save_mark_photos(self, body, pictures, simulated):
        path = self.evidence_path(body, simulated)
        try:
            path.mkdir(parents=True)
            for name, (frame, rings) in pictures.items():
                if rings:
                    frame = frame.copy()
                    draw_planned_rings(frame, rings)
                write_image(path / f'{name}.png', frame)
        except (OSError, RuntimeError, cv2.error) as error:
            self.photo_messages.put(f"마킹 사진 저장 실패 · {body['cmdId']} · {error}")
            return
        detail = '예정 원·복귀 사진' if pictures.keys() == {'planned', 'after'} else ' · '.join(pictures)
        self.photo_messages.put(f"마킹 사진 저장 · {body['cmdId']} · {detail} · {path}")

    def finish(self):
        action, body, future = self.task
        self.task = None
        if action == 'mark':
            self.planned_rings = ()
            self.last_detection = max(self.last_detection, time.monotonic())
        try:
            result = future.result()
        except Exception as error:
            if action == 'check':
                self.stop_reply(body, False, str(error))
            elif action == 'manual':
                self.finish_manual_error(body, error)
            elif action == 'mark':
                self.last_position = None
                if self.arrival:
                    self.arrival.stop_pose = None
                    self.arrival.stop_capture = None
                    self.arrival.missing = None
                self.complete(body, self.error_messages(body, str(error)))
                if self.healthy():
                    self.launch('recover', {}, self.read_position, self.setup)
                elif self.stopped_by_mark_error(error):
                    self.show_state('마킹 ERR · 플로터 정지 · 펜 올림과 대기 위치 재조회 중')
                    self.launch('recover-stopped', {}, self.confirm_stopped_at_park, self.setup,
                                self.setup.plotter.mark_error_stop)
                else:
                    self.disarm('R1 마킹 중단 · 펜과 원판 상태를 확인하세요.')
            elif self.setup:
                self.disarm(str(error))
            return
        if action == 'recover-stopped':
            action = 'recover'
        if action == 'recover-manual':
            if self.setup:
                self.note_position(result)
                self.show_state('수동 점검 ERR 뒤 정지 확인 · R1 연동 유지'
                                + (' · 대기 복귀 전까지 R1 준비 아님' if self.away_from_park else ''))
        elif action == 'manual':
            self.finish_manual(body, result)
        elif action in ('poll', 'recover') and self.setup and self.away_from_park:
            self.note_position(result)
        elif action in ('poll', 'recover'):
            if self.setup:
                first = self.last_position is None
                self.last_position, self.last_poll = result, time.monotonic()
                self.position(result)
                if action == 'recover':
                    self.show_state('마킹 ERR · 펜 올림과 대기 위치 재확인 · R1 상태 보고 유지')
                elif first:
                    self.show_state('R1 자동 운전 중 · 원판 도착 대기')
        elif action == 'check':
            (frame, stamp, detection), status, status_stamp, deadline = result
            if deadline is not None and time.monotonic() >= deadline:
                self.stop_reply(body, False, '고정부 닫힘 이후 원판 정지 확인 시간을 초과했습니다.')
            elif self.healthy() and self.arrival and body.get('arrivalId') == self.arrival.id:
                self.last_position, self.last_poll = status, status_stamp
                outline = isinstance(detection, DiscOutline)
                if not outline:
                    self.arrival.stop_pose = detection.pose
                    self.arrival.stop_capture = (frame, stamp, detection)
                self.arrival.stop_until = stamp + STOP_LEASE
                self.arrival.stop_id = body['cmdId']
                self.last_detection = max(self.last_detection, stamp)
                self.arrival_note('stop_confirmed', stamp, arrival_id=self.arrival.id,
                                  detection_kind='outline' if outline else 'fiducials',
                                  center_px=detection.pose[:2, 2].tolist())
                self.stop_reply(body, True)
            else:
                self.stop_reply(body, False, '연결 또는 도착 정보가 바뀌었습니다.')
        else:
            self.finish_mark(body, result)

    def finish_mark(self, body, result):
        cmd_id = body['cmdId']
        try:
            parked = self.healthy() and self.setup.parked(result.status)
        except MotionError:
            parked = False
        if not parked:
            self.complete(body, self.error_messages(body, '복귀 시 장치 상태를 확인할 수 없습니다.'))
            self.disarm('R1 마킹 확인 중단 · 펜과 대기 위치를 확인하세요.')
            return
        self.last_position, self.last_poll = result.status, time.monotonic()
        self.position(result.status)
        checks = {row['die']: row['result'] for row in (result.checks or [])}
        results = [{'die': die, 'result': checks.get(die, 'UNKNOWN')} for die in result.dies]
        if result.reason:
            self.log(f'CAM2 마킹 검증 실패 · {cmd_id} · {result.reason}')
        for check in result.checks or []:
            if check['result'] != 'OK':
                self.log(f"CAM2 마킹 검증 · {cmd_id} · {check['die']} {check['result']} · {check['reason']}")
        self.arrival.missing = {die: self.arrival.requested[die] for die in result.dies
                                if checks.get(die) == 'MISSING'}
        if self.arrival.stop_pose is not None and result.checks:
            self.arrival.stop_until = time.monotonic() + STOP_LEASE
        self.complete(body, [
            (REPLY, {'cmdId': cmd_id, 'status': 'DONE'}),
            (EVENT, {'cmdId': cmd_id, 'type': 'MARK_VERIFIED', 'results': results}),
            (EVENT, {'cmdId': cmd_id, 'type': 'PEN_CLEAR', 'basis': 'VERIFIED_SEQUENCE'}),
        ])
        self.show_state('대기 위치 복귀 · ' + ', '.join(f"{row['die']} {row['result']}" for row in results))

    def error_messages(self, body, reason):
        return [(REPLY, {'cmdId': body['cmdId'], 'status': 'ERR', 'reason': reason, 'penClear': False})]

    def error(self, body, reason):
        for topic, message in self.error_messages(body, reason):
            self.publish(topic, message)
        self.log(f"ERR · {body['cmdId']} · {reason}")

    def complete(self, body, messages):
        try:
            with self.db:
                self.db.execute('UPDATE jobs SET result = ? WHERE id = ?',
                                (json.dumps(messages, ensure_ascii=False), body['cmdId']))
        except sqlite3.Error as error:
            self.error(body, f'마킹 결과를 저장하지 못했습니다 · {error}')
            self.disarm('마킹 결과 기록 실패 · 원판과 펜을 확인하세요.')
            return
        for topic, message in messages:
            self.publish(topic, message)
            self.log('응답 · ' + message.get('type', message.get('status', '')) +
                     f" · {body['cmdId']}" + (f" · {message['reason']}" if 'reason' in message else ''))
