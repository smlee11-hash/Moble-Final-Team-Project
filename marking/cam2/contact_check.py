"""Match the same wafer fiducials immediately before lowering the pen."""
import time

import cv2
import numpy as np

from r5.plotter import MotionError


CONTACT_FRAME_COUNT = 3
CONTACT_TIMEOUT_S = 2.
MOTION_LIMIT_MM = .35
STABILITY_MM = .20
MATCH_SCORE = .86
MATCH_MARGIN = .06


def crop(image, x, y, radius):
    height, width = image.shape[:2]
    if x - radius < 0 or y - radius < 0 or x + radius >= width or y + radius >= height:
        return None
    return image[y-radius:y+radius+1, x-radius:x+radius+1]


def holder_green(image):
    return cv2.inRange(cv2.cvtColor(image, cv2.COLOR_BGR2HSV), (43, 48, 32), (100, 255, 255))


class FiducialTracker:
    def __init__(self, frame, detection):
        gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
        self.scale = np.linalg.norm(detection.pose[:2, 0])
        self.points = np.asarray(detection.fiducials, dtype=float).copy()
        self.centers = np.rint(self.points).astype(int)
        self.radius = max(4, round(.95 * self.scale))
        self.search = max(5, round(2. * self.scale))
        self.peak_radius = max(2, round(.45 * self.scale))
        self.holder_radius = max(2, round(.65 * self.scale))
        self.templates = []
        self.green_before = []
        for x, y in self.centers:
            template = crop(gray, x, y, self.radius)
            region = crop(frame, x, y, self.radius + self.search)
            if region is None or template is None or np.std(template) < 12:
                raise MotionError('출발 전 기준점 3개의 영상 조각을 확인하지 못했습니다.')
            self.templates.append(template.copy())
            self.green_before.append(self.holder_covers_center(region))

    def holder_covers_center(self, region):
        green = holder_green(region)
        center = green.shape[0] // 2
        patch = crop(green, center, center, self.holder_radius)
        return (green[center, center] != 0 and np.count_nonzero(patch) >= .5 * patch.size
                and np.count_nonzero(green) >= .15 * green.size)

    def match(self, region, template):
        scores = cv2.matchTemplate(region, template, cv2.TM_CCOEFF_NORMED)
        _, score, _, (x, y) = cv2.minMaxLoc(scores)
        if (score < MATCH_SCORE or x in (0, scores.shape[1] - 1) or y in (0, scores.shape[0] - 1)):
            return None
        # Interpolate the peak so integer pixel rounding does not decide the 0.35 mm limit.
        peak = np.array([scores[y, x-1:x+2], scores[y-1:y+2, x]])
        curvature = 2 * (2 * peak[:, 1] - peak[:, 0] - peak[:, 2])
        offset = np.divide(peak[:, 2] - peak[:, 0], curvature, out=np.zeros(2), where=curvature > 1e-6)
        cv2.circle(scores, (x, y), self.peak_radius, -1., -1)
        if score - float(scores.max()) < MATCH_MARGIN:
            return None
        return np.array([x, y]) - self.search + offset

    def locate(self, frame):
        found = np.full_like(self.points, np.nan)
        for index, ((x, y), template) in enumerate(zip(self.centers, self.templates)):
            region = crop(frame, x, y, self.radius + self.search)
            if region is None:
                return None
            if not self.green_before[index] and self.holder_covers_center(region):
                continue
            shift = self.match(cv2.cvtColor(region, cv2.COLOR_BGR2GRAY), template)
            if shift is None:
                return None
            found[index] = self.points[index] + shift
        visible = np.isfinite(found[:, 0])
        if not visible.any():
            return None
        reference, actual = self.points[visible], found[visible]
        ref_edges = np.linalg.norm(reference[:, None] - reference[None, :], axis=2)
        actual_edges = np.linalg.norm(actual[:, None] - actual[None, :], axis=2)
        if np.any(np.abs(actual_edges - ref_edges) > .04 * ref_edges):
            return None
        return found


def contact_frame(camera):
    frame, stamp = camera.snapshot(False)
    if camera.error:
        raise MotionError(f'CAM2 오류 · {camera.error}')
    if frame is None or time.monotonic() - stamp >= .65:
        raise MotionError('최신 CAM2 영상이 없어 펜 하강을 중단했습니다.')
    return frame, stamp


def check_at_contact(camera, plotter, tracker, interlock):
    last_stamp = time.monotonic()
    deadline = last_stamp + CONTACT_TIMEOUT_S
    first = None
    count = 0
    while time.monotonic() < deadline:
        plotter.check()
        frame, stamp = contact_frame(camera)
        if interlock:
            interlock()
        if stamp <= last_stamp:
            plotter.pause(.015)
            continue
        last_stamp = stamp
        points = tracker.locate(frame)
        if points is None:
            first = None
            count = 0
            continue
        visible = np.isfinite(points[:, 0])
        displacement = np.linalg.norm(points - tracker.points, axis=1) / tracker.scale
        moved = displacement > MOTION_LIMIT_MM
        if (first is None or not np.array_equal(visible, first_visible) or not np.array_equal(moved, first_moved)
                or np.any(np.linalg.norm(points[visible] - first[visible], axis=1) > STABILITY_MM * tracker.scale)):
            first, first_visible, first_moved = points, visible, moved
            count = 0
        count += 1
        if count >= CONTACT_FRAME_COUNT:
            if moved.any():
                distance = displacement[moved].max()
                raise MotionError(f'원판이 이동했습니다. 기준점 이동 {distance:.3f} mm '
                                  '(허용 0.35 mm 초과, 3프레임 연속).')
            return points
    raise MotionError('홀더 가림 또는 기준점 위치를 확인하지 못해 펜 하강을 중단했습니다.')
