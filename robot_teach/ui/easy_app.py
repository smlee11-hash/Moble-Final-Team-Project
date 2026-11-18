"""로봇 시험 프로그램 — 한 창에서 연결·점검·조그·자세·동작 순서를 쉽게 (PySide6).

  python -m robot_teach.ui.easy_app        (run_robot_test.bat)

- 위: [가상 로봇 / 실제 로봇 + Pi IP] [연결] · 큰 상태 글 · 속도 · [정지 해제] · 큰 빨간 [정지] (Space / Esc)
- 왼쪽: 팔 그림, 관절 각도 6개, 그리퍼 값
- 오른쪽 탭: ① 처음 점검  ② 조금씩 움직이기  ③ 자세 저장·이동  ④ 동작 순서 실행  ⑤ 기록
안전은 기존과 같다: 모든 명령은 SafeRobot(관절 한계·속도 상한·정지 잠금·큰 이동 확인·연결 감시)을 거친다.
실제 로봇에 처음 연결하면 속도 상한이 20 %(설정 real_first_run_cap_pct)로 묶인다.
"""
from __future__ import annotations

import os
import sys
import threading

from PySide6.QtCore import Qt, QTimer
from PySide6.QtGui import QFont
from PySide6.QtWidgets import (QApplication, QButtonGroup, QGridLayout, QGroupBox, QHBoxLayout, QLabel, QLineEdit,
                               QListWidget, QMainWindow, QMessageBox, QPushButton, QRadioButton, QSlider, QSpinBox,
                               QTabWidget, QVBoxLayout, QWidget)

from ..drivers import make_driver
from ..poses import PoseStore
from ..safety import SafeRobot
from ..sequences import SequenceRunner, SequenceStore
from ..settings import JOINTS, load_config, resolve, update_values
from .app import BTN_STOP, StopKeyFilter
from .arm_view import ArmView
from .pose_panel import PosePanel
from .seq_panel import SeqPanel
from .mailbox import UiMailbox

BIG = "QPushButton{font-size:15px;padding:8px 14px;}"
JOG = "QPushButton{font-size:20px;font-weight:bold;min-width:64px;min-height:38px;}"
WIGGLE_DEG = 5.0       # 처음 점검: 관절 하나를 이만큼 갔다 오기
HOME_POSE = "대기자세"


