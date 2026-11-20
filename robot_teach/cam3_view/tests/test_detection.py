import unittest
import cv2
import numpy as np

from robot_teach.cam3_view.detection import DetectorSettings, detect_region, detect_regions


def pallet_frame(missing=False, extra=False, inverse=False):
    frame = np.full((480, 480, 3), 35, np.uint8)
    cv2.rectangle(frame, (80, 80), (400, 400), (210, 210, 210), -1)
    centers = [(160, 160), (320, 160), (160, 320), (320, 320)]
    for i, center in enumerate(centers):
        if missing and i == 3:
            continue
        cv2.circle(frame, center, 50, (45, 45, 45), -1)
    if extra:
        cv2.circle(frame, (240, 240), 20, (45, 45, 45), -1)
    if inverse:
        frame = 255 - frame
    return frame, centers


def white_receivers(missing=False, crosses_only=False):
    frame = np.full((480, 480, 3), 70, np.uint8)
    cv2.rectangle(frame, (80, 80), (400, 400), (208, 208, 208), -1)
    for i, center in enumerate(((160, 160), (320, 160), (160, 320), (320, 320))):
        if missing and i == 3:
            continue
        if not crosses_only:
            cv2.circle(frame, center, 63, (220, 220, 220), -1)
            cv2.circle(frame, center, 63, (186, 186, 186), 2)
            cv2.circle(frame, center, 56, (207, 207, 207), -1)
            cv2.circle(frame, center, 55, (197, 197, 197), 1)
        x, y = center
        cv2.line(frame, (x-8, y), (x+8, y), (190, 190, 190), 2)
        cv2.line(frame, (x, y-8), (x, y+8), (190, 190, 190), 2)
    return cv2.GaussianBlur(frame, (5, 5), 1)


def degraded_white_receivers(**kwargs):
    """원본 사진 없이 작은 받침의 노출·흐림·픽셀 위상 변화를 재현한다."""
    rng = np.random.default_rng(17)
    base = cv2.resize(white_receivers(**kwargs), (210, 210), interpolation=cv2.INTER_AREA)
    for blur, gain, bias in ((0, 1, 0), (0.8, 1, 0), (0, 0.8, 0), (0.6, 0.85, 35)):
        for shift in (0, 0.25, 0.5, 0.75):
            frame = cv2.GaussianBlur(base, (5, 5), blur) if blur else base
            frame = np.uint8(np.clip(frame.astype(float) * gain + bias +
                                    rng.normal(0, 1, frame.shape), 0, 255))
            transform = np.float32([[1, 0, shift], [0, 1, shift]])
            frame = cv2.warpAffine(frame, transform, (210, 210), borderMode=cv2.BORDER_REFLECT)
            yield (blur, gain, bias, shift), frame


