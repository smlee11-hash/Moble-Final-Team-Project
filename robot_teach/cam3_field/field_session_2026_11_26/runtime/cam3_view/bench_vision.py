"""Fixed-camera desk observations in pixels. Reference images stay in memory."""
from dataclasses import dataclass, field
import math

import cv2
import numpy as np


EMPTY, OCCUPIED, UNKNOWN = "EMPTY", "OCCUPIED", "UNKNOWN"
PATCH_SIDE = 32
MIN_REFERENCE_DISTANCE = 10.0
MAX_PALLET_SHIFT_PX = 4.0
STABLE_PICK_PX = 3.0
ANCHOR_SEARCH_PX = 4
ANCHOR_MIN_SCORE = 0.82


def single_disc(result):
    if result is None or result.state != "CANDIDATE" or len(result.circles) != 1:
        return None
    circle = result.circles[0]
    widths = np.ptp(circle.outline, axis=0)
    return tuple(float(v) for v in circle.center), float(math.sqrt(widths[0] * widths[1]))


def distance(a, b, feature=None):
    diff = cv2.absdiff(a, b)
    return float(np.mean(diff if feature is None else diff[feature]))


def occupied_feature(empty, occupied):
    diff = cv2.absdiff(empty, occupied)
    if float(diff.mean()) >= MIN_REFERENCE_DISTANCE:
        return None
    # A small label can distinguish two white objects even if the rest of
    # the patch looks similar. Require a visible connected area, not single pixels.
    mask = np.ascontiguousarray(diff >= 24, dtype=np.uint8)
    count, labels, stats, _ = cv2.connectedComponentsWithStats(mask, connectivity=8)
    if count > 1:
        largest = 1 + int(np.argmax(stats[1:, cv2.CC_STAT_AREA]))
        if stats[largest, cv2.CC_STAT_AREA] >= 24:
            return labels == largest
    raise ValueError("빈 기준과 차이가 작습니다. 화면 칸 번호를 확인하고 웨이퍼 윗면에 진한 표시를 붙여 다시 저장하세요.")


def patch_at(frame, box):
    x, y, w, h = box
    crop = frame[y:y+h, x:x+w]
    gray = cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY)
    return cv2.resize(gray, (PATCH_SIDE, PATCH_SIDE), interpolation=cv2.INTER_AREA)


def slot_box(circle, frame_shape):
    x, y = (round(float(v)) for v in circle.center)
    # Compare the interior, leaving the pallet rim outside the crop.
    half = int(min(np.ptp(circle.outline, axis=0)) * 0.25)
    height, width = frame_shape[:2]
    if half < 6 or x-half < 0 or y-half < 0 or x+half >= width or y+half >= height:
        raise ValueError("원형 받침이 너무 작거나 화면 가장자리에 있습니다. 카메라를 맞춰 주세요.")
    return (x-half, y-half, 2*half+1, 2*half+1)


def quad_from_centers(centers):
    """Estimate small corner search zones from the operator's four pocket centers."""
    if len(centers) != 4:
        raise ValueError("네 칸의 중심을 모두 지정하세요.")
    a, b, c, d = np.float32(centers)
    if not (a[0] < b[0] and c[0] < d[0] and a[1] < c[1] and b[1] < d[1]):
        raise ValueError("왼쪽 위부터 안내 순서대로 네 칸을 찍으세요.")
    quad = np.float32([a + (a-b)/2 + (a-c)/2, b + (b-a)/2 + (b-d)/2,
                       d + (d-c)/2 + (d-b)/2, c + (c-d)/2 + (c-a)/2])
    if cv2.contourArea(quad) < 900 or not cv2.isContourConvex(quad):
        raise ValueError("서로 다른 네 칸 중심을 확인하세요.")
    return quad


