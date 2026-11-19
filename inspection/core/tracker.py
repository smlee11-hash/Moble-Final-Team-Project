"""원판 추적: 연속 영상에서 원판을 대략 찾아 따라가고, 화면 가운데를 지날 때 '한 번만' 판정하게 한다.

- 대략 찾기: 영상을 1/8로 줄여 밝은 덩어리(흰 PLA 원판 vs 초록 벨트) 중 Ø40 크기인 것
- 같은 원판 판단: 앞 프레임 위치 + 속도로 예측한 곳에서 가장 가까운 것
- 판정 시점: 원판 중심이 화면 가운데에서 벨트 방향으로 -lead ~ +window mm 안
- 기준 마크 실패: 다음 프레임에서 다시 (최대 retry_frames) → 그래도 실패하거나 창을 벗어나면 INSPECT_FAIL
- 판정이 끝난 원판은 화면을 떠날 때까지 다시 판정하지 않음 (멈춰 있는 원판도 한 번만)
"""
from __future__ import annotations

import math
from dataclasses import dataclass, field

import cv2
import numpy as np

from . import geometry as G


@dataclass
class Track:
    id: int
    x: float
    y: float
    vx: float = 0.0
    vy: float = 0.0
    seen: int = 0              # 본 프레임 수
    missed: int = 0            # 연속으로 못 본 프레임 수
    attempts: int = 0          # 판정 시도 횟수
    done: bool = False         # 판정(또는 실패 처리) 끝
    result: object = None      # InspectionResult
    event: dict | None = None
    overlay_rel: dict | None = None   # 판정 순간의 표시 도형 (원판 중심 기준 상대 좌표)
    offset_mm: float = 0.0     # 화면 가운데 기준 벨트 방향 위치
    first_offset_mm: float | None = None  # 처음 보였을 때 위치
    history: list = field(default_factory=list)


