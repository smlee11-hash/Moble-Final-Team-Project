"""카메라 시험 프로그램 — 실물 스티커가 잘 인식되는지 한 화면에서 확인.

- 입력: 카메라 번호 / 사진 파일
- 실시간 판정: 프레임마다 기준 마크 → 번호 → D1~D4 판정, 영상 위에 표시
- 화소 크기: [지금 재기] → [설정에 저장]
- 결과 기록: 같은 결과가 3프레임 이어지면 '안정'
  [자동 기록] 켜면 번호와 다이 판정을 기록 → 표·CSV(results/카메라검출_날짜.csv)·사진(captures/카메라검출/)
- 판정 기준: 잡음 제거·최소 불량 넓이·잉크 차이 슬라이더 → 바로 적용, [설정에 저장]
- 단축키: Space 일시정지 · T 원판 들어옴 신호 · S 스크린샷 · Enter 지금 결과 기록 · Ctrl+Q 끝내기
"""
from __future__ import annotations

import csv
import json
import os
import threading
import time
from collections import Counter, deque
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta
from pathlib import Path

import cv2
import numpy as np
from PySide6.QtCore import QPointF, QRectF, Qt, QThread, QTimer, QUrl, Signal
from PySide6.QtGui import QAction, QColor, QDesktopServices, QFont, QFontMetricsF, QKeySequence, QPainter, QPen, QPolygonF
from PySide6.QtWidgets import (QApplication, QCheckBox, QComboBox, QDoubleSpinBox, QFileDialog, QFormLayout, QGridLayout,
                               QGroupBox, QHBoxLayout, QHeaderView, QLabel, QMainWindow, QMessageBox, QPushButton, QSlider,
                               QPlainTextEdit, QSpinBox, QTableWidget, QTableWidgetItem, QTabWidget, QVBoxLayout, QWidget)

from ..core.align import overlay_shapes, sticker_fits
from ..core.geometry import STATE_LABELS
from ..core.pipeline import Inspector, debug_image
from ..output.writer import imwrite
from ..r3.audit import append_capture_log
from ..r3.camera_run import CameraInspection
from ..r3.pass_aggregator import MIN_PATTERN_SCORE, score_frame
from ..r3.service import R3Coordinator
from ..settings import CONFIG_DIR, config_path, load_config, resolve, update_values, with_overrides
from ..sources.base import Frame
from ..tools.measure_scale import measure
from .app import _np_to_qimage

GREEN, RED, ORANGE = QColor("#1e8e3e"), QColor("#d93025"), QColor("#e37400")
VERDICT_LABELS = {"OK": "정상", "NG": "불량", "UNKNOWN": "검토 필요"}
VERDICT_COLORS = {"OK": GREEN, "NG": RED, "UNKNOWN": ORANGE}
PASS_REASONS = {
    "NO_DISC_ID": "원판 번호 미인식",
    "UNSTABLE_DISC_ID": "원판 번호 판독 불일치",
    "NO_FIDUCIAL": "기준 마크 미검출",
    "LOW_FRAME_QUALITY": "판정 가능한 프레임 부족",
    "UNSTABLE_RESULT": "다이 판정 불일치",
    "OTHER_REVIEW_REQUIRED": "기타 불량 검토 필요",
    "CAPTURE_TIMEOUT": "판정에 필요한 프레임 수집 부족",
    "STICKER_CLIPPED": "스티커 전체가 촬영 범위에 들어오지 않음",
    "CAM1_STALE": "카메라 영상 수신 중단",
}
STABLE_N = 3


def _frame_verdict(res):
    return "UNKNOWN" if any(d.state == "OTHER" for d in res.dies) else res.result


# ------------------------------------------------------------------ 입력

class Provider:
    """입력 하나 (카메라 / 사진). read() → 촬영 시각과 순번이 있는 Frame 또는 None"""
    name = ""

    def open(self): ...

    def read(self): ...

    def close(self): ...


class CameraProvider(Provider):
    def __init__(self, cfg, index):
        from ..sources.camera import CameraSource
        self.src = CameraSource(cfg, index=index, pass_buffer=True, track_frames=True)
        self.name = f"카메라 {index}번"

    def open(self):
        self.src.open()
        a = self.src.actual
        self.name += f" ({a.get('width')}×{a.get('height')})"
        if a.get("exposure_applied"):
            if "exposure_ms" in a:
                self.name += f" · 노출 {a['exposure_ms']:.2f} ms"
            else:
                self.name += f" · 노출 {a['exposure_reported']:g}"
        elif "exposure_requested" in a:
            self.name += f" · 노출 적용 미확인 (요청 {a['exposure_requested']:g}, 읽은 값 {a['exposure_reported']:g})"

    def read(self):
        return self.src.read(ordered=True)

    def close(self):
        self.src.close()


