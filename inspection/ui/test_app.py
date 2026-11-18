"""카메라 시험 프로그램 — 실물 스티커가 잘 인식되는지 한 화면에서 확인.

- 입력: 카메라 번호 / 사진 파일 / 합성 원판(실물 없이 연습)
- 실시간 판정: 프레임마다 기준 마크 → 번호 → D1~D4 판정, 영상 위에 표시
- 화소 크기: [지금 재기] → [설정에 저장]
- 정답 비교: 읽은 번호로 정답표(wafer_v02.py SAMPLES)를 찾아 다이마다 맞음/틀림, 같은 결과가 3프레임 이어지면 '안정'
  [자동 기록] 켜면 안정된 결과를 원판마다 한 번씩 기록 → 표·정확도·CSV(results/카메라시험_날짜.csv)·사진(captures/카메라시험/)
- 판정 기준: 잡음 제거·최소 불량 넓이·잉크 차이 슬라이더 → 바로 적용, [설정에 저장]
- 단축키: Space 일시정지 · T 원판 들어옴 신호 · S 스크린샷 · Enter 지금 결과 기록 · Ctrl+Q 끝내기
"""
from __future__ import annotations

import csv
import json
import os
import threading
import time
from collections import deque
from datetime import datetime
from pathlib import Path

import cv2
import numpy as np
from PySide6.QtCore import QPointF, QRectF, Qt, QThread, QTimer, QUrl, Signal
from PySide6.QtGui import QAction, QColor, QDesktopServices, QFont, QFontMetricsF, QKeySequence, QPainter, QPen, QPolygonF
from PySide6.QtWidgets import (QApplication, QCheckBox, QComboBox, QDoubleSpinBox, QFileDialog, QFormLayout, QGridLayout,
                               QGroupBox, QHBoxLayout, QHeaderView, QLabel, QMainWindow, QMessageBox, QPushButton, QSlider,
                               QPlainTextEdit, QSpinBox, QTableWidget, QTableWidgetItem, QTabWidget, QVBoxLayout, QWidget)

from ..core.align import overlay_shapes
from ..core.geometry import STATE_LABELS
from ..core.pipeline import Inspector, debug_image
from ..output.writer import imwrite
from ..r3.audit import append_pass_audit
from ..r3.pass_aggregator import PassAggregator
from ..r3.triggers import TriggerIgnored, TriggeredPassController
from ..settings import CONFIG_DIR, config_path, load_config, resolve, update_values, with_overrides
from ..sim.samples import load_samples, truth_states
from ..sim.scene import Conditions, render_frame
from ..tools.measure_scale import measure
from .app import _np_to_qimage

GREEN, RED, ORANGE, GRAY = QColor("#1e8e3e"), QColor("#d93025"), QColor("#e37400"), QColor("#9aa0a6")
TRUTH = {no: truth_states(d) for no, d in load_samples()}
STABLE_N = 3


# ------------------------------------------------------------------ 입력

class Provider:
    """입력 하나 (카메라 / 사진 / 합성). read() → BGR 영상 또는 None"""
    name = ""

    def open(self): ...

    def read(self): ...

    def close(self): ...


class CameraProvider(Provider):
    def __init__(self, cfg, index):
        from ..sources.camera import CameraSource
        self.src = CameraSource(cfg, index=index)
        self.name = f"카메라 {index}번"

    def open(self):
        self.src.open()
        a = self.src.actual
        self.name += f" ({a.get('width')}×{a.get('height')})"

    def read(self):
        f = self.src.read()
        return None if f is None else f.image

    def close(self):
        self.src.close()


class ImageProvider(Provider):
    def __init__(self, path):
        self.path = Path(path)
        self.name = f"사진 {self.path.name}"
        self.img = None

    def open(self):
        self.img = cv2.imdecode(np.fromfile(str(self.path), np.uint8), cv2.IMREAD_COLOR)
        if self.img is None:
            raise RuntimeError(f"사진을 읽을 수 없습니다: {self.path}")

    def read(self):
        time.sleep(0.05)
        return self.img


class SynthProvider(Provider):
    """실물 없이 연습: 정답표 원판 하나를 합성 (조금씩 흔들림·잡음)"""

    def __init__(self, no, mm_per_px):
        self.no, self.mpp = no, mm_per_px
        self.defects = dict(load_samples())[no]
        self.name = f"합성 원판 {no:02d}번"
        self.k = 0

    def read(self):
        self.k += 1
        time.sleep(0.03)
        img, _ = render_frame(self.no, self.defects, Conditions(angle_deg=5 + (self.k % 5) * 0.3, mm_per_px=self.mpp,
                                                                noise_sigma=4, defocus_sigma_px=0.7, seed=self.k))
        return img


# ------------------------------------------------------------------ 판정 스레드