class DiscTracker:
    def __init__(self, cfg: dict, frame_shape: tuple[int, int], mm_per_px: float | None = None):
        self.t = cfg["tracker"]
        self.mpp = float(mm_per_px or cfg["camera"]["mm_per_px"])
        self.h, self.w = frame_shape[:2]
        a = math.radians(cfg["camera"].get("belt_direction_deg", 0))
        self.dir = (math.cos(a), math.sin(a))
        self.tracks: list[Track] = []
        self.next_id = 1
        ds = int(self.t["downscale"])
        self.ds = ds
        disc_px = math.pi * (G.DISC_D / 2 / self.mpp / ds) ** 2
        tol = float(self.t["disc_area_tolerance"])
        self.area_lo, self.area_hi = disc_px * (1 - tol), disc_px * (1 + tol)
        self.edge_max_span = 1.35 * G.DISC_D / self.mpp / ds

    def reset(self):
        self.tracks.clear()

    # ---- 대략 찾기 ----
    def detect(self, gray: np.ndarray) -> list[tuple[float, float]]:
        return self.observe(gray)[0]

    def observe(self, gray: np.ndarray) -> tuple[list[tuple[float, float]], bool]:
        """화면 안에 온 원판 중심과 가장자리에 아직 걸친 원판 여부."""
        ds = self.ds
        small = cv2.resize(gray, (gray.shape[1] // ds, gray.shape[0] // ds), interpolation=cv2.INTER_AREA)
        # 밝기 기준: 자동(Otsu)과 가장 밝은 부분(상위 0.5 %)의 중간.
        # Otsu 만 쓰면 원판 옆의 밝은 회색 바닥까지 원판과 한 덩어리가 됨 (실물 카메라 11-10 확인)
        otsu, _ = cv2.threshold(small, 0, 255, cv2.THRESH_BINARY + cv2.THRESH_OTSU)
        top = float(np.percentile(small, 99.5))
        _, binary = cv2.threshold(small, (otsu + top) / 2 if top > otsu else otsu, 255, cv2.THRESH_BINARY)
        binary = cv2.morphologyEx(binary, cv2.MORPH_OPEN, np.ones((3, 3), np.uint8))
        contours, _ = cv2.findContours(binary, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
        out = []
        edge_visible = False
        sh, sw = small.shape
        for c in contours:
            area = cv2.contourArea(c)
            x, y, bw, bh = cv2.boundingRect(c)
            if x <= 0 or y <= 0 or x + bw >= sw or y + bh >= sh:
                if (max(6, self.area_lo * 0.02) <= area <= self.area_hi
                        and max(bw, bh) <= self.edge_max_span):
                    edge_visible = True
                continue  # 화면 가장자리에 걸친 원판은 존재 확인에만 사용
            if not (self.area_lo <= area <= self.area_hi):
                continue
            per = cv2.arcLength(c, True)
            if per <= 0 or 4 * math.pi * area / per ** 2 < 0.6:
                continue
            mo = cv2.moments(c)
            out.append(((mo["m10"] / mo["m00"] + 0.5) * ds - 0.5, (mo["m01"] / mo["m00"] + 0.5) * ds - 0.5))
        return out, edge_visible

    def offset_mm(self, x: float, y: float) -> float:
        return ((x - self.w / 2) * self.dir[0] + (y - self.h / 2) * self.dir[1]) * self.mpp

    # ---- 추적 ----
    def update(self, gray: np.ndarray) -> tuple[list[Track], list[Track]]:
        """반환: (판정할 원판들, 창을 지나도록 판정 못 해서 실패 처리할 원판들)"""
        dets = self.detect(gray)
        max_d = float(self.t["max_match_dist_mm"]) / self.mpp
        free = set(range(len(dets)))
        for tr in sorted(self.tracks, key=lambda t: -t.seen):
            px, py = tr.x + tr.vx, tr.y + tr.vy
            best, bd = None, max_d
            for i in free:
                d = math.hypot(dets[i][0] - px, dets[i][1] - py)
                if d < bd:
                    best, bd = i, d
            if best is None:
                tr.missed += 1
                tr.x, tr.y = px, py
                continue
            free.discard(best)
            nx, ny = dets[best]
            if tr.seen:
                tr.vx = 0.5 * tr.vx + 0.5 * (nx - tr.x)
                tr.vy = 0.5 * tr.vy + 0.5 * (ny - tr.y)
            tr.x, tr.y = nx, ny
            tr.seen += 1
            tr.missed = 0
        for i in free:
            self.tracks.append(Track(self.next_id, dets[i][0], dets[i][1], seen=1))
            self.next_id += 1

        lead, win = float(self.t["trigger_lead_mm"]), float(self.t["trigger_window_mm"])
        to_inspect, to_fail = [], []
        for tr in self.tracks:
            tr.offset_mm = self.offset_mm(tr.x, tr.y)
            if tr.first_offset_mm is None:
                tr.first_offset_mm = tr.offset_mm
                if tr.first_offset_mm > win:
                    tr.done = True  # 판정 창을 이미 지난 곳에서 처음 보임(손으로 올려놓음 등) → 판정 대상 아님
            if tr.done or tr.missed:
                continue
            if -lead <= tr.offset_mm <= win:
                to_inspect.append(tr)
            elif tr.offset_mm > win:
                # 판정 창을 지나감: 한 번도 못 했거나 실패만 했으면 실패 처리
                to_fail.append(tr)
        lost = int(self.t["lost_frames"])
        gone = [t for t in self.tracks if t.missed > lost]
        for t in gone:
            if not t.done and t.attempts > 0:
                to_fail.append(t)
        self.tracks = [t for t in self.tracks if t.missed <= lost]
        return to_inspect, to_fail

    def roi(self, tr: Track) -> tuple[int, int, int, int]:
        half = float(self.t["roi_mm"]) / 2 / self.mpp
        return int(tr.x - half), int(tr.y - half), int(tr.x + half), int(tr.y + half)