class ImageProvider(Provider):
    def __init__(self, path):
        self.path = Path(path)
        self.name = f"사진 {self.path.name}"
        self.img = None
        self.index = 0

    def open(self):
        self.img = cv2.imdecode(np.fromfile(str(self.path), np.uint8), cv2.IMREAD_COLOR)
        if self.img is None:
            raise RuntimeError(f"사진을 읽을 수 없습니다: {self.path}")

    def read(self):
        time.sleep(0.05)
        frame = Frame(self.img, time.monotonic(), self.index)
        self.index += 1
        return frame


# ------------------------------------------------------------------ 판정 스레드

class JudgeWorker(QThread):
    result = Signal(object)
    failed = Signal(str)
    no_frame = Signal(object, float)

    def __init__(self, cfg, view_width=1100):
        super().__init__()
        self._lock = threading.Lock()
        self.cfg = cfg
        self.inspector = Inspector(cfg, parallel_dies=True)
        self.provider: Provider | None = None
        self.paused = False
        self.judge = True
        self._stop = False
        self.result_observed = threading.Event()
        self.view_width = view_width
        self.last_frame = None
        self.last_res = None

    def set_cfg(self, cfg):
        ins = Inspector(cfg, parallel_dies=True)
        with self._lock:
            self.cfg, self.inspector = cfg, ins
            if isinstance(self.provider, CameraProvider):
                self.provider.src.set_measurement_scale(float(cfg["camera"]["mm_per_px"]))

    def set_provider(self, p: Provider | None):
        with self._lock:
            old, self.provider = self.provider, p
        if old:
            old.close()

    def stop(self):
        self._stop = True
        self.result_observed.set()

    def run(self):
        times = deque(maxlen=10)
        while not self._stop:
            with self._lock:
                p, ins, cfg = self.provider, self.inspector, self.cfg
            if p is None or self.paused:
                self.msleep(30)
                continue
            try:
                frame = p.read()
            except Exception as e:  # noqa: BLE001
                self.failed.emit(f"영상 읽기 오류: {e}")
                self.no_frame.emit(p, time.monotonic())
                self.msleep(500)
                continue
            if frame is None:
                self.no_frame.emit(p, time.monotonic())
                self.msleep(20)
                continue
            img = frame.image
            res = ins.inspect(img, keep_debug=True) if self.judge else None
            times.append(time.monotonic())
            s = min(1.0, self.view_width / img.shape[1])
            small = cv2.resize(img, (int(img.shape[1] * s), int(img.shape[0] * s)), interpolation=cv2.INTER_AREA)
            self.last_frame, self.last_res = img, res
            self.result_observed.clear()
            self.result.emit({
                "image": small, "scale": s, "full_shape": img.shape, "res": res,
                "frame": frame, "provider": p,
                "shapes": overlay_shapes(res.fiducial) if res is not None and res.ok else None,
                "debug": debug_image(res) if res is not None and res.ok else None,
                "fps": (len(times) - 1) / max(times[-1] - times[0], 1e-3) if len(times) > 1 else 0.0,
                "mpp": cfg["camera"]["mm_per_px"],
            })
            # 다음 read()의 순서는 방금 촬영한 프레임의 진입·이탈 판정으로 정한다.
            if not self._stop:
                self.result_observed.wait()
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
            qp.setPen(QPen(QColor("#fdd663"), 2))
            qp.setBrush(Qt.BrushStyle.NoBrush)
            qp.drawPolygon(QPolygonF([P(*q) for q in sh["sticker"]]))
            font = QFont("Malgun Gothic", 10, QFont.Weight.Bold)
            qp.setFont(font)
            for d in res.dies:
                quad = sh["dies"][d.id]
                c = ORANGE if d.state == "OTHER" else GREEN if d.state == "OK" else RED
                fill = QColor(c)
                fill.setAlpha(60)
                qp.setPen(QPen(c, 2))
                qp.setBrush(fill)
                qp.drawPolygon(QPolygonF([P(*q) for q in quad]))
                cx, cy = sum(q[0] for q in quad) / 4, sum(q[1] for q in quad) / 4
                txt = f"D{d.id} {d.label}"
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
    save_finished = Signal(object, object)

    SLIDERS = [  # (설정 키, 이름, 최소, 최대, 단계, 소수 자리, 설명)
        ("open_px", "잡음 제거 (px)", 1, 15, 1, 0, "크게 = 가장자리 번짐 무시 (정상을 불량으로 볼 때 올림). 너무 크면 작은 불량을 놓침"),
        ("min_defect_area_mm2", "최소 불량 넓이 (mm²)", 0.02, 0.60, 0.01, 2, "이보다 작은 차이는 불량 아님. 불량을 놓치면 내림"),
        ("diff_threshold", "잉크 차이 기준 (0~1)", 0.15, 0.80, 0.05, 2, "밝기 차이가 이보다 커야 차이로 봄. 흐리거나 반사가 심하면 올림"),
    ]

    def __init__(self, cfg: dict, save_path: Path | None = None, *, cpp_pass: bool = False):
        super().__init__()
        self.cfg = cfg
        self.save_path = config_path(save_path, for_write=True)
        engine_label = "C++" if cpp_pass else "Python"
        self.setWindowTitle(f"다이 검사 — 카메라 시험 프로그램 · 검사 순서 {engine_label}")
        self.resize(1700, 980)
        self.history = deque(maxlen=STABLE_N)
        self._last_preview_number: int | None = None
        self.r3 = R3Coordinator(cfg, on_final_event=self._show_pass_event)
        self.camera_inspection = CameraInspection(cfg, self.r3, cpp_pass=cpp_pass)
        self.records: dict = {}          # 원판 번호 → 마지막 기록
        self.last_p = None
        self._pass_images = {}
        self._recent_images = deque(maxlen=max(3, self.r3.aggregator.min_consensus_frames))
        self._save_pool = ThreadPoolExecutor(max_workers=1, thread_name_prefix="cam1-save")
        self._save_slots = threading.BoundedSemaphore(16)
        self._record_pending = {}
        self._record_generation = 0
        self.save_finished.connect(self._save_done, Qt.ConnectionType.QueuedConnection)

        central = QWidget()
        root = QVBoxLayout(central)
        # ---- 입력 줄 ----
        top = QHBoxLayout()
        top.addWidget(QLabel("입력"))
        self.cmb_src = QComboBox()
        for i in range(5):
            self.cmb_src.addItem(f"카메라 {i}번", ("camera", i))
        self.cmb_src.addItem("사진 파일…", ("image", None))
        self.cmb_src.setCurrentIndex(int(cfg["camera"].get("index", 0)))
        top.addWidget(self.cmb_src)
        self.btn_start = QPushButton("시작")
        self.btn_start.clicked.connect(self.start)
        top.addWidget(self.btn_start)
        self.chk_judge = QCheckBox("실시간 판정")
        self.chk_judge.setChecked(True)
        self.chk_judge.toggled.connect(self._toggle_judge)
        top.addWidget(self.chk_judge)
        self.btn_pause = QPushButton("일시정지 (Space)")
        self.btn_pause.clicked.connect(self.toggle_pause)
        top.addWidget(self.btn_pause)
        self.chk_entry_auto = QCheckBox("자동 시작")
        self.chk_entry_auto.setChecked(True)
        self.chk_entry_auto.toggled.connect(self._update_pass_status)
        top.addWidget(self.chk_entry_auto)
        self.btn_entry = QPushButton("원판 들어옴 (T)")
        self.btn_entry.clicked.connect(self.simulate_entry)
        top.addWidget(self.btn_entry)
        top.addStretch(1)
        self.lbl_src = QLabel("")
        top.addWidget(self.lbl_src)
        root.addLayout(top)

        pass_row = QHBoxLayout()
        self.lbl_pass = QLabel("원판 진입 대기")
        self.lbl_pass.setFont(QFont("Malgun Gothic", 13, QFont.Weight.Bold))
        self.lbl_pass.setStyleSheet("background:#e8f0fe;color:#174ea6;border-radius:5px;padding:8px;")
        pass_row.addWidget(self.lbl_pass)
        self.lbl_r3 = QLabel("첫 검사 결과 대기")
        self.lbl_r3.setWordWrap(True)
        self.lbl_r3.setFont(QFont("Malgun Gothic", 13, QFont.Weight.Bold))
        pass_row.addWidget(self.lbl_r3, 1)
        root.addLayout(pass_row)

        body = QHBoxLayout()
        root.addLayout(body, 1)
        self.view = LiveView()
        body.addWidget(self.view, 1)

        side = QVBoxLayout()
        body.addLayout(side, 0)
        side_w = 470

        # ---- 판정 결과 ----
        g1 = QGroupBox("현재 프레임 판정")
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
        self.lbl_debug.setToolTip("왼쪽: 펴진 스티커 / 오른쪽: 다이별 검출 결함 (빨강 = 끊김·패드누락, 파랑 = 브리지)")
        l1.addWidget(self.lbl_debug)
        side.addWidget(g1)

        tabs = QTabWidget()
        tabs.setFixedWidth(side_w)
        side.addWidget(tabs, 1)

        # ---- 탭: 검출 기록 ----
        t_rec = QWidget()
        lr = QVBoxLayout(t_rec)
        row = QHBoxLayout()
        self.chk_auto = QCheckBox("자동 기록 (안정된 결과를 원판마다 한 번)")
        self.chk_auto.setChecked(True)
        row.addWidget(self.chk_auto)
        b_rec = QPushButton("지금 기록 (Enter)")
        b_rec.clicked.connect(self.record)
        row.addWidget(b_rec)
        lr.addLayout(row)
        self.lbl_record_count = QLabel("번호별 기록 0장")
        self.lbl_record_count.setFont(QFont("Malgun Gothic", 11, QFont.Weight.Bold))
        lr.addWidget(self.lbl_record_count)
        self.table = QTableWidget(0, 4)
        self.table.setHorizontalHeaderLabels(["원판", "판정", "검출 내용", "시각"])
        self.table.verticalHeader().setVisible(False)
        self.table.setEditTriggers(QTableWidget.EditTrigger.NoEditTriggers)
        self.table.setFocusPolicy(Qt.FocusPolicy.NoFocus)
        self.table.horizontalHeader().setSectionResizeMode(2, QHeaderView.ResizeMode.Stretch)
        lr.addWidget(self.table, 1)
        row2 = QHBoxLayout()
        b_clear = QPushButton("기록 지우기")
        b_clear.clicked.connect(self.clear_records)
        b_open = QPushButton("결과 폴더 열기")
        b_open.clicked.connect(lambda: QDesktopServices.openUrl(QUrl.fromLocalFile(str(self._dir("results_dir")))))
        row2.addWidget(b_clear)
        row2.addWidget(b_open)
        lr.addLayout(row2)
        tabs.addTab(t_rec, "번호별 기록")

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

        # ---- 탭: R3 자동·수동 검사 ----
        t_r3 = QWidget()
        lr3 = QVBoxLayout(t_r3)
        self.pass_table = QTableWidget(0, 5)
        self.pass_table.setHorizontalHeaderLabels(["회차", "번호", "판정", "유효/수집", "검출·보류 사유"])
        self.pass_table.verticalHeader().setVisible(False)
        self.pass_table.setEditTriggers(QTableWidget.EditTrigger.NoEditTriggers)
        header = self.pass_table.horizontalHeader()
        header.setSectionResizeMode(QHeaderView.ResizeMode.ResizeToContents)
        header.setSectionResizeMode(4, QHeaderView.ResizeMode.Stretch)
        lr3.addWidget(self.pass_table)
        tabs.addTab(t_r3, "R3 검사 결과")
        tabs.setCurrentWidget(t_r3)

        self.txt_r3 = QPlainTextEdit()
        self.txt_r3.setReadOnly(True)
        self.txt_r3.setPlaceholderText("최종 MQTT 전송 예정 JSON이 여기에 표시됩니다.")
        tabs.addTab(self.txt_r3, "이벤트 원문")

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
                        ("Return", self.record), ("Enter", self.record)):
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
        self.worker.no_frame.connect(self._check_pass_timeout)
        self.worker.failed.connect(lambda m: self.statusBar().showMessage(m, 5000))
        self.worker.start()

    # ---------- 입력 ----------
    def start(self):
        kind, arg = self.cmb_src.currentData()
        try:
            if kind == "camera":
                p = CameraProvider(self.cfg, arg)
            else:
                path, _ = QFileDialog.getOpenFileName(self, "사진 열기", str(resolve(".")), "사진 (*.png *.jpg *.jpeg *.bmp *.tif)")
                if not path:
                    return
                p = ImageProvider(path)
            p.open()
        except Exception as e:  # noqa: BLE001
            QMessageBox.warning(self, "입력을 열 수 없음", str(e))
            return
        self.history.clear()
        self._last_preview_number = None
        self.camera_inspection.reset_source()
        self._pass_images.clear()
        self._recent_images.clear()
        self.worker.set_provider(p)
        self.lbl_src.setText(p.name)
        self.btn_start.setText("다시 시작")
        self._update_pass_status()

    def _toggle_judge(self, enabled):
        self.worker.judge = enabled
        self._update_pass_status()

    def toggle_pause(self):
        self.worker.paused = not self.worker.paused
        self.view.banner = "일시정지 — Space 재개" if self.worker.paused else ""
        self.btn_pause.setText("재개 (Space)" if self.worker.paused else "일시정지 (Space)")
        self.view.update()
        self._update_pass_status()

    def simulate_entry(self):
        """T로 현재 또는 다음 원판의 검사 건을 연다."""
        if self.worker.provider is None:
            self.statusBar().showMessage("먼저 카메라를 [시작]하세요", 3000)
            return
        if not self.camera_inspection.request_manual():
            self.statusBar().showMessage("현재 원판은 검사 중이거나 이탈을 기다리고 있습니다", 3000)
            return
        self._update_pass_status()

    def _show_pass_event(self, event):
        self.txt_r3.setPlainText(json.dumps(event, ensure_ascii=False, indent=2))
        agg = self.r3.aggregator
        audit = agg.last_audit
        summary = audit["frameSummary"]
        verdict = event["verdict"]
        reason = event.get("reason")
        if verdict == "UNKNOWN":
            parts = ["판정 보류", PASS_REASONS.get(reason, reason or "검토 필요")]
            if event.get("discNo") is not None:
                parts.insert(0, f"{event['discNo']}번")
            if reason in {"NO_DISC_ID", "UNSTABLE_DISC_ID", "LOW_FRAME_QUALITY"}:
                frames = [f for f in audit["frames"] if f["dies"]]
                counts = Counter((die, state) for f in frames for die, state in f["dies"].items() if state != "OK")
                if counts:
                    observations = ", ".join(f"{die} {STATE_LABELS[state]} {count}/{len(frames)}장"
                                             for (die, state), count in counts.most_common(4))
                    if len(counts) > 4:
                        observations += " 등"
                    parts.append(f"프레임 관찰 · {observations}")
                elif frames:
                    parts.append(f"프레임 관찰 · {len(frames)}장 모두 불량 미검출")
        else:
            parts = ["최종 판정", f"{event['discNo']}번", VERDICT_LABELS[verdict]]
            parts.extend(f"{d['die']} {STATE_LABELS[d['type']]}" for d in event.get("defects", []))
        received = summary["received"]
        if received > agg.frames_per_pass:
            capture = f"{received}장 수집 (추가 {received - agg.frames_per_pass}장)"
        else:
            capture = f"{received}/{agg.frames_per_pass}장 수집"
        title = (f"검사 완료 · {event['passSeq']}회차 · {datetime.now():%H:%M:%S} · "
                 f"{capture} · {summary['fiducialOk']}장 마크 인식 · {summary['selected']}장 선별")
        self.lbl_r3.setText(title + "\n" + " · ".join(parts))
        self.lbl_r3.setStyleSheet(f"background:#f6f8fa;color:#202124;border-left:6px solid "
                                  f"{VERDICT_COLORS[verdict].name()};padding:6px;")
        details = parts[1:] if verdict == "UNKNOWN" else parts[3:]
        if verdict == "UNKNOWN" and event["discNo"] is not None:
            details = parts[2:]
        self.pass_table.insertRow(0)
        row = (str(event["passSeq"]), str(event["discNo"] or "—"),
               "보류" if verdict == "UNKNOWN" else VERDICT_LABELS[verdict],
               f"{summary['qualityAccepted']}/{received}", " · ".join(details))
        for column, value in enumerate(row):
            item = QTableWidgetItem(value)
            item.setToolTip(value)
            if column == 2:
                item.setForeground(VERDICT_COLORS[verdict])
            self.pass_table.setItem(0, column, item)
        limit = max(1, int(self.cfg["ui"].get("recent_rows", 50)))
        if self.pass_table.rowCount() > limit:
            self.pass_table.removeRow(limit)
        self.statusBar().showMessage(f"R3 결과 저장: {self.r3.results_dir}", 5000)

    def _observe_pass(self, p):
        agg = self.r3.aggregator
        previous_id = agg.inspection_id
        if previous_id is None:
            self._pass_images.clear()
        self._recent_images.append(p)
        event = self.camera_inspection.on_frame(p["frame"], auto=self.chk_entry_auto.isChecked(), inspected=p["res"],
                                                mm_per_px=p["mpp"])
        if agg.active and agg.inspection_id != previous_id:
            if event is not None:
                self._save_pass_image(event)
                event = None
            self._pass_images = {sample["frame"].index: sample for sample in self._recent_images}
        elif agg.last_capture_index == p["frame"].index:
            self._pass_images[p["frame"].index] = p
            if len(self._pass_images) > self.camera_inspection.max_frames + self._recent_images.maxlen:
                self._pass_images.pop(next(iter(self._pass_images)))
        if event is not None:
            self._save_pass_image(event)
        self._update_pass_status()

    @staticmethod
    def _complete_sticker(sample):
        result = sample["res"]
        return (result is not None and result.ok and result.fiducial is not None
                and sticker_fits(result.fiducial, sample["frame"].image.shape))

    @staticmethod
    def _distance_to_center(sample):
        x, y = sample["res"].fiducial.center
        h, w = sample["frame"].image.shape[:2]
        return (x - w / 2) ** 2 + (y - h / 2) ** 2

    def _save_pass_image(self, event):
        audit = self.r3.aggregator.last_audit
        if audit is None or audit["inspectionId"] != event["inspectionId"]:
            return
        available = {sample["frame"].index: sample for sample in self._recent_images} | self._pass_images
        samples = [(frame, available[frame["cameraFrame"]]) for frame in audit["frames"]
                   if frame["cameraFrame"] in available]
        usable = [(frame, sample) for frame, sample in samples if self._complete_sticker(sample)
                  and frame["quality"]["score"] >= audit["frameSummary"]["minQuality"]
                  and frame["quality"]["pattern"] >= MIN_PATTERN_SCORE]
        if event["type"] == "INSPECTED":
            candidates = [sample for frame, sample in usable if frame["selected"] and frame["discNo"] == event["discNo"]
                          and isinstance(sample["provider"], CameraProvider)]
            if candidates and self.chk_auto.isChecked():
                states = {defect["die"]: defect["type"] for defect in event["defects"]}
                agreeing = [sample for sample in candidates
                            if all(die.state == states.get(f"D{die.id}", "OK") for die in sample["res"].dies)]
                self._record_sample(min(agreeing or candidates, key=self._distance_to_center), event=event)
        elif samples:
            sample = min((sample for _, sample in usable), key=self._distance_to_center) if usable else samples[-1][1]
            folder = self._dir("captures_dir") / "카메라검출" / f"{datetime.now():%Y-%m-%d}" / "보류"
            observed = {frame["discNo"] for frame in audit["frames"] if frame["discNo"] is not None}
            number = event["discNo"] if event["discNo"] is not None else next(iter(observed)) if len(observed) == 1 else None
            prefix = f"{number:02d}번_" if number is not None else ""
            stem = f"{prefix}{event['inspectionId']}_frame{sample['frame'].index}"
            self._enqueue_save(self._write_capture, folder / f"{stem}.png", sample["frame"].image,
                               sample["debug"] if usable else None)

    def _check_pass_timeout(self, provider, now):
        if provider is not self.worker.provider or self.worker.paused or not self.chk_judge.isChecked():
            return
        event = self.camera_inspection.expire(now=now)
        if event is not None:
            self._save_pass_image(event)
            self._update_pass_status()

    def _update_pass_status(self):
        camera = self.camera_inspection
        aggregator = self.r3.aggregator
        if not self.chk_judge.isChecked():
            self.lbl_pass.setText("실시간 판정 꺼짐")
        elif self.worker.paused:
            self.lbl_pass.setText("일시정지")
        elif aggregator.active:
            seen, total = aggregator.progress
            if seen >= total:
                self.lbl_pass.setText(f"{aggregator.last_pass_seq}회차 추가 검사 중 · {seen}/{camera.max_frames}장")
            else:
                self.lbl_pass.setText(f"{aggregator.last_pass_seq}회차 수집 중 · {seen}/{total}장")
        elif camera.handled:
            self.lbl_pass.setText("원판 이탈 대기")
        elif camera.manual_pending:
            self.lbl_pass.setText("수동 검사 · 원판 전체가 보일 때까지 대기")
        elif not self.chk_entry_auto.isChecked():
            self.lbl_pass.setText("수동 시작(T) 대기")
        else:
            self.lbl_pass.setText("원판 진입 대기")

    # ---------- 결과 ----------
    def on_result(self, p):
        try:
            self._display_result(p)
            provider = p["provider"]
            if isinstance(provider, CameraProvider) and provider is self.worker.provider:
                self._save_capture_log(provider)
        finally:
            self.worker.result_observed.set()

    def _save_capture_log(self, provider):
        records = provider.src.drain_capture_log()
        if records:
            self._enqueue_save(append_capture_log, self.r3.results_dir, self.r3.aggregator.session_id, records)

    def _display_result(self, p):
        if p["provider"] is not self.worker.provider:
            return
        self.last_p = p
        self.view.show_frame(p)
        res = p["res"]
        self.lbl_status.setText(f"{self.lbl_src.text()} · {p['fps']:.1f} 장/초 · 화소 {p['mpp']} mm/px · 설정 파일 "
                                f"{self.save_path.name}")
        if res is None:
            self.lbl_big.setText("판정 꺼짐")
            return
        self._observe_pass(p)
        if not self._complete_sticker(p) or score_frame(res).pattern < MIN_PATTERN_SCORE:
            self.history.append(None)
            self._last_preview_number = None
            self.lbl_big.setText("스티커 범위 또는 정렬 확인 필요" if res.ok else "기준 마크를 못 찾음")
            self.lbl_debug.clear()
            self.lbl_big.setStyleSheet(f"background:{ORANGE.name()};color:white;border-radius:6px;")
            for d, c in self.cells.items():
                c.setText(f"D{d}\n–")
                c.setStyleSheet("background:#e8eaed;color:#5f6368;border-radius:6px;")
            self.lbl_info.setText("스티커 전체가 보이는지 · 초점 · 반사 · [화소 크기] 탭에서 다시 재기")
            return
        key = (res.disc_no, tuple(d.state for d in res.dies))
        self.history.append(key)
        stable = len(self.history) == STABLE_N and len(set(self.history)) == 1
        no = f"{res.disc_no:02d}번" if res.disc_no is not None else "번호 미인식"
        verdict = _frame_verdict(res)
        self.lbl_big.setText(f"{no} {VERDICT_LABELS[verdict]}" + ("" if stable else " …"))
        col = ORANGE if res.disc_no is None else VERDICT_COLORS[verdict]
        self.lbl_big.setStyleSheet(f"background:{col.name()};color:white;border-radius:6px;")
        for d in res.dies:
            self.cells[d.id].setText(f"D{d.id} {d.label}")
            bg = ORANGE if d.state == "OTHER" else GREEN if d.state == "OK" else RED
            self.cells[d.id].setStyleSheet(f"background:{bg.name()};color:white;border-radius:6px;")
        self.lbl_info.setText(f"각도 {res.fiducial.angle_deg:+.1f}° · 잰 화소 {res.mm_per_px_measured:.4f} mm/px · "
                              f"처리 {res.proc_ms:.0f} ms · 점 코드 {''.join('1' if b > 0.5 else '0' for b in res.disc_id.bits)}"
                              + ("" if stable else " · 결과 안정 기다리는 중"))
        if p.get("debug") is not None:
            pm = _np_to_qimage(p["debug"])
            from PySide6.QtGui import QPixmap
            self.lbl_debug.setPixmap(QPixmap.fromImage(pm).scaledToWidth(440, Qt.TransformationMode.SmoothTransformation))
        if stable and res.disc_no is not None:
            if isinstance(p["provider"], CameraProvider):
                if self._last_preview_number != res.disc_no:
                    self._save_preview_number(p)
            elif self.chk_auto.isChecked() and self.records.get(res.disc_no, {}).get("key") != key:
                if self._record_pending.get(res.disc_no) != key:
                    self.record()

    def _save_preview_number(self, p):
        frame = p["frame"]
        observation = frame.camera_observation
        number = p["res"].disc_no
        captured_at = datetime.now().astimezone() - timedelta(seconds=max(0.0, time.monotonic() - frame.t))
        record = {"type": "CAM1_NUMBER_SEEN", "cameraFrame": frame.index, "discNo": number,
                  "trackId": observation.track_id if observation is not None else None,
                  "droppedFrames": frame.capture_drops, "capturedAt": captured_at.isoformat(timespec="milliseconds")}
        if self._enqueue_save(append_capture_log, self.r3.results_dir, self.r3.aggregator.session_id, [record]):
            self._last_preview_number = number

    def record(self):
        if self.last_p is None or not self._complete_sticker(self.last_p):
            return self.statusBar().showMessage("스티커 전체가 보이는 판정 사진이 필요합니다", 3000)
        self._record_sample(self.last_p)

    def _record_sample(self, p, *, event=None):
        res = p["res"]
        if event is None:
            number, verdict = res.disc_no, _frame_verdict(res)
            states = {f"D{die.id}": die.state for die in res.dies}
        else:
            number, verdict = event["discNo"], event["verdict"]
            states = dict.fromkeys(("D1", "D2", "D3", "D4"), "OK")
            states.update((defect["die"], defect["type"]) for defect in event["defects"])
        key = (number, tuple(states.values()))
        stamp = datetime.now()
        img_dir = self._dir("captures_dir") / "카메라검출" / f"{stamp:%Y-%m-%d}"
        name = f"{stamp:%H%M%S}_{number if number is not None else 'xx'}"
        if event is not None:
            name += f"_{event['inspectionId']}"
        j = self.cfg["judge"]
        row = {
            "시각": stamp.isoformat(timespec="seconds"), "원판": number if number is not None else "",
            "판정": verdict,
            **{die: STATE_LABELS[state] for die, state in states.items()},
            "각도": round(res.fiducial.angle_deg, 2), "잰_mm_per_px": round(res.mm_per_px_measured, 5),
            "설정_mm_per_px": self.cfg["camera"]["mm_per_px"], "open_px": j["open_px"],
            "min_defect_area_mm2": j["min_defect_area_mm2"], "diff_threshold": j["diff_threshold"],
            "사진": str(img_dir / f"{name}.png"),
        }
        csv_path = self._dir("results_dir") / f"카메라검출_{stamp:%Y%m%d}.csv"
        generation = self._record_generation

        def finished(error):
            if generation != self._record_generation:
                return
            if self._record_pending.get(number) == key:
                self._record_pending.pop(number, None)
            if error is None:
                self.csv_path = csv_path
                self.records[number] = {"key": key, "row": row}
                self._refresh_table()
                no = f"{number:02d}번" if number is not None else "번호 미인식"
                self.statusBar().showMessage(f"기록: {no} {VERDICT_LABELS[row['판정']]}", 3000)

        picture = p.get("debug") if event is None else debug_image(res, final_states=states)
        if self._enqueue_save(self._write_record, csv_path, row, p["frame"].image, picture, done=finished):
            self._record_pending[number] = key

    def _enqueue_save(self, save, *args, done=None) -> bool:
        if not self._save_slots.acquire(blocking=False):
            self.statusBar().showMessage("사진 저장 대기열이 가득 찼습니다", 5000)
            return False
        future = self._save_pool.submit(save, *args)

        def finished(job):
            self._save_slots.release()
            error = job.exception()
            self.save_finished.emit(done, error)

        future.add_done_callback(finished)
        return True

    def _save_done(self, done, error):
        if done is not None:
            done(error)
        if error is not None:
            self.statusBar().showMessage(f"사진 기록 실패: {error}", 5000)

    @staticmethod
    def _write_capture(path, image, debug):
        if not imwrite(path, image):
            raise OSError(f"원본 저장 실패: {path.name}")
        if debug is not None and not imwrite(path.with_name(f"{path.stem}_debug.png"), debug):
            raise OSError(f"차이 이미지 저장 실패: {path.name}")

    @classmethod
    def _write_record(cls, p, row, image, debug):
        cls._write_capture(Path(row["사진"]), image, debug)
        cols = ["시각", "원판", "판정", "D1", "D2", "D3", "D4", "각도",
                "잰_mm_per_px", "설정_mm_per_px", "open_px", "min_defect_area_mm2", "diff_threshold", "사진"]
        new = not p.exists()
        with open(p, "a", newline="", encoding="utf-8-sig") as f:   # 엑셀에서 한글이 깨지지 않게 BOM
            w = csv.DictWriter(f, fieldnames=cols)
            if new:
                w.writeheader()
            w.writerow(row)

    def _refresh_table(self):
        self.table.setRowCount(0)
        for no in sorted(self.records, key=lambda x: (x is None, x)):
            r = self.records[no]
            i = self.table.rowCount()
            self.table.insertRow(i)
            row = r["row"]
            bad = ", ".join(f"D{k} {row[f'D{k}']}" for k in (1, 2, 3, 4) if row[f"D{k}"] != "정상") or "모두 정상"
            vals = [f"{no:02d}" if no is not None else "?", row["판정"], bad, row["시각"][11:]]
            for c, v in enumerate(vals):
                it = QTableWidgetItem(v)
                if c == 1:
                    it.setForeground(VERDICT_COLORS[v])
                self.table.setItem(i, c, it)
        n = len(self.records)
        ok_count = sum(1 for r in self.records.values() if r["row"]["판정"] == "OK")
        review_count = sum(1 for r in self.records.values() if r["row"]["판정"] == "UNKNOWN")
        summary = f"번호별 기록 {n}장 · OK {ok_count} · NG {n - ok_count - review_count}"
        self.lbl_record_count.setText(summary + (f" · 검토 {review_count}" if review_count else ""))

    def clear_records(self):
        self._record_generation += 1
        self._record_pending.clear()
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
        if isinstance(self.worker.provider, CameraProvider):
            self._save_capture_log(self.worker.provider)
        self._save_pool.shutdown(wait=True)
        super().closeEvent(e)


def main(argv=None) -> int:
    import argparse
    import sys
    ap = argparse.ArgumentParser(prog="python -m inspection.ui.test_app", description="카메라 시험 프로그램")
    ap.add_argument("--config")
    ap.add_argument("--camera", type=int, help="켜자마자 이 카메라로 시작")
    ap.add_argument("--cpp-pass", action="store_true", help="검사 시작·수집·이탈에 C++ 모듈 사용")
    a = ap.parse_args(argv)
    cfg = load_config(a.config)
    app = QApplication.instance() or QApplication(sys.argv[:1])
    app.setFont(QFont("Malgun Gothic", 10))
    try:
        w = TestWindow(cfg, Path(a.config) if a.config else None, cpp_pass=a.cpp_pass)
    except (OSError, ValueError) as exc:
        if not a.cpp_pass:
            raise
        print(str(exc), file=sys.stderr)
        return 2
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
