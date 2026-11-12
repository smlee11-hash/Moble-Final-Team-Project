"""가상 카메라: 정답표 원판이 벨트를 따라 지나가는 연속 영상.

- 원판마다 각도(±angle_max)와 옆 흔들림(±lateral_jitter)을 무작위로 정하고, 일정 간격(disc_pitch_mm)으로 흘려보냄
- 시간은 프레임마다 1/fps 씩 진행(가상 시간) → 판정이 느려도 원판을 건너뛰지 않음
- realtime=True 면 실제 시계에 맞춰 기다림 (화면용), False 면 최대 속도 (시험용)
"""
from __future__ import annotations

import math
import random
import time

import cv2
import numpy as np

from ..sim.samples import load_samples, truth_states
from ..sim.scene import PLA_TINT, Conditions, belt_background, blur, gain_map, make_sprite
from .base import Frame, FrameSource


class _Disc:
    __slots__ = ("seq", "no", "defects", "angle", "y_off_mm", "x_mm", "sprite")

    def __init__(self, seq, no, defects, angle, y_off_mm, x_mm):
        self.seq, self.no, self.defects, self.angle, self.y_off_mm, self.x_mm = seq, no, defects, angle, y_off_mm, x_mm
        self.sprite = None


class SimSource(FrameSource):
    kind = "sim"

    def __init__(self, cfg: dict, realtime: bool | None = None, max_discs: int | None = None,
                 speed_factor: float | None = None, seed: int | None = None):
        s = cfg["sim"]
        self.cfg = cfg
        self.W, self.H = int(s["frame_width"]), int(s["frame_height"])
        self.fps = float(s["fps"])
        self.speed = float(s["belt_speed_mm_s"])
        self.mpp = float(cfg["camera"]["mm_per_px"])
        self.motion_px = Conditions.motion_from_exposure(s["exposure_ms"], self.speed, self.mpp)
        self.defocus = float(s.get("defocus_sigma_px", 0.7))
        self.noise = float(s.get("noise_sigma", 3))
        self.pitch = float(s["disc_pitch_mm"])
        self.angle_max = float(s["angle_max_deg"])
        self.jitter = float(s["lateral_jitter_mm"])
        self.order = s.get("order", "sequential")
        self.realtime = s.get("realtime", True) if realtime is None else realtime
        self.speed_factor = float(s.get("speed_factor", 1.0) if speed_factor is None else speed_factor)
        self.max_discs = max_discs if max_discs is not None else s.get("max_discs")
        self.rng = random.Random(s.get("seed", 1) if seed is None else seed)
        self.nrng = np.random.default_rng(self.rng.randrange(1 << 30))
        self._samples = load_samples()
        self.index = 0
        self.discs: list[_Disc] = []
        self.spawned = 0

    def info(self):
        return {"kind": self.kind, "size": (self.W, self.H), "fps": self.fps, "belt_mm_s": self.speed,
                "mm_per_px": self.mpp, "exposure_motion_px": round(self.motion_px, 1)}

    def open(self):
        g = self.cfg["sim"]
        self.bg = belt_background(self.W, self.H, self.nrng)
        gain = gain_map(self.W, self.H, float(g.get("brightness", 1.0)), float(g.get("vignette", 0.15)))
        self.gain = np.ascontiguousarray(np.broadcast_to(gain, self.bg.shape), np.float32)
        self.bg_u8 = np.clip(self.bg * self.gain, 0, 255).astype(np.uint8)
        # 잡음: 큰 판을 미리 만들어 두고 매번 다른 위치를 잘라 씀 (+/− 를 나눠 uint8 포화 덧셈으로 빠르게)
        if self.noise > 0:
            n = self.nrng.normal(0, self.noise, (self.H + 64, self.W + 64, 3)).astype(np.float32)
            self.noise_pos = np.clip(n, 0, 255).astype(np.uint8)
            self.noise_neg = np.clip(-n, 0, 255).astype(np.uint8)
        else:
            self.noise_pos = self.noise_neg = None
        self.t0 = time.monotonic()
        self.index = 0
        self.discs.clear()
        self.spawned = 0

    def close(self):
        self.noise_pos = self.noise_neg = None

    # 벨트는 영상 x 방향(+)으로 움직인다. x_mm = 화면 왼쪽 끝 기준 원판 중심 위치
    def _spawn_if_needed(self):
        start_x = -25.0  # 화면 왼쪽 밖에서 등장
        last = self.discs[-1].x_mm if self.discs else None
        if (last is None or last - start_x >= self.pitch) and (self.max_discs is None or self.spawned < self.max_discs):
            if self.order == "random":
                no, d = self.rng.choice(self._samples)
            else:
                no, d = self._samples[self.spawned % len(self._samples)]
            x = start_x if last is None else last - self.pitch
            self.discs.append(_Disc(self.spawned + 1, no, dict(d), self.rng.uniform(-self.angle_max, self.angle_max),
                                    self.rng.uniform(-self.jitter, self.jitter), x))
            self.spawned += 1

    def finished(self) -> bool:
        return self.max_discs is not None and self.spawned >= self.max_discs and not self.discs

    def read(self) -> Frame | None:
        if self.finished():
            return None
        if self.realtime:
            due = self.t0 + self.index / (self.fps * self.speed_factor)
            wait = due - time.monotonic()
            if wait > 0:
                time.sleep(wait)
        dt_mm = self.speed / self.fps
        if self.index > 0:
            for d in self.discs:
                d.x_mm += dt_mm
        self._spawn_if_needed()
        width_mm = self.W * self.mpp
        self.discs = [d for d in self.discs if d.x_mm < width_mm + 25]

        img = self.bg_u8.copy()
        visible = []
        pad = int(self.motion_px) + 6
        for d in self.discs:
            cx = d.x_mm / self.mpp
            cy = self.H / 2 + d.y_off_mm / self.mpp
            if d.sprite is None:
                g, m, c = make_sprite(d.no, d.defects, d.angle, self.mpp)
                m3 = cv2.merge([m, m, m])
                col = cv2.merge([g, g, g]) * PLA_TINT * m3      # 원판 색 × 마스크 (미리 곱해 둠)
                d.sprite = (col.astype(np.float32), (1.0 - m3).astype(np.float32), c)
            col, inv, (scx, scy) = d.sprite
            x0, y0 = int(round(cx - scx)), int(round(cy - scy))
            n = col.shape[0]
            # 원판 주변(번짐 여유 포함)만 실수로 계산
            bx0, by0 = max(0, x0 - pad), max(0, y0 - pad)
            bx1, by1 = min(self.W, x0 + n + pad), min(self.H, y0 + n + pad)
            px0, py0 = max(0, x0), max(0, y0)
            px1, py1 = min(self.W, x0 + n), min(self.H, y0 + n)
            if px1 <= px0 or py1 <= py0:
                continue
            region = self.bg[by0:by1, bx0:bx1].copy()
            rs = region[py0 - by0:py1 - by0, px0 - bx0:px1 - bx0]
            ss = (slice(py0 - y0, py1 - y0), slice(px0 - x0, px1 - x0))
            cv2.multiply(rs, inv[ss], dst=rs)
            cv2.add(rs, col[ss], dst=rs)
            region = cv2.multiply(blur(region, self.motion_px, self.defocus), self.gain[by0:by1, bx0:bx1])
            img[by0:by1, bx0:bx1] = cv2.convertScaleAbs(region)
            visible.append({"seq": d.seq, "disc_no": d.no, "dies": truth_states(d.defects),
                            "result": "NG" if d.defects else "OK", "angle_deg": d.angle,
                            "center_px": [x0 + scx, y0 + scy]})
        if self.noise_pos is not None:
            ox, oy = self.rng.randrange(64), self.rng.randrange(64)
            img = cv2.subtract(cv2.add(img, self.noise_pos[oy:oy + self.H, ox:ox + self.W]),
                               self.noise_neg[oy:oy + self.H, ox:ox + self.W])
        f = Frame(img, time.monotonic(), self.index, truth={"discs": visible, "t_sim": self.index / self.fps})
        self.index += 1
        return f
