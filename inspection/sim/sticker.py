"""원판 윗면(원판 + 사각 홈 + 스티커) 고해상도 합성.

wafer_v02.py 의 sticker() 와 같은 배치로 그린다. 결과는 회색조 영상 + 원판 모양 마스크.
"""
from __future__ import annotations

from functools import lru_cache

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont

from ..core import geometry as G
from .samples import load_die_images

CANVAS_MM = 44.0  # 원판 Ø40 + 여유

# 밝기 (0 검정 ~ 255 흰색)
PLA = 222
RECESS_FLOOR = 196
PAPER = 248
INK = 22
GUIDE = 165


class _Canvas:
    def __init__(self, ppm: float):
        self.ppm = ppm
        self.n = int(round(CANVAS_MM * ppm))
        self.c = self.n / 2.0
        self.img = np.zeros((self.n, self.n), np.uint8)
        self.mask = np.zeros((self.n, self.n), np.uint8)

    def px(self, x: float, y: float) -> tuple[float, float]:
        """mm (y 위로 +) → 화면 px (y 아래로 +)"""
        return self.c + x * self.ppm, self.c - y * self.ppm

    def _pts(self, pts_mm) -> np.ndarray:
        # cv2 소수점 좌표: shift=4 → 1/16 px
        return np.array([[round(v * 16) for v in self.px(x, y)] for x, y in pts_mm], np.int32)

    def circle(self, x, y, r_mm, val, target=None):
        cx, cy = self.px(x, y)
        cv2.circle(self.img if target is None else target, (round(cx * 16), round(cy * 16)), round(r_mm * self.ppm * 16),
                   int(val), -1, cv2.LINE_AA, 4)

    def rect(self, x, y, w, h, val, thickness_mm: float | None = None):
        pts = self._pts([(x - w / 2, y + h / 2), (x + w / 2, y + h / 2), (x + w / 2, y - h / 2), (x - w / 2, y - h / 2)])
        if thickness_mm is None:
            cv2.fillPoly(self.img, [pts], int(val), cv2.LINE_AA, 4)
        else:
            t = max(1, round(thickness_mm * self.ppm))
            cv2.polylines(self.img, [pts], True, int(val), t, cv2.LINE_AA, 4)

    def paste(self, x, y, size_mm, tile: np.ndarray):
        n = int(round(size_mm * self.ppm))
        t = cv2.resize(tile, (n, n), interpolation=cv2.INTER_AREA)
        x0, y0 = self.px(x - size_mm / 2, y + size_mm / 2)
        x0, y0 = int(round(x0)), int(round(y0))
        self.img[y0:y0 + n, x0:x0 + n] = t


def _font(size_px: int):
    for name in ("arialbd.ttf", "DejaVuSans-Bold.ttf", "arial.ttf"):
        try:
            return ImageFont.truetype(name, size_px)
        except OSError:
            continue
    return ImageFont.load_default()


@lru_cache(maxsize=64)
def render_disc(no: int, defects_key: tuple = (), ppm: float = 40.0) -> tuple[np.ndarray, np.ndarray]:
    """원판 윗면 합성.

    defects_key: ((다이 번호, '끊김'), ...) — lru_cache 를 위해 튜플
    반환: (회색조 영상, 원판 마스크 0/255), 중심 = 영상 가운데, 고리 마크가 왼쪽 위, 노치가 위.
    """
    defects = dict(defects_key)
    dies = load_die_images()
    cv = _Canvas(ppm)

    # 원판 + 노치
    cv.circle(0, 0, G.DISC_D / 2, 255, target=cv.mask)
    notch = cv._pts([(-G.NOTCH_DEPTH * 1.2, G.DISC_D / 2 + 1), (0, G.DISC_D / 2 - G.NOTCH_DEPTH),
                     (G.NOTCH_DEPTH * 1.2, G.DISC_D / 2 + 1)])
    cv2.fillPoly(cv.mask, [notch], 0, cv2.LINE_AA, 4)
    cv.img[:] = PLA

    # 사각 홈(바닥이 조금 어둡게 보임) + 스티커
    cv.rect(0, 0, G.RECESS_MM, G.RECESS_MM, RECESS_FLOOR)
    cv.rect(0, 0, G.STICKER_MM, G.STICKER_MM, PAPER)
    cv.rect(0, 0, G.STICKER_MM - 0.05, G.STICKER_MM - 0.05, GUIDE, thickness_mm=0.09)  # 자른 선 흔적

    # 다이 4개
    for d, (x, y) in G.DIE_CENTERS.items():
        tile = dies[defects.get(d, "정상")].astype(np.float32)
        tile = PAPER - (PAPER - INK) * (255 - tile) / (255 - 30)  # PNG 잉크 30 → INK
        cv.paste(x, y, G.DIE_MM, np.clip(tile, 0, 255).astype(np.uint8))

    # 기준 마크
    rx, ry = G.FID_RING
    cv.circle(rx, ry, G.FID_RING_OUTER_D / 2, INK)
    cv.circle(rx, ry, G.FID_RING_INNER_D / 2, PAPER)
    for x, y in (G.FID_DOT_A, G.FID_DOT_B):
        cv.circle(x, y, G.FID_DOT_D / 2, INK)

    # 점 코드 (검정 = 1, 흰색 칸은 가는 테두리)
    for i, (x, y) in enumerate(G.id_bit_centers()):
        bit = (no >> (G.ID_BITS - 1 - i)) & 1
        s = G.ID_BIT_SIZE
        if bit:
            cv.rect(x, y, s, s, INK)
        else:
            cv.rect(x, y, s, s, INK, thickness_mm=0.07)

    # 숫자 2자리 (사람용, 5.6 pt 굵게)
    pil = Image.fromarray(cv.img)
    draw = ImageDraw.Draw(pil)
    font = _font(max(6, int(round(5.6 * 0.3528 * ppm))))
    tx, ty = cv.px(G.ID_TEXT_X, G.ID_Y)
    draw.text((tx, ty), f"{no:02d}", fill=INK, font=font, anchor="mm")
    img = np.array(pil)

    img[cv.mask == 0] = 0
    return img, cv.mask
