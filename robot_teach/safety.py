"""안전층 SafeRobot — 화면과 라인 코드는 드라이버를 직접 부르지 않고 반드시 이것을 거친다.

지키는 것
1. 관절 한계(설정): 넘는 목표는 보내지 않고 이유를 알려 줌 (몰래 잘라서 보내지 않음)
2. 속도 상한: 요청 속도와 상관없이 max_pct, 실물 첫 연결 동안은 real_first_run_cap_pct 이하
3. 정지(ESTOP): 누르면 즉시 장치 stop + '정지 잠금'. 잠금 동안 모든 움직임 명령 거부, '정지 해제'로만 풀림
4. 큰 이동 확인: 한 관절이라도 big_move_confirm_deg 넘게 움직이면 confirmed=True 로 다시 불러야 보냄
5. 서보 힘 뺀 상태: 움직임 명령 거부
6. 연결 감시: 각도 읽기가 fail_count 번 연속 실패 → '연결 끊김' → stop 시도 + 명령 잠금 (다시 연결해야 풀림)
"""
from __future__ import annotations

import threading
import time
from dataclasses import dataclass, field

from .drivers.base import DriverError, RobotDriver
from .settings import JOINTS, joint_limits


@dataclass
class CmdResult:
    ok: bool
    message: str = ""
    needs_confirm: bool = False

    def __bool__(self):
        return self.ok


@dataclass
class Snapshot:
    connected: bool = False
    angles: list | None = None
    coords: list | None = None
    gripper: int | None = None
    moving: bool = False
    released: bool = False
    estop: bool = False
    lost: bool = False            # 연결 끊김으로 잠김
    speed_cap: int = 0
    driver: str = ""
    t: float = 0.0
    log: list = field(default_factory=list)


