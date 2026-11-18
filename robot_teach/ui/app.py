"""로봇 조그 화면 (PySide6).

- 위: 연결 상태 · 연결/끊기 · 큰 빨간 [정지] (Space / Esc, 입력칸에 글 쓰는 중에도 동작) · [정지 해제]
- 왼쪽: 관절 J1~J6 (현재 각도, 한계, −/+ 버튼, 목표 각도 입력), 이동 크기, 속도, [입력 각도로 이동], [현재 각도 가져오기]
        그리퍼(열기/닫기/값), 손 티칭(힘 빼기/힘 주기)
- 오른쪽: 팔 그림(옆·위), 현재 좌표, 탭(자세 · 시퀀스 · 기록)
"""
from __future__ import annotations

import os

from PySide6.QtCore import QEvent, QObject, Qt, QTimer
from PySide6.QtGui import QFont
from PySide6.QtWidgets import (QApplication, QButtonGroup, QDoubleSpinBox, QGridLayout, QGroupBox, QHBoxLayout,
                               QLabel, QListWidget, QMainWindow, QMessageBox, QPushButton, QRadioButton, QSlider,
                               QSpinBox, QTabWidget, QVBoxLayout, QWidget)

from ..poses import PoseStore
from ..safety import SafeRobot
from ..sequences import SequenceStore
from ..settings import JOINTS, resolve
from .arm_view import ArmView
from .pose_panel import PosePanel
from .seq_panel import SeqPanel

BTN_STOP = ("QPushButton{background:#d93025;color:white;font-size:20px;font-weight:bold;border-radius:8px;padding:10px 28px;}"
            "QPushButton:pressed{background:#a50e0e;}")


class StopKeyFilter(QObject):
    """앱 전체에서 Space·Esc 를 가로채 정지. 입력칸에 포커스가 있어도 동작."""

    def __init__(self, on_stop):
        super().__init__()
        self.on_stop = on_stop

    def eventFilter(self, obj, ev):
        if ev.type() in (QEvent.Type.KeyPress, QEvent.Type.ShortcutOverride) and ev.key() in (Qt.Key.Key_Space, Qt.Key.Key_Escape):
            if ev.type() == QEvent.Type.KeyPress and not ev.isAutoRepeat():
                self.on_stop()
            return True
        return False


