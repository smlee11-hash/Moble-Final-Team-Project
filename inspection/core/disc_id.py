"""원판 번호 읽기: 6칸 점 코드 (검정 = 1, 왼쪽이 최상위 비트)."""
from __future__ import annotations

from dataclasses import dataclass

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


def read_disc_id(rect: Rectified, cfg: dict, levels: tuple[float, float] | None = None,
                 offset_px: tuple[float, float] = (0.0, 0.0)) -> DiscIdResult:
    """offset_px: 점 코드 띠가 계산 위치에서 밀린 양 (펴진 영상 px). 렌즈 휘어짐으로 아래쪽이 0.5 mm 쯤 밀릴 수 있어
    바로 위 D3·D4 다이를 맞출 때 찾은 어긋남을 넘겨받는다 (11-10 실물)"""
    c = cfg["disc_id"]
    paper, ink = levels or ink_levels(rect)
    span = max(paper - ink, 1.0)
    half = max(1, int(round(c["sample_mm"] / 2 * rect.ppm)))
    du, dv = offset_px
    bits = []
    for x, y in G.id_bit_centers():
        u, v = rect.mm_to_px(x, y)
        u, v = int(round(u + du)), int(round(v + dv))
        patch = rect.image[v - half:v + half + 1, u - half:u + half + 1].astype(np.float32)
        bits.append(float(np.clip((paper - patch.mean()) / span, 0, 1)))
    th, mg = c["threshold"], c["margin"]
    ok = all(abs(b - th) >= mg for b in bits) and paper - ink > 30
    number = None
    if ok:
        number = 0
        for b in bits:
            number = number * 2 + (1 if b > th else 0)
    return DiscIdResult(number, [round(b, 3) for b in bits], ok)