class DetectionTests(unittest.TestCase):
    def test_small_white_receivers_survive_exposure_blur_and_subpixel_shift(self):
        for conditions, frame in degraded_white_receivers():
            with self.subTest(conditions=conditions):
                result = detect_region(frame, (5, 5, 200, 200), "B")
                self.assertEqual(result.state, "CANDIDATE", result.message)
                self.assertEqual(len(result.circles), 4)
                for center in ((70, 70), (140, 70), (70, 140), (140, 140)):
                    target = np.asarray(center) + conditions[3]
                    self.assertLess(min(np.linalg.norm(np.asarray(c.center) - target)
                                        for c in result.circles), 3)

    def test_degraded_missing_receiver_stays_missing(self):
        for conditions, frame in degraded_white_receivers(missing=True):
            with self.subTest(conditions=conditions):
                result = detect_region(frame, (5, 5, 200, 200), "B")
                self.assertEqual(result.state, "UNKNOWN")
                self.assertEqual(len(result.circles), 3)

    def test_degraded_crosses_without_rims_never_form_four_receivers(self):
        for conditions, frame in degraded_white_receivers(crosses_only=True):
            with self.subTest(conditions=conditions):
                result = detect_region(frame, (5, 5, 200, 200), "B")
                self.assertNotEqual(result.state, "CANDIDATE")
                self.assertEqual(len(result.circles), 0)

    def test_clipped_pallet_is_not_completed_from_four_circles(self):
        frame, _ = pallet_frame()
        result = detect_region(frame, (100, 100, 280, 280), "A")
        self.assertNotEqual(result.state, "CANDIDATE")
        self.assertIsNone(result.pallet)

    def test_plain_white_square_has_no_receiver_centers(self):
        frame = np.full((240, 240, 3), 70, np.uint8)
        cv2.rectangle(frame, (40, 40), (200, 200), (210, 210, 210), -1)
        result = detect_region(frame, (10, 10, 220, 220), "A")
        self.assertEqual(result.state, "UNKNOWN")
        self.assertEqual(len(result.circles), 0)

    def test_low_contrast_white_raised_receivers_are_found(self):
        result = detect_region(white_receivers(), (30, 30, 420, 420), "B")
        self.assertEqual(result.state, "CANDIDATE", result.message)
        self.assertEqual(len(result.circles), 4)

    def test_missing_white_receiver_is_not_invented(self):
        result = detect_region(white_receivers(missing=True), (30, 30, 420, 420), "B")
        self.assertEqual(result.state, "UNKNOWN")
        self.assertEqual(len(result.circles), 3)

    def test_four_center_crosses_without_rims_are_not_receivers(self):
        result = detect_region(white_receivers(crosses_only=True), (30, 30, 420, 420), "B")
        self.assertNotEqual(result.state, "CANDIDATE")
        self.assertEqual(len(result.circles), 0)

    def test_pickup_returns_global_center_and_ignores_other_regions(self):
        frame = np.full((480, 640, 3), 50, np.uint8)
        cv2.circle(frame, (350, 260), 42, (240, 240, 240), -1)
        cv2.circle(frame, (70, 70), 35, (240, 240, 240), -1)
        result = detect_region(frame, (250, 160, 200, 200), "PICK")
        self.assertEqual(result.state, "CANDIDATE")
        self.assertEqual(len(result.circles), 1)
        np.testing.assert_allclose(result.circles[0].center, (350, 260), atol=1.5)

    def test_small_notch_keeps_circle_candidate_without_inventing_angle(self):
        frame = np.full((240, 240, 3), 50, np.uint8)
        cv2.circle(frame, (120, 120), 60, (240, 240, 240), -1)
        cv2.circle(frame, (172, 150), 6, (50, 50, 50), -1)
        result = detect_region(frame, (0, 0, 240, 240), "PICK")
        self.assertEqual(result.state, "CANDIDATE")
        self.assertFalse(hasattr(result, "angleDeg"))

    def test_blank_or_clipped_circle_is_not_verified_empty(self):
        frame = np.full((240, 240, 3), 50, np.uint8)
        self.assertEqual(detect_region(frame, (0, 0, 240, 240), "PICK").state, "NOT_FOUND")
        cv2.circle(frame, (5, 120), 60, (240, 240, 240), -1)
        result = detect_region(frame, (0, 0, 240, 240), "PICK")
        self.assertNotEqual(result.state, "CANDIDATE")

    def test_square_is_not_pickup_circle(self):
        frame = np.full((240, 240, 3), 50, np.uint8)
        cv2.rectangle(frame, (70, 70), (170, 170), (240, 240, 240), -1)
        self.assertNotEqual(detect_region(frame, (0, 0, 240, 240), "PICK").state, "CANDIDATE")

    def test_two_pickup_objects_are_ambiguous(self):
        frame = np.full((300, 500, 3), 50, np.uint8)
        for point in ((130, 150), (360, 150)):
            cv2.circle(frame, point, 50, (240, 240, 240), -1)
        result = detect_region(frame, (0, 0, 500, 300), "PICK")
        self.assertEqual(result.state, "UNKNOWN")
        self.assertEqual(len(result.circles), 2)

    def test_pallet_four_receivers_and_both_contrast_polarities(self):
        for inverse in (False, True):
            frame, centers = pallet_frame(inverse=inverse)
            result = detect_region(frame, (30, 30, 420, 420), "A")
            self.assertEqual(result.state, "CANDIDATE", result.message)
            self.assertEqual(len(result.circles), 4)
            for target in centers:
                self.assertLess(min(np.linalg.norm(np.asarray(c.center) - target) for c in result.circles), 2)

    def test_three_receivers_are_not_filled_in_by_program(self):
        frame, _ = pallet_frame(missing=True)
        result = detect_region(frame, (30, 30, 420, 420), "B")
        self.assertEqual(result.state, "UNKNOWN")
        self.assertEqual(len(result.circles), 3)

    def test_extra_receiver_is_ambiguous(self):
        frame, _ = pallet_frame(extra=True)
        result = detect_region(frame, (30, 30, 420, 420), "A")
        self.assertEqual(result.state, "UNKNOWN")
        self.assertEqual(len(result.circles), 5)

    def test_rotated_pallet_keeps_four_centers(self):
        frame, centers = pallet_frame()
        matrix = cv2.getRotationMatrix2D((240, 240), 23, 1)
        rotated = cv2.warpAffine(frame, matrix, (480, 480), borderValue=(35, 35, 35))
        result = detect_region(rotated, (5, 5, 470, 470), "A")
        self.assertEqual(result.state, "CANDIDATE", result.message)
        expected = cv2.transform(np.float32(centers).reshape(-1, 1, 2), matrix).reshape(-1, 2)
        for target in expected:
            self.assertLess(min(np.linalg.norm(np.asarray(c.center) - target) for c in result.circles), 3)

    def test_perspective_pallet_maps_centers_back_to_original_image(self):
        frame, centers = pallet_frame()
        before = np.float32([[80, 80], [400, 80], [400, 400], [80, 400]])
        after = np.float32([[60, 120], [400, 70], [380, 410], [100, 390]])
        transform = cv2.getPerspectiveTransform(before, after)
        changed = cv2.warpPerspective(frame, transform, (480, 480), borderValue=(35, 35, 35))
        result = detect_region(changed, (10, 10, 460, 460), "B")
        self.assertEqual(result.state, "CANDIDATE", result.message)
        expected = cv2.perspectiveTransform(np.float32(centers).reshape(-1, 1, 2), transform).reshape(-1, 2)
        for target in expected:
            self.assertLess(min(np.linalg.norm(np.asarray(c.center) - target) for c in result.circles), 3)

    def test_circles_without_square_do_not_become_pallet(self):
        frame = np.full((480, 480, 3), 35, np.uint8)
        for point in ((160, 160), (320, 160), (160, 320), (320, 320)):
            cv2.circle(frame, point, 50, (220, 220, 220), -1)
        result = detect_region(frame, (30, 30, 420, 420), "A")
        self.assertNotEqual(result.state, "CANDIDATE")
        self.assertIsNone(result.pallet)

    def test_concentric_receiver_edges_are_counted_once(self):
        frame, centers = pallet_frame()
        for center in centers:
            cv2.circle(frame, center, 43, (180, 180, 180), 2)
        result = detect_region(frame, (30, 30, 420, 420), "A")
        self.assertEqual(result.state, "CANDIDATE", result.message)
        self.assertEqual(len(result.circles), 4)

    def test_missing_or_invalid_region_returns_unknown(self):
        self.assertEqual(detect_region(None, (0, 0, 80, 80), "PICK").state, "UNKNOWN")
        self.assertEqual(detect_region(np.zeros((50, 50, 3), np.uint8), (0, 0, 80, 80), "A").state, "UNKNOWN")

    def test_large_frame_results_still_use_original_pixels(self):
        frame = np.full((1080, 1920, 3), 50, np.uint8)
        cv2.circle(frame, (1400, 800), 100, (240, 240, 240), -1)
        result = detect_region(frame, (0, 0, 1920, 1080), "PICK")
        self.assertEqual(result.state, "CANDIDATE")
        np.testing.assert_allclose(result.circles[0].center, (1400, 800), atol=3)

    def test_multiple_regions_do_not_share_result_objects(self):
        frame = np.full((240, 500, 3), 50, np.uint8)
        cv2.circle(frame, (120, 120), 45, (240, 240, 240), -1)
        results = detect_regions(frame, {"PICK": (0, 0, 240, 240), "A": (250, 0, 240, 240)})
        self.assertEqual(results["PICK"].state, "CANDIDATE")
        self.assertNotEqual(results["A"].state, "CANDIDATE")


if __name__ == "__main__":
    unittest.main()
