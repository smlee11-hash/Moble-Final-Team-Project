"""R5 플로터 수동 점검 명령 (PLOTTER_HOME / PLOTTER_PARK / PEN_SET / PLOTTER_TEST_DOT).

기준: docs/협의/2026-11-24_수동점검/회신_R5.md 「플로터 수동 점검 응답 기준」.
"""
import sqlite3
import sys
import threading
import time
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

import numpy as np

from r5.plotter import MotionError
from test_software_stop import HeldController

with patch.object(sys, 'path', [str(Path(__file__).resolve().parents[1] / 'cam2'), *sys.path]):
    from engine import BenchPlotter, G54Plotter
    from r1_link import REPLY, Arrival, MarkSetup, R1Link

PARK = [0., -12.]
UP, DOWN = 0., -.4


class ManualPlotterTests(unittest.TestCase):
    def setUp(self):
        self.frame = np.zeros((48, 64, 3), np.uint8)
        self.camera = Mock(error='')
        self.camera.binding.return_value = {'camera': 'simulation'}
        self.camera.snapshot.side_effect = lambda *_: (self.frame, time.monotonic())
        self.plotter = BenchPlotter()
        self.plotter.xy = PARK[:]
        wco = [0., 0., 0.]
        self.setup = MarkSetup(self.camera, self.plotter, Mock(), (self.plotter.epoch, wco), PARK, UP, DOWN, 30)
        self.link = R1Link(None, Mock(), Mock(), Mock(), Mock())
        self.addCleanup(self.link.close)
        self.link.setup = self.setup
        self.link.permit.set()
        self.link.connected.set()
        self.link.online = True
        self.link.db = sqlite3.connect(':memory:', check_same_thread=False)
        self.link.db.execute('CREATE TABLE jobs (id TEXT PRIMARY KEY, request TEXT, result TEXT)')
        self.link.last_position, self.link.last_poll = self.plotter.query(), time.monotonic()
        self.sent = []
        self.link.publish = lambda topic, body: self.sent.append((topic, body)) or True

    # helpers -----------------------------------------------------------
    def send(self, cmd, cmd_id, target=None):
        body = {'cmdId': cmd_id, 'cmd': cmd}
        if target is not None:
            body['args'] = {'target': target}
        self.link.handle(body)

    def replies(self, cmd_id):
        return [body for topic, body in self.sent if topic == REPLY and body.get('cmdId') == cmd_id]

    def statuses(self, cmd_id):
        return [body['status'] for body in self.replies(cmd_id)]

    def run_task(self):
        self.link.task[2].exception(timeout=5.)
        self.link.finish()

    def state(self):
        self.link.handle({'cmdId': f'state-{len(self.sent)}', 'cmd': 'STATE?'})
        return self.sent[-1][1]

    def assert_armed(self):
        self.assertIs(self.link.setup, self.setup)
        self.assertTrue(self.link.permit.is_set())

    # four commands: DONE ---------------------------------------------
    def test_home_done_after_controller_home_idle_and_no_limit(self):
        self.send('PLOTTER_HOME', 'home-1')
        self.assertEqual(self.statuses('home-1'), ['ACK'])
        self.run_task()
        self.assertEqual(self.statuses('home-1'), ['ACK', 'DONE'])
        self.assertIn('$H', self.plotter.commands)
        self.assertFalse(any(command.startswith('$X') or command.startswith('$/') for command in self.plotter.commands))
        # 원점은 대기 위치가 아니므로 준비·펜 이탈은 거짓, 연동은 유지.
        reply = self.state()
        self.assertTrue(reply['healthy'])
        self.assertFalse(reply['ready'] or reply['penClear'])
        self.assertIsNone(reply['activeCmdId'])
        self.assert_armed()
        logged = ' '.join(str(call.args[0]) for call in self.link.log.call_args_list)
        self.assertRegex(logged, r'원점 복귀.*\d+\.\d초')

    def test_park_done_raises_pen_then_moves_to_saved_park(self):
        self.plotter.xy, self.plotter.z = [4., -3.], DOWN
        self.link.last_position = None
        self.link.away_from_park = True
        self.send('PLOTTER_PARK', 'park-1')
        self.run_task()
        self.assertEqual(self.statuses('park-1'), ['ACK', 'DONE'])
        z_index = next(i for i, c in enumerate(self.plotter.commands) if c.startswith('G53 G1 Z'))
        jog_index = next(i for i, c in enumerate(self.plotter.commands) if c.startswith('$J='))
        self.assertLess(z_index, jog_index)  # 펜 올림 → XY 이동
        np.testing.assert_allclose(self.plotter.xy, PARK, atol=1e-6)
        self.assertAlmostEqual(self.plotter.z, UP)
        reply = self.state()
        self.assertTrue(reply['healthy'] and reply['ready'] and reply['penClear'])
        self.assert_armed()

    def test_pen_set_down_and_up_reach_saved_heights(self):
        self.send('PEN_SET', 'pen-down', 'DOWN')
        self.run_task()
        self.assertEqual(self.statuses('pen-down'), ['ACK', 'DONE'])
        self.assertAlmostEqual(self.plotter.z, DOWN)
        self.assertFalse(self.state()['penClear'])
        self.send('PEN_SET', 'pen-up', 'UP')
        self.run_task()
        self.assertEqual(self.statuses('pen-up'), ['ACK', 'DONE'])
        self.assertAlmostEqual(self.plotter.z, UP)
        reply = self.state()
        self.assertTrue(reply['ready'] and reply['penClear'])

    def test_pen_set_rejects_unknown_target(self):
        self.send('PEN_SET', 'pen-bad', 'HALF')
        self.assertEqual(self.statuses('pen-bad'), ['ERR'])
        self.assertIsNone(self.link.task)
        self.assertFalse(self.plotter.commands)

    def test_test_dot_marks_one_point_then_lifts_and_parks(self):
        self.setup.test_dot = (3., -8.)
        self.send('PLOTTER_TEST_DOT', 'dot-1')
        self.run_task()
        self.assertEqual(self.statuses('dot-1'), ['ACK', 'DONE'])
        z_moves = [float(c.split()[2][1:]) for c in self.plotter.commands if c.startswith('G53 G1 Z')]
        self.assertEqual(z_moves, [DOWN, UP])  # 점 하나: 내림 한 번 → 올림
        np.testing.assert_allclose(self.plotter.xy, PARK, atol=1e-6)
        self.assertTrue(self.state()['penClear'])

    # ERR ---------------------------------------------------------------
    def test_test_dot_without_saved_point_is_rejected_without_motion(self):
        self.assertIsNone(getattr(self.setup, 'test_dot', 'missing'))
        self.send('PLOTTER_TEST_DOT', 'dot-none')
        self.assertEqual(self.replies('dot-none'),
                         [{'cmdId': 'dot-none', 'status': 'ERR', 'reason': 'TEST_DOT_NOT_CONFIGURED'}])
        self.assertFalse(self.plotter.commands)
        self.assert_armed()

    def test_failed_motion_replies_err_and_keeps_r1_link(self):
        self.plotter.test_pen_z = Mock(side_effect=MotionError('Z 도착을 확인하지 못했습니다.'))
        self.send('PEN_SET', 'pen-fail', 'DOWN')
        self.run_task()
        self.assertEqual(self.statuses('pen-fail'), ['ACK', 'ERR'])
        self.assertIn('Z', self.replies('pen-fail')[-1]['reason'])
        # 실패한 수동 동작이 플로터를 멈췄다면 R5-07처럼 다시 읽고 확인한 뒤 연동을 유지한다.
        self.assertEqual(self.link.task[0], 'recover-manual')
        self.link.tick()  # the periodic tick must not disarm while the stopped plotter is re-read
        self.assert_armed()
        self.run_task()
        self.assertFalse(self.plotter.cancel.is_set())
        self.assert_armed()
        self.assertTrue(self.state()['healthy'])

    def test_failed_home_keeps_r1_link(self):
        self.plotter.home_xyz = Mock(side_effect=MotionError('XYZ 원점 복귀 완료와 Idle 상태를 확인하지 못했습니다.'))
        self.send('PLOTTER_HOME', 'home-fail')
        self.run_task()
        self.assertEqual(self.statuses('home-fail'), ['ACK', 'ERR'])
        self.assertEqual(self.link.task[0], 'poll')  # not stopped: keep checking, stay armed
        self.run_task()
        self.assert_armed()

    def test_stop_locked_rejects_all_manual_commands(self):
        self.link.software_stop.locked.set()
        self.setup.test_dot = (3., -8.)
        for cmd, target in (('PLOTTER_HOME', None), ('PLOTTER_PARK', None), ('PEN_SET', 'UP'),
                            ('PLOTTER_TEST_DOT', None)):
            self.send(cmd, 'locked-' + cmd, target)
            self.assertEqual(self.replies('locked-' + cmd),
                             [{'cmdId': 'locked-' + cmd, 'status': 'ERR', 'reason': 'STOP_LOCKED'}])
        self.assertFalse(self.plotter.commands)

    def test_busy_while_marking_checking_or_another_manual_runs(self):
        for kind in ('mark', 'check'):
            self.link.task = (kind, {'cmdId': 'other'}, Mock(done=lambda: False))
            self.send('PLOTTER_PARK', 'busy-' + kind)
            self.assertEqual(self.replies('busy-' + kind),
                             [{'cmdId': 'busy-' + kind, 'status': 'ERR', 'reason': 'BUSY'}])
        self.link.task = None
        gate = threading.Event()
        self.plotter.home_xyz = lambda: gate.wait(5) and self.plotter.query()
        self.send('PLOTTER_HOME', 'home-slow')
        self.send('PEN_SET', 'busy-manual', 'UP')
        self.assertEqual(self.replies('busy-manual'),
                         [{'cmdId': 'busy-manual', 'status': 'ERR', 'reason': 'BUSY'}])
        gate.set()
        self.run_task()
        self.assertEqual(self.statuses('home-slow'), ['ACK', 'DONE'])

    def test_not_armed_is_rejected(self):
        self.link.setup = None
        self.send('PLOTTER_HOME', 'home-off')
        self.assertEqual(self.statuses('home-off'), ['ERR'])

    # duplicate cmdId ---------------------------------------------------
    def test_duplicate_cmd_id_resends_previous_result_without_moving_again(self):
        self.send('PEN_SET', 'pen-dup', 'DOWN')
        self.run_task()
        commands = list(self.plotter.commands)
        self.send('PEN_SET', 'pen-dup', 'DOWN')
        self.assertEqual(self.statuses('pen-dup'), ['ACK', 'DONE', 'DONE'])
        self.assertEqual(self.plotter.commands, commands)
        self.assertIsNone(self.link.task)

    def test_duplicate_cmd_id_while_running_resends_ack(self):
        gate = threading.Event()
        self.plotter.home_xyz = lambda: gate.wait(5) and self.plotter.query()
        self.send('PLOTTER_HOME', 'home-dup')
        self.send('PLOTTER_HOME', 'home-dup')
        self.assertEqual(self.statuses('home-dup'), ['ACK', 'ACK'])
        gate.set()
        self.run_task()
        self.assertEqual(self.statuses('home-dup'), ['ACK', 'ACK', 'DONE'])

    def test_duplicate_cmd_id_with_other_content_is_rejected(self):
        self.send('PEN_SET', 'pen-same', 'DOWN')
        self.run_task()
        self.send('PEN_SET', 'pen-same', 'UP')
        self.assertEqual(self.statuses('pen-same'), ['ACK', 'DONE', 'ERR'])
        self.assertAlmostEqual(self.plotter.z, DOWN)

    # STATE? during manual ---------------------------------------------
    def test_state_reports_active_manual_cmd_and_rejudges_ready_after(self):
        gate = threading.Event()
        original = self.plotter.test_pen_z

        def slow(target):
            gate.wait(5)
            return original(target)
        self.plotter.test_pen_z = slow
        self.send('PEN_SET', 'pen-active', 'DOWN')
        reply = self.state()
        self.assertEqual(reply['activeCmdId'], 'pen-active')
        self.assertFalse(reply['ready'] or reply['penClear'] or reply['acceptsMark'])
        gate.set()
        self.run_task()
        reply = self.state()
        self.assertIsNone(reply['activeCmdId'])
        self.assertFalse(reply['ready'] or reply['penClear'])  # 펜 내림 = 대기 아님
        self.send('PEN_SET', 'pen-back', 'UP')
        self.run_task()
        reply = self.state()
        self.assertIsNone(reply['activeCmdId'])
        self.assertTrue(reply['ready'] and reply['penClear'])

    def test_periodic_poll_away_from_park_keeps_link_until_park(self):
        self.send('PLOTTER_HOME', 'home-poll')
        self.run_task()
        self.link.start_poll()
        self.run_task()
        self.assert_armed()
        self.assertFalse(self.state()['ready'])
        self.send('PLOTTER_PARK', 'park-poll')
        self.run_task()
        self.link.start_poll()
        self.run_task()
        self.assert_armed()
        self.assertTrue(self.state()['ready'])

    def test_mark_is_not_accepted_while_away_from_park(self):
        self.send('PEN_SET', 'pen-away', 'DOWN')
        self.run_task()
        self.link.applied_recipe = dict(lotNo='L1', recipeId=1, recipeVersion=1)
        self.link.arrival = Arrival('a', last_sent=1., stop_pose=np.eye(3), stop_until=time.monotonic() + 5)
        self.assertFalse(self.state()['acceptsMark'])
        self.assertFalse(self.link.available())


class SerialHomeTests(unittest.TestCase):
    def test_home_xyz_sends_only_home_without_reset_unlock_or_settings(self):
        serial = HeldController()
        serial.state = 'Idle'
        plotter = G54Plotter('EMULATOR', serial_factory=lambda **_: serial)
        self.addCleanup(plotter.close)
        epoch = plotter.epoch
        status = plotter.home_xyz()
        self.assertEqual(status['state'], 'Idle')
        self.assertEqual(plotter.epoch, epoch)
        sent = [item for item in serial.writes if item not in {b'?', b'!'}]
        self.assertEqual(sent, [b'$H\n'])

    def test_home_xyz_fails_when_an_axis_is_not_reported_homed(self):
        serial = HeldController()
        serial.state = 'Idle'
        serial.home_axes = 'ZY'
        plotter = G54Plotter('EMULATOR', serial_factory=lambda **_: serial)
        self.addCleanup(plotter.close)
        with self.assertRaises(MotionError):
            plotter.home_xyz()


if __name__ == '__main__':
    unittest.main()
