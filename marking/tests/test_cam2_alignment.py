import json
import sqlite3
import subprocess
import sys
import tempfile
import time
from concurrent.futures import Future
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch

import cv2
import numpy as np
from r5.defects import Inspection
from r5.geometry import Calibration, DIES, FIDS, targets_for, transform
from r5.plotter import Cancelled, MotionError, SerialPlotter
from r5.preview import detect_preview
from r5.vision import _distance_to_ink, detect, detect_near_calibration, synthetic_frame, verify_circles, verify_marks
from r5.workflow import stable_capture, write_image
from test_station import Emulator


MARKING = Path(__file__).resolve().parents[1]
with patch.object(sys, 'path', [str(MARKING / 'cam2'), *sys.path]):
    from aligned_mark import CIRCLE_DIAMETER_MM, WaferMap, mark_defects, mark_wafer_map, move_z
    from contact_check import FiducialTracker, check_at_contact
    from disc_arrival import DiscArrivalDetector
    from engine import BenchPlotter
    from r1_link import EVENT, REPLY, Arrival, MarkSetup, R1Link
    from standalone_mark import StandaloneMarker


def small_wafer_frame():
    specimen, _ = synthetic_frame(angle=0)
    frame = np.full((1080, 1920, 3), 90, np.uint8)
    frame[470:566, 850:970] = cv2.resize(specimen, (120, 96), interpolation=cv2.INTER_AREA)
    return frame


WORK_ZONE_PIXELS = [(800, 430), (1020, 430), (1020, 640), (800, 640)]


def bright_background_frames():
    specimen, _ = synthetic_frame(angle=0)
    tile = cv2.resize(specimen, (150, 120), interpolation=cv2.INTER_AREA)
    empty = np.full((1080, 1920, 3), 30, np.uint8)
    empty[60:420, 40:560] = 255
    occupied = empty.copy()
    occupied[470:590, 850:1000] = (tile * .55).astype(np.uint8)
    return empty, occupied


class ModalZController(Emulator):
    def __init__(self):
        super().__init__()
        self.grbl_units = None
        self.fluidnc_units = 'false'
        self.unit_mode = 'G20'
        self.distance_mode = 'G91'
        self.feed_mode = 'G93'
        self.z_moves = []

    def write(self, data):
        command = data.decode().strip()
        if command == '$G':
            self.writes.append(data)
            self.rx.put(f'[GC:G0 G54 G17 {self.unit_mode} {self.distance_mode} {self.feed_mode}]\n'.encode())
            self.rx.put(b'ok\n')
            return len(data)
        if command.startswith('G53 G1 Z'):
            self.writes.append(data)
            words = command.split()
            scale = 25.4 if self.unit_mode == 'G20' else 1.
            self.z = float(words[2][1:]) * scale
            feed = float(words[3][1:])
            self.z_moves.append((self.z, feed * scale if self.feed_mode == 'G94' else None))
            self.rx.put(b'ok\n')
            return len(data)
        if command.startswith('G21 ') and command != self.error_command:
            self.unit_mode = 'G21'
            words = command.split()
            if 'G90' in words:
                self.distance_mode = 'G90'
            if 'G94' in words:
                self.feed_mode = 'G94'
        return super().write(data)


