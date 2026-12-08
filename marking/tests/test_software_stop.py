from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import time
import unittest
from unittest.mock import Mock, patch

from r5.plotter import Cancelled, MotionError, parse_status

with patch.object(sys, 'path', [str(Path(__file__).resolve().parents[1] / 'cam2'), *sys.path]):
    from engine import BenchPlotter
    from software_stop import RESET, STOP, SoftwareStop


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
