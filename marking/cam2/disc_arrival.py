"""Find the white wafer outline without reading its printed fiducials."""

from dataclasses import dataclass
import math

import cv2
import numpy as np

from r5.geometry import transform
from r5.vision import calibration_search_bounds


DISC_RADIUS_MM = 20.


@dataclass
class DiscOutline:
    pose: np.ndarray


class DiscArrivalDetector:
    def __init__(self, frame_shape, calibration, entry_inset_px):
        self.zone = cv2.convexHull(np.asarray(calibration.pixel_points, dtype=np.float32))
        points = self.zone.reshape(-1, 2)
        self.entry_inset_px = entry_inset_px
        [center_work] = transform(calibration.matrix, [points.mean(axis=0)])
        angles = np.linspace(0, 2 * np.pi, 24, endpoint=False)
        ring = center_work + DISC_RADIUS_MM * np.column_stack((np.cos(angles), np.sin(angles)))
        image_ring = transform(np.linalg.inv(calibration.matrix), ring)
        self.area = cv2.contourArea(image_ring.astype(np.float32))
        self.px_per_mm = math.sqrt(self.area / math.pi) / DISC_RADIUS_MM
        margin = max(120, math.ceil(np.ptp(image_ring, axis=0).max() * .57))
        self.bounds = calibration_search_bounds(frame_shape, calibration, margin)

    def inside(self, center):
        return cv2.pointPolygonTest(self.zone, tuple(map(float, center)), False) >= 0

    def at_mark(self, center):
        if not self.inside(center):
            return False
        x, y = center
        points = self.zone.reshape(-1, 2)
        intersections = []
        for (x0, y0), (x1, y1) in zip(points, np.roll(points, -1, axis=0)):
            if min(y0, y1) <= y <= max(y0, y1):
                intersections.append(max(x0, x1) if y0 == y1 else x0 + (x1 - x0) * (y - y0) / (y1 - y0))
        return bool(intersections and x <= max(intersections) - self.entry_inset_px)

    def __call__(self, frame):
        x0, y0, x1, y1 = self.bounds
        gray = cv2.cvtColor(frame[y0:y1, x0:x1], cv2.COLOR_BGR2GRAY)
        gray = cv2.GaussianBlur(gray, (5, 5), 0)
        otsu, _ = cv2.threshold(gray, 0, 255, cv2.THRESH_BINARY | cv2.THRESH_OTSU)
        # In bright backgrounds, require the disc to stand out from the belt.
        _, mask = cv2.threshold(gray, max(135., otsu, float(np.median(gray)) + 4.), 255, cv2.THRESH_BINARY)
        contours, _ = cv2.findContours(mask, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        candidates = []
        for contour in contours:
            area = cv2.contourArea(contour)
            if not .68 * self.area <= area <= 1.35 * self.area:
                continue
            x, y, w, h = cv2.boundingRect(contour)
            if (x <= 0 or y <= 0 or x + w >= gray.shape[1] or y + h >= gray.shape[0]
                    or not .70 <= w / h <= 1.43 or not .64 <= area / (w * h) <= .88):
                continue
            perimeter = cv2.arcLength(contour, True)
            if 4 * math.pi * area < .67 * perimeter ** 2:
                continue
            m = cv2.moments(contour)
            center = (x0 + m['m10'] / m['m00'], y0 + m['m01'] / m['m00'])
            candidates.append((center, area))
        if not candidates:
            return None
        (x, y), _ = min(candidates, key=lambda candidate: (
            not self.inside(candidate[0]), abs(candidate[1] - self.area)
        ))
        # A translation-only pose lets the existing stability check compare movement in mm.
        scale = self.px_per_mm
        return DiscOutline(np.array([[scale, 0., x], [0., scale, y], [0., 0., 1.]]))