class Cam2AlignmentTests(unittest.TestCase):
    def test_r1_outline_arrival_waits_for_inset_without_fiducials(self):
        frame = np.full((720, 1280, 3), 35, np.uint8)
        calibration = Calibration.fit([(600, 350), (900, 350), (900, 550), (600, 550)],
                                      [(0, 0), (120, 0), (120, 80), (0, 80)], {}, [])
        link = R1Link(None, Mock(), Mock(), Mock(), Mock(), disc_entry_inset_px=28)
        self.addCleanup(link.close)
        link.setup = SimpleNamespace(calibration=calibration)
        link.disc_detector = DiscArrivalDetector(frame.shape, calibration, 28)
        link.last_position = {'xy': (0., 0.)}
        link.publish = Mock(return_value=True)
        now = time.monotonic()
        stamps = iter((now - .1, now - .05, now))
        link.camera_frame = Mock(side_effect=lambda: (frame, next(stamps)))

        link.observe()
        link.publish.assert_not_called()
        cv2.circle(frame, (880, 450), 50, (245, 245, 245), -1)
        self.assertIsNotNone(link.disc_detector(frame))
        link.observe()
        link.publish.assert_not_called()
        frame[:] = 35
        cv2.circle(frame, (865, 450), 50, (245, 245, 245), -1)
        self.assertIsNone(detect_near_calibration(frame, calibration))
        link.observe()
        link.publish.assert_called_once_with(
            EVENT, {'type': 'AUX_AT_MARK', 'arrivalId': link.arrival.id, 'discNo': None},
        )

    def test_work_zone_ignores_bright_background_and_restores_pixels_and_work_coordinates(self):
        _, frame = bright_background_frames()
        clean = frame.copy()
        clean[60:420, 40:560] = 30
        calibration = Calibration.fit(WORK_ZONE_PIXELS, [(-13, 13), (13, 13), (13, -13), (-13, -13)], {}, [])

        self.assertIsNone(detect(frame))
        original = detect(clean)
        found = detect_near_calibration(frame, calibration)
        np.testing.assert_allclose(found.fiducials, original.fiducials, atol=.05)
        np.testing.assert_allclose(found.pose, original.pose, atol=.05)
        np.testing.assert_allclose(
            calibration.project(transform(found.pose, list(DIES.values()))),
            calibration.project(transform(original.pose, list(DIES.values()))),
            atol=.01,
        )

    def test_r1_reports_arrival_from_original_frame_and_rejects_occupied_recipe_zone(self):
        frame = small_wafer_frame()
        self.assertIsNotNone(detect(frame))
        self.assertIsNone(detect_preview(frame))
        _, frame = bright_background_frames()
        self.assertIsNone(detect(frame))
        link = R1Link(None, Mock(), Mock(), Mock(), Mock())
        self.addCleanup(link.close)
        link.online = True
        link.connected.set()
        link.launch = Mock()
        link.publish = Mock(return_value=True)
        link.camera_frame = Mock(side_effect=lambda: (frame, time.monotonic()))
        calibration = Calibration.fit(WORK_ZONE_PIXELS, [(-13, 13), (13, 13), (13, -13), (-13, -13)], {}, [])
        link.arm(SimpleNamespace(calibration=calibration, plotter=BenchPlotter()))
        outside = np.full_like(frame, 90)
        outside[80:176, 100:220] = small_wafer_frame()[470:566, 850:970]
        self.assertIsNone(detect_near_calibration(outside, calibration))
        link.camera_frame = Mock(side_effect=lambda: (outside, time.monotonic()))
        self.assertEqual(link.recipe_zone_error(), 'ZONE_BUSY')
        link.disc_detector = DiscArrivalDetector(outside.shape, calibration, 28)
        self.assertIsNone(link.disc_detector(outside))
        self.assertEqual(link.recipe_zone_error(), 'ZONE_BUSY')
        link.disc_detector = None
        link.camera_frame = Mock(side_effect=lambda: (frame, time.monotonic()))
        self.assertEqual(link.recipe_zone_error(), 'ZONE_BUSY')
        link.last_position = {'xy': (0., 0.)}

        deadline = time.monotonic() + 3.
        while not link.publish.called and time.monotonic() < deadline:
            link.observe()
            time.sleep(.01)

        self.assertIsNotNone(link.arrival)
        link.publish.assert_called_once_with(
            EVENT, {'type': 'AUX_AT_MARK', 'arrivalId': link.arrival.id, 'discNo': None},
        )

    def test_r1_logs_outside_calibration_once_without_reporting_arrival(self):
        link = R1Link(None, Mock(), Mock(), Mock(), Mock())
        self.addCleanup(link.close)
        calibration = Mock()
        calibration.project.side_effect = ValueError('보정 영역 밖')
        link.setup = SimpleNamespace(calibration=calibration)
        link.detector = Mock()
        link.camera_frame = Mock()
        link.publish = Mock(return_value=True)
        link.last_position = {'xy': (0., 0.)}
        found = SimpleNamespace(pose=np.eye(3))

        with patch('r1_link.time.monotonic') as clock:
            def observe(stamp, detection):
                clock.return_value = stamp
                link.camera_frame.return_value = (object(), stamp)
                link.detector.latest.return_value = (stamp, detection, 0., '', 0)
                link.observe()

            observe(10., found)
            observe(10.1, found)
            link.log.assert_called_once_with('CAM2 원판 감지 · 보정 범위 밖 · AUX_AT_MARK 미발행')
            link.publish.assert_not_called()
            self.assertIsNone(link.arrival)

            observe(10.2, None)
            observe(11., None)
            observe(11.1, found)
            self.assertEqual(link.log.call_count, 2)
            link.publish.assert_not_called()

            calibration.project.side_effect = None
            observe(11.2, found)
            link.publish.assert_called_once_with(
                EVENT, {'type': 'AUX_AT_MARK', 'arrivalId': link.arrival.id, 'discNo': None}
            )

    def test_recipe_replies_correlate_and_old_duplicates_do_not_reapply(self):
        link = R1Link(None, Mock(), Mock(), Mock(), Mock())
        self.addCleanup(link.close)
        link.publish = Mock()
        link.available = Mock(return_value=True)
        empty, _ = synthetic_frame(wafer_present=False)
        link.camera_frame = Mock(side_effect=lambda: (empty, time.monotonic()))
        initial = dict(lotNo='L-OLD', recipeId=1, recipeVersion=2)
        next_recipe = dict(lotNo='L-NEW', recipeId=3, recipeVersion=1)
        previous = dict(cmd='APPLY_RECIPE', cmdId='old', params={'marking': 'CIRCLE'}, **initial)
        current = dict(previous, cmdId='new', **next_recipe)

        link.handle(previous)
        link.publish.assert_called_with(REPLY, dict(cmdId='old', status='DONE', **initial))
        link.handle(current)
        link.publish.assert_called_with(REPLY, dict(cmdId='new', status='DONE', **next_recipe))
        link.handle(previous)
        link.publish.assert_called_with(REPLY, dict(cmdId='old', status='DONE', **initial))
        self.assertEqual(link.applied_recipe, next_recipe)

        link.handle(dict(previous, recipeId=2))
        link.publish.assert_called_with(REPLY, dict(cmdId='old', status='ERR', reason='CMD_ID_CONFLICT'))
        link.handle(dict(previous, cmdId='invalid', recipeVersion=True))
        link.publish.assert_called_with(REPLY, dict(cmdId='invalid', status='ERR', reason='INVALID_RECIPE'))
        link.handle(dict(previous, cmdId='rollback'))
        link.publish.assert_called_with(REPLY, dict(cmdId='rollback', status='DONE', **initial))
        link.handle(dict(cmd='STATE?', cmdId='state'))
        status = link.publish.call_args.args[1]
        self.assertEqual({key: status[key] for key in initial}, initial)

    def test_r1_reports_empty_once_after_0_7_s_and_retries_failed_publish(self):
        link = R1Link(None, Mock(), Mock(), Mock(), Mock())
        self.addCleanup(link.close)
        link.arrival = Arrival('wafer-at-mark', last_sent=10.)
        link.detector = Mock()
        link.camera_frame = Mock()
        link.publish = Mock(side_effect=[False, True])
        event = {'type': 'AUX_EMPTY', 'arrivalId': 'wafer-at-mark'}

        with patch('r1_link.time.monotonic') as clock:
            def observe(stamp, error=''):
                clock.return_value = stamp
                link.camera_frame.return_value = (object(), stamp)
                link.detector.latest.return_value = (stamp, None, 0., error, 0)
                link.observe()

            observe(10.1)
            observe(10.6, 'detector error')
            observe(10.8)
            observe(11.45)
            link.publish.assert_not_called()
            observe(11.52)
            link.publish.assert_called_once_with(EVENT, event)
            self.assertIsNotNone(link.arrival)
            observe(11.62)
            self.assertIsNone(link.arrival)
            observe(11.72)
            self.assertEqual(link.publish.call_count, 2)
            link.publish.assert_called_with(EVENT, event)

    def test_recipe_uses_newest_camera_frame_before_arrival_is_processed(self):
        link = R1Link(None, Mock(), Mock(), Mock(), Mock())
        self.addCleanup(link.close)
        link.publish = Mock()
        link.available = Mock(return_value=True)
        empty, _ = synthetic_frame(wafer_present=False)
        occupied, _ = synthetic_frame()
        link.camera_frame = Mock(side_effect=lambda: (empty, time.monotonic()))
        previous = dict(cmd='APPLY_RECIPE', cmdId='old', lotNo='L-OLD',
                        recipeId=1, recipeVersion=2, params={'marking': 'CIRCLE'})
        link.handle(previous)
        link.publish.assert_called_with(REPLY, dict(cmdId='old', status='DONE',
                                                    lotNo='L-OLD', recipeId=1, recipeVersion=2))
        link.detector = Mock()
        link.detector.latest.return_value = (time.monotonic(), None, 0., '', 0)
        link.camera_frame = Mock(side_effect=lambda: (occupied, time.monotonic()))

        link.handle(dict(previous, cmdId='new', lotNo='L-NEW', recipeId=2, recipeVersion=3))
        self.assertIsNone(link.arrival)
        link.publish.assert_called_with(REPLY, dict(cmdId='new', status='ERR', reason='ZONE_BUSY'))

        link.camera_frame = Mock(return_value=(None, 0.))
        link.handle(dict(previous, cmdId='no-frame', lotNo='L-NEW'))
        link.publish.assert_called_with(REPLY, dict(cmdId='no-frame', status='ERR', reason='ZONE_UNCONFIRMED'))
        link.handle(dict(cmd='STATE?', cmdId='state'))
        status = link.publish.call_args.args[1]
        self.assertEqual((status['lotNo'], status['recipeId'], status['recipeVersion']), ('L-OLD', 1, 2))

    def test_saved_profile_restores_only_under_matching_work_offsets(self):
        with tempfile.TemporaryDirectory() as folder:
            subprocess.run([sys.executable, str(MARKING / 'cam2/align_test.py'), '--self-test', folder],
                           cwd=MARKING, check=True, timeout=50)
            result = json.loads((Path(folder) / 'self_test.json').read_text(encoding='utf-8'))
            self.assertTrue(result['plotter_port_checked_and_restored'])
            self.assertTrue(result['planned_ring_matches_marking_and_clears'])
            self.assertTrue(result['profile_survives_window_restart'])
            self.assertTrue(result['profile_loads_without_wafer'])
            self.assertTrue(result['belt_extension_preserves_side_lines_and_restores_without_wafer'])
            self.assertTrue(result['changed_wco_rejected_without_motion'])
            self.assertTrue(result['automatic_detect_mark_raise_park_and_verify'])

    def test_automatic_z_moves_in_mm_and_mm_per_min_after_inch_modal_state(self):
        controller = ModalZController()
        plotter = SerialPlotter('EMULATOR', serial_factory=lambda **_: controller)
        self.addCleanup(plotter.close)
        status = plotter.ready()
        self.assertEqual(plotter.settings['$/report_inches'], 'false')
        self.assertIn('G20', plotter.modal)
        self.assertIn('G93', plotter.modal)

        arrived = move_z(plotter, -.4, status['wco'])

        self.assertEqual(controller.z_moves, [(-.4, 100.)])
        self.assertEqual(controller.distance_mode, 'G90')
        self.assertAlmostEqual(arrived['MPos'][2], -.4)

    def test_automatic_z_sends_no_move_if_controller_rejects_mode_setup(self):
        controller = ModalZController()
        controller.error_command = 'G21 G90 G94'
        plotter = SerialPlotter('EMULATOR', serial_factory=lambda **_: controller)
        self.addCleanup(plotter.close)
        status = plotter.ready()

        with self.assertRaisesRegex(MotionError, 'error:2'):
            move_z(plotter, -.4, status['wco'])

        self.assertFalse(controller.z_moves)
        self.assertEqual(controller.z, 0.)

    def test_contact_guard_is_checked_after_mode_setup_and_before_z_command(self):
        controller = ModalZController()
        plotter = SerialPlotter('EMULATOR', serial_factory=lambda **_: controller)
        self.addCleanup(plotter.close)
        status = plotter.ready()

        def camera_fault():
            self.assertEqual(controller.unit_mode, 'G21')
            raise MotionError('CAM2 error')

        with self.assertRaisesRegex(MotionError, 'CAM2 error'):
            move_z(plotter, -.4, status['wco'], before_send=camera_fault)
        self.assertFalse(controller.z_moves)


