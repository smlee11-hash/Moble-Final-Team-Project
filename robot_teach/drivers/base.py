"""로봇 장치 공통 틀. 가상(dry_run)과 실물(myCobot, B-4)을 이 틀 하나로 갈아 끼운다.

드라이버는 '장치에 그대로 전달'만 한다. 한계·속도 상한·정지·확인 같은 안전 판단은 safety.SafeRobot 이 한다.
값의 범위는 pymycobot 과 같게: 각도 °, 좌표 mm/°, 속도 1~100, 그리퍼 0~100.
"""
from __future__ import annotations

from abc import ABC, abstractmethod


class DriverError(RuntimeError):
    """장치와 통신할 수 없을 때 (메시지는 한국어)"""


class RobotDriver(ABC):
    kind = "base"        # dry_run / real
    name = ""

    @abstractmethod
    def connect(self) -> None: ...

    @abstractmethod
    def disconnect(self) -> None: ...

    @abstractmethod
    def is_connected(self) -> bool: ...

    @abstractmethod
    def get_angles(self) -> list[float] | None:
        """J1~J6 현재 각도. 읽기 실패면 None"""

    @abstractmethod
    def get_coords(self) -> list[float] | None:
        """X, Y, Z (mm), RX, RY, RZ (°). 읽기 실패면 None"""

    @abstractmethod
    def send_angles(self, angles: list[float], speed: int) -> None: ...

    @abstractmethod
    def send_angle(self, joint: int, angle: float, speed: int) -> None:
        """joint: 1~6"""

    @abstractmethod
    def is_moving(self) -> bool | None: ...

    @abstractmethod
    def stop(self) -> None: ...

    @abstractmethod
    def release_servos(self) -> None:
        """서보 힘 빼기 (손 티칭)"""

    @abstractmethod
    def focus_servos(self) -> None:
        """서보 힘 주기"""

    @abstractmethod
    def set_gripper(self, value: int, speed: int) -> None: ...

    @abstractmethod
    def get_gripper(self) -> int | None: ...

    def joint_limits(self) -> list[tuple[float, float]] | None:
        """장치가 알려 주는 관절 한계 (실물: 연결 후 기기에서 읽음). 모르면 None"""
        return None
