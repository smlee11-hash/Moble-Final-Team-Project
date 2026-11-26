"""Pallet-plane teaching and small-drift preview, using existing CAM3 corner references."""
from dataclasses import dataclass
import math

import cv2
import numpy as np

from .bench_vision import ANCHOR_MIN_SCORE, EMPTY, OCCUPIED, UNKNOWN, patch_at


def fullness(states):
    if len(states) == 4 and all(state == OCCUPIED for state in states):
        return "FULL"
    return "SPACE" if EMPTY in states else "UNKNOWN"


def reference_centers(pallet):
    if pallet.centers is not None:
        return pallet.centers
    return tuple((x + (w - 1) / 2, y + (h - 1) / 2) for x, y, w, h in (s.box for s in pallet.slots))


@dataclass(frozen=True)
class PalletMotion:
    matrix: object
    corners: int

    def points(self, baseline):
        points = np.asarray(baseline, dtype=np.float64)
        return points @ self.matrix[:, :2].T + self.matrix[:, 2]

    @property
    def angle(self):
        return math.degrees(math.atan2(self.matrix[1, 0], self.matrix[0, 0]))


def track_pallet(pallet, frame, margin=12):
    if pallet.anchors is None:
        return None
    gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
    before, after = [], []
    for x, y, template, mask in pallet.anchors.patches:
        h, w = template.shape
        if x < margin or y < margin or x+w+margin > gray.shape[1] or y+h+margin > gray.shape[0]:
            continue
        search = gray[y-margin:y+h+margin, x-margin:x+w+margin]
        scores = cv2.matchTemplate(search, template, cv2.TM_CCOEFF_NORMED, mask=mask)
        scores[~np.isfinite(scores)] = -1
        _, score, _, (dx, dy) = cv2.minMaxLoc(scores)
        if score < ANCHOR_MIN_SCORE or not (0 < dx < 2*margin and 0 < dy < 2*margin):
            continue
        center = x + (w-1)/2, y + (h-1)/2
        before.append(center)
        after.append((center[0]+dx-margin, center[1]+dy-margin))
    if len(before) < 3:
        return None
    before, after = np.float64(before), np.float64(after)
    matrix, _ = cv2.estimateAffinePartial2D(before, after, method=cv2.LMEDS)
    if matrix is None or not np.isfinite(matrix).all():
        return None
    motion = PalletMotion(matrix, len(before))
    scale = math.hypot(matrix[0, 0], matrix[1, 0])
    if abs(motion.angle) > 30 or abs(scale-1) > .035:
        return None
    if np.max(np.linalg.norm(motion.points(before)-after, axis=1)) > 1.6:
        return None
    return motion


def aligned_states(pallet, frame, motion, compare):
    states = []
    height, width = frame.shape[:2]
    for slot in pallet.slots:
        x, y, w, h = slot.box
        corners = motion.points([(x, y), (x+w-1, y), (x+w-1, y+h-1), (x, y+h-1)])
        if (min(corners[:, 0]) < 0 or min(corners[:, 1]) < 0
                or max(corners[:, 0]) >= width-1 or max(corners[:, 1]) >= height-1):
            states.append(UNKNOWN)
            continue
        if motion.matrix.shape == (3, 3):
            origin = np.float64([[1, 0, x], [0, 1, y], [0, 0, 1]])
            local = motion.matrix @ origin
            crop = cv2.warpPerspective(frame, local, (w, h), flags=cv2.INTER_LINEAR | cv2.WARP_INVERSE_MAP)
        else:
            local = motion.matrix.copy()
            local[:, 2] = corners[0]
            crop = cv2.warpAffine(frame, local, (w, h), flags=cv2.INTER_LINEAR | cv2.WARP_INVERSE_MAP)
        states.append(compare(slot, patch_at(crop, (0, 0, w, h))))
    return tuple(states)


def finite_array(data, shape, label):
    try:
        result = np.asarray(data, dtype=np.float64)
    except (TypeError, ValueError):
        raise ValueError(f"{label} must contain numeric measured values.") from None
    if result.shape != shape or not np.isfinite(result).all():
        raise ValueError(f"{label} must contain numeric measured values.")
    return result


class PalletPlane:
    """Optional image-to-robot mapping for the taught height of pallet A."""

    def __init__(self, data):
        frame = finite_array(data["frame"], (2,), "frame")
        if any(v <= 0 or int(v) != v for v in frame):
            raise ValueError("Invalid camera frame size.")
        self.frame = tuple(int(v) for v in frame)
        points = finite_array(data["referencePoints"], (4, 4), "A1-A4 reference points")
        self.pixels = points[:, :2]
        positions = points[:, 2:]
        check = finite_array(data["check"], (4,), "Independent check")
        maximum = finite_array([data["maxErrorMm"]], (1,), "Maximum verification error")[0]
        if maximum <= 0:
            raise ValueError("Maximum verification error must be positive.")
        order = [0, 1, 3, 2]
        image_quad = np.float32(self.pixels[order])
        robot_quad = np.float32(positions[order])
        if (np.any(self.pixels < 0) or np.any(self.pixels >= frame)
                or not cv2.isContourConvex(image_quad) or not cv2.isContourConvex(robot_quad)):
            raise ValueError("Map A1-A4 to four distinct convex pallet positions inside the frame.")
        if cv2.pointPolygonTest(image_quad, tuple(check[:2]), False) <= 0:
            raise ValueError("Use an independent check point inside the four taught slots.")
        self.matrix = cv2.getPerspectiveTransform(np.float32(self.pixels), np.float32(positions))
        if (not np.isfinite(self.matrix).all() or abs(np.linalg.det(self.matrix)) < 1e-9
                or np.max(np.linalg.norm(self.map(self.pixels)-positions, axis=1)) > maximum):
            raise ValueError("Pallet camera-to-robot mapping is degenerate.")
        error = math.dist(self.map([check[:2]])[0], check[2:])
        if error > maximum:
            raise ValueError(f"Pallet independent check error {error:.2f} mm exceeds {maximum:g} mm.")
        self.check_error = error

    def map(self, points):
        samples = np.asarray(points, dtype=np.float64).reshape(-1, 2)
        homogeneous = np.column_stack((samples, np.ones(len(samples)))) @ self.matrix.T
        if np.any(np.abs(homogeneous[:, 2]) < 1e-8):
            raise ValueError("Outside the usable camera-to-robot projection.")
        mapped = homogeneous[:, :2] / homogeneous[:, 2:]
        if not np.isfinite(mapped).all():
            raise ValueError("Outside the usable camera-to-robot projection.")
        return mapped

    def offsets(self, baseline, current, frame_size):
        if tuple(frame_size) != self.frame:
            raise ValueError("Camera resolution differs from pallet calibration.")
        if np.max(np.linalg.norm(np.asarray(baseline)-self.pixels, axis=1)) > 3:
            raise ValueError("Teach the camera reference at the measured pallet position.")
        return self.map(current) - self.map(baseline)