class EasyWindow(QMainWindow):
    def __init__(self, cfg: dict, cfg_path=None, robot: SafeRobot | None = None):
        super().__init__()
        self.cfg = cfg
        self.cfg_path = cfg_path            # IP 저장할 설정 파일 (None = robot.yaml)
        self.robot: SafeRobot | None = None
        self.poses: PoseStore | None = None
        self.seqs: SequenceStore | None = None
        self._busy = False                  # 점검 동작 중
        self._connecting = False
        self._events = UiMailbox()
        self.setWindowTitle("로봇 시험 프로그램")
        self.resize(1440, 900)

        central = QWidget()
        root = QVBoxLayout(central)

        # ---- 위 1줄: 연결 ----
        top = QHBoxLayout()
        top.addWidget(QLabel("로봇:"))
        self.rb_dry = QRadioButton("가상 로봇 (연습)")
        self.rb_real = QRadioButton("실제 로봇  Pi IP")
        self.rb_dry.setChecked(cfg["driver"]["type"] == "dry_run")
        self.rb_real.setChecked(cfg["driver"]["type"] != "dry_run")
        top.addWidget(self.rb_dry)
        top.addWidget(self.rb_real)
        self.ed_ip = QLineEdit(str(cfg["driver"]["socket"].get("ip") or ""))
        self.ed_ip.setPlaceholderText("예: 192.168.0.10")
        self.ed_ip.setFixedWidth(150)
        top.addWidget(self.ed_ip)
        top.addWidget(QLabel("포트"))
        self.sp_port = QSpinBox()
        self.sp_port.setRange(1, 65535)
        self.sp_port.setValue(int(cfg["driver"]["socket"].get("port") or 9000))
        top.addWidget(self.sp_port)
        self.btn_connect = QPushButton("연결")
        self.btn_connect.setStyleSheet(BIG)
        self.btn_connect.clicked.connect(self.toggle_connect)
        top.addWidget(self.btn_connect)
        top.addStretch(1)
        top.addWidget(QLabel("속도"))
        self.sld_speed = QSlider(Qt.Orientation.Horizontal)
        self.sld_speed.setFixedWidth(160)
        self.sld_speed.setRange(1, int(cfg["speed"]["max_pct"]))
        self.sld_speed.setValue(int(cfg["speed"]["default_pct"]))
        self.lbl_speed = QLabel("")
        self.lbl_speed.setMinimumWidth(120)
        self.sld_speed.valueChanged.connect(self._speed_label)
        top.addWidget(self.sld_speed)
        top.addWidget(self.lbl_speed)
        self.btn_reset = QPushButton("정지 해제")
        self.btn_reset.setStyleSheet(BIG)
        self.btn_reset.clicked.connect(self.reset_estop)
        top.addWidget(self.btn_reset)
        self.btn_stop = QPushButton("■ 정지  (Space)")
        self.btn_stop.setStyleSheet(BTN_STOP)
        self.btn_stop.setFocusPolicy(Qt.FocusPolicy.NoFocus)
        self.btn_stop.clicked.connect(self.estop)
        top.addWidget(self.btn_stop)
        root.addLayout(top)

        # ---- 위 2줄: 큰 상태 글 ----
        self.lbl_big = QLabel("연결 안 됨")
        self.lbl_big.setFont(QFont("Malgun Gothic", 16, QFont.Weight.Bold))
        self.lbl_big.setStyleSheet("padding:6px 10px;border-radius:6px;background:#f1f3f4;")
        root.addWidget(self.lbl_big)

        body = QHBoxLayout()
        root.addLayout(body, 1)

        # ---- 왼쪽: 팔 그림·각도 ----
        left = QVBoxLayout()
        body.addLayout(left, 1)
        self.arm = ArmView()
        self.arm.setMaximumHeight(420)     # 팔 그림은 폭에 맞춰 그려지므로 세로로 늘려도 커지지 않음
        left.addWidget(self.arm)
        ga = QGridLayout()
        self.lbl_angle = []
        for i, name in enumerate(JOINTS):
            n = QLabel(name)
            n.setAlignment(Qt.AlignmentFlag.AlignCenter)
            v = QLabel("–")
            v.setFont(QFont("Consolas", 15, QFont.Weight.Bold))
            v.setAlignment(Qt.AlignmentFlag.AlignCenter)
            ga.addWidget(n, 0, i)
            ga.addWidget(v, 1, i)
            self.lbl_angle.append(v)
        left.addLayout(ga)
        self.lbl_extra = QLabel("그리퍼 –")
        self.lbl_extra.setFont(QFont("Consolas", 11))
        left.addWidget(self.lbl_extra)
        left.addStretch(1)

        # ---- 오른쪽: 탭 ----
        self.tabs = QTabWidget()
        body.addWidget(self.tabs, 1)
        self.tabs.addTab(self._build_check_tab(), "① 처음 점검")
        self.tabs.addTab(self._build_jog_tab(), "② 조금씩 움직이기")
        self.tabs.addTab(QWidget(), "③ 자세 저장·이동")      # 연결할 때 로봇에 맞춰 만듦
        self.tabs.addTab(QWidget(), "④ 동작 순서 실행")
        self.log = QListWidget()
        self.log.setFocusPolicy(Qt.FocusPolicy.NoFocus)
        self.tabs.addTab(self.log, "⑤ 기록")
        self.pose_panel: PosePanel | None = None
        self.seq_panel: SeqPanel | None = None

        self.setCentralWidget(central)
        self.statusBar().showMessage("Space 또는 Esc = 즉시 정지 (어느 칸에 글을 쓰는 중이어도 동작)")
        self.key_filter = StopKeyFilter(self.estop)
        QApplication.instance().installEventFilter(self.key_filter)
        self._shown_log = 0
        self.timer = QTimer(self)
        self.timer.timeout.connect(self._poll_events)
        self.timer.start(50)

        if robot is not None:       # 시험용: 미리 만든 로봇
            self._use_robot(robot)
            r = robot.connect()
            self._on_connected(r, "")
        elif self.rb_dry.isChecked():
            self.toggle_connect()   # 가상 로봇은 바로 연결해서 눌러 볼 수 있게
        self._speed_label()

    # =============== 탭 만들기 ===============
    def _build_check_tab(self) -> QWidget:
        w = QWidget()
        v = QVBoxLayout(w)
        intro = QLabel("위에서부터 차례로 눌러 보세요. 결과가 오른쪽에 나옵니다.\n"
                       "실제 로봇: 처음 연결 동안 속도 상한이 낮게 묶입니다. 팔 주변에 손·물건을 두지 마세요.")
        intro.setWordWrap(True)
        v.addWidget(intro)
        self.check_lbl: dict[str, QLabel] = {}

        def row(key, title, buttons):
            g = QGroupBox(title)
            h = QHBoxLayout(g)
            for text, fn in buttons:
                b = QPushButton(text)
                b.setStyleSheet(BIG)
                b.clicked.connect(fn)
                h.addWidget(b)
            h.addStretch(1)
            lbl = QLabel("–")
            lbl.setMinimumWidth(260)
            lbl.setWordWrap(True)
            h.addWidget(lbl)
            self.check_lbl[key] = lbl
            v.addWidget(g)

        row("conn", "1. 연결 · 각도 읽기", [("다시 읽기", self.check_read)])
        row("grip", "2. 그리퍼", [("열기", lambda: self.check_gripper("open")),
                                ("닫기", lambda: self.check_gripper("close"))])
        g = QGroupBox(f"3. 관절 하나씩 조금 ({WIGGLE_DEG:g}°) 갔다 오기")
        h = QHBoxLayout(g)
        for i, name in enumerate(JOINTS):
            b = QPushButton(name)
            b.setStyleSheet(BIG)
            b.clicked.connect(lambda _=False, j=i: self.wiggle(j))
            h.addWidget(b)
        h.addStretch(1)
        self.check_lbl["wiggle"] = QLabel("–")
        self.check_lbl["wiggle"].setMinimumWidth(260)
        self.check_lbl["wiggle"].setWordWrap(True)
        h.addWidget(self.check_lbl["wiggle"])
        v.addWidget(g)
        row("home", f"4. '{HOME_POSE}' 로 가기", [(f"{HOME_POSE}로", self.go_home)])
        row("hand", "5. 손으로 자세 잡기 (서보 힘 빼기)", [("힘 빼기", self.release), ("힘 주기", self.focus)])
        row("cap", "6. 속도 상한 (실제 로봇 처음 연결)", [("처음 실행 제한 해제", self.release_cap)])
        v.addStretch(1)
        return w

    def _build_jog_tab(self) -> QWidget:
        w = QWidget()
        v = QVBoxLayout(w)
        hs = QHBoxLayout()
        hs.addWidget(QLabel("한 번에"))
        self.step_group = QButtonGroup(self)
        self._steps = self.cfg["jog"]["steps_deg"]
        for k, s in enumerate(self._steps):
            rb = QRadioButton(f"{s:g}°")
            rb.setChecked(s == self.cfg["jog"]["default_step_deg"])
            self.step_group.addButton(rb, k)
            hs.addWidget(rb)
        hs.addStretch(1)
        v.addLayout(hs)
        grid = QGridLayout()
        self.lbl_limit = []
        for i, name in enumerate(JOINTS):
            n = QLabel(name)
            n.setFont(QFont("Malgun Gothic", 14, QFont.Weight.Bold))
            n.setFixedWidth(44)
            grid.addWidget(n, i, 0)
            bm, bp = QPushButton("◀  -"), QPushButton("+  ▶")
            for b, sgn in ((bm, -1), (bp, +1)):
                b.setStyleSheet(JOG)
                b.setAutoRepeat(True)          # 누르고 있으면 반복
                b.setAutoRepeatDelay(400)
                b.setAutoRepeatInterval(250)
                b.clicked.connect(lambda _=False, j=i + 1, s=sgn: self.jog(j, s))
            grid.addWidget(bm, i, 1)
            grid.addWidget(bp, i, 2)
            lim = QLabel("")
            grid.addWidget(lim, i, 3)
            self.lbl_limit.append(lim)
        grid.setColumnStretch(1, 1)
        grid.setColumnStretch(2, 1)
        v.addLayout(grid)
        hb = QHBoxLayout()
        for text, fn in [("그리퍼 열기", lambda: self._show(self.robot.gripper_open())),
                         ("그리퍼 닫기", lambda: self._show(self.robot.gripper_close())),
                         (f"{HOME_POSE}로", self.go_home)]:
            b = QPushButton(text)
            b.setStyleSheet(BIG)
            b.clicked.connect(fn)
            hb.addWidget(b)
        hb.addStretch(1)
        v.addLayout(hb)
        tip = QLabel("버튼을 누르고 있으면 계속 움직입니다. 원하는 자세가 되면 ③ 탭에서 '현재 자세 저장'.")
        tip.setWordWrap(True)
        v.addWidget(tip)
        v.addStretch(1)
        return w

    # =============== 로봇 만들기·연결 ===============
    def _want(self):
        """화면에서 고른 연결 대상: ('dry_run', None, None) 또는 ('socket', ip, port)"""
        if self.rb_dry.isChecked():
            return "dry_run", None, None
        return "socket", self.ed_ip.text().strip(), self.sp_port.value()

    def _use_robot(self, robot: SafeRobot):
        if self.seq_panel is not None:
            self.seq_panel.shutdown()
        self.robot = robot
        self.poses = PoseStore(resolve(self.cfg["files"]["poses"]), robot.limits)
        self.seqs = SequenceStore(resolve(self.cfg["files"]["sequences"]), self.poses)
        self.helper = SequenceRunner(self.cfg, robot, self.poses, self.seqs)   # 점검 동작의 도착 기다리기
        self.pose_panel = PosePanel(self, self.poses)
        self.seq_panel = SeqPanel(self, self.seqs)
        for idx, (wdg, title) in enumerate([(self.pose_panel, "③ 자세 저장·이동"), (self.seq_panel, "④ 동작 순서 실행")]):
            old = self.tabs.widget(2 + idx)
            self.tabs.removeTab(2 + idx)
            self.tabs.insertTab(2 + idx, wdg, title)
            old.deleteLater()
        for lim, (lo, hi) in zip(self.lbl_limit, robot.limits):
            lim.setText(f"한계 {lo:g} ~ {hi:g}°")
        self._shown_log = 0
        self.log.clear()

    def toggle_connect(self):
        if self._connecting:
            return
        if self.robot and self.robot.driver.is_connected():
            self.robot.disconnect()
            return
        kind, ip, port = self._want()
        if kind == "socket" and not ip:
            QMessageBox.warning(self, "IP 주소", "실제 로봇 Pi 의 IP 주소를 넣으세요.\n(Pi 화면 또는 공유기 관리 화면에서 확인)")
            return
        try:
            robot = SafeRobot(self.cfg, make_driver(self.cfg, kind, ip=ip, port=port))
        except ValueError as e:
            QMessageBox.warning(self, "설정 오류", str(e))
            return
        try:
            self._use_robot(robot)
        except ValueError as e:      # poses.yaml / sequences.yaml 형식 오류
            QMessageBox.critical(self, "파일 오류", str(e))
            return
        self._connecting = True
        self.btn_connect.setEnabled(False)
        self.lbl_big.setText(f"{robot.driver.name} 에 연결하는 중…")
        post = self._events.post

        def work():   # 실물은 접속에 몇 초 걸림 → 화면이 멈추지 않게
            result = robot.connect()
            if not post("connected", result, kind):
                robot.disconnect()  # 연결 대기 중 화면을 닫은 경우 자원을 회수

        threading.Thread(target=work, name="robot-connect", daemon=True).start()

    def _on_connected(self, res, kind: str):
        self._connecting = False
        self.btn_connect.setEnabled(True)
        if not res.ok:
            self.check_lbl["conn"].setText("× " + res.message)
            QMessageBox.warning(self, "연결 실패", res.message)
            return
        a = self.robot.current_angles()
        self.check_lbl["conn"].setText(f"● 각도 읽힘 {[round(x, 1) for x in a]}" if a else "각도 못 읽음")
        if kind == "socket":    # 다음에 다시 쓰도록 IP 저장
            try:
                ip, port = self.robot.driver.ip, self.robot.driver.port
                p = update_values({("driver", "ip"): ip, ("driver", "port"): port}, self.cfg_path)
                self.cfg["driver"]["socket"].update(ip=ip, port=port)
                self.robot.log(f"IP 저장: {ip}:{port} → {p.name}")
            except (OSError, ValueError) as e:
                self.robot.log(f"IP 저장 실패: {e}")
        self.refresh()

    # =============== 조작 ===============
    def speed(self) -> int:
        return self.sld_speed.value()

    def _speed_label(self):
        cap = self.robot.speed_cap() if self.robot else self.sld_speed.maximum()
        self.lbl_speed.setText(f"{self.sld_speed.value()} % (상한 {cap} %)")

    def _ready(self) -> bool:
        if self.robot is None:
            self.status("먼저 위에서 [연결]을 누르세요")
            return False
        if self._busy:
            self.status("점검 동작이 끝날 때까지 기다리세요 (멈추려면 Space)")
            return False
        return True

    def _show(self, res):
        if not res.ok:
            self.status(res.message)
        return res

    def status(self, msg: str, ms: int = 6000):
        self.statusBar().showMessage(msg, ms)

    def jog(self, joint: int, sign: int):
        if self._ready():
            step = float(self._steps[max(0, self.step_group.checkedId())])
            self._show(self.robot.jog(joint, sign * step, self.speed()))

    # PosePanel / SeqPanel 이 부르는 것
    def set_inputs(self, angles):
        self.status(f"각도 {[round(a, 1) for a in angles]} — 이 화면에서는 [이 자세로 이동]을 쓰세요")

    def on_poses_changed(self):
        if self.seq_panel:
            self.seq_panel.refresh()

    def move_with_confirm(self, target, why="이동"):
        res = self.robot.move_angles(target, self.speed(), why=why)
        if res.needs_confirm:
            ans = QMessageBox.question(self, "큰 이동 확인", res.message + "\n\n주변에 사람·물건이 없는지 확인하세요.")
            if ans == QMessageBox.StandardButton.Yes:
                res = self.robot.move_angles(target, self.speed(), confirmed=True, why=why)
        return self._show(res)

    # ---- 처음 점검 ----
    def check_read(self):
        if not self._ready():
            return
        a = self.robot.current_angles()
        c = self.robot.current_coords()
        self.check_lbl["conn"].setText(f"● 각도 {[round(x, 1) for x in a]}" + (f"\n좌표 {[round(x, 1) for x in c[:3]]} mm" if c else "")
                                       if a else "× 각도를 읽지 못했습니다 (연결 확인)")

    def _run_check(self, key: str, fn):
        """점검 동작을 다른 스레드에서 (도착까지 기다리는 동안 화면·정지 버튼이 살아 있게)"""
        if not self._ready():
            return
        self._busy = True
        self.check_lbl[key].setText("움직이는 중…")
        post = self._events.post

        def work():
            try:
                msg = fn()
            except Exception as e:          # 화면이 죽지 않게
                msg = f"× 오류: {e}"
            post("check", key, msg)

        threading.Thread(target=work, name=f"check-{key}", daemon=True).start()

    def _on_check(self, key: str, msg: str):
        self._busy = False
        self.check_lbl[key].setText(msg)
        if msg.startswith("×"):
            self.status(msg[1:].strip())

    def check_gripper(self, which: str):
        if not self._ready():
            return
        value = self.robot.grip_open if which == "open" else self.robot.grip_close
        robot, helper = self.robot, self.helper

        def fn():
            r = robot.set_gripper(value)
            if not r.ok:
                return "× " + r.message
            err = helper._wait_gripper(value)
            g = robot.gripper_value()
            word = "열기" if which == "open" else "닫기"
            if err:
                return f"× {word}: {err} (현재 값 {g})"
            return f"● {word} 끝 · 현재 값 {g} (목표 {value})"
        self._run_check("grip", fn)

    def wiggle(self, j: int):
        if not self._ready():
            return
        robot, helper, speed = self.robot, self.helper, self.speed()

        def fn():
            a = robot.current_angles()
            if not a:
                return "× 현재 각도를 읽지 못했습니다"
            lo, hi = robot.limits[j]
            d = WIGGLE_DEG if a[j] + WIGGLE_DEG <= hi else -WIGGLE_DEG
            if not lo <= a[j] + d <= hi:
                return f"× {JOINTS[j]} 가 한계 근처라 움직이지 않음"
            there = list(a)
            there[j] += d
            for target, why in ((there, f"점검 {JOINTS[j]} {d:+g}°"), (a, f"점검 {JOINTS[j]} 제자리")):
                r = robot.move_angles(target, speed, confirmed=True, why=why)
                if not r.ok:
                    return "× " + r.message
                err = helper._wait_arrive(target)
                if err:
                    return f"× {JOINTS[j]}: {err}"
            return f"● {JOINTS[j]} {d:+g}° 갔다 옴 — 실제로 그 관절만 움직였는지 눈으로 확인"
        self._run_check("wiggle", fn)

    def go_home(self):
        if not self._ready():
            return
        if HOME_POSE not in self.poses:
            self.check_lbl["home"].setText(f"× '{HOME_POSE}' 자세가 없습니다 (③ 탭에서 저장)")
            return
        p = self.poses.get(HOME_POSE)
        if self.robot.driver.kind != "dry_run" and p.source != "real":
            self.check_lbl["home"].setText(f"× '{HOME_POSE}' 는 가상 로봇에서 만든 예시라 실물에서 움직이지 않습니다.\n"
                                           f"② 탭으로 자세를 잡고 ③ 탭에서 같은 이름으로 덮어쓰세요")
            return
        res = self.move_with_confirm(p.angles, f"자세 {HOME_POSE}")
        if res.ok:
            helper = self.helper
            self._run_check("home", lambda: (lambda e: f"× {e}" if e else f"● '{HOME_POSE}' 도착")(
                helper._wait_arrive(p.angles)))
        else:
            self.check_lbl["home"].setText("× " + res.message if res.message else "취소")

    def release(self):
        if not self._ready():
            return
        if QMessageBox.question(self, "서보 힘 빼기", "모든 관절의 힘이 빠져 팔이 처질 수 있습니다.\n"
                                                    "한 손으로 팔을 받친 상태인가요?") != QMessageBox.StandardButton.Yes:
            return
        r = self._show(self.robot.release_servos())
        self.check_lbl["hand"].setText("● 힘 빠짐 — 손으로 자세를 잡고 [힘 주기]" if r.ok else "× " + r.message)

    def focus(self):
        if not self._ready():
            return
        r = self._show(self.robot.focus_servos())
        a = self.robot.current_angles()
        self.check_lbl["hand"].setText(f"● 힘 줌 · 각도 {[round(x, 1) for x in a]}" if r.ok and a else
                                       ("● 힘 줌" if r.ok else "× " + r.message))

    def release_cap(self):
        if self.robot is None:
            return
        if self.robot.driver.kind == "dry_run":
            self.check_lbl["cap"].setText("가상 로봇은 처음부터 상한 " f"{self.robot.speed_cap()} %")
            return
        if not self.robot.first_run:
            self.check_lbl["cap"].setText(f"이미 해제됨 · 상한 {self.robot.speed_cap()} %")
            return
        if QMessageBox.question(self, "속도 제한 해제", "1~5번 점검이 모두 정상이었나요?\n"
                                f"해제하면 상한이 {self.robot.max_pct} % 로 올라갑니다.") == QMessageBox.StandardButton.Yes:
            self.robot.release_first_run_cap()
            self.check_lbl["cap"].setText(f"● 해제 · 상한 {self.robot.speed_cap()} %")

    def estop(self):
        if self.robot is None:
            return
        if self.seq_panel:
            self.seq_panel.runner.stop()     # 시퀀스 중단 + 정지 잠금
        else:
            self.robot.estop()

    def reset_estop(self):
        if self.robot:
            self.robot.reset_estop()

    # =============== 화면 갱신 ===============
    def _poll_events(self):
        self._events.drain(self._on_worker_event)
        self.refresh()

    def _on_worker_event(self, kind: str, *args):
        if kind == "connected":
            self._on_connected(*args)
        elif kind == "check":
            self._on_check(*args)

    def refresh(self):
        r = self.robot
        connected_ui = bool(r and r.driver.is_connected())
        self.btn_connect.setText("끊기" if connected_ui else "연결")
        for wdg in (self.rb_dry, self.rb_real, self.ed_ip, self.sp_port):
            wdg.setEnabled(not connected_ui and not self._connecting)
        if r is None:
            return
        s = r.snapshot()
        if s.angles:
            for la, a in zip(self.lbl_angle, s.angles):
                la.setText(f"{a:.1f}")
        extra = f"그리퍼 {s.gripper if s.gripper is not None else '–'}"
        if s.coords:
            x, y, z = s.coords[:3]
            extra += f"    손끝 X {x:.0f}  Y {y:.0f}  Z {z:.0f} mm"
        self.lbl_extra.setText(extra)
        if self.sld_speed.maximum() != s.speed_cap:
            self.sld_speed.setMaximum(s.speed_cap)
        self._speed_label()

        if self._connecting:
            text, bg = self.lbl_big.text(), "#fef7e0"
        elif s.estop:
            text, bg = "■ 정지 잠금 — 주변을 확인하고 [정지 해제]를 누르세요", "#fce8e6"
        elif s.lost:
            text, bg = "■ 연결 끊김 — 케이블·전원·네트워크를 확인하고 [연결]을 다시 누르세요", "#fce8e6"
        elif s.connected:
            if r.driver.kind == "dry_run":
                text, bg = "● 가상 로봇 연결됨 — 마음껏 눌러 보세요 (실제 로봇은 안 움직임)", "#e8f0fe"
            else:
                cap = f" · 속도 상한 {s.speed_cap} %" + (" (처음 실행 제한)" if r.first_run else "")
                text, bg = f"● {r.driver.name} 연결됨{cap}", "#e6f4ea"
            if s.released:
                text += "  · 서보 힘 빠짐"
            elif s.moving or self._busy:
                text += "  · 움직이는 중"
        else:
            text, bg = "연결 안 됨 — 위에서 로봇을 고르고 [연결]", "#f1f3f4"
        self.lbl_big.setText(text)
        self.lbl_big.setStyleSheet(f"padding:6px 10px;border-radius:6px;background:{bg};")
        self.btn_reset.setEnabled(s.estop)
        status = "■ 정지 잠금" if s.estop else ("■ 연결 끊김" if s.lost else ("서보 힘 빠짐" if s.released else ""))
        self.arm.set_state(s.angles, s.gripper, status)
        for n, line in s.log:
            if n > self._shown_log:
                self.log.insertItem(0, line)
                self._shown_log = n
        while self.log.count() > 300:
            self.log.takeItem(self.log.count() - 1)

    def closeEvent(self, e):
        self.timer.stop()
        self._events.close()
        if self.seq_panel is not None:
            self.seq_panel.shutdown()
        QApplication.instance().removeEventFilter(self.key_filter)
        try:
            if self.robot and self.robot.driver.is_connected():
                self.robot.disconnect()
        finally:
            super().closeEvent(e)


def main(argv=None) -> int:
    for s in (sys.stdout, sys.stderr):
        try:
            s.reconfigure(encoding="utf-8")
        except Exception:
            pass
    app = QApplication.instance() or QApplication(sys.argv if argv is None else argv)
    app.setFont(QFont("Malgun Gothic", 10))
    try:
        cfg = load_config()
    except (FileNotFoundError, ValueError) as e:
        QMessageBox.critical(None, "설정 오류", str(e))
        return 2
    w = EasyWindow(cfg)
    w.show()
    if os.environ.get("ROBOT_UI_SMOKE"):
        QTimer.singleShot(int(os.environ["ROBOT_UI_SMOKE"]), w.close)
    return app.exec()


if __name__ == "__main__":
    sys.exit(main())