class JudgeWorker(QThread):
    result = Signal(object)
    failed = Signal(str)

    def __init__(self, cfg, view_width=1100):
        super().__init__()
        self._lock = threading.Lock()
        self.cfg = cfg
        self.inspector = Inspector(cfg)
        self.provider: Provider | None = None
        self.paused = False
        self.judge = True
        self._stop = False
        self.view_width = view_width
        self.last_frame = None
        self.last_res = None

    def set_cfg(self, cfg):
        ins = Inspector(cfg)
        with self._lock:
            self.cfg, self.inspector = cfg, ins

    def set_provider(self, p: Provider | None):
        with self._lock:
            old, self.provider = self.provider, p
        if old:
            old.close()

    def stop(self):
        self._stop = True

    def run(self):
        times = deque(maxlen=10)
        while not self._stop:
            with self._lock:
                p, ins, cfg = self.provider, self.inspector, self.cfg
            if p is None or self.paused:
                self.msleep(30)
                continue
            try:
                img = p.read()
            except Exception as e:  # noqa: BLE001
                self.failed.emit(f"영상 읽기 오류: {e}")
                self.msleep(500)
                continue
            if img is None:
                self.msleep(20)
                continue
            res = ins.inspect(img, keep_debug=True) if self.judge else None
            times.append(time.monotonic())
            s = min(1.0, self.view_width / img.shape[1])
            small = cv2.resize(img, (int(img.shape[1] * s), int(img.shape[0] * s)), interpolation=cv2.INTER_AREA)
            self.last_frame, self.last_res = img, res
            self.result.emit({
                "image": small, "scale": s, "full_shape": img.shape, "res": res,
                "shapes": overlay_shapes(res.fiducial) if res is not None and res.ok else None,
                "debug": debug_image(res) if res is not None and res.ok else None,
                "fps": (len(times) - 1) / max(times[-1] - times[0], 1e-3) if len(times) > 1 else 0.0,
                "mpp": cfg["camera"]["mm_per_px"],
            })
        with self._lock:
            if self.provider:
                self.provider.close()


# ------------------------------------------------------------------ 영상 표시

class LiveView(QWidget):
    def __init__(self):
        super().__init__()
        self.setMinimumSize(640, 420)
        self.qimg = None
        self.p = {}
        self.banner = ""

    def show_frame(self, p):
        self.qimg = _np_to_qimage(p["image"])
        self.p = p
        self.update()

    def paintEvent(self, _):
        qp = QPainter(self)
        qp.setRenderHint(QPainter.RenderHint.Antialiasing)
        qp.fillRect(self.rect(), QColor("#202124"))
        if self.qimg is None:
            qp.setPen(QColor("white"))
            qp.setFont(QFont("Malgun Gothic", 13))
            qp.drawText(self.rect(), Qt.AlignmentFlag.AlignCenter, "위에서 입력을 고르고 [시작]을 누르세요")
            return
        iw, ih = self.qimg.width(), self.qimg.height()
        k = min(self.width() / iw, self.height() / ih)
        ox, oy = (self.width() - iw * k) / 2, (self.height() - ih * k) / 2
        qp.drawImage(QRectF(ox, oy, iw * k, ih * k), self.qimg)
        s = k * self.p["scale"]

        def P(x, y):
            return QPointF(ox + x * s, oy + y * s)

        H, W = self.p["full_shape"][:2]
        qp.setPen(QPen(QColor(255, 214, 0, 140), 1, Qt.PenStyle.DashLine))
        qp.drawLine(P(W / 2, 0), P(W / 2, H))
        qp.drawLine(P(0, H / 2), P(W, H / 2))
        res, sh = self.p.get("res"), self.p.get("shapes")
        if sh:
            truth = TRUTH.get(res.disc_no)
            qp.setPen(QPen(QColor("#fdd663"), 2))
            qp.setBrush(Qt.BrushStyle.NoBrush)
            qp.drawPolygon(QPolygonF([P(*q) for q in sh["sticker"]]))
            font = QFont("Malgun Gothic", 10, QFont.Weight.Bold)
            qp.setFont(font)
            for d in res.dies:
                quad = sh["dies"][d.id]
                c = GREEN if d.state == "OK" else RED
                fill = QColor(c)
                fill.setAlpha(60)
                qp.setPen(QPen(c, 2))
                qp.setBrush(fill)
                qp.drawPolygon(QPolygonF([P(*q) for q in quad]))
                cx, cy = sum(q[0] for q in quad) / 4, sum(q[1] for q in quad) / 4
                mark = ""
                if truth:
                    mark = " · 맞음" if truth[d.id] == d.state else f" · 틀림(정답 {STATE_LABELS[truth[d.id]]})"
                txt = f"D{d.id} {d.label}{mark}"
                br = QFontMetricsF(font).boundingRect(txt)
                r = QRectF(P(cx, cy).x() - br.width() / 2 - 4, P(cx, cy).y() - br.height() / 2, br.width() + 8, br.height() + 2)
                qp.fillRect(r, QColor(0, 0, 0, 170))
                qp.setPen(QColor("white"))
                qp.drawText(r, Qt.AlignmentFlag.AlignCenter, txt)
            qp.setBrush(QColor("#00e5ff"))
            qp.setPen(Qt.PenStyle.NoPen)
            for x, y in sh["fiducials"]:
                qp.drawEllipse(P(x, y), 4, 4)
        if self.banner:
            qp.setFont(QFont("Malgun Gothic", 13, QFont.Weight.Bold))
            r = QRectF(ox, oy, iw * k, 32)
            qp.fillRect(r, QColor("#1a73e8"))
            qp.setPen(QColor("white"))
            qp.drawText(r, Qt.AlignmentFlag.AlignCenter, self.banner)


