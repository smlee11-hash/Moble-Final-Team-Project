"""카메라1 화면 합성: 초록 벨트 위의 원판.

회전, 위치, 초점 흐림, 이동 번짐(노출 시간 × 벨트 속도), 잡음, 밝기·주변부 어두움을 넣는다.
- render_frame(): 원판 한 장짜리 정지 화면 (시험·정확도 표)
- 연속 벨트 영상은 sources/sim.py 가 아래 부품(make_sprite 등)으로 빠르게 만든다.
"""
from __future__ import annotations

import math
from dataclasses import asdict, dataclass, field

import cv2
import numpy as np

from .samples import truth_states
from .sticker import CANVAS_MM, render_disc

BELT_BGR = (58, 128, 52)  # 초록 벨트
PLA_TINT = np.array([1.0, 1.0, 1.02], np.float32)  # PLA 약간 따뜻한 흰색


@dataclass
class Conditions:
    angle_deg: float = 0.0               # 반시계 + (위에서 볼 때)
    center_px: tuple | None = None       # 원판 중심 (None = 화면 가운데)
    mm_per_px: float = 0.047
    frame_size: tuple = (1920, 1200)     # (가로, 세로)
    defocus_sigma_px: float = 0.0        # 초점 흐림 (가우시안)
    motion_px: float = 0.0               # 이동 번짐 길이 (벨트 = 영상 x 방향)
    noise_sigma: float = 0.0             # 잡음 (밝기 0~255 기준 표준편차)
    brightness: float = 1.0              # 전체 밝기 배율
    vignette: float = 0.0                # 주변부 어두워짐 (0~0.5)
    seed: int = 0
    extra: dict = field(default_factory=dict)

    @staticmethod
    def motion_from_exposure(exposure_ms: float, belt_mm_s: float, mm_per_px: float) -> float:
        return belt_mm_s * exposure_ms / 1000.0 / mm_per_px


# ---------- 부품 ----------

def make_sprite(no: int, defects: dict[int, str], angle_deg: float, mm_per_px: float,
                frac: tuple[float, float] = (0.0, 0.0), src_ppm: float = 40.0):
    """원판 한 장을 화면 배율·각도로 그린 조각.

    반환: (회색 float32 [n×n], 마스크 float32 0~1 [n×n], 조각 안의 원판 중심 (x, y))
    frac: 원판 중심의 소수 부분 위치 (0~1 px)
    """
    s = 1.0 / mm_per_px
    disc, mask = render_disc(no, tuple(sorted(defects.items())), src_ppm)
    c_src = disc.shape[0] / 2.0
    k = 2.0  # 2배로 그린 뒤 줄여 계단 현상 제거
    base = int(math.ceil(CANVAS_MM / 2 * s)) + 1   # 조각 안 원판 중심의 정수 부분
    n = 2 * base + 2
    cx, cy = base + frac[0], base + frac[1]
    th = math.radians(angle_deg)
    sc = k * s / src_ppm
    a, b = sc * math.cos(th), sc * math.sin(th)
    ox, oy = k * cx, k * cy
    # 원본 px (y 아래) → 조각(2배) px. 반시계 회전은 영상 좌표(y 아래)에서 [cos, sin; -sin, cos]
    M = np.array([[a, b, ox - a * c_src - b * c_src],
                  [-b, a, oy + b * c_src - a * c_src]], np.float64)
    size2 = (int(n * k), int(n * k))
    g2 = cv2.warpAffine(disc, M, size2, flags=cv2.INTER_LINEAR, borderValue=0)
    m2 = cv2.warpAffine(mask, M, size2, flags=cv2.INTER_LINEAR, borderValue=0)
    g = cv2.resize(g2, (n, n), interpolation=cv2.INTER_AREA).astype(np.float32)
    m = cv2.resize(m2, (n, n), interpolation=cv2.INTER_AREA).astype(np.float32) / 255.0
    return g, m, (cx, cy)


