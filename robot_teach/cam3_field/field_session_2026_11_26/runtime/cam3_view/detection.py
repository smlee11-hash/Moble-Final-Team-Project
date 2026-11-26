"""CAM3 형상 후보 검출. 원본 픽셀만 반환하며 칸 점유·로봇 좌표·물체 신원을 판정하지 않는다."""
from dataclasses import dataclass, field
import math
import cv2
import numpy as np

from .model import validate_rect


@dataclass(frozen=True)
class DetectorSettings:
    edge_threshold: int = 65
    min_diameter_px: int = 16

    def __post_init__(self):
        if not 15 <= self.edge_threshold <= 160 or not 4 <= self.min_diameter_px <= 500:
            raise ValueError("윤곽 기준 또는 최소 원 지름 범위를 확인하세요")


@dataclass
class Circle:
    center: tuple
    outline: np.ndarray


@dataclass
class Detection:
    state: str
    message: str
    circles: list = field(default_factory=list)
    pallet: object = None


def _ordered_quad(points):
    points = np.asarray(points, np.float32).reshape(4, 2)
    center = points.mean(axis=0)
    angles = np.arctan2(points[:, 1] - center[1], points[:, 0] - center[0])
    points = points[np.argsort(angles)]
    # 화면 위쪽/왼쪽을 임시 기준으로 쓴다. 정사각형의 물리적 앞 방향을 의미하지 않는다.
    start = min(range(4), key=lambda i: (float(points[i].sum()), float(points[i, 1])))
    return np.roll(points, -start, axis=0)


def _edges(gray, settings):
    return cv2.Canny(cv2.GaussianBlur(gray, (5, 5), 0),
                     settings.edge_threshold / 2, settings.edge_threshold)


def _pallet_edges(gray, settings):
    # 얕은 흰 받침 경계는 큰 흐림 필터로 지우지 않는다.
    high = max(8, settings.edge_threshold * 0.5)
    return cv2.Canny(cv2.GaussianBlur(gray, (3, 3), 0.6), high * 0.4, high)


def _rim_gradients(gray):
    smooth = cv2.GaussianBlur(gray, (3, 3), 0.6)
    return (cv2.Sobel(smooth, cv2.CV_32F, 1, 0, ksize=3),
            cv2.Sobel(smooth, cv2.CV_32F, 0, 1, ksize=3))


def _rim_supported(gradients, outline):
    # 인접 원들의 틈을 가짜 원으로 연결하지 않도록 경계의 방향도 검사한다.
    gx, gy = gradients
    points = np.asarray(outline, np.float32)
    tangent = np.roll(points, -1, axis=0) - np.roll(points, 1, axis=0)
    normal = np.column_stack((-tangent[:, 1], tangent[:, 0]))
    normal /= np.maximum(np.linalg.norm(normal, axis=1, keepdims=True), 1e-6)
    support = np.zeros(len(points), bool)
    for offset in (-3, -2, -1, 0, 1, 2, 3):
        sample = points + normal * offset
        x = sample[:, 0].reshape(1, -1)
        y = sample[:, 1].reshape(1, -1)
        dx = cv2.remap(gx, x, y, cv2.INTER_LINEAR, borderMode=cv2.BORDER_CONSTANT).ravel()
        dy = cv2.remap(gy, x, y, cv2.INTER_LINEAR, borderMode=cv2.BORDER_CONSTANT).ravel()
        magnitude = np.hypot(dx, dy)
        alignment = np.abs(dx * normal[:, 0] + dy * normal[:, 1]) / np.maximum(magnitude, 1e-6)
        support |= (magnitude >= 12) & (alignment >= 0.85)
    return support.mean() >= 0.78 and all(part.mean() >= 0.55 for part in np.array_split(support, 4))


def _merge_circle_edges(proposals):
    unique = []
    for proposal in sorted(proposals, key=lambda p: p[2], reverse=True):
        if any(math.hypot(proposal[0] - p[0], proposal[1] - p[1]) < max(4, min(proposal[2], p[2]) * 0.22)
               and abs(proposal[2] - p[2]) / max(proposal[2], p[2]) < 0.28 for p in unique):
            continue
        unique.append(proposal)
    return unique[:16]


