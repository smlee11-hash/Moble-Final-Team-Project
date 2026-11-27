"""기준 마크 3점 → 스티커 좌표(mm)와 영상(px) 사이 변환, 스티커 펴기."""
from __future__ import annotations

import cv2
import numpy as np

from . import geometry as G
from .fiducials import FiducialMatch

RECT_HALF_MM = 13.5  # 스티커 25 mm + 양쪽 1 mm 여유


def mm_to_image_affine(m: FiducialMatch) -> np.ndarray:
    """스티커 mm (y 위 +) → 영상 px. 3점으로 정확히 정해지는 아핀 변환(회전·크기·약한 기울어짐 포함)."""
    src = np.float32([G.FID_RING, G.FID_DOT_A, G.FID_DOT_B])
    dst = np.float32([m.ring, m.dot_a, m.dot_b])
    return cv2.getAffineTransform(src, dst)


def project_mm(M_mm2img: np.ndarray, pts_mm) -> np.ndarray:
    """스티커 mm 점들 → 영상 px"""
    p = np.asarray(pts_mm, np.float64).reshape(-1, 2)
    return p @ M_mm2img[:, :2].T + M_mm2img[:, 2]


def sticker_fits(match: FiducialMatch, shape: tuple[int, ...]) -> bool:
    """실물 스티커의 네 모서리가 원본 영상 안에 있는지 확인한다."""
    half = G.STICKER_MM / 2
    corners = project_mm(mm_to_image_affine(match), [(-half, half), (half, half), (half, -half), (-half, -half)])
    height, width = shape[:2]
    return all(0 <= x <= width - 1 and 0 <= y <= height - 1 for x, y in corners)


def overlay_shapes(m: FiducialMatch) -> dict:
    """화면 표시용: 스티커 테두리와 다이 4칸의 꼭짓점 (영상 px)"""
    M = mm_to_image_affine(m)
    h = G.STICKER_MM / 2
    out = {"sticker": project_mm(M, [(-h, h), (h, h), (h, -h), (-h, -h)]).tolist(), "dies": {}}
    d = G.DIE_MM / 2
    for k, (x, y) in G.DIE_CENTERS.items():
        out["dies"][k] = project_mm(M, [(x - d, y + d), (x + d, y + d), (x + d, y - d), (x - d, y - d)]).tolist()
    out["fiducials"] = m.points()
    out["id_band"] = project_mm(M, [(G.ID_BIT_X0 - 0.6, G.ID_Y)]).tolist()[0]
    return out


class Rectified:
    """펴진 스티커 영상. 1 px = 1/ppm mm, 가운데 = 스티커 중심."""

    def __init__(self, gray: np.ndarray, M_mm2img: np.ndarray, ppm: float, half_mm: float = RECT_HALF_MM):
        self.ppm = ppm
        self.half = half_mm
        n = int(round(2 * half_mm * ppm))
        # 펴진 영상 px → mm → 영상 px
        R = np.array([[1 / ppm, 0, -half_mm], [0, -1 / ppm, half_mm], [0, 0, 1]], np.float64)
        M3 = np.vstack([M_mm2img, [0, 0, 1]])
        self.rect2img = (M3 @ R)[:2]
        self.image = cv2.warpAffine(gray, self.rect2img, (n, n), flags=cv2.INTER_LINEAR | cv2.WARP_INVERSE_MAP,
                                    borderMode=cv2.BORDER_REPLICATE)

    def mm_to_px(self, x: float, y: float) -> tuple[float, float]:
        return (x + self.half) * self.ppm, (self.half - y) * self.ppm

    def crop_mm(self, x: float, y: float, size_mm: float, margin_px: int = 0) -> np.ndarray:
        """(x, y) mm 중심, 한 변 size_mm 정사각 + 여유 margin_px"""
        n = int(round(size_mm * self.ppm))
        u, v = self.mm_to_px(x, y)
        u0, v0 = int(round(u - n / 2)) - margin_px, int(round(v - n / 2)) - margin_px
        return self.image[v0:v0 + n + 2 * margin_px, u0:u0 + n + 2 * margin_px]

    def image_dir_in_rect(self, angle_deg: float) -> tuple[float, float]:
        """영상의 한 방향(예: 벨트 방향)이 펴진 영상에서 어느 방향인지 (단위 벡터)"""
        A = self.rect2img[:, :2]
        inv = np.linalg.inv(A)
        t = np.radians(angle_deg)
        d = inv @ np.array([np.cos(t), np.sin(t)])
        return tuple(d / np.linalg.norm(d))
