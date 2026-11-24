"""원판 번호 읽기: 6칸 점 코드 (검정 = 1, 왼쪽이 최상위 비트)."""
from __future__ import annotations

from dataclasses import dataclass

import cv2
import numpy as np

from . import geometry as G
from .align import Rectified


@dataclass
class DiscIdResult:
    number: int | None        # 못 읽으면 None
    bits: list[float]         # 칸마다 잉크 정도 (0 흰색 ~ 1 검정)
    ok: bool


def ink_levels(rect: Rectified) -> tuple[float, float]:
    """(종이 밝기, 잉크 밝기). 잉크는 채운 원 두 개의 가운데에서 잰다."""
    r = max(1, int(round(0.3 * rect.ppm)))
    vals = []
    for x, y in (G.FID_DOT_A, G.FID_DOT_B):
        u, v = rect.mm_to_px(x, y)
        u, v = int(round(u)), int(round(v))
        vals.append(np.median(rect.image[v - r:v + r + 1, u - r:u + r + 1]))
    s = int(round(G.STICKER_MM / 2 * rect.ppm))
    c = rect.image.shape[0] // 2
    paper = float(np.percentile(rect.image[c - s:c + s, c - s:c + s], 90))
    return paper, float(np.mean(vals))


def _located_code(rect: Rectified, half: int, threshold: float, margin: float) -> DiscIdResult | None:
    """칸의 외곽으로 코드 줄의 기울기와 간격을 맞추고 각 칸의 실제 중심을 읽는다."""
    pitch = G.ID_BIT_PITCH * rect.ppm
    size = G.ID_BIT_SIZE * rect.ppm
    pad = round(1.85 * rect.ppm)
    first, *_, last = [rect.mm_to_px(x, y) for x, y in G.id_bit_centers()]
    x0, y0 = np.maximum(0, np.floor(first).astype(int) - pad)
    x1, y1 = np.ceil(last).astype(int) + pad + 1
    region = rect.image[y0:y1, x0:x1]
    ink, paper = np.percentile(region, [5, 85])
    span = paper - ink
    if span <= 30:
        return None

    cells = []
    for level in (0.25, 0.40, 0.55, 0.70):
        binary = cv2.threshold(region, paper - level * span, 255, cv2.THRESH_BINARY_INV)[1]
        contours, _ = cv2.findContours(binary, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        for contour in contours:
            x, y, w, h = cv2.boundingRect(contour)
            if not (0.72 * size <= min(w, h) and max(w, h) <= 1.5 * size
                    and min(w, h) >= 0.72 * max(w, h) and cv2.contourArea(contour) >= 0.48 * w * h):
                continue
            center = (x + (w - 1) / 2, y + (h - 1) / 2)
            if all(np.hypot(a - center[0], b - center[1]) >= 0.30 * size for a, b in cells):
                cells.append(center)
    if len(cells) < G.ID_BITS - 1:
        return None

    radius = round(size / 2)
    border_slack = max(2, round(0.18 * size))
    middle = max(1, round(0.18 * size))
    centers = np.array(sorted(cells))
    readings = []
    for i, left in enumerate(centers):
        for right in centers[i + 1:]:
            dx, dy = (right - left) / (G.ID_BITS - 1)
            if not (0.82 * pitch <= dx <= 1.18 * pitch and abs(dy) < 0.18 * dx):
                continue
            fitted = np.linspace(left, right, G.ID_BITS)
            distances = np.linalg.norm(fitted[:, None] - centers[None, :], axis=2)
            if np.count_nonzero(distances.min(axis=1) < 0.18 * pitch) < G.ID_BITS - 1:
                continue
            if not _verify_cell_borders(region, fitted, radius, border_slack, middle, paper - 0.18 * span):
                continue
            values = [cv2.getRectSubPix(region, (2 * half + 1, 2 * half + 1), tuple(c)).mean() for c in fitted]
            readings.append(np.clip((paper - np.array(values)) / span, 0, 1))
    if not readings:
        return None
    weights = 2 ** np.arange(G.ID_BITS - 1, -1, -1)
    numbers = {int((bits > threshold) @ weights) for bits in readings
               if np.all(np.abs(bits - threshold) >= margin)}
    number = next(iter(numbers)) if len(numbers) == 1 else None
    best = max(readings, key=lambda bits: float(np.min(np.abs(bits - threshold))))
    return DiscIdResult(number or None, [round(float(b), 3) for b in best], bool(number))


def _verify_cell_borders(region, centers, radius, slack, middle, max_brightness):
    h, w = region.shape
    padding = radius + slack
    for x, y in np.rint(centers).astype(int):
        if not (padding <= x < w - padding and padding <= y < h - padding):
            return False
        column = region[y - middle:y + middle + 1, :].mean(axis=0)
        row = region[:, x - middle:x + middle + 1].mean(axis=1)
        for profile, pos in ((column, x - radius), (column, x + radius),
                             (row, y - radius), (row, y + radius)):
            if profile[pos - slack:pos + slack + 1].min() > max_brightness:
                return False
    return True


def _match_dim_code(rect: Rectified, half: int, fiducial_span: float,
                    threshold: float, margin: float) -> DiscIdResult | None:
    """테두리가 끊겨도 번호 영역의 연속 밝기에서 여섯 칸을 찾는다."""
    ppm = rect.ppm
    pad = round(1.85 * ppm)
    left, *_, right = [rect.mm_to_px(x, y) for x, y in G.id_bit_centers()]
    origin = np.floor(left).astype(int) - pad
    end = np.ceil(right).astype(int) + pad + 1
    x0, y0 = origin
    x1, y1 = end
    if x0 < 0 or y0 < 0 or x1 > rect.image.shape[1] or y1 > rect.image.shape[0]:
        return None
    region = rect.image[y0:y1, x0:x1]

    # 주변 종이 밝기를 추정해 반사나 그림자로 생긴 위치별 밝기 차를 빼 준다.
    radius = max(2, int(np.ceil(G.ID_BIT_SIZE * ppm / 2)))
    kernel_size = 2 * radius + max(3, 2 * round(0.1 * ppm) + 1)
    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (kernel_size, kernel_size))
    background = cv2.morphologyEx(region, cv2.MORPH_CLOSE, kernel)
    darkness = background.astype(np.float32) - region

    # 점선처럼 끊긴 윤곽도 사용할 수 있도록 채운 칸과 빈 칸의 밝기 패턴을 각각 비교한다.
    extent = radius + max(2, round(0.23 * ppm))
    padded = cv2.copyMakeBorder(darkness, extent, extent, extent, extent, cv2.BORDER_REPLICATE)
    scores = []
    for thickness in (-1, 1, max(2, round(0.10 * ppm)), max(3, round(0.15 * ppm))):
        pattern = np.zeros((2 * extent + 1, 2 * extent + 1), np.float32)
        cv2.rectangle(pattern, (extent - radius, extent - radius), (extent + radius, extent + radius), 1, thickness)
        pattern = cv2.GaussianBlur(pattern, (0, 0), max(0.6, 0.0675 * ppm))
        scores.append(cv2.matchTemplate(padded, pattern, cv2.TM_CCOEFF_NORMED))
    filled = scores[0]
    outline = np.maximum.reduce(scores[1:])
    cell_score = np.maximum(filled, outline)

    pitch = G.ID_BIT_PITCH * ppm
    steps = np.arange(G.ID_BITS) - (G.ID_BITS - 1) / 2
    mid_x, mid_y = (np.array(left) + right) / 2 - origin
    dx, dy = round(1.1 * ppm), round(1.45 * ppm)
    horizontal = mid_x + np.arange(-dx, dx + 1)
    vertical = mid_y + np.arange(-dy, dy + 1)
    strides = np.linspace(0.84, 1.12, 8) * pitch
    slopes = np.linspace(-0.10, 0.10, 9) * pitch
    xs = np.rint(horizontal[:, None, None] + strides[None, :, None] * steps).astype(int).reshape(-1, G.ID_BITS)
    ys = np.rint(vertical[:, None, None] + slopes[None, :, None] * steps).astype(int).reshape(-1, G.ID_BITS)
    xs = xs[np.all((xs >= extent) & (xs < region.shape[1] - extent), axis=1)]
    ys = ys[np.all((ys >= extent) & (ys < region.shape[0] - extent), axis=1)]
    if not len(xs) or not len(ys):
        return None
    row_scores = cell_score[ys[:, None, :], xs[None, :, :]]
    means = row_scores.mean(axis=2)
    aligned = (means >= max(0.50, float(means.max()) - 0.025)) & (row_scores.min(axis=2) >= 0.26)
    y_indices, x_indices = np.nonzero(aligned)
    if not len(y_indices):
        return None
    x, y = xs[x_indices], ys[y_indices]
    centers = cv2.blur(darkness, (2 * half + 1, 2 * half + 1))[y, x]
    darkest = centers.max(axis=1, keepdims=True)
    dark_samples = np.where(centers >= threshold * darkest, centers, np.nan)
    ink_darkness = np.nanmedian(dark_samples, axis=1, keepdims=True)
    bits = np.clip(centers / np.maximum(1, ink_darkness), 0, 1)
    black = bits > threshold
    shape_score = np.where(black, filled[y, x], outline[y, x])
    alternative = np.where(black, outline[y, x], filled[y, x])
    # 번호 영역에서 잉크 대비를 다시 재되 흰 칸의 테두리를 검은 칸으로 해석하지 않도록 모양도 확인한다.
    readable = ((ink_darkness[:, 0] >= max(22, 0.42 * fiducial_span))
                & np.all(np.abs(bits - threshold) >= margin, axis=1)
                & np.all(shape_score >= np.where(black, 0.55, 0.25), axis=1)
                & np.all(shape_score - alternative >= 0.06, axis=1))
    weights = 2 ** np.arange(G.ID_BITS - 1, -1, -1)
    numbers = np.unique(black[readable] @ weights)
    candidates = means[y_indices, x_indices]
    best = np.where(readable, candidates, -1).argmax() if readable.any() else candidates.argmax()
    number = int(numbers[0]) if len(numbers) == 1 else None
    return DiscIdResult(number, [round(float(b), 3) for b in bits[best]], number is not None)


