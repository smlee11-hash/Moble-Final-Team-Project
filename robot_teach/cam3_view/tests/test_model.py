import json
from pathlib import Path
import tempfile
import unittest

from robot_teach.cam3_view.model import Layout, image_point, is_fresh, pixel_distance, rectangle


class GeometryTests(unittest.TestCase):
    def test_letterbox_mapping_uses_original_pixels(self):
        self.assertEqual(image_point((640, 360), (1280, 720), (640, 480)), (320, 240))
        self.assertIsNone(image_point((100, 360), (1280, 720), (640, 480)))
        self.assertIsNone(image_point((1120, 360), (1280, 720), (640, 480)))

    def test_reverse_drag_and_bounds(self):
        self.assertEqual(rectangle((110, 100), (10, 20), (640, 480)), (10, 20, 101, 81))
        self.assertEqual(rectangle((-5, -5), (700, 500), (640, 480)), (0, 0, 640, 480))
        with self.assertRaises(ValueError):
            rectangle((10, 10), (11, 15), (640, 480))

    def test_freshness_never_accepts_failure_old_or_future_timestamp(self):
        self.assertTrue(is_fresh(10, 10.5, True))
        for received, now, healthy in ((10, 11.01, True), (10, 10.5, False), (11, 10, True), (None, 10, True)):
            self.assertFalse(is_fresh(received, now, healthy))

    def test_distance_is_pixels_not_mm(self):
        self.assertIsNone(pixel_distance([(0, 0)]))
        self.assertEqual(pixel_distance([(0, 0), (3, 4)]), 5)

    def test_saved_regions_are_bound_to_source_and_actual_resolution(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "regions.json"
            layout = Layout("camera:0", (640, 480))
            layout.set_region("PICK", (10, 20, 100, 150))
            layout.set_region("A", (200, 20, 100, 150))
            layout.save(path)
            restored = Layout.load(path, "camera:0", (640, 480))
            self.assertEqual(restored.regions, layout.regions)
            self.assertNotIn("image", json.loads(path.read_text(encoding="utf-8")))
            for source, size in (("demo", (640, 480)), ("camera:0", (1280, 720))):
                with self.assertRaises(ValueError):
                    Layout.load(path, source, size)

    def test_invalid_region_files_are_rejected_without_changing_existing_layout(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / "regions.json"
            for region in ((-1, 0, 30, 30), (0, 0, 650, 30), (0, 0, True, 30), (0, 0, 2, 2)):
                data = {"schemaVersion": 1, "source": "demo", "frameSize": [640, 480],
                        "regionsPx": {"PICK": region}}
                path.write_text(json.dumps(data), encoding="utf-8")
                with self.assertRaises(ValueError):
                    Layout.load(path, "demo", (640, 480))
            data["regionsPx"] = {"wrong": [0, 0, 30, 30]}
            path.write_text(json.dumps(data), encoding="utf-8")
            with self.assertRaises(ValueError):
                Layout.load(path, "demo", (640, 480))


if __name__ == "__main__":
    unittest.main()