def manual_slot_boxes(quad, centers, frame_shape):
    """Use explicit centers, ordered top left, top right, bottom left, bottom right."""
    if len(centers) != 4:
        raise ValueError("네 칸의 중심을 모두 지정하세요.")
    if quad is None:
        quad = quad_from_centers(centers)
    square = np.float32([[0, 0], [1, 0], [1, 1], [0, 1]])
    transform = cv2.getPerspectiveTransform(np.float32(quad), square)
    normalized = cv2.perspectiveTransform(np.float32(centers).reshape(-1, 1, 2), transform).reshape(-1, 2)
    half = int(np.min(np.linalg.norm(np.roll(quad, -1, axis=0) - quad, axis=1)) * 0.11)
    height, width = frame_shape[:2]
    boxes = []
    for index, ((x, y), (u, v)) in enumerate(zip(centers, normalized)):
        quadrant = (int(u >= 0.5), int(v >= 0.5))
        if not 0.16 <= u <= 0.84 or not 0.16 <= v <= 0.84 or quadrant != (index % 2, index // 2):
            raise ValueError(f"{index + 1}번은 안내한 위치의 원형 받침 가운데를 눌러 주세요.")
        x, y = round(x), round(y)
        if half < 6 or x-half < 0 or y-half < 0 or x+half >= width or y+half >= height:
            raise ValueError("팔레트를 더 크게 비춘 뒤 다시 지정하세요.")
        boxes.append((x-half, y-half, 2*half+1, 2*half+1))
    return boxes


@dataclass(frozen=True)
class PalletAnchors:
    patches: tuple

    @classmethod
    def capture(cls, frame, corners):
        gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
        height, width = gray.shape
        side = np.min(np.linalg.norm(np.roll(corners, -1, axis=0) - corners, axis=1))
        half = max(10, min(36, round(float(side) * 0.13)))
        margin = ANCHOR_SEARCH_PX
        unit_square = np.float32([[0, 0], [1, 0], [1, 1], [0, 1]])
        warp = cv2.getPerspectiveTransform(np.float32(corners), unit_square)
        patches = []
        for cx, cy in corners:
            x, y = round(float(cx)) - half, round(float(cy)) - half
            size = 2 * half + 1
            if x-margin < 0 or y-margin < 0 or x+size+margin > width or y+size+margin > height:
                continue
            template = gray[y:y+size, x:x+size]
            iy, ix = np.mgrid[y:y+size, x:x+size]
            points = np.dstack((ix, iy)).astype(np.float32).reshape(-1, 1, 2)
            uv = cv2.perspectiveTransform(points, warp).reshape(size, size, 2)
            # Compare the rim and its outside, excluding the interior that a wafer can change.
            interior = np.all((uv > 0.055) & (uv < 0.945), axis=2)
            mask = np.ascontiguousarray(~interior, dtype=np.uint8)
            pixels = template[mask != 0]
            if pixels.size and pixels.std() >= 8:
                patches.append((x, y, template.copy(), mask))
        return cls(tuple(patches)) if len(patches) >= 3 else None

    def check_view(self, frame):
        gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
        margin = ANCHOR_SEARCH_PX
        shifts = []
        for x, y, template, mask in self.patches:
            height, width = template.shape
            search = gray[y-margin:y+height+margin, x-margin:x+width+margin]
            if search.shape != (height + 2 * margin, width + 2 * margin):
                return False, "Pallet corner outside frame"
            scores = cv2.matchTemplate(search, template, cv2.TM_CCOEFF_NORMED, mask=mask)
            scores[~np.isfinite(scores)] = -1
            _, maximum, _, (dx, dy) = cv2.minMaxLoc(scores)
            if maximum < ANCHOR_MIN_SCORE:
                continue
            if math.hypot(dx-margin, dy-margin) > 3.0:
                return False, "Pallet corner shifted"
            shifts.append((dx, dy))
        # One weak corner can be obscured while three independently locate the tray.
        count = f"{len(shifts)}/{len(self.patches)}"
        if len(shifts) < 3:
            return False, f"Pallet corners matched {count}; need 3"
        if np.any(np.ptp(shifts, axis=0) > 2):
            return False, "Pallet corners disagree"
        return True, f"Pallet corners matched {count}"

    def matches(self, frame):
        return self.check_view(frame)[0]


@dataclass
class SlotReference:
    box: tuple
    empty: object
    occupied: object = None
    feature: object = None

    def state(self, sample):
        if self.occupied is None:
            return UNKNOWN
        if self.feature is not None and min(distance(sample, self.empty), distance(sample, self.occupied)) > 10:
            return UNKNOWN
        separation = distance(self.empty, self.occupied, self.feature)
        if separation < MIN_REFERENCE_DISTANCE:
            return UNKNOWN
        d_empty = distance(sample, self.empty, self.feature)
        d_occupied = distance(sample, self.occupied, self.feature)
        # Allow only a close match to one calibration sample. A hand,
        # ambiguous contrast, or a lighting change can land between them.
        if d_empty <= separation * 0.30 and d_occupied >= separation * 0.60:
            return EMPTY
        if d_occupied <= separation * 0.30 and d_empty >= separation * 0.60:
            return OCCUPIED
        return UNKNOWN


@dataclass
class PalletReference:
    quad: object
    slots: list
    anchors: object = None
    centers: object = None

    def check_view(self, frame, result):
        if self.anchors is not None:
            return self.anchors.check_view(frame)
        observed_quad = None if result is None else result.pallet
        if self.quad is None or observed_quad is None:
            return False, "Pallet outline missing"
        if np.max(np.linalg.norm(observed_quad - self.quad, axis=1)) > MAX_PALLET_SHIFT_PX:
            return False, "Pallet outline shifted"
        return True, "Pallet outline matched"

    def matches_view(self, frame, result):
        return self.check_view(frame, result)[0]


@dataclass(frozen=True)
class Observation:
    pick_center: object = None
    pick_offset: object = None
    slot_states: tuple = (UNKNOWN, UNKNOWN, UNKNOWN, UNKNOWN)
    pallet_visible: bool = False
    view_note: str = ""


@dataclass
class BenchVision:
    pick_reference: object = None
    pallets: dict = field(default_factory=dict)

    def remember_pick(self, result):
        reference = single_disc(result)
        if reference is None or reference[1] < 12:
            raise ValueError("픽업 영역에 웨이퍼 원형 후보 하나가 보여야 합니다.")
        self.pick_reference = reference
        return reference[0]

    def remember_empty(self, name, frame, result, centers=None):
        quad = None if result is None else result.pallet
        if centers is None:
            if quad is None or result.state != "CANDIDATE" or len(result.circles) != 4:
                raise ValueError("원형 받침 네 칸의 중심을 직접 지정하세요.")
            boxes = [slot_box(circle, frame.shape) for circle in result.circles]
            centers = [circle.center for circle in result.circles]
        else:
            boxes = manual_slot_boxes(quad, centers, frame.shape)
        corners = quad_from_centers(centers) if quad is None else quad
        anchors = PalletAnchors.capture(frame, corners)
        if quad is None and anchors is None:
            raise ValueError("팔레트 모서리 비교에 필요한 대비가 부족합니다. 조명을 맞추고 다시 지정하세요.")
        slots = [SlotReference(box, patch_at(frame, box)) for box in boxes]
        self.pallets[name] = PalletReference(None if quad is None else quad.copy(), slots, anchors,
                                              tuple((float(x), float(y)) for x, y in centers))

    def remember_occupied(self, name, slot_index, frame, result, adjust=None):
        pallet = self.pallets.get(name)
        if pallet is None:
            raise ValueError("모든 칸이 비어 있을 때 먼저 빈 팔레트 기준을 저장하세요.")
        if not pallet.matches_view(frame, result):
            raise ValueError("팔레트 위치가 기준과 다르거나 가렸습니다.")
        slot = pallet.slots[slot_index]
        sample = patch_at(frame, slot.box)
        empty_for_comparison = adjust(slot.empty) if adjust else slot.empty
        occupied_for_comparison = adjust(sample) if adjust else sample
        feature = occupied_feature(empty_for_comparison, occupied_for_comparison)
        slot.occupied = sample
        slot.feature = feature

    def observe(self, name, frame, results, compare=None):
        center = offset = None
        disc = single_disc(results.get("PICK"))
        if disc is not None:
            center = disc[0]
        if disc is not None and self.pick_reference is not None:
            origin, diameter = self.pick_reference
            if 0.8 * diameter <= disc[1] <= 1.2 * diameter:
                offset = (center[0] - origin[0], center[1] - origin[1])
            else:
                center = None
        pallet = self.pallets.get(name)
        states = (UNKNOWN,) * 4
        visible, note = pallet.check_view(frame, results.get(name)) if pallet else (False, "Pallet reference missing")
        if visible:
            compare = compare or SlotReference.state
            states = tuple(compare(slot, patch_at(frame, slot.box)) for slot in pallet.slots)
        return Observation(center, offset, states, visible, note)


def stable_observation(samples):
    """Require three distinct fresh observations; caller handles frame identity."""
    if len(samples) < 3:
        return Observation()
    current = samples[-1]
    centers = [sample.pick_center for sample in samples]
    steady = (all(center is not None for center in centers)
              and all(math.dist(current.pick_center, earlier) <= STABLE_PICK_PX for earlier in centers))
    states = tuple(state if all(v == state for v in slot) else UNKNOWN
                   for state, slot in zip(current.slot_states, zip(*(s.slot_states for s in samples))))
    return Observation(current.pick_center if steady else None,
                       current.pick_offset if steady else None, states, current.pallet_visible, current.view_note)