# ------------------------------------------------------------------ 메인 창

class TestWindow(QMainWindow):
    SLIDERS = [  # (설정 키, 이름, 최소, 최대, 단계, 소수 자리, 설명)
        ("open_px", "잡음 제거 (px)", 1, 15, 1, 0, "크게 = 가장자리 번짐 무시 (정상을 불량으로 볼 때 올림). 너무 크면 작은 불량을 놓침"),
        ("min_defect_area_mm2", "최소 불량 넓이 (mm²)", 0.02, 0.60, 0.01, 2, "이보다 작은 차이는 불량 아님. 불량을 놓치면 내림"),
        ("diff_threshold", "잉크 차이 기준 (0~1)", 0.15, 0.80, 0.05, 2, "밝기 차이가 이보다 커야 차이로 봄. 흐리거나 반사가 심하면 올림"),
    ]

    def __init__(self, cfg: dict, save_path: Path | None = None):
        super().__init__()
        self.cfg = cfg
        self.save_path = Path(save_path) if save_path else CONFIG_DIR / "inspection.yaml"
        self.setWindowTitle("다이 검사 — 카메라 시험 프로그램")
        self.resize(1700, 980)
        self.history = deque(maxlen=STABLE_N)
        r3 = cfg.get("r3", {})
        self.pass_aggregator = PassAggregator(
            frames_per_pass=r3.get("frames_per_pass", 7),
            min_consensus_frames=r3.get("min_consensus_frames", 3),
            max_selected_frames=r3.get("max_selected_frames", 5),
            min_frame_quality=r3.get("min_frame_quality", 0.35),
            id_threshold=cfg["disc_id"].get("threshold", 0.6),
        )
        self.pass_controller = TriggeredPassController(
            self.pass_aggregator,
            debounce_ms=r3.get("trigger_debounce_ms", 150),
            sensor_to_camera_mm=r3.get("sensor_to_camera_mm", 0.0),
            belt_speed_mm_s=r3.get("belt_speed_mm_s", cfg.get("sim", {}).get("belt_speed_mm_s", 50.0)),
        )
        self.records: dict = {}          # 원판 번호 → 마지막 기록
        self.last_key = None
        self.last_p = None

        central = QWidget()
        root = QVBoxLayout(central)
        # ---- 입력 줄 ----
        top = QHBoxLayout()
        top.addWidget(QLabel("입력"))
        self.cmb_src = QComboBox()
        for i in range(5):
            self.cmb_src.addItem(f"카메라 {i}번", ("camera", i))
        self.cmb_src.addItem("사진 파일…", ("image", None))
        for no, _ in load_samples():
            self.cmb_src.addItem(f"합성 원판 {no:02d}번 (연습)", ("synth", no))
        self.cmb_src.setCurrentIndex(int(cfg["camera"].get("index", 0)))
        top.addWidget(self.cmb_src)
        self.btn_start = QPushButton("시작")
        self.btn_start.clicked.connect(self.start)
        top.addWidget(self.btn_start)
        self.chk_judge = QCheckBox("실시간 판정")
        self.chk_judge.setChecked(True)
        self.chk_judge.toggled.connect(lambda v: setattr(self.worker, "judge", v))
        top.addWidget(self.chk_judge)
        self.btn_pause = QPushButton("일시정지 (Space)")
        self.btn_pause.clicked.connect(self.toggle_pause)
        top.addWidget(self.btn_pause)
        self.btn_entry = QPushButton("원판 들어옴 (T)")
        self.btn_entry.clicked.connect(self.simulate_entry)
        top.addWidget(self.btn_entry)
        self.lbl_pass = QLabel("원판 진입 신호 대기")
        top.addWidget(self.lbl_pass)
        top.addStretch(1)
        self.lbl_src = QLabel("")
        top.addWidget(self.lbl_src)
        root.addLayout(top)

        body = QHBoxLayout()
        root.addLayout(body, 1)
        self.view = LiveView()
        body.addWidget(self.view, 1)

        side = QVBoxLayout()
        body.addLayout(side, 0)
        side_w = 470

        # ---- 판정 결과 ----
        g1 = QGroupBox("지금 판정")
        g1.setFixedWidth(side_w)
        l1 = QVBoxLayout(g1)
        self.lbl_big = QLabel("–")
        self.lbl_big.setFont(QFont("Malgun Gothic", 18, QFont.Weight.Bold))
        self.lbl_big.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.lbl_big.setMinimumHeight(44)
        l1.addWidget(self.lbl_big)
        grid = QGridLayout()
        self.cells = {}
        for d, (r, c) in {1: (0, 0), 2: (0, 1), 4: (1, 0), 3: (1, 1)}.items():
            lab = QLabel(f"D{d}")
            lab.setAlignment(Qt.AlignmentFlag.AlignCenter)
            lab.setMinimumHeight(46)
            lab.setFont(QFont("Malgun Gothic", 10, QFont.Weight.Bold))
            grid.addWidget(lab, r, c)
            self.cells[d] = lab
        l1.addLayout(grid)
        self.lbl_info = QLabel("")
        self.lbl_info.setWordWrap(True)
        l1.addWidget(self.lbl_info)
        self.lbl_debug = QLabel()
        self.lbl_debug.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.lbl_debug.setMinimumHeight(150)
        self.lbl_debug.setToolTip("왼쪽: 펴진 스티커 / 오른쪽: 다이별 차이 (빨강 = 잉크 빠짐, 파랑 = 잉크 추가)")
        l1.addWidget(self.lbl_debug)
        side.addWidget(g1)

        tabs = QTabWidget()
        tabs.setFixedWidth(side_w)
        side.addWidget(tabs, 1)

        # ---- 탭: 정답 비교·기록 ----
        t_rec = QWidget()
        lr = QVBoxLayout(t_rec)
        row = QHBoxLayout()
        self.chk_auto = QCheckBox("자동 기록 (안정된 결과를 원판마다 한 번)")
        self.chk_auto.setChecked(True)
        row.addWidget(self.chk_auto)
        b_rec = QPushButton("지금 기록 (Enter)")
        b_rec.clicked.connect(lambda: self.record(force=True))
        row.addWidget(b_rec)
        lr.addLayout(row)
        self.lbl_score = QLabel("기록 0장")
        self.lbl_score.setFont(QFont("Malgun Gothic", 11, QFont.Weight.Bold))
        lr.addWidget(self.lbl_score)
        self.table = QTableWidget(0, 4)
        self.table.setHorizontalHeaderLabels(["원판", "판정", "정답과", "시각"])
        self.table.verticalHeader().setVisible(False)
        self.table.setEditTriggers(QTableWidget.EditTrigger.NoEditTriggers)
        self.table.setFocusPolicy(Qt.FocusPolicy.NoFocus)
        self.table.horizontalHeader().setSectionResizeMode(1, QHeaderView.ResizeMode.Stretch)
        lr.addWidget(self.table, 1)
        row2 = QHBoxLayout()
        b_clear = QPushButton("기록 지우기")
        b_clear.clicked.connect(self.clear_records)
        b_open = QPushButton("결과 폴더 열기")
        b_open.clicked.connect(lambda: QDesktopServices.openUrl(QUrl.fromLocalFile(str(self._dir("results_dir")))))
        row2.addWidget(b_clear)
        row2.addWidget(b_open)
        lr.addLayout(row2)
        tabs.addTab(t_rec, "정답 비교·기록")

        # ---- 탭: 화소 크기 ----
        t_sc = QWidget()
        ls = QVBoxLayout(t_sc)
        ls.addWidget(QLabel("카메라 높이·줌을 바꾸면 다시 재세요. 스티커 전체가 화면에 보이게 놓고 [지금 재기]."))
        self.lbl_mpp = QLabel("")
        self.lbl_mpp.setFont(QFont("Malgun Gothic", 12, QFont.Weight.Bold))
        ls.addWidget(self.lbl_mpp)
        rs = QHBoxLayout()
        b_meas = QPushButton("지금 재기")
        b_meas.clicked.connect(self.measure_scale)
        self.btn_save_mpp = QPushButton("설정에 저장")
        self.btn_save_mpp.setEnabled(False)
        self.btn_save_mpp.clicked.connect(self.save_scale)
        rs.addWidget(b_meas)
        rs.addWidget(self.btn_save_mpp)
        ls.addLayout(rs)
        self.lbl_meas = QLabel("")
        self.lbl_meas.setWordWrap(True)
        ls.addWidget(self.lbl_meas)
        ls.addStretch(1)
        tabs.addTab(t_sc, "화소 크기")
        self._measured = None

        # ---- 탭: 판정 기준 ----
        t_th = QWidget()
        lt = QVBoxLayout(t_th)
        lt.addWidget(QLabel("슬라이더를 움직이면 바로 적용됩니다 (저장 전까지는 이 창에서만)."))
        form = QFormLayout()
        self.sliders = {}
        for key, name, lo, hi, step, dec, tip in self.SLIDERS:
            sp = QDoubleSpinBox() if dec else QSpinBox()
            sp.setRange(lo, hi)
            sp.setSingleStep(step)
            if dec:
                sp.setDecimals(dec)
            sp.setValue(cfg["judge"][key])
            sl = QSlider(Qt.Orientation.Horizontal)
            n = round((hi - lo) / step)
            sl.setRange(0, n)
            sl.setValue(round((cfg["judge"][key] - lo) / step))
            sl.valueChanged.connect(lambda v, sp=sp, lo=lo, step=step: sp.setValue(lo + v * step))
            sp.valueChanged.connect(lambda v, sl=sl, lo=lo, step=step: (sl.blockSignals(True), sl.setValue(round((v - lo) / step)),
                                                                         sl.blockSignals(False), self.apply_params()))
            w = QWidget()
            h = QHBoxLayout(w)
            h.setContentsMargins(0, 0, 0, 0)
            h.addWidget(sl, 1)
            h.addWidget(sp)
            form.addRow(name, w)
            tl = QLabel(tip)
            tl.setWordWrap(True)
            tl.setStyleSheet("color:#5f6368;")
            form.addRow("", tl)
            self.sliders[key] = sp
        lt.addLayout(form)
        rb = QHBoxLayout()
        b_def = QPushButton("예시 설정값으로")
        b_def.clicked.connect(self.reset_params)
        b_save = QPushButton("설정에 저장")
        b_save.clicked.connect(self.save_params)
        rb.addWidget(b_def)
        rb.addWidget(b_save)
        lt.addLayout(rb)
        lt.addStretch(1)
        tabs.addTab(t_th, "판정 기준")

        # ---- 탭: R3 가상 광센서 ----
        t_r3 = QWidget()
        lr3 = QVBoxLayout(t_r3)
        lr3.addWidget(QLabel("광센서가 아직 없을 때 [원판 들어옴 (T)] 버튼을 누르세요.\n"
                             "IR/PLC가 연결되면 같은 시작 함수를 센서 신호가 호출합니다.\n"
                             "여러 프레임 중 품질 좋은 최대 5장만 골라, 3프레임 이상 합의한 최종 JSON 한 건을 만듭니다."))
        self.lbl_r3 = QLabel("아직 가상 신호가 없습니다.")
        self.lbl_r3.setWordWrap(True)
        lr3.addWidget(self.lbl_r3)
        self.txt_r3 = QPlainTextEdit()
        self.txt_r3.setReadOnly(True)
        self.txt_r3.setPlaceholderText("최종 MQTT 전송 예정 JSON이 여기에 표시됩니다.")
        lr3.addWidget(self.txt_r3, 1)
        tabs.addTab(t_r3, "R3 센서 신호")

        self.setCentralWidget(central)
        tb = self.addToolBar("조작")
        tb.setMovable(False)
        for text, key, fn in (("스크린샷 (S)", "S", self.screenshot), ("원본 사진 저장", None, self.save_frame),
                              ("끝내기 (Ctrl+Q)", "Ctrl+Q", self.close)):
            a = QAction(text, self)
            if key:
                a.setShortcut(QKeySequence(key))
            a.triggered.connect(fn)
            tb.addAction(a)
        for key, fn in (("Space", self.toggle_pause), ("T", self.simulate_entry),
                        ("Return", lambda: self.record(force=True)), ("Enter", lambda: self.record(force=True))):
            a = QAction(self)
            a.setShortcut(QKeySequence(key))
            a.setShortcutContext(Qt.ShortcutContext.ApplicationShortcut)
            a.triggered.connect(fn)
            self.addAction(a)
        self.lbl_status = QLabel("")
        self.statusBar().addWidget(self.lbl_status, 1)
        self._show_mpp()

        self.worker = JudgeWorker(cfg)
        self.worker.result.connect(self.on_result)
        self.worker.failed.connect(lambda m: self.statusBar().showMessage(m, 5000))
        self.worker.start()

    # ---------- 입력 ----------
    def start(self):
        kind, arg = self.cmb_src.currentData()
        try:
            if kind == "camera":
                p = CameraProvider(self.cfg, arg)
            elif kind == "image":
                path, _ = QFileDialog.getOpenFileName(self, "사진 열기", str(resolve(".")), "사진 (*.png *.jpg *.jpeg *.bmp *.tif)")
                if not path:
                    return
                p = ImageProvider(path)
            else:
                p = SynthProvider(arg, self.cfg["camera"]["mm_per_px"])
            p.open()
        except Exception as e:  # noqa: BLE001
            QMessageBox.warning(self, "입력을 열 수 없음", str(e))
            return
        self.history.clear()
        self.worker.set_provider(p)
        self.lbl_src.setText(p.name)
        self.btn_start.setText("다시 시작")

    def toggle_pause(self):
        self.worker.paused = not self.worker.paused
        self.view.banner = "일시정지 — Space 재개" if self.worker.paused else ""
        self.btn_pause.setText("재개 (Space)" if self.worker.paused else "일시정지 (Space)")
        self.view.update()

    def simulate_entry(self):
        """광센서/PLC의 '원판 들어옴' 펄스를 버튼으로 흉내 낸다."""
        if self.worker.provider is None:
            self.statusBar().showMessage("먼저 카메라를 [시작]하세요", 3000)
            return
        try:
            opened = self.pass_controller.trigger(source="virtual", trigger_id=f"ui-{time.monotonic_ns()}")
        except TriggerIgnored as e:
            self.statusBar().showMessage(str(e), 3000)
            return
        self.btn_entry.setEnabled(False)
        if opened.capture_delay_s:
            self.lbl_pass.setText(f"센서 신호 수신 {opened.inspection_id} · 카메라 위치까지 {opened.capture_delay_s:.2f}초 대기")
        else:
            self.lbl_pass.setText(f"검사 중 {opened.inspection_id} · 0/{self.pass_aggregator.frames_per_pass} 프레임")
        self.lbl_r3.setText("원판 진입 신호 수신 — 프레임 품질 선별·수집 중")

    def _collect_pass_frame(self, res):
        event = self.pass_controller.add_frame(res)
        if event is None:
            if self.pass_controller.waiting_for_camera:
                self.lbl_pass.setText(f"센서 신호 수신 · 카메라 위치까지 {self.pass_controller.wait_remaining_s:.2f}초 대기")
                return
            seen, total = self.pass_aggregator.progress
            self.lbl_pass.setText(f"검사 중 {self.pass_aggregator.inspection_id} · {seen}/{total} 프레임")
            return
        self.btn_entry.setEnabled(True)
        text = json.dumps(event, ensure_ascii=False, indent=2)
        self.txt_r3.setPlainText(text)
        summary = (self.pass_aggregator.last_audit or {}).get("frameSummary", {})
        self.lbl_r3.setText(f"최종 이벤트 확정: {event['type']} · {event.get('discNo', '?')}번 · {event['verdict']}"
                            f" · {summary.get('selected', 0)}/{summary.get('received', 0)} 프레임 선별")
        self.lbl_pass.setText("원판 진입 신호 대기")
        p = self._dir("results_dir") / f"r3_pass_events_{datetime.now():%Y%m%d}.jsonl"
        with open(p, "a", encoding="utf-8") as f:
            f.write(json.dumps(event, ensure_ascii=False) + "\n")
        audit_path = append_pass_audit(self._dir("results_dir"), self.pass_aggregator.last_audit or {})
        self.statusBar().showMessage(f"R3 최종 JSON: {p.name} · 프레임 근거: {audit_path.name}", 5000)

    # ---------- 결과 ----------
    def on_result(self, p):
        self.last_p = p
        self.view.show_frame(p)
        res = p["res"]
        self.lbl_status.setText(f"{self.lbl_src.text()} · {p['fps']:.1f} 장/초 · 화소 {p['mpp']} mm/px · 설정 파일 "
                                f"{self.save_path.name}")
        if res is None:
            self.lbl_big.setText("판정 꺼짐")
            return
        if not res.ok:
            self.history.append(None)
            if self.pass_controller.active:
                self._collect_pass_frame(res)
            self.lbl_big.setText("기준 마크를 못 찾음")
            self.lbl_big.setStyleSheet(f"background:{ORANGE.name()};color:white;border-radius:6px;")
            for d, c in self.cells.items():
                c.setText(f"D{d}\n–")
                c.setStyleSheet("background:#e8eaed;color:#5f6368;border-radius:6px;")
            self.lbl_info.setText("스티커 전체가 보이는지 · 초점 · 반사 · [화소 크기] 탭에서 다시 재기")
            return
        truth = TRUTH.get(res.disc_no)
        key = (res.disc_no, tuple(d.state for d in res.dies))
        self.history.append(key)
        stable = len(self.history) == STABLE_N and len(set(self.history)) == 1
        no = f"{res.disc_no:02d}번" if res.disc_no is not None else "번호 ?"
        ok_all = truth is not None and all(truth[d.id] == d.state for d in res.dies)
        verdict = "" if truth is None else (" · 정답과 같음" if ok_all else " · 정답과 다름")
        self.lbl_big.setText(f"{no} {'정상' if res.result == 'OK' else '불량'}{verdict}" + ("" if stable else " …"))
        col = GRAY if truth is None else (GREEN if ok_all else RED)
        self.lbl_big.setStyleSheet(f"background:{col.name()};color:white;border-radius:6px;")
        for d in res.dies:
            t = truth[d.id] if truth else None
            good = t is None or t == d.state
            extra = "" if t is None or good else f"\n(정답 {STATE_LABELS[t]})"
            self.cells[d.id].setText(f"D{d.id} {d.label}{extra}")
            bg = (GREEN if d.state == "OK" else RED) if good else ORANGE
            self.cells[d.id].setStyleSheet(f"background:{bg.name()};color:white;border-radius:6px;"
                                           + ("" if good else "border:3px solid black;"))
        self.lbl_info.setText(f"각도 {res.fiducial.angle_deg:+.1f}° · 잰 화소 {res.mm_per_px_measured:.4f} mm/px · "
                              f"처리 {res.proc_ms:.0f} ms · 점 코드 {''.join('1' if b > 0.5 else '0' for b in res.disc_id.bits)}"
                              + ("" if stable else " · 결과 안정 기다리는 중"))
        if p.get("debug") is not None:
            pm = _np_to_qimage(p["debug"])
            from PySide6.QtGui import QPixmap
            self.lbl_debug.setPixmap(QPixmap.fromImage(pm).scaledToWidth(440, Qt.TransformationMode.SmoothTransformation))
        if self.pass_controller.active:
            self._collect_pass_frame(res)
        if stable and self.chk_auto.isChecked() and res.disc_no is not None:
            if self.records.get(res.disc_no, {}).get("key") != key:
                self.record()

    def record(self, force=False):
        p = self.last_p
        if not p or p["res"] is None or not p["res"].ok:
            return self.statusBar().showMessage("기록할 판정 결과가 없습니다", 3000)
        res = p["res"]
        key = (res.disc_no, tuple(d.state for d in res.dies))
        truth = TRUTH.get(res.disc_no)
        ok = None if truth is None else all(truth[d.id] == d.state for d in res.dies)
        stamp = datetime.now()
        img_dir = self._dir("captures_dir") / "카메라시험" / f"{stamp:%Y-%m-%d}"
        name = f"{stamp:%H%M%S}_{res.disc_no if res.disc_no is not None else 'xx'}"
        if self.worker.last_frame is not None:
            imwrite(img_dir / f"{name}.png", self.worker.last_frame)
        if p.get("debug") is not None:
            imwrite(img_dir / f"{name}_debug.png", p["debug"])
        j = self.cfg["judge"]
        row = {
            "시각": stamp.isoformat(timespec="seconds"), "원판": res.disc_no if res.disc_no is not None else "",
            **{f"D{d.id}": d.label for d in res.dies},
            **{f"정답D{k}": STATE_LABELS[v] for k, v in (truth or {}).items()},
            "정답과_같음": "" if ok is None else ("O" if ok else "X"),
            "각도": round(res.fiducial.angle_deg, 2), "잰_mm_per_px": round(res.mm_per_px_measured, 5),
            "설정_mm_per_px": self.cfg["camera"]["mm_per_px"], "open_px": j["open_px"],
            "min_defect_area_mm2": j["min_defect_area_mm2"], "diff_threshold": j["diff_threshold"],
            "사진": str(img_dir / f"{name}.png"),
        }
        self._append_csv(row)
        self.records[res.disc_no] = {"key": key, "ok": ok, "row": row}
        self._refresh_table()
        self.statusBar().showMessage(f"기록: {row['원판']}번 {'정답과 같음' if ok else '정답과 다름' if ok is False else ''}", 3000)

    def _append_csv(self, row):
        p = self._dir("results_dir") / f"카메라시험_{datetime.now():%Y%m%d}.csv"
        cols = ["시각", "원판", "D1", "D2", "D3", "D4", "정답D1", "정답D2", "정답D3", "정답D4", "정답과_같음", "각도",
                "잰_mm_per_px", "설정_mm_per_px", "open_px", "min_defect_area_mm2", "diff_threshold", "사진"]
        new = not p.exists()
        with open(p, "a", newline="", encoding="utf-8-sig") as f:   # 엑셀에서 한글이 깨지지 않게 BOM
            w = csv.DictWriter(f, fieldnames=cols, extrasaction="ignore")
            if new:
                w.writeheader()
            w.writerow(row)
        self.csv_path = p

    def _refresh_table(self):
        self.table.setRowCount(0)
        for no in sorted(self.records, key=lambda x: (x is None, x)):
            r = self.records[no]
            i = self.table.rowCount()
            self.table.insertRow(i)
            row = r["row"]
            bad = ", ".join(f"D{k} {row[f'D{k}']}" for k in (1, 2, 3, 4) if row[f"D{k}"] != "정상") or "모두 정상"
            vals = [f"{no:02d}" if no is not None else "?", bad,
                    {True: "맞음", False: "틀림", None: "정답 없음"}[r["ok"]], row["시각"][11:]]
            for c, v in enumerate(vals):
                it = QTableWidgetItem(v)
                if c == 2:
                    it.setForeground(GREEN if r["ok"] else RED if r["ok"] is False else GRAY)
                self.table.setItem(i, c, it)
        n = len(self.records)
        good = sum(1 for r in self.records.values() if r["ok"])
        dies = sum(sum(1 for k in (1, 2, 3, 4) if r["row"].get(f"D{k}") == r["row"].get(f"정답D{k}"))
                   for r in self.records.values() if r["ok"] is not None)
        nd = 4 * sum(1 for r in self.records.values() if r["ok"] is not None)
        self.lbl_score.setText(f"기록 {n}장 · 원판 전부 맞음 {good}/{n}" + (f" · 다이 {dies}/{nd} ({100 * dies / nd:.0f} %)" if nd else ""))

    def clear_records(self):
        self.records.clear()
        self._refresh_table()

    # ---------- 화소 크기 ----------
    def _show_mpp(self):
        v = self.cfg["camera"]["mm_per_px"]
        self.lbl_mpp.setText(f"지금 설정: {v} mm/px  (스티커 25 mm = {25 / v:.0f} px)")

    def measure_scale(self):
        img = self.worker.last_frame
        if img is None:
            return self.lbl_meas.setText("먼저 입력을 [시작]하세요")
        fm, mpp = measure(img, self.cfg)
        if fm is None:
            self._measured = None
            self.btn_save_mpp.setEnabled(False)
            return self.lbl_meas.setText("실패: 기준 마크 3점을 찾지 못했습니다. 스티커 전체·초점·밝기·반사를 확인하세요")
        self._measured = mpp
        self.btn_save_mpp.setEnabled(True)
        old = self.cfg["camera"]["mm_per_px"]
        self.lbl_meas.setText(f"잰 값 {mpp:.4f} mm/px (고리↔점 21 mm = {21 / mpp:.0f} px)\n지금 설정과 {abs(mpp / old - 1) * 100:.1f} % 차이"
                              f" · 바로 적용됨 · 계속 쓰려면 [설정에 저장]")
        self.cfg = with_overrides(self.cfg, camera={"mm_per_px": round(mpp, 4)})
        self.worker.set_cfg(self.cfg)
        self._show_mpp()

    def save_scale(self):
        if self._measured:
            p = update_values({("camera", "mm_per_px"): round(self._measured, 4)}, self.save_path,
                              f"{datetime.now():%Y-%m-%d %H:%M} 시험 프로그램에서 잼")
            self.statusBar().showMessage(f"저장: {p}", 5000)
            self.btn_save_mpp.setEnabled(False)

    # ---------- 판정 기준 ----------
    def apply_params(self):
        vals = {k: (int(sp.value()) if isinstance(sp, QSpinBox) else round(sp.value(), 3)) for k, sp in self.sliders.items()}
        self.cfg = with_overrides(self.cfg, judge=vals)
        self.worker.set_cfg(self.cfg)
        self.history.clear()

    def reset_params(self):
        ex = load_config(CONFIG_DIR / "inspection.example.yaml")["judge"]
        for k, sp in self.sliders.items():
            sp.setValue(ex[k])

    def save_params(self):
        vals = {("judge", k): (int(sp.value()) if isinstance(sp, QSpinBox) else round(sp.value(), 3)) for k, sp in self.sliders.items()}
        p = update_values(vals, self.save_path, f"{datetime.now():%Y-%m-%d %H:%M} 시험 프로그램에서 조정")
        self.statusBar().showMessage(f"판정 기준 저장: {p} (검사 프로그램을 다시 켜면 적용)", 6000)

    # ---------- 저장 ----------
    def _dir(self, key) -> Path:
        d = resolve(self.cfg["output"][key])
        d.mkdir(parents=True, exist_ok=True)
        return d

    def screenshot(self):
        p = self._dir("screenshots_dir") / f"{datetime.now():%Y%m%d_%H%M%S}_시험화면.png"
        self.grab().save(str(p))
        self.save_frame(quiet=True)
        self.statusBar().showMessage(f"스크린샷: {p}", 5000)

    def save_frame(self, quiet=False):
        if self.worker.last_frame is None:
            return
        p = self._dir("screenshots_dir") / f"{datetime.now():%Y%m%d_%H%M%S}_원본.png"
        imwrite(p, self.worker.last_frame)
        if not quiet:
            self.statusBar().showMessage(f"원본 사진: {p}", 5000)

    def closeEvent(self, e):
        self.worker.stop()
        self.worker.wait(3000)
        super().closeEvent(e)


def main(argv=None) -> int:
    import argparse
    import sys
    ap = argparse.ArgumentParser(prog="python -m inspection.ui.test_app", description="카메라 시험 프로그램")
    ap.add_argument("--config")
    ap.add_argument("--camera", type=int, help="켜자마자 이 카메라로 시작")
    a = ap.parse_args(argv)
    cfg = load_config(a.config)
    app = QApplication.instance() or QApplication(sys.argv[:1])
    app.setFont(QFont("Malgun Gothic", 10))
    w = TestWindow(cfg, Path(a.config) if a.config else None)
    w.show()
    if a.camera is not None:
        w.cmb_src.setCurrentIndex(a.camera)
        QTimer.singleShot(100, w.start)
    if os.environ.get("INSPECTION_UI_SMOKE"):
        QTimer.singleShot(int(os.environ["INSPECTION_UI_SMOKE"]), w.close)
    return app.exec()


if __name__ == "__main__":
    import sys
    sys.exit(main())
