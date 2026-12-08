import os
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import time
import unittest
from unittest.mock import Mock, patch

from PySide6.QtWidgets import QApplication, QMessageBox

from r5.plotter import Cancelled, MotionError, parse_status
from test_station import Emulator

with patch.object(sys, 'path', [str(Path(__file__).resolve().parents[1] / 'cam2'), *sys.path]):
    from align_test import AlignmentWindow
    from engine import BenchPlotter, G54Plotter
    from software_stop import RESET, STOP, SoftwareStop


class HeldController(Emulator):
    state = 'Hold:0'
    home_axes = 'ZYX'
    queued_mark = True

    def write(self, data):
        if data == b'\x18':
            self.writes.append(data)
            self.queued_mark = False
            self.state = 'Alarm'
            self.rx.put(b"Grbl 3.8 [FluidNC v3.8.0 (wifi) '$' for help]\n")
            return len(data)
        if data == b'$H\n':
            self.state = 'Idle'
            for axis in self.home_axes:
                self.rx.put(f'[MSG:Homed:{axis}]\n'.encode())
        return super().write(data)


class SoftwareStopTest(unittest.TestCase):
    def setUp(self):
        self.tmp = TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.service = SoftwareStop(Path(self.tmp.name))
        self.addCleanup(self.service.close)
        self.plotter = BenchPlotter()
        self.plotter.motion_locked = self.service.locked
        self.replies = []
        self.disarm = Mock()

    def request(self, command, cmd_id, stop_id='A'):
        self.service.offer(dict(cmd=command, cmdId=cmd_id, stopId=stop_id))

    def tick(self):
        self.service.tick(self.plotter, self.replies.append, self.disarm)

    def result(self, cmd_id, status):
        deadline = time.monotonic() + 3.5
        while time.monotonic() < deadline:
            self.tick()
            for reply in self.replies:
                if reply['cmdId'] == cmd_id and reply['status'] == status:
                    return reply
            time.sleep(.01)
        self.fail(f'{cmd_id} {status} missing: {self.replies}')

    def test_hold_in_progress_and_moving_xyz_do_not_confirm_stop(self):
        reports = [parse_status(raw) for raw in (
            '<Hold:1|MPos:1,2,3>', '<Hold:1|MPos:1,2,3>', '<Hold:0|MPos:1,2,3>',
            '<Hold:0|MPos:1,2,3.1>', '<Hold:0|MPos:1,2,3.1>',
        )]
        with patch.object(self.plotter, 'read_status', side_effect=reports) as reader:
            self.request(STOP, 'stop')
            with self.assertRaises(Cancelled):
                self.plotter.send('G1 X1')
            result = self.result('stop', 'DONE')
            self.assertGreaterEqual(reader.call_count, 5)
        self.assertEqual(result, dict(cmdId='stop', stopId='A', status='DONE', stopped=True, stopLocked=True))
        self.disarm.assert_called_once()
        self.request(RESET, 'reset')
        self.assertFalse(self.result('reset', 'DONE')['stopLocked'])
        self.assertTrue(self.plotter.cancel.is_set())
        self.assertEqual(self.plotter.commands, [])
        self.request(STOP, 'delayed-stop')
        self.assertEqual(self.result('delayed-stop', 'ERR')['reason'], 'STOP_ID_MISMATCH')
        self.assertFalse(self.service.locked.is_set())

    def test_status_read_failure_keeps_lock_and_rejects_reset(self):
        with patch.object(self.plotter, 'read_status', side_effect=MotionError('USB lost')):
            self.request(STOP, 'stop')
            self.assertEqual(self.result('stop', 'ERR')['reason'], 'STOP_UNCONFIRMED')
            self.request(RESET, 'reset')
            self.assertEqual(self.result('reset', 'ERR')['reason'], 'STOP_UNCONFIRMED')
            self.assertEqual(self.service.snapshot(self.plotter),
                             dict(stopId='A', stopped=False, stopLocked=True))

    def test_new_stop_supersedes_queued_reset_and_is_restored(self):
        self.request(STOP, 'first')
        self.result('first', 'DONE')
        self.request(RESET, 'stale-reset')
        self.request(STOP, 'second', 'B')
        self.assertEqual(self.result('stale-reset', 'ERR')['reason'], 'STOP_ID_MISMATCH')
        self.result('second', 'DONE')
        restored = SoftwareStop(Path(self.tmp.name))
        self.addCleanup(restored.close)
        self.assertEqual(restored.snapshot(self.plotter), dict(stopId='B', stopped=False, stopLocked=True))
        restored.offer(dict(cmd=STOP, cmdId='delayed', stopId='A'))
        restored.tick(None, self.replies.append, self.disarm)
        self.assertEqual(self.replies[-1]['reason'], 'STOP_ID_MISMATCH')
        self.assertEqual(restored.stop_id, 'B')

    def attach_held_controller(self):
        serial = HeldController()
        self.plotter = G54Plotter('EMULATOR', serial_factory=lambda **_: serial)
        self.plotter.motion_locked = self.service.locked
        self.addCleanup(self.plotter.close)
        return serial

    def test_hold_unlock_keeps_motion_pending_until_explicit_recovery(self):
        serial = self.attach_held_controller()
        self.request(STOP, 'stop')
        self.result('stop', 'DONE')
        self.request(RESET, 'reset')
        self.result('reset', 'DONE')
        self.assertTrue(self.service.needs_recovery)
        self.assertTrue(serial.queued_mark)
        self.assertTrue(self.plotter.cancel.is_set())
        self.assertTrue(set(serial.writes) <= {b'!', b'?'})
        restored = SoftwareStop(Path(self.tmp.name))
        self.addCleanup(restored.close)
        self.assertTrue(restored.needs_recovery)
        self.assertFalse(restored.locked.is_set())
        epoch = self.plotter.epoch
        self.assertEqual(self.plotter.recover_interrupted_job()['state'], 'Idle')
        self.assertNotEqual(self.plotter.epoch, epoch)
        self.assertFalse(serial.queued_mark)
        self.assertEqual([item for item in serial.writes if item not in {b'?', b'!'}],
                         [b'\x18', b'$H\n', b'$$\n', b'$G\n'])
        self.assertTrue(self.service.finish_recovery(self.service.sequence))
        self.assertFalse(self.service.needs_recovery)

    def test_recovery_accepts_grouped_xy_homing_report(self):
        serial = self.attach_held_controller()
        serial.home_axes = ('Z', 'XY')

        status = self.plotter.recover_interrupted_job()

        self.assertEqual(status['state'], 'Idle')
        self.assertEqual(self.plotter.homed_axes, {'X', 'Y', 'Z'})
        self.assertEqual(self.plotter.y_homed_count, 1)

    def test_recovery_rejects_active_limit_and_incomplete_home(self):
        serial = self.attach_held_controller()
        serial.pin_state = '|Pn:X'
        with self.assertRaisesRegex(MotionError, '리미트'):
            self.plotter.recover_interrupted_job()
        self.assertEqual(serial.writes, [b'?'])
        serial.pin_state = ''
        serial.home_axes = 'YX'
        with self.assertRaisesRegex(MotionError, 'XYZ 원점 복귀 완료'):
            self.plotter.recover_interrupted_job()
        self.assertTrue(self.plotter.cancel.is_set())
        self.assertNotIn(b'~', serial.writes)
        self.assertNotIn(b'$G\n', serial.writes)

    def test_new_software_stop_rejects_recovery(self):
        serial = self.attach_held_controller()
        self.request(STOP, 'next-stop', 'B')
        with self.assertRaises(Cancelled):
            self.plotter.recover_interrupted_job()
        self.assertEqual(serial.writes, [])

    def test_ui_reconnects_to_hold_and_waits_for_local_recovery_confirmation(self):
        with patch.dict(os.environ, {'QT_QPA_PLATFORM': 'offscreen'}):
            app = QApplication.instance() or QApplication([])
        window = AlignmentWindow(Path(self.tmp.name) / 'camera_settings.json')
        self.addCleanup(window.close)
        window.mode.setCurrentIndex(1)
        window.port.setText('COM5')
        stop = window.r1.software_stop
        stop.stop_id = 'previous-release'
        stop.save(False)
        serial = HeldController()
        plotter = G54Plotter('EMULATOR', serial_factory=lambda **_: serial)
        self.addCleanup(plotter.close)

        def finish_gui_task():
            deadline = time.monotonic() + 3.
            while window.busy and time.monotonic() < deadline:
                app.processEvents()
                time.sleep(.01)
            self.assertFalse(window.busy, window.status.text())

        with patch('align_test.G54Plotter', return_value=plotter):
            window.plotter_button.click()
            finish_gui_task()
        self.assertIs(window.plotter, plotter)
        self.assertTrue(stop.needs_recovery)
        self.assertTrue(window.recover_plotter_button.isEnabled())
        with patch.object(QMessageBox, 'question', return_value=QMessageBox.StandardButton.No):
            window.recover_plotter_button.click()
        self.assertTrue(set(serial.writes) <= {b'?'})
        with patch.object(QMessageBox, 'question', return_value=QMessageBox.StandardButton.Yes):
            window.recover_plotter_button.click()
            finish_gui_task()
        self.assertFalse(stop.needs_recovery)
        self.assertFalse(plotter.cancel.is_set())
        self.assertFalse(window.r1.armed)
        self.assertEqual(window.current_xy, [0., 0.])
        self.assertNotIn(b'~', serial.writes)
