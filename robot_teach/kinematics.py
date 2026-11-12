"""myCobot 280 정기구학 (관절 각도 → 각 관절 위치·끝점 좌표). 팔 그림과 가상 로봇 좌표 표시용.

수정 DH 표 (alpha_{i-1}, a_{i-1}, d_i, theta 기준값). 영점 자세 끝점 높이 412.7 mm 가
pymycobot 4.0.7 robot_info.py 의 MyCobot280 coords_max Z(412.67)와 일치하는 것을 확인함.
실물 좌표는 로봇이 알려 주는 get_coords 를 쓰고, 이 계산은 가상 로봇에서만 좌표로 쓴다.
"""
from __future__ import annotations

import math

import numpy as np

MDH = [
    (0.0, 0.0, 131.22, 0.0),
    (math.pi / 2, 0.0, 0.0, -math.pi / 2),
    (0.0, -110.4, 0.0, 0.0),
    (0.0, -96.0, 63.4, -math.pi / 2),
    (math.pi / 2, 0.0, 75.05, math.pi / 2),
    (-math.pi / 2, 0.0, 45.6, 0.0),
]


def fk(angles_deg) -> tuple[np.ndarray, list[np.ndarray]]:
    """반환: (끝점 4×4 변환, [바닥, J1 … J6 위치(mm)])"""
    M = np.eye(4)
    pts = [M[:3, 3].copy()]
    for (al, a, d, off), q in zip(MDH, angles_deg):
        th = math.radians(q) + off
        ca, sa, ct, st = math.cos(al), math.sin(al), math.cos(th), math.sin(th)
        A = np.array([[ct, -st, 0, a],
                      [st * ca, ct * ca, -sa, -sa * d],
                      [st * sa, ct * sa, ca, ca * d],
                      [0, 0, 0, 1]])
        M = M @ A
        pts.append(M[:3, 3].copy())
    return M, pts


def coords(angles_deg) -> list[float]:
    """X, Y, Z (mm), RX, RY, RZ (°, XYZ 고정축 오일러) — 가상 로봇 표시용"""
    M, _ = fk(angles_deg)
    R = M[:3, :3]
    ry = math.asin(max(-1.0, min(1.0, -R[2, 0])))
    if abs(math.cos(ry)) > 1e-6:
        rx = math.atan2(R[2, 1], R[2, 2])
        rz = math.atan2(R[1, 0], R[0, 0])
    else:
        rx, rz = math.atan2(-R[1, 2], R[1, 1]), 0.0
    x, y, z = M[:3, 3]
    return [round(float(v), 2) for v in (x, y, z, math.degrees(rx), math.degrees(ry), math.degrees(rz))]
