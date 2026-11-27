"""다이 검사 실행 화면 (PySide6).

왼쪽: 실시간 영상 + 판정 위치 띠 + 원판·기준 마크·다이 칸 표시
오른쪽: 최근 판정(원판 번호, D1~D4), 판정 이미지, 누적 통계, 경보, 최근 결과 목록
단축키: Space 일시정지/재개 · N(→) 한 장 넘기기 · S 스크린샷 · R 다시 판정 · Ctrl+Q 끝내기
"""
from __future__ import annotations

import os
from datetime import datetime

import numpy as np
from PySide6.QtCore import QPointF, QRectF, Qt, QUrl
from PySide6.QtGui import QAction, QColor, QDesktopServices, QFont, QFontMetricsF, QImage, QKeySequence, QPainter, QPen, QPixmap, QPolygonF
from PySide6.QtWidgets import (QApplication, QFrame, QGridLayout, QGroupBox, QHBoxLayout, QHeaderView, QLabel,
                               QListWidget, QMainWindow, QMessageBox, QSizePolicy, QTableWidget, QTableWidgetItem,
                               QToolBar, QVBoxLayout, QWidget)

from ..core.geometry import DISC_D, STATE_LABELS
from ..line import LineRunner
from ..output.writer import imwrite
from ..settings import resolve
from .worker import LineWorker

C_OK = QColor("#2e9e44")
C_NG = QColor("#d93025")
C_UNK = QColor("#f29900")
C_WAIT = QColor("#9aa0a6")
C_BAND = QColor(255, 214, 0, 50)
RESULT_KO = {"OK": "정상", "NG": "불량", "UNKNOWN": "판정 불가"}


def _rcolor(result: str | None) -> QColor:
    return {"OK": C_OK, "NG": C_NG}.get(result or "", C_UNK)


def _np_to_qimage(img: np.ndarray) -> QImage:
    img = np.ascontiguousarray(img)
    h, w = img.shape[:2]
    if img.ndim == 2:
        return QImage(img.data, w, h, w, QImage.Format.Format_Grayscale8).copy()
    return QImage(img.data, w, h, 3 * w, QImage.Format.Format_BGR888).copy()