def _read_code_row(rect: Rectified, paper: float, span: float, half: int, threshold: float,
                   margin: float) -> DiscIdResult | None:
    """여섯 칸의 테두리와 판독 가능한 주변 위치의 일치를 확인한다."""
    ppm = rect.ppm
    radius = max(2, round(G.ID_BIT_SIZE * ppm / 2))
    search = max(1, round(0.5 * ppm))
    outer = max(2, round(0.15 * ppm))
    band = max(1, round(0.05 * ppm))
    band_width = max(1, round(0.2 * ppm))
    centers = np.rint([rect.mm_to_px(x, y) for x, y in G.id_bit_centers()]).astype(int)
    h, w = rect.image.shape
    if (centers[0, 0] < search + band_width or centers[-1, 0] + search + band_width >= w
            or not search + radius + outer + band <= centers[0, 1] < h - search - radius - outer - band):
        return None
    image = rect.image.astype(np.float32)
    local = cv2.blur(image, (2 * band_width + 1, 2 * band + 1))
    offsets = np.arange(-search, search + 1)
    xs = centers[:, 0] + offsets[None, :, None]
    ys = centers[:, 1] + offsets[:, None, None]
    top = local[ys - radius - outer, xs] - local[ys - radius + band, xs]
    bottom = local[ys + radius + outer, xs] - local[ys + radius - band, xs]
    contrast = np.minimum(top, bottom) / span
    score = contrast.mean(axis=2)
    # 판독 가능한 위치 중 테두리 대비가 가장 높은 후보와 가까운 후보만 대조한다.
    edges = (contrast.min(axis=2) >= 0.035) & (score >= 0.15)
    if not edges.any():
        return None
    centers_ink = cv2.blur(image, (2 * half + 1, 2 * half + 1))
    bits = np.clip((paper - centers_ink[ys, xs]) / span, 0, 1)
    readable = edges & np.all(np.abs(bits - threshold) >= margin, axis=2)
    if not readable.any():
        return None
    strongest = readable & (score >= 0.92 * score[readable].max())
    candidates = bits[strongest]
    weights = 2 ** np.arange(G.ID_BITS - 1, -1, -1)
    numbers = (candidates > threshold) @ weights
    if numbers[0] == 0 or np.any(numbers != numbers[0]):
        return None
    best = candidates[score[strongest].argmax()]
    return DiscIdResult(int(numbers[0]), [round(float(b), 3) for b in best], True)


