"""실물 myCobot 280 Pi 드라이버 (pymycobot 4.0.7 기준).

연결 방식 (설정 driver.type 또는 화면에서 고름)
- socket: PC → Pi 의 소켓 서버(기본 포트 9000)에 접속. pymycobot.MyCobot280Socket(ip, netport)
          Pi 안에서 소켓 서버 프로그램이 먼저 돌고 있어야 한다 (TODO(B-4): Pi 이미지에 든 서버 파일 이름·실행법 확인)
- serial: Pi 안에서 직접 실행할 때. pymycobot.MyCobot280(port, baudrate)

API 이름·인자는 설치된 pymycobot 4.0.7 원본(generate.py, mycobot280socket.py)에서 확인한 것만 쓴다.
- 읽기 실패 시 pymycobot 는 -1 또는 빈 값을 돌려줌 → 여기서는 None
- 통신 예외(소켓 끊김 등)는 DriverError 로 바꿔서 안전층(SafeRobot)이 '연결 끊김'으로 처리하게 함
"""
from __future__ import annotations

import socket

from .base import DriverError, RobotDriver


def _default_factory(kind: str, **kw):
    if kind == "socket":
        from pymycobot import MyCobot280Socket
        return MyCobot280Socket(kw["ip"], netport=int(kw["port"]))
    from pymycobot import MyCobot280
    return MyCobot280(kw["port"], baudrate=str(kw["baudrate"]))


class MyCobotDriver(RobotDriver):
    kind = "real"

    def __init__(self, cfg: dict, kind: str = "socket", ip: str | None = None, port=None, factory=None,
                 precheck_timeout_s: float = 3.0):
        d = cfg["driver"]
        self.mode = kind
        if kind == "socket":
            self.ip = (ip if ip is not None else d["socket"].get("ip") or "").strip()
            self.port = int(port if port is not None else d["socket"].get("port") or 9000)
            self.name = f"실제 로봇 ({self.ip}:{self.port})"
        elif kind == "serial":
            self.ip = None
            self.port = port if port is not None else d["serial"].get("port")
            self.baudrate = d["serial"].get("baudrate")
            self.name = f"실제 로봇 ({self.port})"
        else:
            raise ValueError(f"알 수 없는 연결 방식: {kind} (socket / serial)")
        self.grip_type = int(cfg["gripper"]["type"])
        self.factory = factory or _default_factory
        self.precheck_timeout_s = precheck_timeout_s
        self.mc = None

    # ---- 연결 ----
    def connect(self):
        if self.mode == "socket":
            if not self.ip:
                raise DriverError("로봇 Pi 의 IP 주소가 비어 있습니다")
            # pymycobot 은 접속 시간 제한이 없어 잘못된 IP 에서 오래 멈춤 → 먼저 짧게 확인
            try:
                socket.create_connection((self.ip, self.port), timeout=self.precheck_timeout_s).close()
            except OSError as e:
                raise DriverError(f"{self.ip}:{self.port} 에 접속할 수 없습니다 — Pi 전원·같은 네트워크·"
                                  f"Pi 의 소켓 서버 실행 여부를 확인하세요 ({e})") from None
            kw = {"ip": self.ip, "port": self.port}
        else:
            if not self.port or not self.baudrate:
                raise DriverError("설정 driver.serial 의 port·baudrate 가 비어 있습니다")
            kw = {"port": self.port, "baudrate": self.baudrate}
        try:
            self.mc = self.factory(self.mode, **kw)
        except Exception as e:
            self.mc = None
            raise DriverError(f"로봇 연결 실패: {e}") from None
        # 팔 제어기(Atom) 전원이 꺼져 있으면 켬 (power_on = 'Open communication with Atom', 움직임 없음)
        if self._call(self.mc.is_power_on) != 1:
            self._call(self.mc.power_on)

    def disconnect(self):
        mc, self.mc = self.mc, None
        if mc is not None:
            try:
                mc.close()
            except Exception:
                pass

    def is_connected(self) -> bool:
        return self.mc is not None

    def _call(self, fn, *a):
        if self.mc is None:
            raise DriverError("실제 로봇과 연결되어 있지 않습니다")
        try:
            return fn(*a)
        except DriverError:
            raise
        except Exception as e:      # 소켓 끊김·시간 초과·응답 형식 오류
            raise DriverError(f"로봇 통신 오류: {e}") from None

    @staticmethod
    def _floats(r, n=6):
        if isinstance(r, (list, tuple)) and len(r) == n and all(isinstance(x, (int, float)) for x in r):
            return [float(x) for x in r]
        return None

    # ---- 상태 ----
    def get_angles(self):
        return self._floats(self._call(self.mc.get_angles) if self.mc else None)

    def get_coords(self):
        return self._floats(self._call(self.mc.get_coords) if self.mc else None)

    def is_moving(self):
        r = self._call(self.mc.is_moving)
        return {1: True, 0: False}.get(r)

    def get_gripper(self):
        r = self._call(self.mc.get_gripper_value, self.grip_type)
        return int(r) if isinstance(r, int) and 0 <= r <= 100 else None

    # ---- 명령 ----
    def send_angles(self, angles, speed):
        self._call(self.mc.send_angles, [float(a) for a in angles], int(speed))

    def send_angle(self, joint, angle, speed):
        self._call(self.mc.send_angle, int(joint), float(angle), int(speed))

    def stop(self):
        self._call(self.mc.stop)

    def release_servos(self):
        self._call(self.mc.release_all_servos)

    def focus_servos(self):
        self._call(self.mc.focus_all_servos)

    def set_gripper(self, value, speed):
        self._call(self.mc.set_gripper_value, int(value), int(speed), self.grip_type)
