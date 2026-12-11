"""Run the packaged R1 control tab against a loopback MQTT broker and virtual devices."""
import json
import queue
import socket
import subprocess
import time
import uuid
from unittest.mock import patch

import cv2
import numpy as np
from paho.mqtt import client as mqtt
from PySide6.QtWidgets import QMessageBox

from align_test import AlignmentWindow, POINTS
from r1_link import COMMAND, EVENT, REPLY, STOP_LEASE
from r5.geometry import FIDS, transform
from r5.plotter import Cancelled
from r5.vision import detect_near_calibration, pose_drift_mm


def run(app, folder, broker, *, mark_x_offset_mm=0., disc_entry_inset_px=None):
    folder = folder.resolve()
    folder.mkdir(parents=True, exist_ok=True)
    with socket.socket() as sock:
        sock.bind(('127.0.0.1', 0))
        port = sock.getsockname()[1]
    process = subprocess.Popen([str(broker.resolve()), str(port)], stdin=subprocess.PIPE,
                               stdout=subprocess.PIPE, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    window = AlignmentWindow(folder / 'camera_settings.json', mark_x_offset_mm=mark_x_offset_mm,
                             disc_entry_inset_px=disc_entry_inset_px)
    outline_mode = disc_entry_inset_px is not None
    window.show()
    previous_photos = set(window.r1.photo_root.glob('virtual/*/*/planned.png'))
    previous_diagnostics = set(window.r1.photo_root.glob('virtual/*/*/diagnostic.json'))
    incoming = queue.Queue()
    peer = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id='r1-smoke-' + uuid.uuid4().hex[:12])
    peer.on_connect = lambda client, *_: client.subscribe([(REPLY, 1), (EVENT, 1)])
    peer.on_message = lambda _client, _userdata, msg: incoming.put(json.loads(msg.payload))
    received = []

    def wait(condition, reason):
        deadline = time.monotonic() + 14
        while time.monotonic() < deadline:
            app.processEvents()
            while not incoming.empty():
                received.append(incoming.get_nowait())
            if condition():
                return
            time.sleep(.02)
        raise AssertionError(f'{reason}\n{window.status.text()}\n{window.r1_log.toPlainText()}\n{received[-12:]}')

    prefix = uuid.uuid4().hex

    def send(command, name, **fields):
        command_id = f'{prefix}-{name}'
        peer.publish(COMMAND, json.dumps(dict(cmd=command, cmdId=command_id, **fields)), qos=1)
        return command_id

    def find(command_id, **fields):
        return next((item for item in reversed(received) if item.get('cmdId') == command_id
                     and all(item.get(key) == value for key, value in fields.items())), None)

    def expect(command_id, **fields):
        wait(lambda: find(command_id, **fields), f'{command_id} {fields}')
        return find(command_id, **fields)

    try:
        peer.connect_async('127.0.0.1', port)
        peer.loop_start()
        window.camera_button.click()
        wait(lambda: window.camera and window.camera.binding()['width'] > 0, 'CAM2 connected')
        window.plotter_button.click()
        wait(lambda: window.plotter is not None, 'Plotter connected')
        window.measure.click()
        wait(lambda: window.reference is not None and not window.busy, 'Reference measured')
        window.origin = (window.plotter.epoch, [0., 0., 0.])
        window.work = {row: (25. + x, 83. + y) for row, (x, y) in enumerate(POINTS.values())}
        window.park = tuple(window.plotter.xy)
        window.heights = {'up': 0., 'down': -.4}
        window.height_origin = window.park_origin = window.origin
        window.refresh()
        window.save_profile_button.click()
        wait(lambda: window.profile_path().is_file() and not window.busy, 'Saved alignment')
        window.virtual_wafer.click()
        hidden_at = time.monotonic()
        wait(lambda: window.camera.snapshot(False)[1] > hidden_at + .15, 'Empty camera view')
        window.load_profile_button.click()
        wait(lambda: not window.busy and '불러오기 완료' in window.status.text(), 'Loaded with empty station')
        window.mqtt_port.setValue(port)
        window.mqtt_button.click()
        wait(lambda: window.r1.online, 'MQTT subscribed')
        unapplied = dict(lotNo=None, recipeId=None, recipeVersion=None)
        state = expect(send('STATE?', 'unapplied'), ready=False, penClear=False)
        assert all(state[key] is None for key in unapplied)
        recipe = dict(lotNo='L-TEST32', recipeId=3, recipeVersion=1, params={'marking': 'CIRCLE'})
        identity = {key: recipe[key] for key in unapplied}
        expect(send('APPLY_RECIPE', 'unarmed', **recipe), status='ERR', reason='PLOTTER_NOT_READY')
        window.feed.setValue(600)
        window.r1_button.click()
        wait(window.r1.available, 'Ready before wafer arrival')
        expect(send('APPLY_RECIPE', 'recipe', **recipe), status='DONE', **identity)
        expect(send('STATE?', 'applied'), ready=True, penClear=True, **identity)
        expect(send('APPLY_RECIPE', 'unsupported', **{**recipe, 'params': {'marking': 'DOT'}}),
               status='ERR', reason='UNSUPPORTED_MARKING')
        expect(send('APPLY_RECIPE', 'recipe', **{**recipe, 'recipeVersion': 2}),
               status='ERR', reason='CMD_ID_CONFLICT')
        expect(send('STATE?', 'rejected-recipe'), **identity)
        assert not window.plotter.commands and not any(item.get('type') == 'AUX_AT_MARK' for item in received)
        window.arrival_diagnostic_button.click()
        diagnostic = window.r1.arrival_diagnostic
        assert diagnostic is not None and window.arrival_diagnostic_button.text() == '도착 진단 저장'
        wait(lambda: diagnostic.folder.is_dir(), 'Arrival diagnostic started')
        capture_started = time.monotonic()
        wait(lambda: window.camera.snapshot(False)[1] > capture_started + .25, 'Recorded the empty belt')
        assert not window.plotter.commands and not any(item.get('type') == 'AUX_AT_MARK' for item in received)
        with patch.object(window.r1, 'observe'):
            window.virtual_wafer.click()
            shown_at = time.monotonic()
            wait(lambda: window.camera.snapshot(False)[1] > shown_at + .15, 'Occupied camera frame')
            frame, stamp = window.camera.snapshot(False)
            window.r1.detector.submit(frame, stamp)
            wait(lambda: (latest := window.r1.detector.latest()) and latest[0] == stamp and latest[1] is not None,
                 'Occupied result pending')
            assert window.r1.arrival is None
            expect(send('APPLY_RECIPE', 'occupied-before-observe',
                        **{**recipe, 'lotNo': 'L-OTHER', 'recipeVersion': 2}),
                   status='ERR', reason='ZONE_BUSY')
            expect(send('STATE?', 'occupied-recipe-unchanged'), **identity)
            assert not window.plotter.commands
        wait(lambda: any(item.get('type') == 'AUX_AT_MARK' for item in received), 'Arrival observed')
        arrival = next(item['arrivalId'] for item in received if item.get('type') == 'AUX_AT_MARK')
        expect(send('APPLY_RECIPE', 'occupied', **{**recipe, 'lotNo': 'L-OTHER'}),
               status='ERR', reason='ZONE_BUSY')
        command = dict(arrivalId=arrival, discNo=6, markFrame='sticker-v0.2',
                       targets=[{'die': 'D1', 'markMm': {'x': -5.25, 'y': 5.25}}])
        expect(send('MARK', 'before-stop', **command), status='ERR')
        expect(send('CHECK_DISC_STOP', 'wrong-arrival', arrivalId='another-one'), stopped=False)
        assert not window.plotter.commands
        expect(send('CHECK_DISC_STOP', 'disc-stop', arrivalId=arrival), stopped=True)
        if outline_mode:
            assert window.r1.arrival.stop_pose is None
            expect(send('STATE?', 'state-before-clamp'), acceptsMark=False, penClear=True)
            expect(send('MARK', 'mark-before-clamp', **command), status='ERR')
        window.arrival_diagnostic_button.click()
        wait(lambda: '도착 진단 저장 완료' in window.r1_log.toPlainText(), 'Arrival diagnostic saved')
        assert window.camera.frame_observer is None and window.r1.detector.result_observer is None
        records = [json.loads(line) for line in
                   (diagnostic.folder / 'events.jsonl').read_text(encoding='utf-8').splitlines()]
        assert records[0]['event'] == 'start' and records[-1]['event'] == 'stop'
        assert any(row['event'] == 'detected' and row['fiducials_px'] is None for row in records)
        [arrival_event] = [row for row in records
                           if row['event'] == 'AUX_AT_MARK' and row['queued'] and row['arrival_id'] == arrival]
        arrival_frame = arrival_event['frame_id']
        [captured] = [row for row in records if row['frame_id'] == arrival_frame and row['event'] == 'captured']
        assert any(row['event'] == 'detected' and row['frame_id'] == arrival_frame
                   and row['detection_kind'] == ('outline' if outline_mode else 'fiducials') for row in records)
        if outline_mode:
            assert all(row['fiducials_px'] is None for row in records if row['event'] == 'detected')
        assert any(row['event'] == 'CHECK_DISC_STOP' and row['arrival_id'] == arrival for row in records)
        assert any(row['event'] == 'stop_confirmed' and row['arrival_id'] == arrival
                   and row['detection_kind'] == ('outline' if outline_mode else 'fiducials') for row in records)
        x0, y0, x1, y1 = records[0]['search_roi_xyxy']
        raw = cv2.imdecode(np.frombuffer((diagnostic.folder / captured['image']).read_bytes(), np.uint8),
                           cv2.IMREAD_COLOR)
        assert raw.shape[:2] == (y1 - y0, x1 - x0)
        assert not window.plotter.commands
        clamped_requested_at = time.monotonic()
        clamped_check = send('CHECK_DISC_STOP', 'disc-stop-clamped', arrivalId=arrival)
        expect(send('STATE?', 'clamped-pending'), acceptsMark=False, penClear=True)
        assert find(clamped_check, stopped=True) is None
        send('CHECK_DISC_STOP', 'disc-stop-clamped', arrivalId=arrival)
        expect(clamped_check, stopped=True, arrivalId=arrival)
        assert 1.5 <= time.monotonic() - clamped_requested_at <= 3.
        expect(send('STATE?', 'clamped-confirmed'), acceptsMark=True)
        wrong_die = [{'die': 'D1', 'markMm': {'x': 5.25, 'y': 5.25}}]
        expect(send('MARK', 'bad-coordinates', **{**command, 'targets': wrong_die}), status='ERR')
        assert set(window.r1.photo_root.glob('virtual/*/*/planned.png')) == previous_photos

        add_circle = window.camera.add_circle
        snapshot = window.camera.snapshot
        fiducials = transform(window.reference.pose, FIDS).round().astype(int)

        def holder_snapshot(*args):
            frame, stamp = snapshot(*args)
            if frame is not None and tuple(window.plotter.xy) != tuple(window.park):
                frame = frame.copy()
                for x, y in fiducials:
                    frame[y-22:y+23, x-22:x+23] = (35, 150, 40)
            return frame, stamp

        # The shown path stays centred. The deposited ring overlaps the
        # tolerance area even though its centre lies beyond the boundary.
        with patch.object(window.camera, 'add_circle',
                          side_effect=lambda path: add_circle(np.asarray(path) + [2.7, 0.])), \
                patch.object(window.camera, 'snapshot', side_effect=holder_snapshot):
            command_id = send('MARK', 'mark', **command)
            expect(command_id, status='ACK')
            expect(send('STATE?', 'during-mark'), healthy=True, ready=False, activeCmdId=command_id, acceptsMark=False,
                   **identity)
            expect(command_id, status='DONE')
            expect(command_id, type='MARK_VERIFIED', results=[{'die': 'D1', 'result': 'OK'}])
            expect(command_id, type='PEN_CLEAR', basis='VERIFIED_SEQUENCE')
        motion = window.plotter.commands[:]
        xy_moves = [command for command in motion if command.startswith('$J=')]
        assert len(xy_moves) == 2 and all(command.endswith(' F600.00') for command in xy_moves), motion
        assert [cmd for cmd in motion if cmd.startswith('G53 G1 Z')] == [
            'G53 G1 Z-0.400 F100', 'G53 G1 Z0.000 F100'
        ], motion
        segments = [cmd for cmd in motion if cmd.startswith('G53 G1 X')]
        assert len(segments) == 24 and all(cmd.endswith(' F120.00') for cmd in segments), motion
        xy = [(float(words[2][1:]), float(words[3][1:])) for words in map(str.split, segments)]
        assert all(abs(max(axis) - min(axis) - 1.5) < .002 for axis in zip(*xy)), xy
        assert window.plotter.z == 0 and tuple(window.plotter.xy) == tuple(window.park)
        assert not window.r1.planned_rings
        wait(lambda: f'마킹 사진 저장 · {command_id}' in window.r1_log.toPlainText(), 'Mark photos saved')
        [planned_path] = set(window.r1.photo_root.glob('virtual/*/*/planned.png')) - previous_photos
        assert '_disc-6_' in planned_path.parent.name
        after_path = planned_path.with_name('after.png')
        planned, after = [cv2.imdecode(np.frombuffer(path.read_bytes(), np.uint8), cv2.IMREAD_COLOR)
                          for path in (planned_path, after_path)]
        assert planned.shape == after.shape
        work_to_pixel = np.linalg.inv(window.r1.setup.calibration.matrix)
        intended_xy = np.asarray(xy) - [mark_x_offset_mm, 0.]
        for x, y in transform(work_to_pixel, intended_xy).round().astype(int):
            blue, green, red = planned[y, x].astype(int)
            assert green > max(blue, red) + 30, (x, y, planned[y, x])
        changed = (after[:, :, 2].astype(int) - after[:, :, 1].astype(int)) > 70
        assert changed.any()
        assert set(window.r1.photo_root.glob('virtual/*/*/diagnostic.json')) == previous_diagnostics

        counts = sum(item.get('cmdId') == command_id and item.get('status') == 'DONE' for item in received)
        send('MARK', 'mark', **command)
        wait(lambda: sum(item.get('cmdId') == command_id and item.get('status') == 'DONE'
                         for item in received) > counts, 'Stored result replayed')
        expect(send('MARK', 'new-id', **command), status='ERR')
        assert window.plotter.commands == motion
        assert set(window.r1.photo_root.glob('virtual/*/*/planned.png')) - previous_photos == {planned_path}

        window.virtual_wafer.click()
        wait(lambda: window.r1.arrival is None, 'Removed wafer invalidated arrival')
        wait(lambda: any(item.get('type') == 'AUX_EMPTY' and item.get('arrivalId') == arrival for item in received),
             'First AUX_EMPTY received')
        assert sum(item.get('type') == 'AUX_EMPTY' and item.get('arrivalId') == arrival for item in received) == 1
        expect(send('MARK', 'removed-wafer', **command), status='ERR')

        window.camera.camera.clear_ink()
        window.virtual_wafer.click()
        wait(lambda: any(item.get('type') == 'AUX_AT_MARK' and item.get('arrivalId') != arrival
                         for item in received), 'Second wafer arrived')
        second = next(item['arrivalId'] for item in reversed(received) if item.get('type') == 'AUX_AT_MARK')
        expect(send('CHECK_DISC_STOP', 'stop-for-error', arrivalId=second), stopped=True)
        first_stop_stamp = window.r1.arrival.stop_until - STOP_LEASE
        expect(send('CHECK_DISC_STOP', 'error-disc-stop-clamped', arrivalId=second), stopped=True)
        stop_frame, stop_stamp, stop_detection = window.r1.arrival.stop_capture
        assert stop_stamp > first_stop_stamp
        run_mark = window.r1.run_mark
        shifted_frames = {}

        def shifted_snapshot(*args):
            frame, stamp = snapshot(*args)
            if frame is not None:
                height, width = frame.shape[:2]
                frame = cv2.warpAffine(frame, np.float32([[1, 0, 14], [0, 1, 0]]), (width, height),
                                       borderMode=cv2.BORDER_REPLICATE)
                shifted_frames[stamp] = frame
            return frame, stamp

        def mark_shifted_wafer(*args):
            with patch.object(window.camera, 'snapshot', side_effect=shifted_snapshot):
                return run_mark(*args)

        with patch.object(window.r1, 'run_mark', side_effect=mark_shifted_wafer):
            failed_mark = send('MARK', 'moved-before-approach', **{**command, 'arrivalId': second})
            expect(failed_mark, status='ACK')
            reply = expect(failed_mark, status='ERR', penClear=False)
            assert '기준점 이동' in reply['reason'] and ' mm' in reply['reason']
        wait(lambda: f'CAM2 오류 영상 저장 · {failed_mark}' in window.r1_log.toPlainText(),
             'Pre-mark drift evidence saved')
        [diagnostic_file] = set(window.r1.photo_root.glob('virtual/*/*/diagnostic.json')) - previous_diagnostics
        diagnostic = json.loads(diagnostic_file.read_text(encoding='utf-8'))
        assert diagnostic['cmdId'] == failed_mark and diagnostic['arrivalId'] == second
        assert diagnostic['discNo'] == command['discNo'] and diagnostic['stage'] == 'pre_mark'
        assert diagnostic['limitMm'] == .35 and diagnostic['driftMm'] > diagnostic['limitMm']
        assert {path.name for path in diagnostic_file.parent.iterdir()} == {'stop.png', 'failure.png',
                                                                             'diagnostic.json'}
        saved_stop, saved_failure = [
            cv2.imdecode(np.frombuffer((diagnostic_file.parent / name).read_bytes(), np.uint8), cv2.IMREAD_COLOR)
            for name in ('stop.png', 'failure.png')
        ]
        np.testing.assert_array_equal(saved_stop, stop_frame)
        assert diagnostic['stop']['capturedMonotonicS'] == stop_stamp
        assert diagnostic['failure']['capturedMonotonicS'] > stop_stamp
        np.testing.assert_array_equal(saved_failure, shifted_frames[diagnostic['failure']['capturedMonotonicS']])
        np.testing.assert_allclose(diagnostic['stop']['fiducialsPx'], stop_detection.fiducials)
        detected_failure = detect_near_calibration(saved_failure, window.r1.setup.calibration)
        np.testing.assert_allclose(diagnostic['failure']['fiducialsPx'], detected_failure.fiducials)
        np.testing.assert_allclose(diagnostic['driftMm'], pose_drift_mm(stop_detection.pose, detected_failure.pose))
        wait(window.r1.available, 'Fresh parked position after MARK error')
        expect(send('STATE?', 'recovered-after-mark'), healthy=True, ready=True, penClear=True,
               activeCmdId=None, acceptsMark=False, **identity)
        assert window.plotter.commands == motion
        window.virtual_wafer.click()
        wait(lambda: any(item.get('type') == 'AUX_EMPTY' and item.get('arrivalId') == second for item in received),
             'Removed wafer after MARK error')
        window.virtual_wafer.click()
        wait(lambda: any(item.get('type') == 'AUX_AT_MARK' and item.get('arrivalId') not in (arrival, second)
                         for item in received), 'Third wafer arrived')
        third = next(item['arrivalId'] for item in reversed(received) if item.get('type') == 'AUX_AT_MARK')
        expect(send('CHECK_DISC_STOP', 'stop-for-outside', arrivalId=third), stopped=True)
        if outline_mode:
            expect(send('CHECK_DISC_STOP', 'outside-disc-stop-clamped', arrivalId=third), stopped=True)
        def add_wrong_die_and_correct_rings(path):
            coordinates = np.asarray(path)
            if coordinates[:, 0].mean() < 0:
                coordinates = coordinates + [8.25, 0.]
            add_circle(coordinates)

        targets = [*command['targets'], {'die': 'D2', 'markMm': {'x': 5.25, 'y': 5.25}}]
        with patch.object(window.camera, 'add_circle', side_effect=add_wrong_die_and_correct_rings):
            outside_mark = send('MARK', 'outside-mark', **{**command, 'arrivalId': third, 'targets': targets})
            expect(outside_mark, status='DONE')
            expect(outside_mark, type='MARK_VERIFIED',
                   results=[{'die': 'D1', 'result': 'OUTSIDE'}, {'die': 'D2', 'result': 'OK'}])
            expect(outside_mark, type='PEN_CLEAR')
        motion = window.plotter.commands[:]
        window.r1_button.click()
        wait(lambda: not window.r1.armed, 'Disarmed')
        window.mqtt_button.click()
        window.mqtt_button.click()
        wait(lambda: window.r1.online, 'Reconnected')
        expect(send('STATE?', 'reconnected-recipe'), ready=False, **identity)
        counts = sum(item.get('cmdId') == command_id and item.get('status') == 'DONE' for item in received)
        send('MARK', 'mark', **command)
        wait(lambda: sum(item.get('cmdId') == command_id and item.get('status') == 'DONE'
                         for item in received) > counts, 'Persistent result replayed')
        assert window.plotter.commands == motion
        window.virtual_wafer.click()
        window.r1_button.click()
        wait(lambda: window.r1.aux_empty_at, 'Empty station before software stop test')
        window.virtual_wafer.click()
        wait(lambda: window.r1.arrival is not None, 'Wafer before software stop test')
        interrupted_arrival = window.r1.arrival.id
        expect(send('CHECK_DISC_STOP', 'stop-for-interrupted', arrivalId=interrupted_arrival), stopped=True)
        if outline_mode:
            expect(send('CHECK_DISC_STOP', 'interrupted-disc-stop-clamped', arrivalId=interrupted_arrival), stopped=True)

        def hold_circle(*_):
            # The pen has gone down and the worker is entering the circle stroke.
            if not window.plotter.cancel.wait(10):
                raise AssertionError('Software stop did not cancel active MARK')
            raise Cancelled('Virtual plotter stopped during the circle')

        with patch.object(window.plotter, 'trace_xy', side_effect=hold_circle) as trace:
            interrupted = send('MARK', 'interrupted', **{**command, 'arrivalId': interrupted_arrival})
            expect(interrupted, status='ACK')
            wait(lambda: trace.called, 'MARK reached the circle stroke')
            motion_at_stop = window.plotter.commands[:]
            stop_id = f'{prefix}-stop-episode'
            stop = send('SOFTWARE_STOP', 'software-stop', stopId=stop_id)
            expect(stop, status='ACK', stopId=stop_id)
            expect(stop, status='DONE', stopId=stop_id, stopped=True, stopLocked=True)
            expect(interrupted, status='ERR', penClear=False)
            expect(send('STATE?', 'software-stopped'), stopId=stop_id, stopped=True, stopLocked=True,
                   acceptsMark=False, penClear=False)
            expect(send('MARK', 'locked-mark', **command), status='ERR', reason='STOP_LOCKED')
            assert not window.move.isEnabled() and not window.z_move.isEnabled()
            assert not window.r1_button.isEnabled()

            stop_count = window.plotter.stop_count
            send('SOFTWARE_STOP', 'software-stop', stopId=stop_id)
            wait(lambda: sum(item.get('cmdId') == stop and item.get('status') == 'DONE'
                             for item in received) == 2, 'Duplicate stop replied without motion')
            assert window.plotter.stop_count == stop_count
            window.mqtt_button.click()
            window.mqtt_button.click()
            wait(lambda: window.r1.online, 'Reconnected with software stop active')
            expect(send('SOFTWARE_STOP', 'reconnected-stop', stopId=stop_id), status='DONE',
                   stopped=True, stopLocked=True)
            assert window.plotter.stop_count == stop_count
            expect(send('SOFTWARE_STOP_RESET', 'wrong-reset', stopId='old'), status='ERR',
                   reason='STOP_ID_MISMATCH')
            expect(send('SOFTWARE_STOP_RESET', 'reset', stopId=stop_id), status='DONE',
                   stopId=stop_id, stopped=True, stopLocked=False)
            expect(send('STATE?', 'after-reset'), stopId=stop_id, stopLocked=False, acceptsMark=False)
            assert not window.r1.armed and window.plotter.cancel.is_set()
            assert window.plotter.commands == motion_at_stop
            assert find(interrupted, type='PEN_CLEAR') is None

        # After local recovery and explicit preparation, R1 can verify removal from CAM2 again.
        window.virtual_wafer.click()
        hidden_at = time.monotonic()
        wait(lambda: window.camera.snapshot(False)[1] > hidden_at + .15, 'Fresh empty recovery view')
        with patch.object(QMessageBox, 'question', return_value=QMessageBox.StandardButton.Yes):
            window.plotter_button.click()
        wait(lambda: window.plotter is None, 'Disconnected stopped virtual plotter')
        window.plotter_button.click()
        wait(lambda: window.plotter is not None, 'Reconnected virtual plotter after reset')
        window.load_profile_button.click()
        wait(lambda: not window.busy and '불러오기 완료' in window.status.text(), 'Reloaded saved profile')
        window.r1_button.click()
        wait(lambda: window.r1.aux_empty_at, 'CAM2 confirmed empty after explicit recovery and re-arm')
        expect(send('STATE?', 'ready-after-local-recovery'), ready=True, penClear=True, auxOccupied=False,
               stopId=stop_id, stopLocked=False, acceptsMark=False)
        assert not window.plotter.commands
        (folder / 'r1-exchange.json').write_text(json.dumps(received, ensure_ascii=False, indent=2), 'utf-8')
        assert window.grab().save(str(folder / 'r1-mqtt.png'))
        return 0
    finally:
        if window.r1.armed:
            window.r1.disarm('시험 종료')
            wait(lambda: not window.r1.armed, 'Stopped worker')
        window.close()
        peer.disconnect()
        peer.loop_stop()
        process.stdin.close()
        try:
            process.wait(timeout=4)
        except subprocess.TimeoutExpired:
            process.terminate()
            process.wait(timeout=4)