def read_disc_id(rect: Rectified, cfg: dict, levels: tuple[float, float] | None = None,
                 offset_px: tuple[float, float] = (0.0, 0.0)) -> DiscIdResult:
    """offset_px: 점 코드 띠가 계산 위치에서 밀린 양 (펴진 영상 px). 렌즈 휘어짐으로 아래쪽이 0.5 mm 쯤 밀릴 수 있어
    바로 위 D3·D4 다이를 맞출 때 찾은 어긋남을 넘겨받는다 (11-10 실물)"""
    c = cfg["disc_id"]
    paper, ink = levels or ink_levels(rect)
    span = max(paper - ink, 1.0)
    half = max(1, int(round(c["sample_mm"] / 2 * rect.ppm)))
    located = _located_code(rect, half, c["threshold"], c["margin"])
    if located is not None:
        return located
    matched = _match_dim_code(rect, half, span, c["threshold"], c["margin"])
    if matched is not None:
        return matched
    if paper - ink > 30:
        aligned = _read_code_row(rect, paper, span, half, c["threshold"], c["margin"])
        if aligned is not None:
            return aligned
    diagnostic = _read_at(rect, paper, span, half, c["threshold"], c["margin"], offset_px)
    return DiscIdResult(None, diagnostic.bits, False)


def _read_at(rect: Rectified, paper: float, span: float, half: int, threshold: float, margin: float,
             offset_px: tuple[float, float]) -> DiscIdResult:
    du, dv = offset_px
    bits = []
    for x, y in G.id_bit_centers():
        u, v = rect.mm_to_px(x, y)
        u, v = int(round(u + du)), int(round(v + dv))
        patch = rect.image[v - half:v + half + 1, u - half:u + half + 1].astype(np.float32)
        bits.append(float(np.clip((paper - patch.mean()) / span, 0, 1)))
    ok = span > 30 and all(abs(b - threshold) >= margin for b in bits)
    number = None
    if ok:
        number = 0
        for b in bits:
            number = number * 2 + (1 if b > threshold else 0)
    # 모든 칸이 비어 있으면 원판 번호를 읽은 것으로 처리하지 않는다.
    return DiscIdResult(number or None, [round(b, 3) for b in bits], bool(number))