class TeachWindow(QMainWindow):
    def __init__(self, cfg: dict, robot: SafeRobot, poses: PoseStore | None = None, seqs: SequenceStore | None = None):
        super().__init__()
        self.cfg = cfg
        self.robot = robot
        self.poses = poses or PoseStore(resolve(cfg["files"]["poses"]), robot.limits)
        self.seqs = seqs or SequenceStore(resolve(cfg["files"]["sequences"]), self.poses)
        poses, seqs = self.poses, self.seqs
        self.setWindowTitle(f"로봇 티칭·조그 — {robot.driver.name}")
        self.resize(1400, 860)
        central = QWidget()
        root = QVBoxLayout(central)

        # ---- 위: 연결·정지 ----
        top = QHBoxLayout()
        self.lbl_conn = QLabel("연결 안 됨")
        self.lbl_conn.setFont(QFont("Malgun Gothic", 12, QFont.Weight.Bold))
        top.addWidget(self.lbl_conn)
        self.btn_connect = QPushButton("연결")
        self.btn_connect.clicked.connect(self.toggle_connect)
        top.addWidget(self.btn_connect)
        top.addStretch(1)
        self.lbl_mode = QLabel("")
        top.addWidget(self.lbl_mode)
        self.btn_reset = QPushButton("정지 해제")
        self.btn_reset.clicked.connect(self.reset_estop)
        top.addWidget(self.btn_reset)
        self.btn_stop = QPushButton("정지  (Space)")
        self.btn_stop.setStyleSheet(BTN_STOP)
        self.btn_stop.setFocusPolicy(Qt.FocusPolicy.NoFocus)
        self.btn_stop.clicked.connect(self.estop)
        top.addWidget(self.btn_stop)
        root.addLayout(top)

        body = QHBoxLayout()
        root.addLayout(body, 1)
        left = QVBoxLayout()
        body.addLayout(left, 0)

        # ---- 관절 조그 ----
        gj = QGroupBox("관절 조그")
        grid = QGridLayout(gj)
        for c, t in enumerate(["관절", "현재 (°)", "한계 (°)", "", "", "목표 입력 (°)"]):
            grid.addWidget(QLabel(t), 0, c)
        self.lbl_angle, self.spin_target = [], []
        for i, name in enumerate(JOINTS):
            r = i + 1
            nm = QLabel(name)
            nm.setFont(QFont("Malgun Gothic", 11, QFont.Weight.Bold))
            grid.addWidget(nm, r, 0)
            la = QLabel("–")
            la.setFont(QFont("Consolas", 12))
            la.setMinimumWidth(80)
            grid.addWidget(la, r, 1)
            lo, hi = robot.limits[i]
            grid.addWidget(QLabel(f"{lo:g} ~ {hi:g}"), r, 2)
            bm, bp = QPushButton("-"), QPushButton("+")
            for b, sgn in ((bm, -1), (bp, +1)):
                b.setFixedWidth(52)
                b.setFont(QFont("Malgun Gothic", 14, QFont.Weight.Bold))
                b.setAutoRepeat(True)                 # 누르고 있으면 반복
                b.setAutoRepeatDelay(400)
                b.setAutoRepeatInterval(250)
                b.clicked.connect(lambda _=False, j=i + 1, s=sgn: self.jog(j, s))
            grid.addWidget(bm, r, 3)
            grid.addWidget(bp, r, 4)
            sp = QDoubleSpinBox()
            sp.setRange(lo, hi)
            sp.setDecimals(1)
            sp.setSingleStep(1.0)
            grid.addWidget(sp, r, 5)
            self.lbl_angle.append(la)
            self.spin_target.append(sp)
        left.addWidget(gj)

        # 이동 크기·속도
        gs = QGroupBox("이동 크기 · 속도")
        ls = QGridLayout(gs)
        ls.addWidget(QLabel("한 번에"), 0, 0)
        self.step_group = QButtonGroup(self)
        steps = cfg["jog"]["steps_deg"]
        row = QHBoxLayout()
        for k, s in enumerate(steps):
            rb = QRadioButton(f"{s:g}°")
            rb.setChecked(s == cfg["jog"]["default_step_deg"])
            self.step_group.addButton(rb, k)
            row.addWidget(rb)
        ls.addLayout(row, 0, 1)
        self._steps = steps
        ls.addWidget(QLabel("속도"), 1, 0)
        self.sld_speed = QSlider(Qt.Orientation.Horizontal)
        self.sld_speed.setRange(1, robot.speed_cap())
        self.sld_speed.setValue(min(int(cfg["speed"]["default_pct"]), robot.speed_cap()))
        self.lbl_speed = QLabel("")
        self.sld_speed.valueChanged.connect(self._speed_label)
        sr = QHBoxLayout()
        sr.addWidget(self.sld_speed, 1)
        sr.addWidget(self.lbl_speed)
        ls.addLayout(sr, 1, 1)
        self._speed_label()
        bmove = QPushButton("입력 각도로 이동")
        bmove.clicked.connect(self.move_to_inputs)
        bget = QPushButton("현재 각도 가져오기")
        bget.clicked.connect(self.copy_current)
        bzero = QPushButton("영점 자세 [0,0,0,0,0,0]")
        bzero.clicked.connect(lambda: self._set_inputs([0] * 6))
        br = QHBoxLayout()
        br.addWidget(bmove)
        br.addWidget(bget)
        br.addWidget(bzero)
        ls.addLayout(br, 2, 0, 1, 2)
        left.addWidget(gs)

        # 그리퍼·손 티칭
        gg = QGroupBox("그리퍼 · 손 티칭")
        lg = QGridLayout(gg)
        b_open, b_close = QPushButton("그리퍼 열기"), QPushButton("그리퍼 닫기")
        b_open.clicked.connect(lambda: self._show(self.robot.gripper_open()))
        b_close.clicked.connect(lambda: self._show(self.robot.gripper_close()))
        lg.addWidget(b_open, 0, 0)
        lg.addWidget(b_close, 0, 1)
        self.spin_grip = QSpinBox()
        self.spin_grip.setRange(0, 100)
        b_grip = QPushButton("값으로")
        b_grip.clicked.connect(lambda: self._show(self.robot.set_gripper(self.spin_grip.value())))
        self.lbl_grip = QLabel("현재 –")
        lg.addWidget(self.spin_grip, 0, 2)
        lg.addWidget(b_grip, 0, 3)
        lg.addWidget(self.lbl_grip, 0, 4)
        b_rel, b_foc = QPushButton("서보 힘 빼기 (손으로 자세 잡기)"), QPushButton("서보 힘 주기 (현재 각도 고정)")
        b_rel.clicked.connect(self.release)
        b_foc.clicked.connect(lambda: self._show(self.robot.focus_servos(), copy=True))
        lg.addWidget(b_rel, 1, 0, 1, 2)
        lg.addWidget(b_foc, 1, 2, 1, 3)
        left.addWidget(gg)
        left.addStretch(1)

        # ---- 오른쪽: 팔 그림·좌표·기록 ----
        right = QVBoxLayout()
        body.addLayout(right, 1)
        self.arm = ArmView()
        right.addWidget(self.arm, 3)
        self.lbl_coords = QLabel("좌표 –")
        self.lbl_coords.setFont(QFont("Consolas", 11))
        right.addWidget(self.lbl_coords)
        self.log = QListWidget()
        self.log.setFocusPolicy(Qt.FocusPolicy.NoFocus)
        self.tabs = QTabWidget()
        self.pose_panel = PosePanel(self, poses)
        self.seq_panel = SeqPanel(self, seqs)
        self.tabs.addTab(self.pose_panel, "자세")
        self.tabs.addTab(self.seq_panel, "시퀀스")
        self.tabs.addTab(self.log, "기록")
        right.addWidget(self.tabs, 4)
        self.setCentralWidget(central)
        self.statusBar().showMessage("Space 또는 Esc = 즉시 정지 · - / + 를 누르고 있으면 반복")

        self._shown_log = 0
        self.timer = QTimer(self)
        self.timer.timeout.connect(self.refresh)
        self.timer.start(50)
        self.key_filter = StopKeyFilter(self.estop)
        QApplication.instance().installEventFilter(self.key_filter)
        self.toggle_connect()

    # ---------- 조작 ----------
    def step_deg(self) -> float:
        return float(self._steps[max(0, self.step_group.checkedId())])

    def speed(self) -> int:
        return self.sld_speed.value()

    def _speed_label(self):
        self.lbl_speed.setText(f"{self.sld_speed.value()} % (상한 {self.robot.speed_cap()} %)")

    def _show(self, res, copy=False):
        if not res.ok:
            self.statusBar().showMessage(res.message, 6000)
        elif copy:
            self.copy_current()
        return res

    def jog(self, joint: int, sign: int):
        self._show(self.robot.jog(joint, sign * self.step_deg(), self.speed()))

    # ---- 자세·시퀀스 탭에서 부름 ----
    def status(self, msg: str, ms: int = 6000):
        self.statusBar().showMessage(msg, ms)

    def set_inputs(self, angles):
        self._set_inputs(angles)

    def on_poses_changed(self):
        if hasattr(self, "seq_panel"):
            self.seq_panel.refresh()

    def move_with_confirm(self, target, why="이동"):
        res = self.robot.move_angles(target, self.speed(), why=why)
        if res.needs_confirm:
            ans = QMessageBox.question(self, "큰 이동 확인", res.message + "\n\n주변에 사람·물건이 없는지 확인하세요.")
            if ans == QMessageBox.StandardButton.Yes:
                res = self.robot.move_angles(target, self.speed(), confirmed=True, why=why)
        return self._show(res)

    def _set_inputs(self, angles):
        for sp, a in zip(self.spin_target, angles):
            sp.setValue(float(a))

    def copy_current(self):
        a = self.robot.current_angles()
        if a:
            self._set_inputs(a)

    def move_to_inputs(self):
        target = [sp.value() for sp in self.spin_target]
        res = self.robot.move_angles(target, self.speed())
        if res.needs_confirm:
            ans = QMessageBox.question(self, "큰 이동 확인", res.message + "\n\n주변에 사람·물건이 없는지 확인하세요.")
            if ans == QMessageBox.StandardButton.Yes:
                res = self.robot.move_angles(target, self.speed(), confirmed=True)
        self._show(res)

    def release(self):
        ans = QMessageBox.question(self, "서보 힘 빼기",
                                   "모든 관절의 힘이 빠져 팔이 처질 수 있습니다.\n한 손으로 팔을 받친 상태인가요?")
        if ans == QMessageBox.StandardButton.Yes:
            self._show(self.robot.release_servos())

    def estop(self):
        if hasattr(self, "seq_panel"):
            self.seq_panel.runner.stop()   # 시퀀스 중단 + 정지
        else:
            self.robot.estop()

    def reset_estop(self):
        self.robot.reset_estop()
        self.copy_current()

    def toggle_connect(self):
        if self.robot.driver.is_connected() and not self.robot.snapshot().lost:
            self.robot.disconnect()
        else:
            res = self.robot.connect()
            if res.ok:
                self.copy_current()
            else:
                QMessageBox.warning(self, "연결 실패", res.message)

    # ---------- 화면 갱신 ----------
    def refresh(self):
        s = self.robot.snapshot()
        if s.angles:
            for la, a in zip(self.lbl_angle, s.angles):
                la.setText(f"{a:8.1f}")
        if s.coords:
            x, y, z, rx, ry, rz = s.coords
            self.lbl_coords.setText(f"좌표  X {x:7.1f}  Y {y:7.1f}  Z {z:7.1f} mm   RX {rx:6.1f}  RY {ry:6.1f}  RZ {rz:6.1f}°")
        self.lbl_grip.setText(f"현재 {s.gripper if s.gripper is not None else '–'}")
        if s.lost:
            conn, col = "■ 연결 끊김 (다시 연결)", "#d93025"
        elif s.connected:
            conn, col = f"● {s.driver} 연결됨" + (" · 움직이는 중" if s.moving else ""), "#188038"
        else:
            conn, col = "연결 안 됨", "#5f6368"
        self.lbl_conn.setText(conn)
        self.lbl_conn.setStyleSheet(f"color:{col};")
        self.btn_connect.setText("끊기" if s.connected else "연결")
        mode = []
        if s.estop:
            mode.append("■ 정지 잠금")
        if s.released:
            mode.append("서보 힘 빠짐")
        self.lbl_mode.setText("  ·  ".join(mode))
        self.lbl_mode.setStyleSheet("color:#d93025;font-weight:bold;")
        self.btn_reset.setEnabled(s.estop)
        if self.sld_speed.maximum() != s.speed_cap:
            self.sld_speed.setMaximum(s.speed_cap)
            self._speed_label()
        status = "■ 정지 잠금" if s.estop else ("■ 연결 끊김" if s.lost else ("서보 힘 빠짐" if s.released else ""))
        self.arm.set_state(s.angles, s.gripper, status)
        # 기록 (새 줄만)
        for n, line in s.log:
            if n > self._shown_log:
                self.log.insertItem(0, line)
                self._shown_log = n
        while self.log.count() > 300:
            self.log.takeItem(self.log.count() - 1)

    def closeEvent(self, e):
        self.timer.stop()
        self.seq_panel.shutdown()
        QApplication.instance().removeEventFilter(self.key_filter)
        try:
            self.robot.disconnect()
        finally:
            super().closeEvent(e)


def run_gui(cfg: dict, robot: SafeRobot) -> int:
    app = QApplication.instance() or QApplication([])
    app.setFont(QFont("Malgun Gothic", 10))
    try:
        w = TeachWindow(cfg, robot)
    except ValueError as e:   # poses.yaml / sequences.yaml 형식 오류 등
        QMessageBox.critical(None, "파일 오류", str(e))
        return 2
    w.show()
    if os.environ.get("ROBOT_UI_SMOKE"):
        QTimer.singleShot(int(os.environ["ROBOT_UI_SMOKE"]), w.close)
    return app.exec()
