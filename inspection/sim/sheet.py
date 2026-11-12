"""실제 인쇄용 시트(inspection/assets/sample_sheet/웨이퍼시편_사각스티커_v0.2.png, 300 dpi)에서 스티커 28장을 잘라낸다.

이 PNG 는 wafer_v02.py(matplotlib)가 만든 진짜 인쇄 원본이므로, 우리 합성기(sticker.py)와 독립된 정답 시험이 된다.
배치는 wafer_v02.py: 첫 칸 중심 (30, 257.5) mm, 7열, 25 mm 간격, A4 210 × 297 mm.
"""
from __future__ import annotations

import cv2
import numpy as np

from .samples import SHEET_PNG, load_samples

A4_W, A4_H = 210.0, 297.0
X0, Y0, PITCH, COLS = 17.5 + 12.5, 270 - 12.5, 25.0, 7


def load_sheet() -> np.ndarray:
    img = cv2.imdecode(np.fromfile(str(SHEET_PNG), np.uint8), cv2.IMREAD_UNCHANGED)
    if img.ndim == 3 and img.shape[2] == 4:  # 투명 배경 → 흰색
        a = img[..., 3:4].astype(np.float32) / 255
        img = (img[..., :3] * a + 255 * (1 - a)).astype(np.uint8)
    return img


def sheet_crops(half_mm: float = 14.0):
    """[(번호, 불량 dict, 잘라낸 영상, mm_per_px), ...]"""
    img = load_sheet()
    h, w = img.shape[:2]
    sx, sy = w / A4_W, h / A4_H
    out = []
    for i, (no, d) in enumerate(load_samples()):
        r, c = divmod(i, COLS)
        cx, cy = X0 + c * PITCH, Y0 - r * PITCH
        u, v = cx * sx, (A4_H - cy) * sy
        x0, x1 = int(round(u - half_mm * sx)), int(round(u + half_mm * sx))
        y0, y1 = int(round(v - half_mm * sy)), int(round(v + half_mm * sy))
        out.append((no, d, img[y0:y1, x0:x1].copy(), 1.0 / sx))
    return out
