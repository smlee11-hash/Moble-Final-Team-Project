import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from r5.plotter import MotionError, SerialPlotter
from test_station import Emulator


MARKING = Path(__file__).resolve().parents[1]
with patch.object(sys, 'path', [str(MARKING / 'cam2'), *sys.path]):
    from aligned_mark import move_z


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
    def test_saved_profile_restores_only_under_matching_work_offsets(self):
        with tempfile.TemporaryDirectory() as folder:
            subprocess.run([sys.executable, str(MARKING / 'cam2/align_test.py'), '--self-test', folder],
                           cwd=MARKING, check=True, timeout=50)
            result = json.loads((Path(folder) / 'self_test.json').read_text(encoding='utf-8'))
            self.assertTrue(result['profile_survives_window_restart'])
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

        self.assertEqual(controller.z_moves, [(-.4, 60.)])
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
