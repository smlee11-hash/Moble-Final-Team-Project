import json
import os
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
from pathlib import Path
import tempfile
import time
import unittest

import numpy as np
from PySide6.QtWidgets import QApplication

from robot_teach.cam3_view.app import MainWindow, configure_app
from robot_teach.cam3_view.detection import Detection, DetectorSettings
from robot_teach.cam3_view.model import Layout
from robot_teach.cam3_view.vision import VisionJob


class VisionScreenTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])
        configure_app(cls.app)

    def setUp(self):
        def forbidden(*args):
            raise AssertionError("webcam must not open")
        self.window = MainWindow(camera_factory=forbidden)

    def tearDown(self):
        self.window.close()

    def wait_for(self, predicate):
        deadline = time.monotonic() + 3
        while time.monotonic() < deadline:
            self.app.processEvents()
            if predicate():
                return
            time.sleep(0.005)
        self.fail("GUI detector result timeout")

    def test_demo_finds_pickup_and_both_four_receiver_pallets(self):
        w = self.window
        w.start_demo()
        self.wait_for(lambda: len(w.vision_results) == 3)
        self.assertEqual([len(w.vision_results[k].circles) for k in ("PICK", "A", "B")], [1, 4, 4])
        self.assertTrue(all(r.state == "CANDIDATE" for r in w.vision_results.values()))
        self.assertEqual(len(w.overview.detections), 3)
        self.assertEqual(len(w.crops["A"].detections[0].circles), 4)

    def test_roi_or_options_change_discards_old_results_immediately(self):
        w = self.window
        w.start_demo()
        self.wait_for(lambda: bool(w.vision_results))
        epoch = w.vision_epoch
        w.min_diameter.setValue(30)
        self.assertGreater(w.vision_epoch, epoch)
        self.assertEqual(w.vision_results, {})
        self.assertEqual(w.overview.detections, [])
        w.clear_regions()
        self.assertEqual(w.layout.regions, {})
        self.assertIsNone(w.vision_frame)

    def test_old_epoch_result_is_not_applied_after_scene_change(self):
        w = self.window
        w.start_demo()
        w.vision.close()
        stale_epoch = w.vision_epoch
        w.clear_regions()
        request = VisionJob(stale_epoch, 1, False, w.raw.copy(), {"PICK": (0, 0, 50, 50)},
                            DetectorSettings(), time.monotonic())
        w.vision.outputs.put_nowait((request, {"PICK": Detection("CANDIDATE", "obsolete")}))
        w.detection_tick()
        self.assertEqual(w.vision_results, {})

    def test_overlays_are_drawn_on_processed_frame_not_newer_live_frame(self):
        w = self.window
        w.start_demo()
        w.vision.close()
        processed = np.full(w.raw.shape, 77, np.uint8)
        request = VisionJob(w.vision_epoch, 1, False, processed, w.layout.regions.copy(),
                            DetectorSettings(), time.monotonic())
        w.raw = np.full(w.raw.shape, 190, np.uint8)
        w.vision.outputs.put_nowait((request, {"PICK": Detection("NOT_FOUND", "test")}))
        w.detection_tick()
        self.assertIs(w.vision_frame, processed)
        self.assertEqual(w.overview.image.pixelColor(100, 100).red(), 77)

    def test_brightness_applies_once_to_frozen_preview_and_detector_input(self):
        w = self.window
        w.start_demo()
        w.accept_frame(np.full(w.raw.shape, 20, np.uint8))
        w.brightness_slider.setValue(250)
        self.assertEqual(w.brightness.value(), 250)
        self.assertTrue(w.ensure_frozen())
        w.render()
        self.assertEqual(w.overview.image.pixelColor(100, 100).red(), 50)
        self.wait_for(lambda: w.vision_frame is not None)
        self.assertEqual(int(w.vision_frame[100, 100, 2]), 50)
        self.assertEqual(w.overview.image.pixelColor(100, 100).red(), 50)
        self.assertEqual(int(w.raw[100, 100, 2]), 20)
        self.assertEqual(int(w.frozen[100, 100, 2]), 20)
        self.assertEqual(int(w.adjust_brightness(np.zeros((2, 2, 3), np.uint8)).max()), 0)
        w.brightness.setValue(100)
        self.assertEqual(w.overview.image.pixelColor(100, 100).red(), 20)

    def test_stream_loss_removes_shape_results_even_on_frozen_frame(self):
        w = self.window
        w.start_demo()
        self.wait_for(lambda: bool(w.vision_results))
        w.ensure_frozen()
        self.wait_for(lambda: bool(w.vision_results))
        w.demo = False
        class Failed:
            def snapshot(self):
                return w.raw, time.monotonic(), 3, False, "lost"
            def close(self):
                return True
        w.source = Failed()
        w.poll()
        self.assertEqual(w.vision_results, {})
        self.assertEqual(w.overview.detections, [])
        self.assertIn("미확인", w.region_labels["A"].text())

    def test_file_dialog_load_restores_both_controls_without_losing_second_value(self):
        from unittest.mock import patch
        w = self.window
        w.start_demo()
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "regions.json"
            saved = Layout("demo", w.layout.size)
            saved.set_region("A", (100, 100, 240, 240))
            saved.detector_settings = {"edgeThreshold": 35, "minDiameterPx": 30}
            saved.brightness_percent = 180
            saved.save(path)
            with patch("robot_teach.cam3_view.app.QFileDialog.getOpenFileName",
                       return_value=(str(path), "JSON")):
                w.load_settings()
        self.assertEqual(w.edge_threshold.value(), 35)
        self.assertEqual(w.min_diameter.value(), 30)
        self.assertEqual(w.brightness_slider.value(), 180)
        self.assertEqual(w.layout.brightness_percent, 180)
        self.assertEqual(w.layout.detector_settings, {"edgeThreshold": 35, "minDiameterPx": 30})
        self.assertEqual(w.layout.regions["A"], (100, 100, 240, 240))

    def test_detector_settings_round_trip_and_legacy_defaults(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "regions.json"
            layout = Layout("demo", (480, 480))
            layout.set_region("A", (10, 10, 200, 200))
            layout.detector_settings = {"edgeThreshold": 35, "minDiameterPx": 30}
            layout.save(path)
            restored = Layout.load(path, "demo", (480, 480))
            self.assertEqual(restored.detector_settings, layout.detector_settings)
            data = json.loads(path.read_text(encoding="utf-8"))
            del data["detectorSettings"]
            del data["brightnessPercent"]
            path.write_text(json.dumps(data), encoding="utf-8")
            self.assertEqual(Layout.load(path, "demo", (480, 480)).detector_settings["edgeThreshold"], 65)
            self.assertEqual(Layout.load(path, "demo", (480, 480)).brightness_percent, 100)
            data["brightnessPercent"] = True
            path.write_text(json.dumps(data), encoding="utf-8")
            with self.assertRaises(ValueError):
                Layout.load(path, "demo", (480, 480))
            del data["brightnessPercent"]
            data["detectorSettings"] = {"edgeThreshold": True}
            path.write_text(json.dumps(data), encoding="utf-8")
            with self.assertRaises(ValueError):
                Layout.load(path, "demo", (480, 480))


if __name__ == "__main__":
    unittest.main()