class R1CircleVerificationTests(unittest.TestCase):
    def setUp(self):
        self.before, self.pose = synthetic_frame(angle=0)
        self.calibration = SimpleNamespace(matrix=np.linalg.inv(self.pose))
        self.target = self.plan('D1')

    @staticmethod
    def ring(center, radius=.75):
        angles = np.linspace(0., 2 * np.pi, 25)
        return np.asarray(center) + np.column_stack((np.cos(angles), np.sin(angles))) * radius

    def plan(self, die, radius=.75):
        center = np.asarray(DIES[die])
        return {'die': die, 'sticker_mm': center, 'work_mm': center, 'circle_work_mm': self.ring(center, radius),
                'circle_sticker_mm': self.ring(center, radius)}

    def verify(self, after, targets=None, margin=1.5):
        return verify_circles(self.before, self.pose, after, self.pose, targets or [self.target],
                              calibration=self.calibration, outside_margin_mm=margin)

    def test_ring_at_or_across_tolerance_boundary(self):
        center = self.target['sticker_mm']
        for shift, expected in ((0., 'OK'), (1.2, 'OK'), (1.8, 'OK'), (2.6, 'OK'),
                                (3.0, 'OK'), (3.35, 'OUTSIDE')):
            with self.subTest(shift=shift):
                rim = self.ring(center + [shift, 0.])
                after, _ = synthetic_frame(angle=0, circles=[rim])
                self.assertEqual(self.verify(after)[0]['result'], expected)
        after, _ = synthetic_frame(angle=0, circles=[self.ring(center + [1.2, 0.])])
        self.assertNotEqual(self.verify(after, margin=0.)[0]['result'], 'OK')

    def test_distance_checks_between_vertices_and_includes_tangency(self):
        rim = np.array([[2.25, -.5], [3., -.5], [3., .5], [2.25, .5]])
        self.assertTrue(all(np.linalg.norm(point) > 2.25 for point in rim))
        self.assertAlmostEqual(_distance_to_ink(np.zeros(2), [rim]), 2.25)

    def test_active_plan_radius_changes_the_tolerance(self):
        center = self.target['sticker_mm']
        after, _ = synthetic_frame(angle=0, circles=[self.ring(center + [3.22, 0.])])
        self.assertEqual(self.verify(after)[0]['result'], 'OUTSIDE')
        self.assertEqual(self.verify(after, [self.plan('D1', radius=1.)])[0]['result'], 'OK')

    def test_distance_is_measured_in_calibrated_g54(self):
        center = self.target['sticker_mm']
        sticker_to_work = np.diag([1.5, 1., 1.])
        self.calibration.matrix = sticker_to_work @ np.linalg.inv(self.pose)
        self.target['work_mm'] = transform(sticker_to_work, [center])[0]
        self.target['circle_work_mm'] = self.ring(self.target['work_mm'])
        sticker_rim = transform(np.linalg.inv(sticker_to_work),
                                self.ring(self.target['work_mm'] + [3.35, 0.]))
        after, _ = synthetic_frame(angle=0, circles=[sticker_rim])
        self.assertEqual(self.verify(after)[0]['result'], 'OUTSIDE')

    def test_half_circle_dot_non_circular_outline_and_old_ink_are_not_verified(self):
        center = self.target['sticker_mm']
        for segments in (13, 21):
            after = self.before.copy()
            arc = transform(self.pose, self.ring(center)[:segments]).round().astype(np.int32)
            cv2.polylines(after, [arc], False, (20, 20, 190), 3, cv2.LINE_AA)
            self.assertEqual(self.verify(after)[0]['result'], 'UNKNOWN')
        dot, _ = synthetic_frame(angle=0, ink=[center])
        self.assertEqual(self.verify(dot)[0]['result'], 'UNKNOWN')
        square = self.before.copy()
        corners = center + np.array([[-.65, -.65], [.65, -.65], [.65, .65], [-.65, .65]])
        box = transform(self.pose, corners).round().astype(np.int32)
        cv2.polylines(square, [box], True, (20, 20, 190), 3, cv2.LINE_AA)
        self.assertEqual(self.verify(square)[0]['result'], 'UNKNOWN')
        self.before, _ = synthetic_frame(angle=0, circles=[self.ring(center)])
        self.assertEqual(self.verify(self.before.copy())[0]['result'], 'MISSING')

    def test_one_ring_only_verifies_its_own_die(self):
        after, _ = synthetic_frame(angle=0, circles=[self.ring(DIES['D1'])])
        results = self.verify(after, [self.target, self.plan('D2')])
        self.assertEqual([(row['die'], row['result']) for row in results], [('D1', 'OK'), ('D2', 'MISSING')])

    def test_wrong_die_ring_is_not_absorbed_by_a_second_good_ring(self):
        d2 = self.plan('D2')
        after, _ = synthetic_frame(angle=0, circles=[self.ring((3., 5.25)), self.ring(DIES['D2'])])
        for targets in ([self.target, d2], [d2, self.target]):
            results = {row['die']: row for row in self.verify(after, targets)}
            self.assertEqual(results['D1']['result'], 'OUTSIDE')
            self.assertEqual(results['D1']['reason'], 'CIRCLE_OUTSIDE_DIE')
            self.assertEqual(results['D2']['result'], 'OK')

    def test_complete_ring_beyond_die_is_outside_even_if_it_hits_tolerance(self):
        planned = self.plan('D1')
        planned['work_mm'] = np.array([-2., 5.25])
        planned['circle_work_mm'] = self.ring(planned['work_mm'])
        for x in (-.75, .1):
            after, _ = synthetic_frame(angle=0, circles=[self.ring([x, 5.25])])
            results = self.verify(after, [planned, self.plan('D2')])
            self.assertEqual([(row['die'], row['result']) for row in results],
                             [('D1', 'OUTSIDE'), ('D2', 'MISSING')])


