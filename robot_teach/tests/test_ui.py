"""조그 화면 시험 (offscreen): 버튼 조그, Space 정지(입력칸에 포커스가 있어도), 한계 거부 표시."""
import os

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

import pytest
from PySide6.QtCore import QEventLoop, Qt, QTimer
from PySide6.QtTest import QTest
from PySide6.QtWidgets import QApplication

from robot_teach.drivers.dry_run import DryRunDriver
from robot_teach.safety import SafeRobot
from robot_teach.settings import CONFIG_DIR, load_config


@pytest.fixture(scope="module")
def app():
    return QApplication.instance() or QApplication([])


def _wait(ms):
    loop = QEventLoop()
    QTimer.singleShot(ms, loop.quit)
    loop.exec()


def test_jog_buttons_and_space_stop(app):
    from robot_teach.ui.app import TeachWindow
    cfg = load_config(CONFIG_DIR / "robot.example.yaml")
    drv = DryRunDriver(cfg)
    robot = SafeRobot(cfg, drv)
    w = TeachWindow(cfg, robot)
    w.show()
    assert robot.snapshot().connected or robot.driver.is_connected()

    # 이동 크기 10° 고르고 J1 + 버튼
    w.step_group.button(3).setChecked(True)
    w.jog(1, +1)
    _wait(1500)
    assert drv.get_angles()[0] == pytest.approx(10, abs=0.01)
    assert w.lbl_angle[0].text().strip() == "10.0"

    # 입력칸에 포커스를 둔 채 Space → 정지 잠금
    w.spin_target[0].setFocus()
    robot.move_angles([60, 0, 0, 0, 0, 0], 50, confirmed=True)
    _wait(100)
    QTest.keyClick(w.spin_target[0], Qt.Key.Key_Space)
    _wait(200)
    s = robot.snapshot()
    assert s.estop
    a = drv.get_angles()[0]
    _wait(300)
    assert drv.get_angles()[0] == a and 10 < a < 60
    assert not robot.jog(1, 1, 30).ok
    assert "정지 잠금" in w.lbl_mode.text()

    # 한계 거부는 상태 표시줄에
    w.reset_estop()
    robot.move_angles([160, 0, 0, 0, 0, 0], 50, confirmed=True)
    _wait(2500)
    w.jog(1, +1)   # 160 + 10 > 163
    assert "한계" in w.statusBar().currentMessage()
    w.close()


def test_pose_and_sequence_tabs(app, tmp_path):
    import shutil
    from robot_teach.poses import PoseStore
    from robot_teach.sequences import SequenceStore
    from robot_teach.settings import ROOT_DIR
    from robot_teach.ui.app import TeachWindow
    for f in ("poses.yaml", "sequences.yaml"):
        shutil.copy(ROOT_DIR / "robot_teach" / "data" / f, tmp_path / f)
    cfg = load_config(CONFIG_DIR / "robot.example.yaml")
    drv = DryRunDriver(cfg)
    robot = SafeRobot(cfg, drv)
    poses = PoseStore(tmp_path / "poses.yaml", robot.limits)
    seqs = SequenceStore(tmp_path / "sequences.yaml", poses)
    w = TeachWindow(cfg, robot, poses, seqs)
    w.show()
    assert w.pose_panel.table.rowCount() == len(poses.names())
    assert w.seq_panel.lst.count() == 3
    # 첫 시퀀스를 100 % 로 끝까지 (확인 창 없이)
    w.seq_panel.lst.setCurrentRow(0)
    w.seq_panel.cmb_ratio.setCurrentIndex(3)
    w.seq_panel.run(step=False, confirm=False)
    for _ in range(150):
        _wait(100)
        if not w.seq_panel._busy:
            break
    assert w.seq_panel.lbl_run.text().startswith("완료")
    assert drv.get_angles() == poses.get("받침_위").angles
    # 실행 중 Space → 중단
    w.seq_panel.lst.setCurrentRow(1)
    w.seq_panel.run(step=False, confirm=False)
    _wait(300)
    QTest.keyClick(w, Qt.Key.Key_Space)
    for _ in range(50):
        _wait(100)
        if not w.seq_panel._busy:
            break
    assert "■" in w.seq_panel.lbl_run.text() and robot.snapshot().estop
    w.close()