def _circle_candidates(gray, settings, min_diameter=None, expected_count=1):
    height, width = gray.shape
    minimum = settings.min_diameter_px if min_diameter is None else min_diameter
    edges = _pallet_edges(gray, settings) if expected_count == 4 else _edges(gray, settings)
    gradients = _rim_gradients(gray) if expected_count == 4 else None
    contours, _ = cv2.findContours(edges, cv2.RETR_LIST, cv2.CHAIN_APPROX_SIMPLE)
    proposals = []
    for contour in contours:
        area = cv2.contourArea(contour)
        perimeter = cv2.arcLength(contour, True)
        if len(contour) < 5 or perimeter <= 0 or area < max(18, math.pi * (minimum / 2) ** 2 * 0.65):
            continue
        if 4 * math.pi * area / perimeter ** 2 < 0.62:
            continue
        if len(cv2.approxPolyDP(contour, perimeter * 0.025, True)) <= 5:
            continue
        (cx, cy), (diam1, diam2), angle = cv2.fitEllipse(contour)
        small, large = min(diam1, diam2), max(diam1, diam2)
        if small <= 0 or small / large < 0.53 or math.sqrt(small * large) < minimum:
            continue
        if large > min(width, height) * 0.96 or area / (math.pi * diam1 * diam2 / 4) < 0.7:
            continue
        # ROI에 잘린 윤곽으로 원을 완성해 추정하지 않는다.
        bx, by, bw, bh = cv2.boundingRect(contour)
        if bx <= 1 or by <= 1 or bx + bw >= width - 1 or by + bh >= height - 1:
            continue
        outline = cv2.ellipse2Poly((round(cx), round(cy)), (round(diam1 / 2), round(diam2 / 2)),
                                  round(angle), 0, 360, 5).astype(np.float32)
        if expected_count != 4 or _rim_supported(gradients, outline):
            proposals.append((cx, cy, math.sqrt(diam1 * diam2) / 2, outline))

    # 잘 닫히지 않은 얕은 원형 윤곽은 Hough로 보완하되 실제 경계 지지율을 확인한다.
    merged = _merge_circle_edges(proposals)
    needs_more = (len(merged) < expected_count or
                  (expected_count == 4 and not _pattern_is_four(merged, min(width, height))))
    if needs_more and min(width, height) >= 30:
        four_receivers = expected_count == 4
        minimum_radius = max(3, round(minimum / 2), round(min(width, height) * 0.10) if four_receivers else 0)
        # 두꺼운 받침의 바깥 테두리가 먼저 선택되면 안쪽 원도 별도 범위로 탐색한다.
        radius_limits = (0.25, 0.22) if four_receivers else (0.47,)
        for radius_fraction in radius_limits:
            maximum_radius = max(minimum_radius + 1, round(min(width, height) * radius_fraction))
            circles = cv2.HoughCircles(cv2.GaussianBlur(gray, (3, 3), 0.6), cv2.HOUGH_GRADIENT,
                                      dp=1, minDist=max(12, minimum, min(width, height) * 0.28 if four_receivers else 0),
                                      param1=settings.edge_threshold, param2=22,
                                      minRadius=minimum_radius, maxRadius=maximum_radius)
            if circles is None:
                continue
            for cx, cy, radius in circles[0][:16]:
                # 팔레트 외곽은 이미 ROI 내부에서 확인했다. 틀에 가까운 받침도 검사한다.
                margin = -1 if four_receivers else 3
                if (cx - radius < margin or cy - radius < margin
                        or cx + radius >= width - margin or cy + radius >= height - margin):
                    continue
                theta = np.linspace(0, 2 * math.pi, 72, endpoint=False)
                points = np.column_stack((cx + radius * np.cos(theta), cy + radius * np.sin(theta)))
                supported = 0
                for x, y in points:
                    ix, iy = round(float(x)), round(float(y))
                    if np.any(edges[max(0, iy-2):iy+3, max(0, ix-2):ix+3]):
                        supported += 1
                if ((four_receivers and _rim_supported(gradients, points))
                        or (not four_receivers and supported / len(points) >= 0.78)):
                    proposals.append((float(cx), float(cy), float(radius), points.astype(np.float32)))
    return _merge_circle_edges(proposals)


