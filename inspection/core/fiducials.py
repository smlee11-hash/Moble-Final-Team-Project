"""기준 마크 3점 찾기: 고리 1개(구멍 있음) + 채운 원 2개.

판단 순서
1. 회색조 → 약하게 흐림 → 주변보다 어두운 곳을 이진화(조명 변화에 강함)
2. 윤곽선을 구멍 포함 구조로 찾음 → 크기·원 모양으로 '고리 후보', '채운 원 후보' 골라냄
3. 고리 1 + 채운 원 2 조합 중 두 변이 21 mm·직각·같은 길이인 것을 고름
   (고리에서 본 오른쪽 위 점 A, 왼쪽 아래 점 B 는 외적의 부호로 구분 → 뒤집힘 없음)
"""
from __future__ import annotations

import math
from dataclasses import dataclass

import cv2
import numpy as np

from . import geometry as G


@dataclass
class Blob:
    x: float
    y: float
    area_mm2: float
    circularity: float
    fill: float
    hole_area_mm2: float = 0.0


@dataclass
class FiducialMatch:
    ring: tuple[float, float]
    dot_a: tuple[float, float]   # 오른쪽 위 채운 원
    dot_b: tuple[float, float]   # 왼쪽 아래 채운 원
    px_per_mm: float
    angle_deg: float             # 스티커 x축의 회전 (반시계 +)
    error: float                 # 작을수록 모양이 잘 맞음

    @property
    def center(self) -> tuple[float, float]:
        return ((self.dot_a[0] + self.dot_b[0]) / 2, (self.dot_a[1] + self.dot_b[1]) / 2)

    def points(self) -> list[list[float]]:
        return [list(self.ring), list(self.dot_a), list(self.dot_b)]


def _odd(n: float) -> int:
    n = max(3, int(round(n)))
    return n if n % 2 else n + 1


def to_gray(img: np.ndarray) -> np.ndarray:
    return img if img.ndim == 2 else cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)


def find_blobs(gray: np.ndarray, px_per_mm: float, cfg: dict, *, adaptive_c: int | None = None) -> tuple[list[Blob], list[Blob]]:
    """(고리 후보, 채운 원 후보)"""
    f = cfg["fiducial"]
    s = px_per_mm
    g = gray
    if f["pre_blur_mm"] * s >= 0.5:
        g = cv2.GaussianBlur(gray, (0, 0), f["pre_blur_mm"] * s)
    binary = cv2.adaptiveThreshold(g, 255, cv2.ADAPTIVE_THRESH_MEAN_C, cv2.THRESH_BINARY_INV,
                                   _odd(f["adaptive_block_mm"] * s), f["adaptive_c"] if adaptive_c is None else adaptive_c)
    contours, hier = cv2.findContours(binary, cv2.RETR_CCOMP, cv2.CHAIN_APPROX_NONE)
    if hier is None:
        return [], []
    hier = hier[0]

    tol = f["scale_tolerance"]
    lo, hi = (1 - tol) ** 2, (1 + tol) ** 2  # 넓이는 길이 배율의 제곱
    ring_area = math.pi * (G.FID_RING_OUTER_D / 2) ** 2
    hole_area = math.pi * (G.FID_RING_INNER_D / 2) ** 2
    dot_area = math.pi * (G.FID_DOT_D / 2) ** 2
    min_px = 0.5 * dot_area * lo * s * s

    rings, dots = [], []
    for i, c in enumerate(contours):
        if hier[i][3] != -1:  # 구멍(안쪽 윤곽)은 바깥 윤곽에서 처리
            continue
        area = cv2.contourArea(c)
        if area < min_px or area > 3 * ring_area * hi * s * s:
            continue
        per = cv2.arcLength(c, True)
        circ = 4 * math.pi * area / (per * per) if per > 0 else 0
        (_, _), r = cv2.minEnclosingCircle(c)
        fill = area / (math.pi * r * r) if r > 0 else 0
        mom = cv2.moments(c)
        if mom["m00"] == 0:
            continue
        x, y = mom["m10"] / mom["m00"], mom["m01"] / mom["m00"]
        a_mm = area / (s * s)

        holes = []
        j = hier[i][2]
        while j != -1:
            holes.append(cv2.contourArea(contours[j]) / (s * s))
            j = hier[j][0]
        big_holes = [h for h in holes if h > 0.15 * hole_area * lo]

        if len(big_holes) == 1 and fill >= f["min_fill_ratio"] * 0.9:
            h = big_holes[0]
            if ring_area * lo * 0.6 <= a_mm <= ring_area * hi * 1.3 and 0.15 * hole_area * lo <= h <= hole_area * hi * 1.6:
                rings.append(Blob(x, y, a_mm, circ, fill, h))
        elif not big_holes:
            if (dot_area * lo * 0.6 <= a_mm <= dot_area * hi * 1.4 and circ >= f["min_circularity"]
                    and fill >= f["min_fill_ratio"]):
                dots.append(Blob(x, y, a_mm, circ, fill))
    return rings, dots


