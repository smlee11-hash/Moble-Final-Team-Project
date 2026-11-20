import unittest
from dataclasses import replace

import cv2
import numpy as np

from robot_teach.cam3_view.app import demo_frame
from robot_teach.cam3_view.bench_vision import BenchVision, EMPTY, OCCUPIED, UNKNOWN, SlotReference, occupied_feature, stable_observation
from robot_teach.cam3_view.detection import detect_regions


class BenchVisionTests(unittest.TestCase):
    def setUp(self):
        self.frame = demo_frame()
        self.regions = {"PICK": (40, 70, 350, 560), "A": (440, 140, 370, 420)}
        self.results = detect_regions(self.frame, self.regions)
        self.bench = BenchVision()
        self.bench.remember_pick(self.results["PICK"])
        self.bench.remember_empty("A", self.frame, self.results["A"])
        self.occupied = self.frame.copy()
        center = tuple(round(float(v)) for v in self.results["A"].circles[0].center)
        cv2.circle(self.occupied, center, 42, (245, 245, 245), -1)
        cv2.rectangle(self.occupied, (center[0]-26, center[1]-26),
                      (center[0]+26, center[1]+26), (80, 80, 80), -1)

    def test_real_detector_and_templates_distinguish_only_calibrated_slot(self):
        self.assertEqual(self.bench.observe("A", self.frame, self.results).slot_states, (UNKNOWN,) * 4)
        filled_results = detect_regions(self.occupied, self.regions)
        self.bench.remember_occupied("A", 0, self.occupied, filled_results["A"])
        empty = self.bench.observe("A", self.frame, self.results)
        filled = self.bench.observe("A", self.occupied, filled_results)
        self.assertEqual(empty.pick_offset, (0.0, 0.0))
        self.assertEqual(empty.slot_states, (EMPTY, UNKNOWN, UNKNOWN, UNKNOWN))
        self.assertEqual(filled.slot_states, (OCCUPIED, UNKNOWN, UNKNOWN, UNKNOWN))
        self.assertEqual(stable_observation([empty, empty, filled]).slot_states[0], UNKNOWN)
        self.assertEqual(stable_observation([filled] * 3).slot_states[0], OCCUPIED)

    def test_manual_centers_work_when_only_pallet_outline_is_detected(self):
        outline = replace(self.results["A"], state="UNKNOWN", circles=[])
        centers = [tuple(c.center) for c in self.results["A"].circles]
        with self.assertRaises(ValueError):
            self.bench.remember_empty("A", self.frame, outline)
        with self.assertRaises(ValueError):
            self.bench.remember_empty("A", self.frame, outline, centers[::-1])
        self.bench.remember_empty("A", self.frame, outline, centers)
        self.bench.remember_occupied("A", 0, self.occupied, outline)
        self.assertEqual(self.bench.observe("A", self.frame, dict(self.results, A=outline)).slot_states[0], EMPTY)
        self.assertEqual(self.bench.observe("A", self.occupied, dict(self.results, A=outline)).slot_states[0], OCCUPIED)

    def test_register_without_contour_and_reject_moved_or_blank_scene(self):
        centers = [tuple(c.center) for c in self.results["A"].circles]
        no_contours = dict(self.results, A=None)
        self.bench.remember_empty("A", self.frame, None, centers)
        self.bench.remember_occupied("A", 0, self.occupied, None)
        self.assertEqual(self.bench.observe("A", self.frame, no_contours).slot_states[0], EMPTY)
        self.assertEqual(self.bench.observe("A", self.occupied, no_contours).slot_states[0], OCCUPIED)
        shifted = cv2.warpAffine(self.frame, np.float32([[1, 0, 10], [0, 1, 0]]),
                                 (self.frame.shape[1], self.frame.shape[0]))
        self.assertEqual(self.bench.observe("A", shifted, no_contours).slot_states[0], UNKNOWN)
        plain = np.full_like(self.frame, 212)
        self.assertEqual(self.bench.observe("A", plain, no_contours).slot_states[0], UNKNOWN)
        with self.assertRaises(ValueError):
            self.bench.remember_empty("B", plain, None, centers)

    def test_moved_pallet_and_ambiguous_patch_are_unknown(self):
        self.bench.remember_occupied("A", 0, self.occupied, self.results["A"])
        shifted = replace(self.results["A"], pallet=self.results["A"].pallet + (8, 0))
        moved_frame = cv2.warpAffine(self.frame, np.float32([[1, 0, 8], [0, 1, 0]]),
                                     (self.frame.shape[1], self.frame.shape[0]))
        self.assertEqual(self.bench.observe("A", moved_frame, dict(self.results, A=shifted)).slot_states[0], UNKNOWN)
        middle = cv2.addWeighted(self.frame, 0.5, self.occupied, 0.5, 0)
        self.assertEqual(self.bench.observe("A", middle, self.results).slot_states[0], UNKNOWN)
        with self.assertRaises(ValueError):
            self.bench.remember_occupied("A", 0, self.frame, self.results["A"])

    def test_wafer_change_can_shift_outline_candidate_without_a_pallet_move(self):
        reference = self.bench.pallets["A"]
        self.assertIsNotNone(reference.anchors)
        false_outline = replace(self.results["A"], pallet=self.results["A"].pallet + (8, 0))
        x, y = self.results["A"].pallet[0].astype(int)
        changed = self.occupied.copy()
        changed[y+27:y+38, x+27:x+38] = 0
        self.bench.remember_occupied("A", 0, changed, false_outline)
        self.assertEqual(self.bench.observe("A", changed, dict(self.results, A=false_outline)).slot_states[0], OCCUPIED)
        covered = changed.copy()
        covered[y-40:y+40, x-40:x+40] = 100
        self.assertEqual(self.bench.observe("A", covered, self.results).slot_states[0], UNKNOWN)

    def test_small_visible_marker_separates_otherwise_white_references(self):
        empty = np.full((32, 32), 158, np.uint8)
        marked = empty.copy()
        marked[13:19, 13:19] = 48
        feature = occupied_feature(empty, marked)
        self.assertEqual(int(feature.sum()), 36)
        slot = SlotReference((0, 0, 32, 32), empty, marked, feature)
        self.assertEqual(slot.state(empty + 2), EMPTY)
        self.assertEqual(slot.state(marked + 2), OCCUPIED)
        other = np.full_like(empty, 112)
        other[13:19, 13:19] = 48
        self.assertEqual(slot.state(other), UNKNOWN)
        self.assertRaises(ValueError, occupied_feature, empty, empty - 3)
        noise = empty.copy()
        noise[1::4, 1::4] = 0
        self.assertRaises(ValueError, occupied_feature, empty, noise)

    def test_moved_wafer_shows_offset_and_jitter_hides_stable_center(self):
        shifted = self.frame.copy()
        shifted[240:460, 90:333] = (42, 45, 48)
        cv2.circle(shifted, (222, 343), 60, (240, 240, 240), -1)
        observation = self.bench.observe("A", shifted, detect_regions(shifted, self.regions))
        self.assertAlmostEqual(observation.pick_offset[0], 12, delta=2)
        self.assertAlmostEqual(observation.pick_offset[1], -7, delta=2)
        initial = self.bench.observe("A", self.frame, self.results)
        self.assertIsNone(stable_observation([initial, initial, observation]).pick_center)
        self.assertEqual(stable_observation([observation] * 3).pick_center, observation.pick_center)
        self.assertIsNone(stable_observation([observation] * 2).pick_center)