class SafeRobot:
    def __init__(self, cfg: dict, driver: RobotDriver, log_cb=None):
        self.cfg = cfg
        self.driver = driver
        self.limits = joint_limits(cfg)
        sp = cfg["speed"]
        self.max_pct = int(sp["max_pct"])
        self.first_run_cap = int(sp["real_first_run_cap_pct"])
        self.first_run = driver.kind != "dry_run"   # 실물은 처음엔 낮은 상한
        self.big_move = float(cfg["limits"]["big_move_confirm_deg"])
        w = cfg["watchdog"]
        self.poll_dt = 1.0 / float(w["poll_hz"])
        self.fail_limit = int(w["fail_count"])
        g = cfg["gripper"]
        self.grip_open, self.grip_close, self.grip_speed = int(g["open_value"]), int(g["close_value"]), int(g["speed_pct"])

        self._io = threading.Lock()       # 드라이버 호출은 한 번에 하나 (실물 소켓은 동시 호출 불가)
        self._state = threading.Lock()
        self._estop = False
        self._lost = False
        self._released = False
        self._fails = 0
        self._last_target: list[float] | None = None
        self._snap = Snapshot(driver=driver.name)
        self._log: list[tuple[int, str]] = []   # (번호, 글)
        self._log_n = 0
        self._log_cb = log_cb
        self._stop_poll = threading.Event()
        self._poll_thread = None

    # ---------- 기록 ----------
    def log(self, msg: str):
        line = f"{time.strftime('%H:%M:%S')} {msg}"
        with self._state:
            self._log_n += 1
            self._log.append((self._log_n, line))
            del self._log[:-200]
        if self._log_cb:
            self._log_cb(line)

    def _fail(self, msg: str, needs_confirm=False) -> CmdResult:
        if not needs_confirm:
            self.log(f"거부: {msg}")
        return CmdResult(False, msg, needs_confirm)

    # ---------- 연결 ----------
    def connect(self) -> CmdResult:
        try:
            with self._io:
                self.driver.connect()
                angles = self.driver.get_angles()
        except DriverError as e:
            return self._fail(f"연결 실패: {e}")
        if angles is None:
            return self._fail("연결은 되었지만 각도를 읽지 못했습니다")
        dev = self.driver.joint_limits()
        if dev:
            for i, ((lo, hi), (dlo, dhi)) in enumerate(zip(self.limits, dev)):
                if lo < dlo or hi > dhi:
                    self.log(f"주의: 설정의 J{i + 1} 한계 {lo:g}~{hi:g}° 가 장치 한계 {dlo:g}~{dhi:g}° 보다 넓음 → 장치 값으로 좁힘")
                    self.limits[i] = (max(lo, dlo), min(hi, dhi))
        with self._state:
            self._lost = False
            self._fails = 0
            self._last_target = list(angles)
        self.log(f"연결됨: {self.driver.name} · 현재 각도 {self._fmt(angles)}")
        self._start_poll()
        return CmdResult(True, "연결됨")

    def disconnect(self):
        self._stop_poll.set()
        if self._poll_thread:
            self._poll_thread.join(timeout=2)
        with self._io:
            try:
                self.driver.stop()
            except DriverError:
                pass
            self.driver.disconnect()
        self.log("연결 끊음")

    # ---------- 감시 ----------
    def _start_poll(self):
        self._stop_poll.clear()
        if self._poll_thread and self._poll_thread.is_alive():
            return
        self._poll_thread = threading.Thread(target=self._poll_loop, name="robot-watchdog", daemon=True)
        self._poll_thread.start()

    def _poll_loop(self):
        while not self._stop_poll.is_set():
            self.poll_once()
            self._stop_poll.wait(self.poll_dt)

    def poll_once(self):
        try:
            with self._io:
                angles = self.driver.get_angles()
                coords = self.driver.get_coords() if angles is not None else None
                grip = self.driver.get_gripper() if angles is not None else None
                moving = self.driver.is_moving() if angles is not None else None
        except DriverError:
            angles = None
        with self._state:
            if angles is None:
                self._fails += 1
                lost_now = self._fails >= self.fail_limit and not self._lost
                if lost_now:
                    self._lost = True
            else:
                self._fails = 0
                lost_now = False
                s = self._snap
                s.angles, s.coords, s.gripper, s.moving = angles, coords, grip, bool(moving)
            self._snap.connected = angles is not None and not self._lost
        if lost_now:
            self.log(f"■ 연결 끊김: 각도 읽기 {self.fail_limit}번 연속 실패 → 정지 시도, 명령 잠금 (다시 연결하세요)")
            try:
                with self._io:
                    self.driver.stop()
            except DriverError:
                pass

    def snapshot(self) -> Snapshot:
        with self._state:
            s = self._snap
            return Snapshot(s.connected and not self._lost, s.angles, s.coords, s.gripper, s.moving, self._released,
                            self._estop, self._lost, self.speed_cap(), self.driver.name, time.monotonic(),
                            list(self._log[-50:]))

    # ---------- 정지 ----------
    def estop(self):
        """즉시 정지 + 잠금. 어떤 상태에서도 부를 수 있음"""
        with self._state:
            self._estop = True
        try:
            with self._io:
                self.driver.stop()
        except DriverError as e:
            self.log(f"■ 정지 명령 전달 실패: {e}")
        self.log("■ 정지 (잠금) — '정지 해제'를 눌러야 다시 움직입니다")

    def reset_estop(self):
        with self._state:
            self._estop = False
            ang = self._snap.angles
            self._last_target = list(ang) if ang else self._last_target
        self.log("정지 해제")

    # ---------- 속도 ----------
    def speed_cap(self) -> int:
        cap = self.max_pct
        if self.first_run:
            cap = min(cap, self.first_run_cap)
        return cap

    def release_first_run_cap(self):
        self.first_run = False
        self.log(f"처음 실행 속도 제한 해제 → 상한 {self.speed_cap()} %")

    def _speed(self, speed) -> int:
        return max(1, min(int(speed), self.speed_cap()))

    # ---------- 움직임 ----------
    def _can_move(self) -> str | None:
        if self._estop:
            return "정지 잠금 중입니다 ('정지 해제' 후 다시)"
        if self._lost:
            return "연결이 끊겨 잠겼습니다 (다시 연결하세요)"
        if not self.driver.is_connected():
            return "로봇이 연결되어 있지 않습니다"
        if self._released:
            return "서보 힘이 빠져 있습니다 ('힘 주기' 후 다시)"
        return None

    def check_angles(self, angles) -> str | None:
        if len(angles) != 6:
            return "각도는 6개(J1~J6)여야 합니다"
        for i, (q, (lo, hi)) in enumerate(zip(angles, self.limits)):
            if not lo <= q <= hi:
                return f"{JOINTS[i]} 목표 {q:.1f}° 가 한계 {lo:g}~{hi:g}° 밖입니다"
        return None

    def current_angles(self) -> list[float] | None:
        try:
            with self._io:
                return self.driver.get_angles()
        except DriverError:
            return None

    def current_coords(self) -> list[float] | None:
        try:
            with self._io:
                return self.driver.get_coords()
        except DriverError:
            return None

    def is_moving(self) -> bool | None:
        try:
            with self._io:
                return self.driver.is_moving()
        except DriverError:
            return None

    def gripper_value(self) -> int | None:
        try:
            with self._io:
                return self.driver.get_gripper()
        except DriverError:
            return None

    def move_angles(self, angles, speed, confirmed: bool = False, why: str = "이동") -> CmdResult:
        angles = [float(a) for a in angles]
        err = self._can_move() or self.check_angles(angles)
        if err:
            return self._fail(err)
        cur = self.current_angles()
        if cur is None:
            return self._fail("현재 각도를 읽지 못해 보내지 않았습니다")
        big = max(abs(a - b) for a, b in zip(angles, cur))
        if big > self.big_move and not confirmed:
            j = max(range(6), key=lambda i: abs(angles[i] - cur[i]))
            return self._fail(f"{JOINTS[j]} 가 {big:.0f}° 움직입니다 (확인 기준 {self.big_move:g}°). 계속할까요?",
                              needs_confirm=True)
        sp = self._speed(speed)
        try:
            with self._io:
                self.driver.send_angles(angles, sp)
        except DriverError as e:
            return self._fail(str(e))
        with self._state:
            self._last_target = angles
        self.log(f"{why}: {self._fmt(angles)} · 속도 {sp} %")
        return CmdResult(True, f"{why} 시작 (속도 {sp} %)")

    def jog(self, joint: int, delta: float, speed) -> CmdResult:
        """joint 1~6 을 delta° 만큼. 기준 = 움직이는 중이면 마지막 목표, 아니면 현재 각도"""
        err = self._can_move()
        if err:
            return self._fail(err)
        with self._io:
            cur = self.driver.get_angles()
            moving = self.driver.is_moving()
        if cur is None:
            return self._fail("현재 각도를 읽지 못해 보내지 않았습니다")
        base = list(self._last_target) if (moving and self._last_target) else list(cur)
        target = base[:]
        target[joint - 1] = round(base[joint - 1] + delta, 2)
        lo, hi = self.limits[joint - 1]
        if not lo <= target[joint - 1] <= hi:
            return self._fail(f"J{joint} {target[joint - 1]:.1f}° 는 한계 {lo:g}~{hi:g}° 밖 — 더 못 움직입니다")
        return self.move_angles(target, speed, confirmed=True, why=f"조그 J{joint} {delta:+g}°")

    def set_gripper(self, value: int, speed=None) -> CmdResult:
        err = self._can_move()
        if err:
            return self._fail(err)
        if not 0 <= int(value) <= 100:
            return self._fail("그리퍼 값은 0~100 입니다")
        sp = self._speed(speed if speed is not None else self.grip_speed)
        try:
            with self._io:
                self.driver.set_gripper(int(value), sp)
        except DriverError as e:
            return self._fail(str(e))
        self.log(f"그리퍼 {int(value)} · 속도 {sp} %")
        return CmdResult(True)

    def gripper_open(self):
        return self.set_gripper(self.grip_open)

    def gripper_close(self):
        return self.set_gripper(self.grip_close)

    # ---------- 손 티칭 ----------
    def release_servos(self) -> CmdResult:
        if self._lost or not self.driver.is_connected():
            return self._fail("로봇이 연결되어 있지 않습니다")
        try:
            with self._io:
                self.driver.release_servos()
        except DriverError as e:
            return self._fail(str(e))
        self._released = True
        self.log("서보 힘 빼기 — 손으로 자세를 잡으세요 (팔이 처질 수 있으니 받쳐 주세요)")
        return CmdResult(True)

    def focus_servos(self) -> CmdResult:
        try:
            with self._io:
                self.driver.focus_servos()
                ang = self.driver.get_angles()
        except DriverError as e:
            return self._fail(str(e))
        self._released = False
        with self._state:
            self._last_target = ang
        self.log(f"서보 힘 주기 — 현재 각도 {self._fmt(ang) if ang else '?'}")
        return CmdResult(True)

    @staticmethod
    def _fmt(a) -> str:
        return "[" + ", ".join(f"{v:.1f}" for v in a) + "]"
