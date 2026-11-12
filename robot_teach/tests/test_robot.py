"""가상 로봇 + 안전층 시험. 시간은 가짜 시계로 (기다리지 않음)."""
import pytest

from robot_teach import kinematics
from robot_teach.drivers.base import DriverError
from robot_teach.drivers.dry_run import DryRunDriver
from robot_teach.safety import SafeRobot
from robot_teach.settings import CONFIG_DIR, load_config, with_overrides


class Clock:
    def __init__(self):
        self.t = 100.0

    def __call__(self):
        return self.t

    def advance(self, dt):
        self.t += dt


@pytest.fixture
def cfg():
    return load_config(CONFIG_DIR / "robot.example.yaml")


@pytest.fixture
def rig(cfg):
    clock = Clock()
    drv = DryRunDriver(cfg, clock=clock)
    robot = SafeRobot(cfg, drv)
    assert robot.connect().ok
    robot._stop_poll.set()   # 시험에서는 감시 스레드 대신 poll_once 를 직접 부름
    return robot, drv, clock


def test_motion_takes_time_and_joints_arrive_together(rig):
    robot, drv, clock = rig
    # 속도 50 % → 60°/s. J1 60°, J2 30° → 1초 걸림, 둘 다 같이 도착
    assert robot.move_angles([60, 30, 0, 0, 0, 0], 50, confirmed=True).ok
    assert drv.is_moving()
    clock.advance(0.5)
    a = drv.get_angles()
    assert a[0] == pytest.approx(30, abs=0.1) and a[1] == pytest.approx(15, abs=0.1)
    clock.advance(0.6)
    assert drv.get_angles()[:2] == [60, 30] and not drv.is_moving()


def test_joint_limit_refused_with_reason(rig, cfg):
    robot, drv, clock = rig
    res = robot.move_angles([0, 136, 0, 0, 0, 0], 30, confirmed=True)
    assert not res.ok and "J2" in res.message and "한계" in res.message
    assert not [c for c in drv.commands if c[0] == "move"]       # 장치에는 아무것도 안 감
    # 가상 로봇 자체도 거부 (안전층을 거치지 않아도)
    with pytest.raises(DriverError):
        drv.send_angles([0, 0, 0, 0, 0, 200], 30)


def test_jog_steps_and_limit(rig):
    robot, drv, clock = rig
    assert robot.jog(3, 5, 30).ok
    clock.advance(5)
    assert drv.get_angles()[2] == 5
    assert robot.jog(3, -0.5, 30).ok
    clock.advance(5)
    assert drv.get_angles()[2] == 4.5
    # 한계 근처: 140° 에서 +10 → 150 > 145 거부
    assert robot.move_angles([0, 0, 140, 0, 0, 0], 50, confirmed=True).ok
    clock.advance(10)
    res = robot.jog(3, 10, 30)
    assert not res.ok and "한계" in res.message


def test_jog_while_moving_uses_last_target(rig):
    robot, drv, clock = rig
    robot.jog(1, 10, 10)          # 10 % = 12°/s, 아직 이동 중
    clock.advance(0.2)
    robot.jog(1, 10, 10)          # 현재(약 2.4°)가 아니라 목표 10° 기준 → 20°
    clock.advance(10)
    assert drv.get_angles()[0] == 20


def test_speed_cap(rig, cfg):
    robot, drv, clock = rig
    robot.move_angles([10, 0, 0, 0, 0, 0], 100, confirmed=True)
    assert drv.commands[-1][2] == cfg["speed"]["max_pct"]
    # 실물 첫 연결 동안은 20 %
    robot.first_run = True
    robot.move_angles([20, 0, 0, 0, 0, 0], 100, confirmed=True)
    assert drv.commands[-1][2] == cfg["speed"]["real_first_run_cap_pct"]
    robot.release_first_run_cap()
    assert robot.speed_cap() == cfg["speed"]["max_pct"]


def test_estop_stops_and_locks(rig):
    robot, drv, clock = rig
    robot.move_angles([90, 0, 0, 0, 0, 0], 50, confirmed=True)
    clock.advance(0.5)                      # 30° 쯤
    robot.estop()
    here = drv.get_angles()[0]
    assert here == pytest.approx(30, abs=0.1)
    clock.advance(5)
    assert drv.get_angles()[0] == here       # 멈춘 자리에 그대로
    for res in (robot.jog(1, 1, 30), robot.move_angles([0] * 6, 30, confirmed=True), robot.gripper_open()):
        assert not res.ok and "정지" in res.message
    robot.reset_estop()
    assert robot.jog(1, 1, 30).ok


def test_big_move_needs_confirm(rig):
    robot, drv, clock = rig
    res = robot.move_angles([0, 0, 45, 0, 0, 0], 30)
    assert not res.ok and res.needs_confirm and "J3" in res.message
    assert robot.move_angles([0, 0, 45, 0, 0, 0], 30, confirmed=True).ok
    clock.advance(10)
    assert robot.move_angles([0, 0, 60, 0, 0, 0], 30).ok   # 15° 는 확인 없이


def test_released_servos_refuse_motion(rig):
    robot, drv, clock = rig
    assert robot.release_servos().ok
    res = robot.jog(1, 5, 30)
    assert not res.ok and "힘" in res.message
    assert robot.focus_servos().ok
    assert robot.jog(1, 5, 30).ok


def test_connection_lost_locks(rig):
    robot, drv, clock = rig
    robot.poll_once()
    assert robot.snapshot().connected
    drv.simulate_disconnect()
    for _ in range(3):
        robot.poll_once()
    s = robot.snapshot()
    assert s.lost and not s.connected
    assert drv.commands[-1] == ("stop",)
    assert not robot.jog(1, 1, 30).ok
    # 다시 연결하면 풀림
    assert robot.connect().ok
    robot._stop_poll.set()
    assert robot.jog(1, 1, 30).ok


def test_gripper(rig):
    robot, drv, clock = rig
    assert robot.set_gripper(60).ok
    clock.advance(5)
    assert drv.get_gripper() == 60
    assert not robot.set_gripper(120).ok


def test_config_limits_never_wider_than_library(cfg):
    """설정 한계가 pymycobot 4.0.7 MyCobot280 한계 안쪽인지"""
    lib_min = [-168, -140, -150, -150, -155, -180]
    lib_max = [168, 140, 150, 150, 160, 180]
    for (lo, hi), a, b in zip(load_config(CONFIG_DIR / "robot.example.yaml")["limits"]["joints"].values(), lib_min, lib_max):
        assert a <= lo < hi <= b


def test_kinematics_zero_pose_height():
    x, y, z, *_ = kinematics.coords([0] * 6)
    assert z == pytest.approx(412.67, abs=0.1)   # pymycobot coords_max Z


def test_wrong_limits_in_config(cfg):
    from robot_teach.settings import joint_limits
    bad = with_overrides(cfg, limits={"joints": {**cfg["limits"]["joints"], "J2": [10, -10]}, "big_move_confirm_deg": 30})
    with pytest.raises(ValueError, match="J2"):
        joint_limits(bad)
