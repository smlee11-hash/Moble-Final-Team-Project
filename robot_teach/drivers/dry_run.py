"""가상 로봇 (--dry-run). 실물 없이 화면·티칭·시퀀스를 개발하기 위한 것.

- 실제처럼 이동에 시간이 걸린다: 모든 관절이 같이 출발해 같이 도착(가장 많이 움직이는 관절 기준)
- 관절 한계를 넘는 명령은 장치 단계에서도 거부 (안전층을 거치지 않아도)
- 서보 힘을 뺀 상태에서는 움직임 명령을 무시 (실물과 같게)
- 시간은 바꿔 끼울 수 있음(clock) → 시험에서 기다리지 않고 확인
"""
from __future__ import annotations

import threading
import time

from .. import kinematics
from ..settings import joint_limits
from .base import DriverError, RobotDriver


class DryRunDriver(RobotDriver):
    kind = "dry_run"
    name = "가상 로봇"

    def __init__(self, cfg: dict, clock=time.monotonic):
        d = cfg["dry_run"]
        self.clock = clock
        self.vmax = float(d["max_joint_speed_deg_s"])
        self.grip_stroke_s = float(d["gripper_full_stroke_s"])
        self.limits = joint_limits(cfg)
        self._lock = threading.Lock()
        self._connected = False
        self._released = False
        self._fail_reads = False   # 시험용: 연결 끊김 흉내
        start = [float(a) for a in d.get("start_angles", [0] * 6)]
        self._from = list(start)
        self._to = list(start)
        self._t0 = 0.0
        self._dur = 0.0
        self._g_from = self._g_to = 0.0
        self._g_t0 = self._g_dur = 0.0
        self.commands: list[tuple] = []   # 받은 명령 기록 (시험·확인용)

    # ---- 연결 ----
    def connect(self):
        self._connected = True
        self._fail_reads = False

    def disconnect(self):
        self._connected = False

    def is_connected(self) -> bool:
        return self._connected and not self._fail_reads

    def simulate_disconnect(self, on: bool = True):
        """시험용: 통신이 끊긴 것처럼 읽기 실패"""
        self._fail_reads = on

    def _check(self):
        if not self._connected or self._fail_reads:
            raise DriverError("가상 로봇과 연결되어 있지 않습니다")

    # ---- 상태 ----
    def _current_locked(self) -> list[float]:
        if self._dur <= 0:
            return list(self._to)
        f = min(1.0, max(0.0, (self.clock() - self._t0) / self._dur))
        return [a + (b - a) * f for a, b in zip(self._from, self._to)]

    def get_angles(self):
        if not self.is_connected():
            return None
        with self._lock:
            return [round(a, 2) for a in self._current_locked()]

    def get_coords(self):
        a = self.get_angles()
        return None if a is None else kinematics.coords(a)

    def is_moving(self):
        if not self.is_connected():
            return None
        with self._lock:
            return self._dur > 0 and self.clock() - self._t0 < self._dur

    # ---- 움직임 ----
    def _move_to(self, target: list[float], speed: int):
        for i, (q, (lo, hi)) in enumerate(zip(target, self.limits)):
            if not lo <= q <= hi:
                raise DriverError(f"J{i + 1} 목표 {q:.1f}° 가 한계 {lo:g}~{hi:g}° 밖이라 가상 로봇이 거부했습니다")
        with self._lock:
            self.commands.append(("move", list(target), speed))
            if self._released:
                return  # 힘이 빠진 서보는 명령을 따르지 않음
            cur = self._current_locked()
            v = self.vmax * max(1, min(100, int(speed))) / 100.0
            delta = max(abs(b - a) for a, b in zip(cur, target))
            self._from, self._to = cur, list(target)
            self._t0 = self.clock()
            self._dur = delta / v if v > 0 else 0.0

    def send_angles(self, angles, speed):
        self._check()
        if len(angles) != 6:
            raise DriverError("각도는 6개(J1~J6)여야 합니다")
        self._move_to([float(a) for a in angles], speed)

    def send_angle(self, joint, angle, speed):
        self._check()
        with self._lock:
            target = self._current_locked() if self._dur and self.clock() - self._t0 < self._dur else list(self._to)
        target[joint - 1] = float(angle)
        self._move_to(target, speed)

    def stop(self):
        with self._lock:
            self.commands.append(("stop",))
            cur = self._current_locked()
            self._from = self._to = cur
            self._dur = 0.0
            g = self._gripper_locked()
            self._g_from = self._g_to = g
            self._g_dur = 0.0

    def release_servos(self):
        self._check()
        with self._lock:
            self.commands.append(("release",))
            cur = self._current_locked()
            self._from = self._to = cur
            self._dur = 0.0
            self._released = True

    def focus_servos(self):
        self._check()
        with self._lock:
            self.commands.append(("focus",))
            self._released = False

    # ---- 그리퍼 ----
    def _gripper_locked(self) -> float:
        if self._g_dur <= 0:
            return self._g_to
        f = min(1.0, max(0.0, (self.clock() - self._g_t0) / self._g_dur))
        return self._g_from + (self._g_to - self._g_from) * f

    def set_gripper(self, value, speed):
        self._check()
        if not 0 <= int(value) <= 100:
            raise DriverError("그리퍼 값은 0~100 이어야 합니다")
        with self._lock:
            self.commands.append(("gripper", int(value), speed))
            cur = self._gripper_locked()
            self._g_from, self._g_to = cur, float(value)
            self._g_t0 = self.clock()
            self._g_dur = abs(value - cur) / 100.0 * self.grip_stroke_s * 100.0 / max(1, min(100, int(speed)))

    def get_gripper(self):
        if not self.is_connected():
            return None
        with self._lock:
            return int(round(self._gripper_locked()))

    def joint_limits(self):
        return list(self.limits)
