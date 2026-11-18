"""실물 드라이버(가짜 myCobot 으로) + 로봇 시험 프로그램 화면 (offscreen)."""
import os

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

import shutil
import socket
import threading
import time

import pytest
from PySide6.QtCore import QEventLoop, QTimer
from PySide6.QtWidgets import QApplication, QMessageBox

from robot_teach.drivers import make_driver
from robot_teach.drivers import mycobot as mycobot_mod
from robot_teach.drivers.base import DriverError
from robot_teach.drivers.mycobot import MyCobotDriver
from robot_teach.safety import SafeRobot
from robot_teach.settings import CONFIG_DIR, load_config


class FakeMC:
    """pymycobot MyCobot280Socket 흉내 (명령은 바로 도착). broken=True 면 통신 예외"""

    def __init__(self, *a, **kw):
        self.angles = [0.0, 0.0, 0.0, 0.0, 0.0, 0.0]
        self.grip = 50
        self.calls = []
        self.broken = False
        self.power = 0

    def _c(self, name, *a):
        if self.broken:
            raise OSError("연결이 끊어짐")
        self.calls.append((name, *a))

    def is_power_on(self):
        self._c("is_power_on")
        return self.power

    def power_on(self):
        self._c("power_on")
        self.power = 1

    def get_angles(self):
        self._c("get_angles")
        return list(self.angles)

    def get_coords(self):
        self._c("get_coords")
        return [200.0, 0.0, 300.0, -180.0, 0.0, 0.0]

    def is_moving(self):
        self._c("is_moving")
        return 0

    def get_gripper_value(self, t=None):
        self._c("get_gripper_value", t)
        return self.grip

    def send_angles(self, a, speed):
        self._c("send_angles", list(a), speed)
        self.angles = list(a)

    def send_angle(self, j, a, speed):
        self._c("send_angle", j, a, speed)
        self.angles[j - 1] = a

    def stop(self):
        self._c("stop")

    def release_all_servos(self):
        self._c("release_all_servos")

    def focus_all_servos(self):
        self._c("focus_all_servos")

    def set_gripper_value(self, v, speed, t=None):
        self._c("set_gripper_value", v, speed, t)
        self.grip = v

    def close(self):
        self.calls.append(("close",))


@pytest.fixture
def cfg():
    return load_config(CONFIG_DIR / "robot.example.yaml")


@pytest.fixture
def listener():
    """접속만 받아 주는 로컬 소켓 (driver 의 사전 접속 확인용)"""
    s = socket.socket()
    s.bind(("127.0.0.1", 0))
    s.listen(5)
    stop = threading.Event()

    def loop():
        s.settimeout(0.2)
        while not stop.is_set():
            try:
                c, _ = s.accept()
                c.close()
            except OSError:
                pass

    t = threading.Thread(target=loop, daemon=True)
    t.start()
    yield s.getsockname()[1]
    stop.set()
    t.join(1)
    s.close()


def _free_port():
    s = socket.socket()
    s.bind(("127.0.0.1", 0))
    p = s.getsockname()[1]
    s.close()
    return p


# ------------------------- 실물 드라이버 -------------------------
def test_mycobot_driver_maps_pymycobot(cfg, listener):
    fake = FakeMC()
    d = MyCobotDriver(cfg, "socket", ip="127.0.0.1", port=listener, factory=lambda kind, **kw: fake)
    d.connect()
    assert ("power_on",) in fake.calls          # 꺼져 있으면 켬
    d.send_angles([10, 0, 0, 0, 0, 0], 20)
    assert d.get_angles()[0] == 10
    d.set_gripper(30, 50)
    assert ("set_gripper_value", 30, 50, 1) in fake.calls   # gripper_type = 설정 gripper.type
    assert d.get_gripper() == 30
    assert d.is_moving() is False
    # 읽기 실패 값(-1) → None
    fake.get_angles = lambda: -1
    assert d.get_angles() is None
    # 통신 예외 → DriverError (안전층이 '연결 끊김'으로 처리)
    fake.broken = True
    with pytest.raises(DriverError):
        d.stop()
    d.disconnect()
    assert not d.is_connected()


def test_mycobot_unreachable_fails_fast(cfg):
    d = MyCobotDriver(cfg, "socket", ip="127.0.0.1", port=_free_port(), factory=lambda *a, **k: FakeMC(),
                      precheck_timeout_s=1)
    t0 = time.monotonic()
    with pytest.raises(DriverError, match="접속할 수 없습니다"):
        d.connect()
    assert time.monotonic() - t0 < 3
    with pytest.raises(DriverError, match="IP"):
        MyCobotDriver(cfg, "socket", ip="").connect()


def test_safe_robot_on_real_driver(cfg, listener):
    fake = FakeMC()
    robot = SafeRobot(cfg, MyCobotDriver(cfg, "socket", ip="127.0.0.1", port=listener,
                                         factory=lambda kind, **kw: fake))
    assert robot.connect().ok
    assert robot.speed_cap() == cfg["speed"]["real_first_run_cap_pct"]     # 처음엔 20 %
    assert robot.move_angles([5, 0, 0, 0, 0, 0], 50).ok
    assert fake.calls[-1] == ("send_angles", [5.0, 0, 0, 0, 0, 0], 20)      # 50 % 요청 → 20 %로 깎임
    assert not robot.move_angles([170, 0, 0, 0, 0, 0], 10, confirmed=True).ok   # 한계 밖
    fake.broken = True
    for _ in range(cfg["watchdog"]["fail_count"]):
        robot.poll_once()
    assert robot.snapshot().lost
    assert not robot.jog(1, 1, 10).ok
    robot.disconnect()