class WaferMapContactTests(unittest.TestCase):
    def setUp(self):
        self.frame, self.pose = synthetic_frame(angle=0)
        self.detection = SimpleNamespace(pose=self.pose, fiducials=transform(self.pose, FIDS))
        self.camera = Mock(error='')
        self.camera.binding.return_value = {'camera': 'simulation'}
        self.camera.snapshot.side_effect = lambda *_: (self.frame, time.monotonic())
        self.plotter = BenchPlotter()
        park = [0., -12.]
        self.plotter.xy = park[:]
        wco = [0., 0., 0.]
        corners = [(-10.5, 10.5), (10.5, 10.5), (10.5, -10.5), (-10.5, -10.5)]
        calibration = Calibration.fit(transform(self.pose, corners), corners, self.camera.binding(), wco)
        calibration.check(transform(self.pose, [(0., 0.)])[0], (0., 0.))
        self.setup = MarkSetup(self.camera, self.plotter, calibration, (self.plotter.epoch, wco),
                               park, 0., -.4, 30)
        point = list(DIES['D1'])
        targets = targets_for(self.pose, ['D1'])
        targets[0]['work_mm'] = point
        inspection = Inspection('NG', [{'id': 'D1', 'state': 'OPEN'}], {'D1': point})
        self.plan = WaferMap(self.detection, inspection, [], targets)
        scan = patch('aligned_mark.scan_wafer_map', return_value=(self.plan, self.frame))
        scan.start()
        self.addCleanup(scan.stop)

    @staticmethod
    def rings(points):
        angles = np.linspace(0., 2*np.pi, 25)
        offsets = np.column_stack((np.cos(angles), np.sin(angles))) * (CIRCLE_DIAMETER_MM / 2)
        return [np.asarray(point) + offsets for point in points]

    def assert_no_contact(self):
        self.assertTrue(any(command.startswith('$J=') for command in self.plotter.commands))
        self.assertFalse(any(command.startswith('G53 G1 Z') for command in self.plotter.commands))
        self.assertFalse(any(command.startswith('G53 G1 X') for command in self.plotter.commands))

    def obscure_marks(self, indices, color=(35, 150, 40), frame=None):
        frame = (self.frame if frame is None else frame).copy()
        for x, y in self.detection.fiducials[list(indices)].round().astype(int):
            frame[y-21:y+22, x-22:x+23] = color
        return frame

    def test_standalone_uses_work_zone_to_start_with_a_bright_background(self):
        empty, frame = bright_background_frames()
        corners = [(-13, 13), (13, 13), (13, -13), (-13, -13)]
        self.setup.calibration = Calibration.fit(
            WORK_ZONE_PIXELS, corners, self.camera.binding(), self.setup.origin[1],
        )
        marker = StandaloneMarker(self.setup)
        start = time.monotonic()
        sample = [(empty, start+.1), (empty, start+.9)]
        sample.extend((frame, start+t) for t in (1., 1.11, 1.22, 1.33))

        with patch.object(marker, 'frames', return_value=iter(sample)), patch.object(marker, 'guard'):
            with patch('standalone_mark.mark_defects', return_value=SimpleNamespace(state='NO_DEFECT')) as mark:
                marker.run_session(Mock())

        mark.assert_called_once()
        np.testing.assert_allclose(
            mark.call_args.kwargs['reference'], detect_near_calibration(frame, self.setup.calibration).pose,
        )

    def r1_link(self, folder=None):
        link = R1Link(folder, Mock(), Mock(), Mock(), Mock())
        self.addCleanup(link.close)
        link.setup = self.setup
        link.permit.set()
        link.connected.set()
        return link

    def test_r1_reports_parked_after_mark_err_only_after_fresh_controller_read(self):
        link = self.r1_link()
        link.publish = Mock()
        link.complete = Mock()
        link.arrival = Arrival('arrived', stop_pose=self.pose, attempts=1)
        # Simulate the position cache that existed before MARK started.
        link.last_position, link.last_poll = self.plotter.query(), time.monotonic()
        failed = Future()
        failed.set_exception(MotionError('원판이 이동했습니다. 0.706 mm'))
        link.task = ('mark', {'cmdId': 'failed-mark'}, failed)
        link.finish()
        link.complete.assert_called_once_with({'cmdId': 'failed-mark'}, [
            (REPLY, {'cmdId': 'failed-mark', 'status': 'ERR',
                     'reason': '원판이 이동했습니다. 0.706 mm', 'penClear': False}),
        ])
        self.assertIsNone(link.arrival.stop_pose)
        link.handle({'cmdId': 'pending', 'cmd': 'STATE?'})
        self.assertFalse(link.publish.call_args.args[1]['penClear'])
        link.task[2].result(timeout=2.)
        link.finish()
        link.handle({'cmdId': 'recovered', 'cmd': 'STATE?'})
        reply = link.publish.call_args.args[1]
        self.assertTrue(reply['healthy'] and reply['ready'] and reply['penClear'])
        self.assertFalse(reply['acceptsMark'])
        self.assertIsNone(reply['activeCmdId'])
        self.assertIs(link.setup, self.setup)
        self.assertFalse(self.plotter.commands)

    def test_r1_leaves_pen_not_ready_if_mark_err_recheck_finds_it_away_from_park(self):
        link = self.r1_link()
        link.publish = Mock()
        link.complete = Mock()
        link.arrival = Arrival('arrived', stop_pose=self.pose, attempts=1)
        link.last_position, link.last_poll = self.plotter.query(), time.monotonic()
        self.plotter.xy = [-1., -12.]
        failed = Future()
        failed.set_exception(MotionError('검증 실패'))
        link.task = ('mark', {'cmdId': 'failed-mark'}, failed)
        link.finish()
        self.assertIsInstance(link.task[2].exception(timeout=2.), MotionError)
        link.finish()
        link.handle({'cmdId': 'unsafe', 'cmd': 'STATE?'})
        reply = link.publish.call_args.args[1]
        self.assertFalse(reply['ready'] or reply['penClear'])
        self.assertIsNone(link.setup)
        self.assertFalse(self.plotter.commands)

    def failed_mark_after_plotter_stop(self, error, before_finish=None):
        link = self.r1_link()
        link.publish = Mock()
        link.complete = Mock()
        link.arrival = Arrival('arrived', stop_pose=self.pose, attempts=1)
        link.last_position, link.last_poll = self.plotter.query(), time.monotonic()
        # aligned_mark stops the plotter itself when an error happens while not parked.
        self.plotter.mark_error_stop = self.plotter.stop()
        if before_finish:
            before_finish()
        failed = Future()
        failed.set_exception(error)
        link.task = ('mark', {'cmdId': 'failed-mark'}, failed)
        link.finish()
        return link

    def test_r5_07_mark_err_after_plotter_stop_recovers_when_reread_at_park(self):
        link = self.failed_mark_after_plotter_stop(MotionError('원판이 이동했습니다. 0.9 mm'))
        self.assertEqual(link.task[0], 'recover-stopped')
        # The periodic tick must not disarm while the stopped plotter is re-read.
        link.tick()
        self.assertIs(link.setup, self.setup)
        link.task[2].result(timeout=3.)
        link.finish()
        self.assertFalse(self.plotter.cancel.is_set())
        link.handle({'cmdId': 'recovered', 'cmd': 'STATE?'})
        reply = link.publish.call_args.args[1]
        self.assertTrue(reply['healthy'] and reply['ready'] and reply['penClear'])
        self.assertIsNone(reply['activeCmdId'])
        self.assertIs(link.setup, self.setup)
        self.assertFalse(self.plotter.commands)

    def test_r5_07_mark_err_after_plotter_stop_disarms_when_reread_is_away_from_park(self):
        self.plotter.xy = [-1., -12.]
        link = self.failed_mark_after_plotter_stop(MotionError('원형 이동 중 XY 또는 펜 높이를 확인하지 못했습니다.'))
        self.assertIsInstance(link.task[2].exception(timeout=3.), MotionError)
        link.finish()
        self.assertIsNone(link.setup)
        self.assertTrue(self.plotter.cancel.is_set())

    def test_r5_07_mark_err_after_plotter_stop_disarms_when_reread_fails(self):
        def lose_usb():
            self.plotter.read_status = Mock(side_effect=MotionError('USB 상태 수신이 종료되었습니다.'))
        link = self.failed_mark_after_plotter_stop(MotionError('원판이 이동했습니다.'), lose_usb)
        self.assertIsInstance(link.task[2].exception(timeout=3.), MotionError)
        link.finish()
        self.assertIsNone(link.setup)
        self.assertTrue(self.plotter.cancel.is_set())

    def test_r1_41_state_reports_current_cam2_occupancy(self):
        link = self.r1_link()
        link.publish = Mock()
        link.last_position, link.last_poll = self.plotter.query(), time.monotonic()
        link.handle({'cmdId': 'start', 'cmd': 'STATE?'})
        reply = link.publish.call_args.args[1]
        self.assertIsNone(reply['auxOccupied'])            # before the first detection: unknown, not empty
        self.assertIsNone(reply['auxArrivalId'])
        link.aux_empty_at = time.monotonic()               # empty confirmed for EMPTY_DWELL_S
        link.handle({'cmdId': 'empty', 'cmd': 'STATE?'})
        self.assertIs(link.publish.call_args.args[1]['auxOccupied'], False)
        link.aux_empty_at = time.monotonic() - 5.          # expired view
        link.handle({'cmdId': 'expired', 'cmd': 'STATE?'})
        self.assertIsNone(link.publish.call_args.args[1]['auxOccupied'])
        link.arrival = Arrival('cam2-seen')
        link.handle({'cmdId': 'seen', 'cmd': 'STATE?'})
        reply = link.publish.call_args.args[1]
        self.assertIs(reply['auxOccupied'], True)
        self.assertEqual('cam2-seen', reply['auxArrivalId'])

    def test_r1_41_detection_error_reports_unknown(self):
        link = self.r1_link()
        link.publish = Mock()
        link.last_position, link.last_poll = self.plotter.query(), time.monotonic()
        link.aux_empty_at = time.monotonic()
        stamp = time.monotonic()
        link.camera_frame = Mock(return_value=(np.zeros((4, 4, 3), np.uint8), stamp))
        link.detector = Mock()
        link.detector.latest.return_value = (stamp, None, None, 'detector failed', None)
        link.observe()
        link.handle({'cmdId': 'error', 'cmd': 'STATE?'})
        self.assertIsNone(link.publish.call_args.args[1]['auxOccupied'])

    def test_r5_07_operator_stop_after_permit_check_keeps_plotter_stopped(self):
        # Plotter already stopped by the MARK error; the GUI stop disarms R1 and stops again
        # right when the compare-and-release section is entered.
        plotter = self.plotter

        class GuiStopOnEnter:
            def __init__(self, link):
                self.link = link
            def __enter__(self):
                self.link.disarm('즉시 정지 · R1 자동 운전 해제', stop=False)
                plotter.stop()
            def __exit__(self, *_):
                return False

        holder = {}
        def install():
            plotter.home_lock = GuiStopOnEnter(holder['link'])
        link = self.r1_link()
        holder['link'] = link
        link.publish = Mock()
        link.complete = Mock()
        link.arrival = Arrival('arrived', stop_pose=self.pose, attempts=1)
        link.last_position, link.last_poll = self.plotter.query(), time.monotonic()
        plotter.mark_error_stop = plotter.stop()
        install()
        failed = Future()
        failed.set_exception(MotionError('원판이 이동했습니다.'))
        link.task = ('mark', {'cmdId': 'failed-mark'}, failed)
        link.finish()
        self.assertIsInstance(link.task[2].exception(timeout=3.), MotionError)
        link.finish()
        self.assertIsNone(link.setup)
        self.assertTrue(plotter.cancel.is_set())

    def test_r5_07_stop_before_mark_error_is_not_recovered(self):
        # An operator stop came first; the MARK error then found cancel already set and issued no stop.
        def operator_stop_first():
            self.plotter.mark_error_stop = None
        link = self.failed_mark_after_plotter_stop(MotionError('원판이 이동했습니다.'), operator_stop_first)
        self.assertIsNone(link.task)
        self.assertIsNone(link.setup)
        self.assertTrue(self.plotter.cancel.is_set())

    def test_r5_07_stop_after_mark_error_is_not_recovered(self):
        link = self.failed_mark_after_plotter_stop(MotionError('원판이 이동했습니다.'), self.plotter.stop)
        self.assertIsNone(link.task)
        self.assertIsNone(link.setup)
        self.assertTrue(self.plotter.cancel.is_set())

    def test_r5_07_stop_inside_compare_and_release_window_keeps_plotter_stopped(self):
        plotter = self.plotter

        class StopOnEnter:
            # Another stop arrives right as the compare-and-release section is entered.
            def __enter__(self):
                plotter.stop()
            def __exit__(self, *_):
                return False

        def install():
            plotter.home_lock = StopOnEnter()
        link = self.failed_mark_after_plotter_stop(MotionError('원판이 이동했습니다.'), install)
        self.assertIsInstance(link.task[2].exception(timeout=3.), MotionError)
        link.finish()
        self.assertIsNone(link.setup)
        self.assertTrue(plotter.cancel.is_set())

    def test_r5_07_stop_right_after_release_is_not_lost(self):
        plotter = self.plotter

        def install():
            original = plotter.cancel.clear
            def clear_then_stop():
                original()
                plotter.stop()
            plotter.cancel.clear = clear_then_stop
        link = self.failed_mark_after_plotter_stop(MotionError('원판이 이동했습니다.'), install)
        self.assertIsInstance(link.task[2].exception(timeout=3.), MotionError)
        link.finish()
        self.assertIsNone(link.setup)
        self.assertTrue(plotter.cancel.is_set())

    def test_r5_07_explicit_stop_is_never_cleared_automatically(self):
        link = self.failed_mark_after_plotter_stop(Cancelled('중지됨'))
        self.assertIsNone(link.task)
        self.assertIsNone(link.setup)
        self.assertTrue(self.plotter.cancel.is_set())

    def test_r5_07_stop_requested_during_reread_keeps_plotter_stopped(self):
        original = self.plotter.read_status
        calls = []

        def read_then_stop(timeout=2):
            calls.append(timeout)
            if len(calls) == 1:
                self.plotter.stop()
            return original(timeout)

        def install():
            self.plotter.read_status = read_then_stop
        link = self.failed_mark_after_plotter_stop(MotionError('원판이 이동했습니다.'), install)
        self.assertIsInstance(link.task[2].exception(timeout=3.), MotionError)
        link.finish()
        self.assertIsNone(link.setup)
        self.assertTrue(self.plotter.cancel.is_set())

    def test_r1_confirms_stop_in_work_zone_with_a_bright_background(self):
        _, frame = bright_background_frames()
        calibration = Calibration.fit(
            WORK_ZONE_PIXELS, [(-13, 13), (13, 13), (13, -13), (-13, -13)],
            self.camera.binding(), self.setup.origin[1],
        )
        calibration.check((910, 535), (0, 0))
        self.setup.calibration = calibration
        self.camera.snapshot.side_effect = lambda *_: (frame, time.monotonic())
        link = self.r1_link()

        (captured, _, found), _, _, _ = link.check_position_and_stop(self.setup, time.monotonic())

        self.assertIs(captured, frame)
        self.assertIsNone(detect(frame))
        np.testing.assert_allclose(found.pose, detect_near_calibration(frame, calibration).pose)

    def test_continuous_stop_restarts_after_motion_and_missing_fiducials(self):
        original = SimpleNamespace(pose=self.pose)
        moved = SimpleNamespace(pose=self.pose.copy())
        moved.pose[0, 2] += 8.
        samples = iter([
            (10., original), (10.25, original), (10.5, original), (10.75, moved),
            (11., moved), (11.25, None), (11.5, moved), (11.75, moved),
            (12., moved), (12.25, moved), (12.5, moved), (12.75, moved), (13., moved),
        ])
        clock = Mock()
        clock.monotonic.return_value = 10.

        def snapshot():
            stamp, detection = next(samples)
            clock.monotonic.return_value = stamp
            return (detection,), stamp

        with patch('r5.workflow.time', clock):
            result = stable_capture(SimpleNamespace(snapshot=snapshot), timeout=3.25,
                                    newer_than=10., detector=lambda frame: frame[0], min_stable_s=1.5)

        self.assertEqual(result[1], 13.)
        self.assertIs(result[2], moved)

    def test_continuous_stop_times_out_after_late_movement(self):
        original = SimpleNamespace(pose=self.pose)
        moved = SimpleNamespace(pose=self.pose.copy())
        moved.pose[0, 2] += 8.
        clock = Mock()
        clock.monotonic.return_value = 10.

        def snapshot():
            stamp = clock.monotonic.return_value + .25
            clock.monotonic.return_value = stamp
            return (original if stamp < 11.5 else moved,), stamp

        with patch('r5.workflow.time', clock):
            with self.assertRaisesRegex(MotionError, '안정적으로 확인하지 못했습니다'):
                stable_capture(SimpleNamespace(snapshot=snapshot), timeout=2.75,
                               newer_than=10., detector=lambda frame: frame[0], min_stable_s=1.5)

    def test_r1_expired_clamped_confirmation_does_not_authorize_marking(self):
        link = self.r1_link()
        link.publish = Mock()
        link.arrival = Arrival('arrived')
        check = {'cmdId': 'cycle-disc-stop-clamped', 'arrivalId': 'arrived'}
        now = time.monotonic()
        result = Future()
        result.set_result(((self.frame, now, SimpleNamespace(pose=self.pose)),
                           self.plotter.query(), now, now))
        link.task = ('check', check, result)

        link.finish()

        reply = link.publish.call_args.args[1]
        self.assertEqual(reply['cmdId'], check['cmdId'])
        self.assertEqual(reply['arrivalId'], check['arrivalId'])
        self.assertFalse(reply['stopped'])
        self.assertIsNone(link.arrival.stop_pose)
        self.assertFalse(self.plotter.commands)

    def test_r1_diagnostic_write_failure_does_not_change_mark_error(self):
        with tempfile.TemporaryDirectory() as folder:
            link = self.r1_link(Path(folder))
            link.publish = Mock(return_value=True)
            link.db = sqlite3.connect(':memory:')
            link.db.execute('CREATE TABLE jobs (id TEXT PRIMARY KEY, request TEXT, result TEXT)')
            link.applied_recipe['lotNo'] = 'LOT-TEST'
            link.arrival = Arrival('arrived')
            now = time.monotonic()
            detection = detect_near_calibration(self.frame, self.setup.calibration)
            checked = Future()
            checked.set_result(((self.frame, now, detection), self.plotter.query(), now, now + 3.))
            link.task = ('check', {'cmdId': 'cycle-disc-stop-clamped', 'arrivalId': 'arrived'}, checked)
            link.finish()
            shifted, _ = synthetic_frame(angle=0, shift=(14, 0))
            self.camera.snapshot.side_effect = lambda *_: (shifted, time.monotonic())
            body = {'cmdId': 'pre-mark-drift', 'arrivalId': 'arrived', 'discNo': 19, 'markFrame': 'sticker-v0.2',
                    'targets': [{'die': 'D1', 'markMm': {'x': -5.25, 'y': 5.25}}]}

            def fail_second_image(path, image):
                if path.name == 'failure.png':
                    raise OSError('simulated write failure')
                write_image(path, image)

            with patch('r1_link.write_image', side_effect=fail_second_image) as writer:
                link.accept_mark(body)
                link.task[2].exception(timeout=5.)
                link.finish()
                link.photo_worker.submit(lambda: None).result(timeout=5.)

            reply = link.publish.call_args.args[1]
            self.assertEqual((reply['cmdId'], reply['status'], reply['penClear']), ('pre-mark-drift', 'ERR', False))
            self.assertIn('기준점 이동', reply['reason'])
            self.assertFalse(self.plotter.commands)
            self.assertIsNone(link.arrival.stop_capture)
            self.assertEqual(writer.call_count, 2)
            self.assertIn('pre-mark-drift · simulated write failure', link.photo_messages.get_nowait())
            self.assertEqual(list(link.photo_root.glob('virtual/*/*')), [])

    def test_r1_marks_two_targets_with_holder_occlusion_and_verifies_at_park(self):
        link = self.r1_link()
        points = {die: list(DIES[die]) for die in ('D2', 'D3')}
        covered = self.obscure_marks([0])
        self.assertIsNone(detect(covered))
        verified_frame, _ = synthetic_frame(angle=0, circles=self.rings(points.values()))
        marked = []
        self.camera.add_circle.side_effect = marked.append

        def snapshot(*_):
            if self.plotter.xy != self.setup.park:
                return covered, time.monotonic()
            return (verified_frame if marked else self.frame), time.monotonic()

        self.camera.snapshot.side_effect = snapshot
        result = link.run_mark(self.setup, self.pose, points)

        self.assertEqual(result.state, 'VERIFIED')
        self.assertEqual(len(marked), len(points))
        for path, xy in zip(marked, points.values()):
            np.testing.assert_allclose(np.mean(path[:-1], axis=0), xy, atol=.001)
        traces = [cmd for cmd in self.plotter.commands if cmd.startswith('G53 G1 X')]
        self.assertEqual(len(traces), 24 * len(points))
        self.assertEqual(sum(command.startswith('$J=') for command in self.plotter.commands), 3)
        self.assertEqual(self.plotter.xy, self.setup.park)
        self.assertEqual(self.plotter.z, self.setup.up)

    def test_r1_uses_fixed_coordinates_after_confirming_the_clamped_wafer(self):
        link = self.r1_link()
        link.db = sqlite3.connect(':memory:')
        link.db.execute('CREATE TABLE jobs (id TEXT PRIMARY KEY, request TEXT, result TEXT)')
        link.publish = Mock(return_value=True)
        link.applied_recipe['lotNo'] = 'LOT-TEST'
        now = time.monotonic()
        link.last_position, link.last_poll = self.plotter.query(), now
        link.arrival = Arrival('arrived', stop_pose=self.pose, stop_id='cycle-disc-stop-clamped',
                               stop_until=now + 5.)
        points = {die: list(DIES[die]) for die in ('D2', 'D3')}
        covered = self.obscure_marks(range(3))
        after, _ = synthetic_frame(angle=0, circles=self.rings(points.values()))
        self.camera.snapshot.side_effect = lambda *_: (
            covered if self.plotter.xy != self.setup.park else after if self.camera.add_circle.called else self.frame,
            time.monotonic(),
        )
        body = {'cmdId': 'clamped-mark', 'arrivalId': 'arrived', 'discNo': 22, 'markFrame': 'sticker-v0.2',
                'targets': [{'die': die, 'markMm': {'x': x, 'y': y}} for die, (x, y) in points.items()]}
        with patch('aligned_mark.check_at_contact') as check_at_xy:
            link.accept_mark(body)
            result = link.task[2].result(timeout=8.)
            check_at_xy.assert_not_called()
        self.assertEqual(result.state, 'VERIFIED')
        self.assertEqual(self.camera.add_circle.call_count, 2)
        self.assertEqual(sum(command.startswith('$J=') for command in self.plotter.commands), 3)
        self.assertEqual((self.plotter.xy, self.plotter.z), (self.setup.park, self.setup.up))

    def test_r1_clamped_wafer_still_requires_live_camera_before_lowering(self):
        link = self.r1_link()
        self.camera.snapshot.side_effect = lambda *_: (
            self.frame, time.monotonic() if self.plotter.xy == self.setup.park else time.monotonic() - 1.,
        )
        with self.assertRaisesRegex(MotionError, '최신 영상'):
            link.run_mark(self.setup, self.pose, {'D1': list(DIES['D1'])}, fixed_coordinates=True)
        self.assert_no_contact()

    def test_r1_clamped_wafer_keeps_fixed_coordinates_when_landing_frame_differs(self):
        link = self.r1_link()
        shifted_frame, _ = synthetic_frame(angle=0, shift=(12, 0))
        points = {'D1': list(DIES['D1'])}
        after, _ = synthetic_frame(angle=0, circles=self.rings(points.values()))

        def frame_at_position(*_):
            if self.plotter.xy != self.setup.park:
                return shifted_frame, time.monotonic()
            frame = after if self.camera.add_circle.called else self.frame
            return frame, time.monotonic()

        self.camera.snapshot.side_effect = frame_at_position
        with patch('aligned_mark.detect_near_calibration', wraps=detect_near_calibration) as detect_at_xy:
            result = link.run_mark(self.setup, self.pose, points, fixed_coordinates=True)
        self.assertTrue(all(call.args[0] is not shifted_frame for call in detect_at_xy.call_args_list))
        self.assertEqual(result.state, 'VERIFIED')
        self.assertEqual(self.camera.add_circle.call_count, 1)
        self.assertEqual((self.plotter.xy, self.plotter.z), (self.setup.park, self.setup.up))

    def test_r1_blocks_contact_if_camera_fails_after_landing_frame(self):
        link = self.r1_link()

        def contact_then_fail(*args):
            found = check_at_contact(*args)
            self.camera.error = 'Camera capture failed'
            return found

        with patch('aligned_mark.check_at_contact', side_effect=contact_then_fail):
            with self.assertRaisesRegex(MotionError, 'CAM2 오류'):
                link.run_mark(self.setup, self.pose, {'D1': list(DIES['D1'])})
        self.assert_no_contact()

    def test_r1_blocks_contact_when_visible_wafer_has_shifted_after_xy(self):
        link = self.r1_link()
        moved_frame, _ = synthetic_frame(angle=0, shift=(12, 0))
        frames = []

        self.camera.snapshot.side_effect = lambda *_: (
            self.frame if self.plotter.xy == self.setup.park else moved_frame, time.monotonic(),
        )
        original = FiducialTracker.locate

        def tracked(tracker, frame):
            frames.append(frame)
            return original(tracker, frame)
        with patch.object(FiducialTracker, 'locate', tracked):
            with self.assertRaisesRegex(MotionError, r'기준점 이동 0\.7\d+ mm .*3프레임'):
                link.run_mark(self.setup, self.pose, {'D1': list(DIES['D1'])})
        self.assertEqual(len(frames), 3)
        self.assert_no_contact()

    def test_r1_ignores_false_triple_when_remaining_original_marks_are_still(self):
        link = self.r1_link()
        covered = self.obscure_marks([0])
        for index, center in enumerate(self.detection.fiducials.round().astype(int) + [51, 0]):
            cv2.circle(covered, tuple(center), 11, (15, 20, 18), -1, cv2.LINE_AA)
            if index == 0:
                cv2.circle(covered, tuple(center), 6, (255, 255, 252), -1, cv2.LINE_AA)
        found = detect_near_calibration(covered, self.setup.calibration)
        self.assertIsNotNone(found)
        self.assertGreater(np.linalg.norm(found.pose[:2, 2] - self.pose[:2, 2]), 10.)
        after, _ = synthetic_frame(angle=0, circles=self.rings([DIES['D1']]))
        self.camera.snapshot.side_effect = lambda *_: (
            covered if self.plotter.xy != self.setup.park else after if self.camera.add_circle.called else self.frame,
            time.monotonic(),
        )

        result = link.run_mark(self.setup, self.pose, {'D1': list(DIES['D1'])})

        self.assertEqual(result.state, 'VERIFIED')
        self.camera.add_circle.assert_called_once()

    def test_all_three_marks_under_green_holder_block_pen_even_if_wafer_moved(self):
        tracker = FiducialTracker(self.frame, self.detection)
        moved, _ = synthetic_frame(angle=0, shift=(12, 0))
        covered = self.obscure_marks(range(3), frame=moved)
        self.assertIsNone(tracker.locate(covered))
        self.camera.snapshot.side_effect = lambda *_: (
            self.frame if self.plotter.xy == self.setup.park else covered, time.monotonic(),
        )
        with patch('contact_check.CONTACT_TIMEOUT_S', .2):
            with self.assertRaisesRegex(MotionError, '가림 또는 기준점'):
                mark_wafer_map(self.setup, self.plan, lambda _: None)
        self.assert_no_contact()

    def test_same_capture_timestamp_is_counted_once(self):
        tracker = FiducialTracker(self.frame, self.detection)
        moved, _ = synthetic_frame(angle=0, shift=(12, 0))
        samples = [(moved, 10. + offset) for offset in (.1, .1, .2, .2, .3)]
        with patch('contact_check.time.monotonic', return_value=10.), \
                patch('contact_check.contact_frame', side_effect=samples) as capture:
            with self.assertRaisesRegex(MotionError, '3프레임 연속'):
                check_at_contact(self.camera, self.plotter, tracker, None)
        self.assertEqual(capture.call_count, 5)

    def test_missing_mark_without_green_evidence_blocks_pen_and_circle(self):
        missing = self.obscure_marks([0], color=(255, 255, 252))
        self.camera.snapshot.side_effect = lambda *_: (
            self.frame if self.plotter.xy == self.setup.park else missing, time.monotonic(),
        )
        with patch('contact_check.CONTACT_TIMEOUT_S', .2):
            with self.assertRaisesRegex(MotionError, '가림 또는 기준점'):
                mark_wafer_map(self.setup, self.plan, lambda _: None)
        self.assert_no_contact()

    def test_stale_landing_image_blocks_pen_and_circle(self):
        self.camera.snapshot.side_effect = lambda *_: (
            self.frame, time.monotonic() if self.plotter.xy == self.setup.park else time.monotonic() - 1.,
        )
        with self.assertRaisesRegex(MotionError, '최신 CAM2 영상'):
            mark_wafer_map(self.setup, self.plan, lambda _: None)
        self.assert_no_contact()

    def test_wafer_shift_after_xy_blocks_contact_when_fiducials_are_visible(self):
        moved_frame, _ = synthetic_frame(angle=0, shift=(4, 0))
        self.camera.snapshot.side_effect = lambda *_: (
            self.frame if self.plotter.xy == self.setup.park else moved_frame, time.monotonic()
        )
        with self.assertRaisesRegex(MotionError, 'G54 마킹 좌표가 바뀌었습니다'):
            mark_wafer_map(self.setup, self.plan, lambda _: None)
        self.assert_no_contact()

    def test_camera_fault_after_landing_frame_blocks_contact(self):
        def contact_then_fail(*args):
            found = check_at_contact(*args)
            self.camera.error = 'Camera capture failed'
            return found

        with patch('aligned_mark.check_at_contact', side_effect=contact_then_fail):
            with self.assertRaisesRegex(MotionError, 'CAM2 오류'):
                mark_wafer_map(self.setup, self.plan, lambda _: None)
        self.assert_no_contact()

    def test_each_target_rechecks_from_park_and_marks_with_an_occluded_fiducial(self):
        points = {die: list(DIES[die]) for die in ('D1', 'D2')}
        self.plan.inspection = Inspection(
            'NG', [{'id': die, 'state': 'OPEN'} for die in points], points
        )
        self.plan.targets = targets_for(self.pose, list(points))
        for target in self.plan.targets:
            target['work_mm'] = points[target['die']]

        covered = self.obscure_marks([0])
        self.assertIsNone(detect(covered))
        frames = [synthetic_frame(angle=0, circles=self.rings(list(points.values())[:count]))[0] for count in range(3)]
        marked = []
        self.camera.add_circle.side_effect = marked.append

        def snapshot(*_):
            frame = frames[len(marked)] if self.plotter.xy == self.setup.park else covered
            return frame, time.monotonic()

        self.camera.snapshot.side_effect = snapshot
        with patch('aligned_mark.stable_capture', wraps=stable_capture) as capture:
            result = mark_wafer_map(self.setup, self.plan, lambda _: None)

        self.assertEqual(result.state, 'VERIFIED')
        self.assertEqual(len(marked), len(points))
        for path, xy in zip(marked, points.values()):
            np.testing.assert_allclose(np.mean(path[:-1], axis=0), xy, atol=.001)
        traces = [cmd for cmd in self.plotter.commands if cmd.startswith('G53 G1 X')]
        self.assertEqual(len(traces), 24 * len(points))
        self.assertEqual(capture.call_count, 3)
        self.assertEqual(sum(command.startswith('$J=') for command in self.plotter.commands), 4)
        self.assertEqual(self.plotter.xy, self.setup.park)
        self.assertEqual(self.plotter.z, self.setup.up)

    def test_standalone_marks_second_target_directly_and_parks_after_the_last(self):
        points = {die: list(DIES[die]) for die in ('D2', 'D3')}
        inspection = Inspection('NG', [{'id': die, 'state': 'OPEN'} for die in points], points)
        covered = self.obscure_marks([0])
        self.assertIsNone(detect(covered))
        marked_frame, _ = synthetic_frame(angle=0, circles=self.rings(points.values()))
        marked = []
        self.camera.add_circle.side_effect = marked.append

        def snapshot(*_):
            if self.plotter.xy != self.setup.park:
                return covered, time.monotonic()
            return (marked_frame if marked else self.frame), time.monotonic()

        self.camera.snapshot.side_effect = snapshot
        with patch('aligned_mark.stable_inspection', return_value=(inspection, self.frame, self.detection)):
            result = mark_defects(
                self.camera, self.plotter, self.setup.calibration, self.setup.park,
                self.setup.up, self.setup.down, self.setup.origin, self.setup.feed,
                lambda _: None, interlock=StandaloneMarker(self.setup).guard,
                verify_before_approach=True
            )

        self.assertEqual(result.state, 'VERIFIED')
        self.assertEqual(len(marked), len(points))
        for path, xy in zip(marked, points.values()):
            np.testing.assert_allclose(np.mean(path[:-1], axis=0), xy, atol=.001)
        traces = [cmd for cmd in self.plotter.commands if cmd.startswith('G53 G1 X')]
        self.assertEqual(len(traces), 24 * len(points))
        outer_moves = [cmd for cmd in self.plotter.commands if not cmd.startswith('G53 G1 X')]
        self.assertEqual(outer_moves, [
            '$J=G91 G21 X6.000 Y17.250 F30.00',
            'G53 G1 Z-0.400 F100',
            'G53 G1 Z0.000 F100',
            '$J=G91 G21 X0.000 Y-10.500 F30.00',
            'G53 G1 Z-0.400 F100',
            'G53 G1 Z0.000 F100',
            '$J=G91 G21 X-6.000 Y-6.750 F30.00',
        ])
        self.assertEqual(self.plotter.xy, self.setup.park)
        self.assertEqual(self.plotter.z, self.setup.up)

    def test_shift_before_approach_blocks_xy_and_contact(self):
        moved_frame, _ = synthetic_frame(angle=0, shift=(5, 0))
        self.camera.snapshot.side_effect = lambda *_: (moved_frame, time.monotonic())
        with self.assertRaisesRegex(MotionError, 'G54 마킹 좌표가 바뀌었습니다'):
            mark_wafer_map(self.setup, self.plan, lambda _: None)
        self.assertFalse(self.plotter.commands)

    def test_circle_crossing_die_edge_is_rejected_before_motion(self):
        target = self.plan.targets[0]
        target['work_mm'] = [DIES['D1'][0] + 3.8, DIES['D1'][1]]
        with self.assertRaisesRegex(MotionError, '원 둘레가 다이 경계'):
            mark_wafer_map(self.setup, self.plan, lambda _: None)
        self.assertFalse(self.plotter.commands)

    def test_dot_at_correct_center_does_not_verify_as_circle(self):
        after, _ = synthetic_frame(angle=0, ink=[DIES['D1']])
        with patch('aligned_mark.stable_capture', side_effect=[(self.frame, 1., self.detection),
                                                              (after, 2., self.detection)]):
            result = mark_wafer_map(self.setup, self.plan, lambda _: None)
        self.assertEqual(result.state, 'VERIFY_FAILED')
        self.assertEqual(result.checks[0]['result'], 'UNKNOWN')

    def test_same_die_mark_4_62_mm_away_fails(self):
        x, y = DIES['D1']
        misplaced = (x + 3.3, y + np.sqrt(4.62**2 - 3.3**2))
        after, _ = synthetic_frame(angle=0, ink=[misplaced])
        self.assertTrue(verify_marks(self.frame, self.pose, after, self.pose,
                                     self.plan.targets, within_die=True)[0]['verified'])
        with patch('aligned_mark.stable_capture', side_effect=[(self.frame, 1., self.detection),
                                                              (after, 2., self.detection)]):
            result = mark_wafer_map(self.setup, self.plan, lambda _: None)
        self.assertEqual(result.state, 'VERIFY_FAILED')
        self.assertFalse(result.checks[0]['verified'])
        xy_moves = [command for command in self.plotter.commands if command.startswith('$J=')]
        self.assertEqual(len(xy_moves), 2)
        self.assertTrue(all(command.endswith(' F30.00') for command in xy_moves))
        self.assertEqual(self.plotter.xy, self.setup.park)
