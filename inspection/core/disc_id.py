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
    result = _read_at(rect, paper, span, half, c["threshold"], c["margin"], offset_px)
    if not result.ok and paper - ink > 30:
        aligned = _read_code_row(rect, paper, span, half, c["threshold"], c["margin"])
        if aligned is not None:
            return aligned
    return result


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