def match_fiducials(rings: list[Blob], dots: list[Blob], px_per_mm: float, cfg: dict) -> list[FiducialMatch]:
    f = cfg["fiducial"]
    side_exp = G.FID_SIDE_MM * px_per_mm
    tol = f["scale_tolerance"]
    out = []
    for r in rings:
        near = [d for d in dots if (1 - tol) * side_exp * 0.9 <= math.hypot(d.x - r.x, d.y - r.y) <= (1 + tol) * side_exp * 1.1]
        for i in range(len(near)):
            for j in range(len(near)):
                if i == j:
                    continue
                a, b = near[i], near[j]
                ux, uy = a.x - r.x, a.y - r.y
                vx, vy = b.x - r.x, b.y - r.y
                cross = ux * vy - uy * vx      # 영상 좌표(y 아래)에서 A=오른쪽, B=아래 이면 +
                if cross <= 0:
                    continue
                lu, lv = math.hypot(ux, uy), math.hypot(vx, vy)
                ratio_err = abs(lu - lv) / max(lu, lv)
                ang = math.degrees(math.acos(max(-1.0, min(1.0, (ux * vx + uy * vy) / (lu * lv)))))
                ang_err = abs(ang - 90)
                if ratio_err > f["side_ratio_tolerance"] or ang_err > f["right_angle_tolerance_deg"]:
                    continue
                ppm = (lu + lv) / 2 / G.FID_SIDE_MM
                if abs(ppm / px_per_mm - 1) > tol:
                    continue
                err = ratio_err / f["side_ratio_tolerance"] + ang_err / f["right_angle_tolerance_deg"]
                angle = math.degrees(math.atan2(-uy, ux))
                out.append(FiducialMatch((r.x, r.y), (a.x, a.y), (b.x, b.y), ppm, angle, err))
    out.sort(key=lambda m: m.error)
    # 같은 고리를 쓰는 중복 조합 제거
    seen, uniq = set(), []
    for m in out:
        key = (round(m.ring[0]), round(m.ring[1]))
        if key not in seen:
            seen.add(key)
            uniq.append(m)
    return uniq


def find_fiducials(img: np.ndarray, cfg: dict, mm_per_px: float | None = None, *,
                   retry_contrast: bool = False) -> list[FiducialMatch]:
    """영상에서 스티커(기준 마크 3점 조합)를 모두 찾는다. 잘 맞는 순."""
    gray = to_gray(img)
    mm_per_px = mm_per_px or cfg["camera"]["mm_per_px"]
    ppm = 1.0 / mm_per_px
    base = cfg["fiducial"]["adaptive_c"]
    thresholds = (base, max(1, base - 6), base + 6) if retry_contrast else (base,)
    for value in thresholds:
        rings, dots = find_blobs(gray, ppm, cfg, adaptive_c=value)
        matches = match_fiducials(rings, dots, ppm, cfg)
        if matches:
            return matches
    return []