def _quads(gray, settings):
    height, width = gray.shape
    edges = _pallet_edges(gray, settings)
    closed = cv2.morphologyEx(edges, cv2.MORPH_CLOSE, np.ones((3, 3), np.uint8))
    # 배경 무늬와 연결된 Canny 선 대신 밝기 영역의 외곽도 독립적으로 검사한다.
    # Otsu 임계값은 매 영상에서 계산하므로 특정 사진의 밝기를 고정하지 않는다.
    smooth = cv2.GaussianBlur(gray, (3, 3), 0.6)
    _, bright = cv2.threshold(smooth, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
    masks = [edges, closed]
    for mask in (bright, 255 - bright):
        masks.append(cv2.morphologyEx(mask, cv2.MORPH_CLOSE, np.ones((3, 3), np.uint8)))
    contours = []
    for mask in masks:
        found, _ = cv2.findContours(mask, cv2.RETR_LIST, cv2.CHAIN_APPROX_SIMPLE)
        contours.extend(found)
    candidates = []
    for contour in contours:
        area = cv2.contourArea(contour)
        if area < max(900, width * height * 0.12):
            continue
        perimeter = cv2.arcLength(contour, True)
        polygon = cv2.approxPolyDP(contour, perimeter * 0.025, True)
        if len(polygon) != 4 or not cv2.isContourConvex(polygon):
            continue
        quad = _ordered_quad(polygon)
        if (quad[:, 0].min() <= 1 or quad[:, 1].min() <= 1 or
                quad[:, 0].max() >= width - 2 or quad[:, 1].max() >= height - 2):
            continue
        sides = np.linalg.norm(np.roll(quad, -1, axis=0) - quad, axis=1)
        if min(sides) < 25 or max(sides) / min(sides) > 2.2:
            continue
        valid_angles = True
        for i in range(4):
            a, b = quad[(i - 1) % 4] - quad[i], quad[(i + 1) % 4] - quad[i]
            if abs(float(np.dot(a, b) / (np.linalg.norm(a) * np.linalg.norm(b)))) > 0.72:
                valid_angles = False
        if valid_angles:
            candidates.append((area, quad))
    unique = []
    for area, quad in sorted(candidates, key=lambda p: p[0], reverse=True):
        # 두께가 있는 틀의 내외선은 한 틀 후보로 취급한다.
        if any(np.linalg.norm(quad - other, axis=1).mean() < max(5, math.sqrt(area) * 0.08)
               for other in unique):
            continue
        unique.append(quad)
    return unique[:4]


def _to_original(points, offset, scale=1, inverse=None):
    points = np.asarray(points, np.float32).reshape(-1, 1, 2)
    if inverse is not None:
        points = cv2.perspectiveTransform(points, inverse)
    return points.reshape(-1, 2) / scale + np.asarray(offset, np.float32)


def _pattern_is_four(circles, side):
    if len(circles) != 4:
        return False
    quadrants = {(int(c[0] >= side / 2), int(c[1] >= side / 2)) for c in circles}
    if len(quadrants) != 4 or max(c[2] for c in circles) / min(c[2] for c in circles) > 1.65:
        return False
    for i, a in enumerate(circles):
        if not (side * 0.13 < a[0] < side * 0.87 and side * 0.13 < a[1] < side * 0.87):
            return False
        for b in circles[i+1:]:
            if math.hypot(a[0] - b[0], a[1] - b[1]) < max(side * 0.25, (a[2] + b[2]) * 0.95):
                return False
    return True


def detect_region(frame, region, kind, settings=None):
    settings = settings or DetectorSettings()
    if kind not in ("PICK", "A", "B"):
        raise ValueError("지원하지 않는 구역")
    if frame is None or frame.ndim != 3 or frame.shape[2] != 3:
        return Detection("UNKNOWN", "영상 미수신")
    try:
        validate_rect(region, (frame.shape[1], frame.shape[0]))
    except ValueError:
        return Detection("UNKNOWN", "구역 미지정 또는 영상 크기 변경")
    x, y, width, height = region
    crop = frame[y:y+height, x:x+width]
    # 처리 비용을 제한하되 결과는 원본 좌표로 돌려준다.
    scale = min(1.0, 640 / max(width, height))
    if scale < 1:
        crop = cv2.resize(crop, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA)
    gray = cv2.cvtColor(crop, cv2.COLOR_BGR2GRAY)
    if kind == "PICK":
        proposals = _circle_candidates(gray, settings, max(5, settings.min_diameter_px * scale))
        circles = [Circle(tuple(_to_original([(p[0], p[1])], (x, y), scale)[0]),
                          _to_original(p[3], (x, y), scale)) for p in proposals]
        if len(circles) == 1:
            return Detection("CANDIDATE", "웨이퍼 원형 후보 1개", circles)
        if not circles:
            return Detection("NOT_FOUND", "원형 미검출 · 원판 부재를 뜻하지 않음")
        return Detection("UNKNOWN", f"원형 후보 {len(circles)}개 · 대상 구분 필요", circles)

    quads = _quads(gray, settings)
    if not quads:
        return Detection("NOT_FOUND", "사각 틀 미검출 · 틀 전체와 주변 여유를 포함하세요")
    side = 320
    canonical = np.float32([[0, 0], [side-1, 0], [side-1, side-1], [0, side-1]])
    evaluated = []
    for quad in quads:
        transform = cv2.getPerspectiveTransform(quad, canonical)
        inverse = cv2.getPerspectiveTransform(canonical, quad)
        warped = cv2.warpPerspective(gray, transform, (side, side))
        typical_side = np.linalg.norm(np.roll(quad, -1, axis=0) - quad, axis=1).mean()
        minimum = max(8, settings.min_diameter_px * scale * side / typical_side)
        # 흰 받침의 연한 양각/음각 테두리를 국소 대비로 보강한다. 명암 방향은 가정하지 않는다.
        enhanced = cv2.createCLAHE(clipLimit=3.0, tileGridSize=(4, 4)).apply(warped)
        proposals = _circle_candidates(enhanced, settings, minimum, expected_count=4)
        # 받침이 틀의 모서리·가장자리에 걸쳐 있으면 4칸 배치로 추정하지 않는다.
        proposals = [p for p in proposals if 0.04 * side < p[2] < 0.25 * side]
        proposals.sort(key=lambda p: (p[1] >= side / 2, p[0]))
        circles = [Circle(tuple(_to_original([(p[0], p[1])], (x, y), scale, inverse)[0]),
                          _to_original(p[3], (x, y), scale, inverse)) for p in proposals]
        evaluated.append((_pattern_is_four(proposals, side), quad, circles))
    complete = [item for item in evaluated if item[0]]
    if len(complete) > 1:
        return Detection("UNKNOWN", "사각 틀+4원형 후보가 여러 개 · 구역을 좁혀 주세요")
    chosen = complete[0] if complete else max(evaluated, key=lambda item: min(len(item[2]), 4))
    valid, quad, circles = chosen
    pallet = _to_original(quad, (x, y), scale)
    if valid:
        return Detection("CANDIDATE", "사각 틀 + 원형 받침 후보 4개", circles, pallet)
    return Detection("UNKNOWN", f"사각 틀 후보 · 원형 {len(circles)}개 / 4개 배치 미확인", circles, pallet)


def detect_regions(frame, regions, settings=None):
    return {name: detect_region(frame, region, name, settings) for name, region in regions.items()}