def belt_background(W: int, H: int, rng: np.random.Generator) -> np.ndarray:
    frame = np.empty((H, W, 3), np.float32)
    frame[:] = BELT_BGR
    frame += rng.normal(0, 4, (H, W, 1)).astype(np.float32)
    return frame


def paste(frame: np.ndarray, g: np.ndarray, m: np.ndarray, x0: int, y0: int) -> tuple[int, int, int, int] | None:
    """조각을 (x0, y0) 위치에 붙임. 화면 밖은 자름. 반환: 붙인 영역 (x0, y0, x1, y1)"""
    H, W = frame.shape[:2]
    n = g.shape[0]
    fx0, fy0, fx1, fy1 = max(0, x0), max(0, y0), min(W, x0 + n), min(H, y0 + n)
    if fx1 <= fx0 or fy1 <= fy0:
        return None
    sx0, sy0 = fx0 - x0, fy0 - y0
    gg = g[sy0:sy0 + fy1 - fy0, sx0:sx0 + fx1 - fx0, None]
    mm = m[sy0:sy0 + fy1 - fy0, sx0:sx0 + fx1 - fx0, None]
    region = frame[fy0:fy1, fx0:fx1]
    region *= (1 - mm)
    region += gg * PLA_TINT * mm
    return fx0, fy0, fx1, fy1


def motion_kernel(length_px: float) -> np.ndarray | None:
    if length_px < 1.0:
        return None
    n = int(math.ceil(length_px)) | 1
    k = np.ones((1, n), np.float32)
    if n > 1:
        frac = (length_px - (n - 2)) / 2.0
        k[0, 0] = k[0, -1] = min(1.0, max(0.0, frac))
    return k / k.sum()


def blur(img: np.ndarray, motion_px: float, defocus_sigma_px: float) -> np.ndarray:
    kern = motion_kernel(motion_px)
    if kern is not None:
        img = cv2.filter2D(img, -1, kern, borderType=cv2.BORDER_REFLECT)
    if defocus_sigma_px > 0:
        img = cv2.GaussianBlur(img, (0, 0), defocus_sigma_px)
    return img


def gain_map(W: int, H: int, brightness: float, vignette: float) -> np.ndarray | float:
    if vignette <= 0:
        return np.float32(brightness)
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    r2 = ((xx - W / 2) / (W / 2)) ** 2 + ((yy - H / 2) / (H / 2)) ** 2
    return (brightness * (1 - vignette * r2 / 2))[..., None].astype(np.float32)


# ---------- 정지 화면 한 장 ----------

def render_frame(no: int, defects: dict[int, str], cond: Conditions, src_ppm: float = 40.0):
    """반환: (BGR 영상, 정답 dict)"""
    rng = np.random.default_rng(cond.seed)
    W, H = cond.frame_size
    cx, cy = cond.center_px if cond.center_px is not None else (W / 2.0, H / 2.0)
    ix, iy = math.floor(cx), math.floor(cy)
    g, m, (scx, scy) = make_sprite(no, defects, cond.angle_deg, cond.mm_per_px, (cx - ix, cy - iy), src_ppm)
    frame = belt_background(W, H, rng)
    paste(frame, g, m, ix - int(round(scx - (cx - ix))), iy - int(round(scy - (cy - iy))))
    frame = blur(frame, cond.motion_px, cond.defocus_sigma_px)
    frame = frame * gain_map(W, H, cond.brightness, cond.vignette)
    if cond.noise_sigma > 0:
        frame += rng.normal(0, cond.noise_sigma, frame.shape).astype(np.float32)
    out = np.clip(frame, 0, 255).astype(np.uint8)

    truth = {
        "disc_no": no,
        "dies": truth_states(defects),
        "result": "NG" if defects else "OK",
        "center_px": [cx, cy],
        "angle_deg": cond.angle_deg,
        "conditions": {k_: v for k_, v in asdict(cond).items() if k_ != "extra"},
    }
    return out, truth