def test_make_driver(cfg):
    assert make_driver(cfg, "dry_run").kind == "dry_run"
    assert make_driver(cfg, "socket", ip="1.2.3.4", port=9000).name == "실제 로봇 (1.2.3.4:9000)"
    with pytest.raises(ValueError):
        make_driver(cfg, "usb")


# ------------------------- 화면 -------------------------
@pytest.fixture(scope="module")
def app():
    return QApplication.instance() or QApplication([])


def _wait_until(cond, ms=15000):
    for _ in range(ms // 50):
        loop = QEventLoop()
        QTimer.singleShot(50, loop.quit)
        loop.exec()
        if cond():
            return True
    return False


@pytest.fixture
def yes(monkeypatch):
    monkeypatch.setattr(QMessageBox, "question", lambda *a, **k: QMessageBox.StandardButton.Yes)
    monkeypatch.setattr(QMessageBox, "warning", lambda *a, **k: None)


def test_easy_app_dry_run(app, cfg, yes, monkeypatch):
    from robot_teach.ui.easy_app import EasyWindow
    w = EasyWindow(cfg)        # 가상 로봇 → 바로 연결
    w.show()
    assert _wait_until(lambda: w.robot and w.robot.snapshot().connected and not w._connecting)
    assert "가상 로봇 연결됨" in w.lbl_big.text()

    w.check_gripper("open")
    assert _wait_until(lambda: w.check_lbl["grip"].text().startswith("●"))
    owner = threading.get_ident()
    original_speed = w.speed

    def gui_speed():
        assert threading.get_ident() == owner, "작업 스레드가 속도 위젯을 읽었습니다"
        return original_speed()

    monkeypatch.setattr(w, "speed", gui_speed)
    w.wiggle(0)
    assert _wait_until(lambda: w.check_lbl["wiggle"].text().startswith("●"))
    assert w.robot.current_angles()[0] == pytest.approx(0, abs=1)          # 갔다가 제자리

    w.step_group.button(3).setChecked(True)                                # 10°
    w.jog(2, +1)
    assert _wait_until(lambda: abs(w.robot.current_angles()[1] - 10) < 0.1)

    w.go_home()
    assert _wait_until(lambda: w.check_lbl["home"].text().startswith("●"))
    home = w.poses.get("대기자세").angles
    assert w.robot.current_angles() == pytest.approx(home, abs=1)

    # 정지 → 잠금 → 움직임 거부 → 해제
    w.estop()
    assert _wait_until(lambda: "정지 잠금" in w.lbl_big.text())
    assert not w.robot.jog(1, 1, 10).ok
    w.reset_estop()
    assert w.robot.jog(1, 1, 10).ok
    w.close()


def test_easy_app_real_via_fake(app, cfg, yes, listener, monkeypatch, tmp_path):
    from robot_teach.ui.easy_app import EasyWindow
    fake = FakeMC()
    monkeypatch.setattr(mycobot_mod, "_default_factory", lambda kind, **kw: fake)
    cfg_file = tmp_path / "robot.yaml"
    shutil.copy(CONFIG_DIR / "robot.example.yaml", cfg_file)
    w = EasyWindow(cfg, cfg_file)
    w.show()
    # 드라이버 연결뿐 아니라 큐 결과가 화면에 반영되어 버튼이 다시 활성화될 때까지 기다린다.
    assert _wait_until(lambda: w.robot and w.robot.snapshot().connected and not w._connecting)
    w.toggle_connect()                       # 가상 끊기
    assert _wait_until(lambda: not w.robot.driver.is_connected())
    w.rb_real.setChecked(True)
    w.ed_ip.setText("127.0.0.1")
    w.sp_port.setValue(listener)
    w.toggle_connect()
    assert _wait_until(lambda: w.robot.driver.kind == "real" and w.robot.snapshot().connected
                       and not w._connecting)
    assert "처음 실행 제한" in w.lbl_big.text()
    # IP 저장
    saved = load_config(cfg_file)["driver"]["socket"]
    assert saved["ip"] == "127.0.0.1" and saved["port"] == listener
    # 가상에서 만든 '대기자세' 는 실물에서 안 움직임
    w.go_home()
    assert "가상 로봇에서 만든" in w.check_lbl["home"].text()
    # 관절 점검은 실물(가짜)로 명령이 감
    w.wiggle(0)
    assert _wait_until(lambda: w.check_lbl["wiggle"].text().startswith("●"))
    sent = [c for c in fake.calls if c[0] == "send_angles"]
    assert sent[0][1][0] == pytest.approx(5) and sent[-1][1][0] == pytest.approx(0)
    assert all(c[2] <= cfg["speed"]["real_first_run_cap_pct"] for c in sent)
    # 속도 제한 해제
    w.release_cap()
    assert w.robot.speed_cap() == cfg["speed"]["max_pct"]
    w.close()
    assert ("close",) in fake.calls


def test_closed_window_ignores_late_check_result(app, cfg, yes, monkeypatch):
    from robot_teach.ui.easy_app import EasyWindow
    window = EasyWindow(cfg)
    assert _wait_until(lambda: window.robot and window.robot.snapshot().connected and not window._connecting)
    started, release, finished = threading.Event(), threading.Event(), threading.Event()
    delivered = []

    def check():
        started.set()
        release.wait(timeout=2)
        finished.set()
        return "● 늦은 결과"

    monkeypatch.setattr(window, "_on_check", lambda *args: delivered.append(args))
    try:
        window._run_check("grip", check)
        assert started.wait(timeout=2)
        window.close()
        release.set()
        assert finished.wait(timeout=2)
        _wait_until(lambda: bool(delivered), ms=200)
        assert delivered == []
    finally:
        release.set()
        window.close()