class VideoView(QWidget):
    def __init__(self, cfg: dict):
        super().__init__()
        self.cfg = cfg
        self.setMinimumSize(640, 400)
        self.setSizePolicy(QSizePolicy.Policy.Expanding, QSizePolicy.Policy.Expanding)
        self.qimg: QImage | None = None
        self.scale = 1.0          # 전체 영상 px → 보낸 영상 px
        self.full_shape = None
        self.tracks = []
        self.paused = False
        self.camera_ok = True
        self.message = "영상 기다리는 중…"

    def set_frame(self, p: dict):
        if "image" in p:
            self.qimg = _np_to_qimage(p["image"])
            self.scale = p["scale"]
            self.full_shape = p["full_shape"]
            self.message = ""
        self.tracks = p.get("tracks", self.tracks)
        self.camera_ok = p.get("camera_ok", True)
        self.update()

    def paintEvent(self, _):
        qp = QPainter(self)
        qp.setRenderHint(QPainter.RenderHint.Antialiasing)
        qp.fillRect(self.rect(), QColor("#202124"))
        if self.qimg is None:
            qp.setPen(QColor("white"))
            qp.setFont(QFont("Malgun Gothic", 14))
            qp.drawText(self.rect(), Qt.AlignmentFlag.AlignCenter, self.message)
            return
        iw, ih = self.qimg.width(), self.qimg.height()
        k = min(self.width() / iw, self.height() / ih)
        ox, oy = (self.width() - iw * k) / 2, (self.height() - ih * k) / 2
        qp.drawImage(QRectF(ox, oy, iw * k, ih * k), self.qimg)
        s = k * self.scale  # 전체 영상 px → 화면 px

        def P(x, y):
            return QPointF(ox + x * s, oy + y * s)

        H, W = self.full_shape[:2]
        mpp = self.cfg["camera"]["mm_per_px"]
        t = self.cfg["tracker"]
        # 판정 위치 띠 (벨트가 영상 x 방향일 때)
        if abs(self.cfg["camera"].get("belt_direction_deg", 0)) < 1e-6:
            x0 = W / 2 - t["trigger_lead_mm"] / mpp
            x1 = W / 2 + t["trigger_window_mm"] / mpp
            qp.fillRect(QRectF(P(x0, 0), P(x1, H)), C_BAND)
            qp.setPen(QPen(QColor(255, 214, 0, 160), 1, Qt.PenStyle.DashLine))
            qp.drawLine(P(W / 2, 0), P(W / 2, H))

        r_disc = DISC_D / 2 / mpp * s
        small = QFont("Malgun Gothic", 9)
        big = QFont("Malgun Gothic", 13, QFont.Weight.Bold)
        for tid, x, y, done, off, ov, ev in self.tracks:
            col = _rcolor(ev.get("result")) if (done and ev) else C_WAIT
            qp.setPen(QPen(col, 2))
            qp.setBrush(Qt.BrushStyle.NoBrush)
            qp.drawEllipse(P(x, y), r_disc, r_disc)
            if ov:
                qp.setPen(QPen(QColor(255, 255, 255, 200), 1))
                qp.drawPolygon(QPolygonF([P(*p) for p in ov["sticker"]]))
                states = {d["id"]: d for d in ev.get("dies", [])} if ev else {}
                for d, quad in ov["dies"].items():
                    st = states.get(int(d), {}).get("state", "OK")
                    c = C_OK if st == "OK" else C_NG
                    fill = QColor(c)
                    fill.setAlpha(70)
                    qp.setPen(QPen(c, 2))
                    qp.setBrush(fill)
                    poly = QPolygonF([P(*p) for p in quad])
                    qp.drawPolygon(poly)
                    cx = sum(p[0] for p in quad) / 4
                    cy = sum(p[1] for p in quad) / 4
                    qp.setFont(small)
                    qp.setPen(QColor("white"))
                    label = f"D{d} {STATE_LABELS.get(st, st)}"
                    br = QFontMetricsF(qp.font()).boundingRect(label)
                    rp = P(cx, cy)
                    qp.fillRect(QRectF(rp.x() - br.width() / 2 - 3, rp.y() - br.height() / 2, br.width() + 6, br.height()),
                                QColor(0, 0, 0, 150))
                    qp.drawText(QRectF(rp.x() - br.width() / 2 - 3, rp.y() - br.height() / 2, br.width() + 6, br.height()),
                                Qt.AlignmentFlag.AlignCenter, label)
                qp.setBrush(QColor("#00e5ff"))
                qp.setPen(Qt.PenStyle.NoPen)
                for fx, fy in ov["fiducials"]:
                    qp.drawEllipse(P(fx, fy), 3, 3)
            # 원판 이름표
            if done and ev:
                no = ev.get("disc_no")
                txt = f"{no:02d}번 {RESULT_KO.get(ev['result'], ev['result'])}" if isinstance(no, int) else RESULT_KO.get(ev["result"], "")
            else:
                txt = f"#{tid} 대기"
            qp.setFont(big if done else small)
            br = QFontMetricsF(qp.font()).boundingRect(txt)
            tp = P(x, y)
            rect = QRectF(tp.x() - br.width() / 2 - 4, tp.y() - r_disc - br.height() - 6, br.width() + 8, br.height() + 2)
            qp.fillRect(rect, col)
            qp.setPen(QColor("white"))
            qp.drawText(rect, Qt.AlignmentFlag.AlignCenter, txt)

        banner = None
        if not self.camera_ok:
            banner = ("■ 카메라1 영상 없음 (CAM1_STALE) — USB 연결 확인", C_NG)
        elif self.paused:
            banner = ("일시정지 — Space 재개, N 한 장 넘기기", QColor("#1a73e8"))
        if banner:
            qp.setFont(big)
            rect = QRectF(ox, oy, iw * k, 34)
            qp.fillRect(rect, banner[1])
            qp.setPen(QColor("white"))
            qp.drawText(rect, Qt.AlignmentFlag.AlignCenter, banner[0])


