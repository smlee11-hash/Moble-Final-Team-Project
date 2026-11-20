import os
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

import time
import unittest
import numpy as np
from PySide6.QtWidgets import QApplication
from robot_teach.cam3_view.app import MainWindow, configure_app


class ScreenTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])
        configure_app(cls.app)

    def setUp(self):
        def forbidden_camera(*args):
            raise AssertionError("모의 시험에서 카메라를 열었습니다")
        self.window = MainWindow(camera_factory=forbidden_camera)

    def tearDown(self):
        self.window.close()

    def test_startup_and_demo_never_open_webcam(self):
        self.assertIsNone(self.window.raw)
        self.assertIsNone(self.window.source)
        self.window.start_demo()
        self.assertEqual(self.window.layout.size, (1280, 720))
        self.assertIn("모의", self.window.status.text())

    def test_three_regions_crop_original_pixels_and_measure_on_frozen_image(self):
        w = self.window
        w.start_demo()
        for name, start, end in (("PICK", (40, 80), (380, 620)), ("A", (470, 170), (780, 530)),
                                 ("B", (880, 170), (1190, 530))):
            w.select_region(name)
            w.set_region(start, end)
        self.assertEqual(set(w.layout.regions), {"PICK", "A", "B"})
        self.assertEqual(w.crops["B"].offset, (880, 170))
        self.assertEqual(w.crops["B"].image.width(), 311)
        w.start_measurement()
        w.measure_point((260, 350))
        w.measure_point((270, 350))
        self.assertIn("10.00 px", w.hint.text())
        w.toggle_freeze()
        self.assertIsNone(w.frozen)
        self.assertEqual(w.measurements, [])

    def test_new_resolution_invalidates_regions_and_measurements(self):
        w = self.window
        w.start_demo()
        w.select_region("A")
        w.set_region((100, 100), (300, 300))
        w.accept_frame(np.zeros((480, 640, 3), np.uint8))
        self.assertEqual(w.layout.regions, {})
        self.assertIsNone(w.frozen)
        self.assertIn("크기가 바뀌어", w.hint.text())

    def test_stream_failure_clears_live_views_and_blocks_new_measurements(self):
        w = self.window
        w.start_demo()
        w.select_region("A")
        w.set_region((100, 100), (300, 300))
        w.toggle_freeze()
        w.demo = False

        class FailedSource:
            def snapshot(self):
                return w.raw, time.monotonic(), 4, False, "연결 끊김"

            def close(self):
                return True

        w.source = FailedSource()
        w.poll()
        self.assertTrue(w.overview.image.isNull())
        self.assertTrue(w.crops["A"].image.isNull())
        self.assertIn("미확인", w.status.text())
        w.start_measurement()
        self.assertIsNone(w.frozen)

    def test_crop_click_maps_to_full_frame(self):
        from PySide6.QtCore import QPointF
        w = self.window
        w.start_demo()
        w.select_region("B")
        w.set_region((880, 170), (1190, 530))
        pane = w.crops["B"]
        pane.resize(622, 722)
        self.assertEqual(pane.original_point(QPointF(100, 100)), (930, 220))


if __name__ == "__main__":
    unittest.main()
