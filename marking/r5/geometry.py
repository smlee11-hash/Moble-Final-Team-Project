from __future__ import annotations
from dataclasses import dataclass, field
import math
import numpy as np
import cv2

FIDS = np.array([[-10.5, 10.5], [10.5, 10.5], [-10.5, -10.5]], dtype=float)
DIES = {'D1': (-5.25, 5.25), 'D2': (5.25, 5.25), 'D3': (5.25, -5.25), 'D4': (-5.25, -5.25)}


def transform(matrix, points):
    a = np.asarray(points, dtype=float).reshape(-1, 2)
    if not np.isfinite(a).all():
        raise ValueError('좌표에 숫자가 아닌 값이 있습니다.')
    h = np.c_[a, np.ones(len(a))] @ np.asarray(matrix, dtype=float).T
    if np.any(np.abs(h[:, 2]) < 1e-9):
        raise ValueError('좌표 변환이 불안정합니다.')
    return h[:, :2] / h[:, 2, None]


def pose_from_fids(points):
    points = np.asarray(points, float)
    if points.shape != (3, 2) or not np.isfinite(points).all():
        raise ValueError('기준점3개가 필요합니다.')
    m = cv2.getAffineTransform(FIDS.astype(np.float32), points.astype(np.float32))
    if abs(np.linalg.det(m[:, :2])) < .1:
        raise ValueError('일직선/너무 가까운 기준점')
    return np.vstack([m, [0, 0, 1]])


def die_polygon(die):
    x, y = DIES[die]
    return np.array([[x-4.25, y+4.25], [x+4.25, y+4.25], [x+4.25, y-4.25], [x-4.25, y-4.25]])


def validate_target(die, xy, diameter=1):
    if die not in DIES or not np.isfinite(xy).all() or not 0 < diameter <= 8.5:
        raise ValueError('다이·목표 좌표·점 지름을 확인하세요.')
    if np.max(np.abs(np.asarray(xy)-DIES[die])) + diameter/2 > 4.25+1e-8:
        raise ValueError(f'{die}: 점이 다이 경계를 벗어납니다.')


@dataclass
class Calibration:
    matrix: list = field(default_factory=list)
    pixel_points: list = field(default_factory=list)
    work_points: list = field(default_factory=list)
    binding: dict = field(default_factory=dict)
    wco: list = field(default_factory=list)
    rms_mm: float = math.inf
    check_error_mm: float | None = None

    @classmethod
    def fit(cls, pixels, work, binding, wco):
        p, w = np.asarray(pixels, float), np.asarray(work, float)
        if p.shape != w.shape or p.ndim != 2 or p.shape[1] != 2 or len(p) < 4:
            raise ValueError('서로 다른 보정점4개 이상을 입력하세요.')
        if not np.isfinite(p).all() or not np.isfinite(w).all():
            raise ValueError('보정점은 유한한 숫자여야 합니다.')
        if len(np.unique(p, axis=0)) != len(p) or len(np.unique(w, axis=0)) != len(w):
            raise ValueError('중복 보정점은 사용할 수 없습니다.')
        if cv2.contourArea(cv2.convexHull(p.astype(np.float32))) < 100 or cv2.contourArea(cv2.convexHull(w.astype(np.float32))) < 1:
            raise ValueError('넓은 영역의 네 모서리와 내부 점을 사용하세요.')
        matrix, _ = cv2.findHomography(p, w, 0)
        if matrix is None or not np.isfinite(matrix).all() or abs(np.linalg.det(matrix)) < 1e-12:
            raise ValueError('보정 계산에 실패했습니다.')
        errors = np.linalg.norm(transform(matrix, p)-w, axis=1)
        rms = float(np.sqrt(np.mean(errors**2)))
        if rms > .8:
            raise ValueError(f'보정 잔차 {rms:.2f}mm: 점 입력/설치를 확인하세요.')
        return cls(matrix.tolist(), p.tolist(), w.tolist(), binding, list(wco), rms, None)

    def check(self, pixel, work):
        if min(np.linalg.norm(np.asarray(self.pixel_points)-pixel, axis=1)) < 5:
            raise ValueError('계산에 쓰지 않은 별도 확인점을 지정하세요.')
        error = float(np.linalg.norm(transform(self.matrix, [pixel])[0]-work))
        self.check_error_mm = error
        return error

    def usable(self, binding, wco):
        return bool(self.matrix) and self.binding == binding and len(wco) >= 2 and len(self.wco) >= 2 and np.allclose(wco[:2], self.wco[:2], atol=.02) and self.check_error_mm is not None and self.check_error_mm <= 1

    def project(self, pixels):
        hull = cv2.convexHull(np.asarray(self.pixel_points, np.float32))
        for p in pixels:
            if cv2.pointPolygonTest(hull, (float(p[0]), float(p[1])), False) < 0:
                raise ValueError('목표점이 보정 영역 밖입니다. 보정점을 더 넓게 배치하세요.')
        return transform(self.matrix, pixels)


def targets_for(pose, dies, custom=None, diameter=1):
    if not dies or len(set(dies)) != len(dies):
        raise ValueError('불량 다이를 선택하세요.')
    targets=[]
    for die in dies:
        xy = (custom or {}).get(die, DIES.get(die))
        validate_target(die, xy, diameter)
        pixel = transform(pose, [xy])[0]
        targets.append({'die':die, 'sticker_mm':list(xy), 'pixel':pixel.tolist()})
    return targets