class DieCell(QLabel):
    def __init__(self, die: int):
        super().__init__(f"D{die}\n–")
        self.die = die
        self.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.setMinimumHeight(54)
        self.setFont(QFont("Malgun Gothic", 11, QFont.Weight.Bold))
        self.set_state(None)

    def set_state(self, d: dict | None):
        if d is None:
            self.setText(f"D{self.die}\n–")
            self.setStyleSheet("background:#e8eaed;color:#5f6368;border-radius:6px;")
            return
        ok = d["state"] == "OK"
        self.setText(f"D{self.die}\n{d['label']}")
        self.setStyleSheet(f"background:{(C_OK if ok else C_NG).name()};color:white;border-radius:6px;")


class SidePanel(QWidget):
    def __init__(self, cfg: dict):
        super().__init__()
        self.setFixedWidth(400)
        v = QVBoxLayout(self)
        v.setContentsMargins(6, 6, 6, 6)

        g1 = QGroupBox("최근 판정")
        l1 = QVBoxLayout(g1)
        self.lbl_disc = QLabel("–")
        self.lbl_disc.setFont(QFont("Malgun Gothic", 20, QFont.Weight.Bold))
        self.lbl_disc.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.lbl_disc.setMinimumHeight(48)
        l1.addWidget(self.lbl_disc)
        grid = QGridLayout()
        self.cells = {d: DieCell(d) for d in (1, 2, 3, 4)}
        grid.addWidget(self.cells[1], 0, 0)
        grid.addWidget(self.cells[2], 0, 1)
        grid.addWidget(self.cells[4], 1, 0)
        grid.addWidget(self.cells[3], 1, 1)
        l1.addLayout(grid)
        self.lbl_detail = QLabel("")
        self.lbl_detail.setWordWrap(True)
        l1.addWidget(self.lbl_detail)
        self.lbl_debug = QLabel()
        self.lbl_debug.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.lbl_debug.setMinimumHeight(120)
        self.lbl_debug.setToolTip("왼쪽: 펴진 스티커 / 오른쪽: 다이별 검출 결함 (빨강 = 끊김·패드누락, 파랑 = 브리지)")
        l1.addWidget(self.lbl_debug)
        v.addWidget(g1)

        g2 = QGroupBox("누적 통계")
        self.stat_grid = QGridLayout(g2)
        self.stat = {}
        rows = [("검사", "total"), ("정상(OK)", "ok"), ("불량(NG)", "ng"), ("판정 불가", "unknown"), ("수율", "yield"),
                ("번호 못 읽음", "ids_unread")]
        for i, (name, key) in enumerate(rows):
            self.stat_grid.addWidget(QLabel(name), i // 2, (i % 2) * 2)
            lab = QLabel("0")
            lab.setFont(QFont("Malgun Gothic", 11, QFont.Weight.Bold))
            self.stat_grid.addWidget(lab, i // 2, (i % 2) * 2 + 1)
            self.stat[key] = lab
        self.lbl_kinds = QLabel("")
        self.lbl_dies = QLabel("")
        self.stat_grid.addWidget(QLabel("종류별"), 3, 0)
        self.stat_grid.addWidget(self.lbl_kinds, 3, 1, 1, 3)
        self.stat_grid.addWidget(QLabel("위치별"), 4, 0)
        self.stat_grid.addWidget(self.lbl_dies, 4, 1, 1, 3)
        v.addWidget(g2)

        g3 = QGroupBox("경보")
        l3 = QVBoxLayout(g3)
        self.alarms = QListWidget()
        self.alarms.setMaximumHeight(90)
        self.alarms.setFocusPolicy(Qt.FocusPolicy.NoFocus)
        l3.addWidget(self.alarms)
        v.addWidget(g3)

        g4 = QGroupBox("최근 결과")
        l4 = QVBoxLayout(g4)
        self.table = QTableWidget(0, 5)
        self.table.setHorizontalHeaderLabels(["순번", "시각", "원판", "결과", "불량 다이"])
        self.table.verticalHeader().setVisible(False)
        self.table.setEditTriggers(QTableWidget.EditTrigger.NoEditTriggers)
        self.table.setFocusPolicy(Qt.FocusPolicy.NoFocus)
        hh = self.table.horizontalHeader()
        hh.setSectionResizeMode(QHeaderView.ResizeMode.ResizeToContents)
        hh.setStretchLastSection(True)
        l4.addWidget(self.table)
        v.addWidget(g4, 1)
        self.max_rows = int(cfg["ui"].get("recent_rows", 50))

    def show_event(self, ev: dict):
        if ev["event"] in ("INSPECTED", "INSPECT_FAIL"):
            res = ev["result"]
            no = ev.get("disc_no")
            name = f"{no:02d}번" if isinstance(no, int) else "번호 ?"
            self.lbl_disc.setText(f"{name}  {RESULT_KO.get(res, res)}")
            self.lbl_disc.setStyleSheet(f"background:{_rcolor(res).name()};color:white;border-radius:6px;")
            dies = {d["id"]: d for d in ev.get("dies", [])}
            for k, c in self.cells.items():
                c.set_state(dies.get(k))
            if ev["event"] == "INSPECTED":
                det = f"각도 {ev['angle_deg']:+.1f}° · 처리 {ev['proc_ms']:.0f} ms · 시도 {ev.get('attempts', 1)}회"
                if ev.get("warning"):
                    det += f"\n▲ {ev['warning']}"
            else:
                det = f"■ {ev.get('reason', '')}"
                self.lbl_debug.clear()
            self.lbl_detail.setText(det)
            self._add_row(ev)
        elif ev["event"] in ("SPC_ALARM", "CAM1_STALE", "CAM1_RECOVERED"):
            mark = {"alarm": "■", "warning": "▲"}.get(ev.get("level"), "·")
            self.alarms.insertItem(0, f"{ev['time'][11:19]} {mark} {ev['message']}")

    def _add_row(self, ev):
        self.table.insertRow(0)
        no = ev.get("disc_no")
        bad = ", ".join(f"D{d['id']} {d['label']}" for d in ev.get("dies", []) if d["state"] != "OK")
        if ev["event"] == "INSPECT_FAIL":
            bad = ev.get("reason", "")
        vals = [str(ev["seq"]), ev["time"][11:19], f"{no:02d}" if isinstance(no, int) else "?",
                RESULT_KO.get(ev["result"], ev["result"]), bad]
        for i, v in enumerate(vals):
            it = QTableWidgetItem(v)
            if i == 3:
                it.setForeground(_rcolor(ev["result"]))
            self.table.setItem(0, i, it)
        while self.table.rowCount() > self.max_rows:
            self.table.removeRow(self.table.rowCount() - 1)

    def show_stats(self, s: dict):
        self.stat["total"].setText(str(s["total"]))
        self.stat["ok"].setText(str(s["ok"]))
        self.stat["ng"].setText(str(s["ng"]))
        self.stat["unknown"].setText(str(s["unknown"]))
        self.stat["yield"].setText("–" if s["yield_pct"] is None else f"{s['yield_pct']:.1f} %")
        self.stat["ids_unread"].setText(str(s["ids_unread"]))
        self.lbl_kinds.setText(" · ".join(f"{k} {v}" for k, v in s["kinds"].items()))
        self.lbl_dies.setText(" · ".join(f"{k} {v}" for k, v in s["dies"].items()))

    def show_debug(self, img: np.ndarray):
        pm = QPixmap.fromImage(_np_to_qimage(img))
        self.lbl_debug.setPixmap(pm.scaledToWidth(self.width() - 30, Qt.TransformationMode.SmoothTransformation))


class MainWindow(QMainWindow):
    def __init__(self, cfg: dict, runner: LineRunner, title_src: str):
        super().__init__()
        self.cfg = cfg
        self.runner = runner
        self.setWindowTitle(f"다이 검사 — {title_src}")
        self.resize(1700, 950)
        self.view = VideoView(cfg)
        self.side = SidePanel(cfg)
        central = QWidget()
        h = QHBoxLayout(central)
        h.setContentsMargins(0, 0, 0, 0)
        h.addWidget(self.view, 1)
        line = QFrame()
        line.setFrameShape(QFrame.Shape.VLine)
        h.addWidget(line)
        h.addWidget(self.side)
        self.setCentralWidget(central)

        tb = QToolBar("조작")
        tb.setMovable(False)
        self.addToolBar(tb)
        self.act_pause = self._act(tb, "일시정지 (Space)", "Space", self.toggle_pause)
        self._act(tb, "한 장 넘기기 (N)", ["N", "Right"], self.step_once)
        self._act(tb, "스크린샷 (S)", "S", self.screenshot)
        self._act(tb, "다시 판정 (R)", "R", self.reset_tracking)
        tb.addSeparator()
        self._act(tb, "결과 폴더 열기", None, self.open_results)
        self._act(tb, "끝내기 (Ctrl+Q)", "Ctrl+Q", self.close)

        self.lbl_status = QLabel("")
        self.statusBar().addWidget(self.lbl_status, 1)
        self.src_info = runner.source.info()

        self.worker = LineWorker(runner, int(cfg["ui"].get("view_width", 1280)))
        self.worker.stepped.connect(self.on_step)
        self.worker.failed.connect(self.on_fail)
        self.worker.start()

    def _act(self, tb, text, keys, slot):
        a = QAction(text, self)
        if keys:
            keys = keys if isinstance(keys, list) else [keys]
            a.setShortcuts([QKeySequence(k) for k in keys])
            a.setShortcutContext(Qt.ShortcutContext.ApplicationShortcut)
        a.triggered.connect(slot)
        tb.addAction(a)
        return a

    # ---- 조작 ----
    def toggle_pause(self):
        p = self.worker.toggle_pause()
        self.view.paused = p
        self.act_pause.setText("재개 (Space)" if p else "일시정지 (Space)")
        self.view.update()

    def step_once(self):
        self.worker.step_once()
        self.view.paused = True
        self.act_pause.setText("재개 (Space)")

    def reset_tracking(self):
        self.worker.request_reset()
        self.statusBar().showMessage("추적을 초기화했습니다 — 화면에 있는 원판을 다시 판정합니다", 4000)

    def screenshot(self):
        d = resolve(self.cfg["output"]["screenshots_dir"])
        stamp = datetime.now().strftime("%Y%m%d_%H%M%S")
        p = d / f"{stamp}_화면.png"
        d.mkdir(parents=True, exist_ok=True)
        self.grab().save(str(p))
        f = self.runner.last_frame
        if f is not None:
            imwrite(d / f"{stamp}_원본.png", f.image)
        self.statusBar().showMessage(f"스크린샷 저장: {p}", 5000)

    def open_results(self):
        d = resolve(self.cfg["output"]["results_dir"])
        d.mkdir(parents=True, exist_ok=True)
        QDesktopServices.openUrl(QUrl.fromLocalFile(str(d)))

    # ---- 라인 결과 받기 ----
    def on_step(self, p: dict):
        for ev in p.get("events", []):
            self.side.show_event(ev)
        if "stats" in p:
            self.side.show_stats(p["stats"])
        if p.get("debug") is not None:
            self.side.show_debug(p["debug"])
        if p.get("finished"):
            self.statusBar().showMessage("입력이 끝났습니다 (모든 원판 처리 완료)", 0)
            return
        self.view.set_frame(p)
        if "image" in p:
            info = self.src_info
            src = {"sim": "합성 영상", "camera": f"카메라 {info.get('index', '')}번", "folder": "사진 폴더"}.get(info["kind"], "")
            extra = f" · {p['frame_name']}" if p.get("frame_name") else ""
            self.lbl_status.setText(
                f"입력: {src}{extra} · 프레임 {p['frame_index']} · {p['fps']:.1f} fps · 처리 {p['proc_ms']:.0f} ms · "
                f"카메라 {'정상' if p['camera_ok'] else '■ 끊김'} · 저장: {self.runner.writer.jsonl_path}")

    def on_fail(self, msg: str):
        QMessageBox.critical(self, "오류", f"검사 중 오류가 났습니다.\n\n{msg}")

    def closeEvent(self, e):
        self.worker.stop()
        self.worker.wait(3000)
        try:
            self.runner.source.close()
        finally:
            self.runner.close()
        super().closeEvent(e)


def run_gui(cfg: dict, runner: LineRunner, title_src: str) -> int:
    app = QApplication.instance() or QApplication([])
    app.setFont(QFont("Malgun Gothic", 10))
    w = MainWindow(cfg, runner, title_src)
    w.show()
    if os.environ.get("INSPECTION_UI_SMOKE"):  # 시험용: 잠깐 띄웠다가 닫기
        from PySide6.QtCore import QTimer
        QTimer.singleShot(int(os.environ["INSPECTION_UI_SMOKE"]), w.close)
    return app.exec()
