"""한 카메라의 픽업·팔레트 A/B 시야 확인. 실행만으로 카메라를 열지 않는다."""
import argparse
from collections import deque
import os
from pathlib import Path
import time

import cv2
import numpy as np
from PySide6.QtCore import QPointF, QRectF, Qt, QTimer, Signal
from PySide6.QtGui import QColor, QFont, QFontDatabase, QImage, QPainter, QPen, QPolygonF
from PySide6.QtWidgets import (QApplication, QCheckBox, QComboBox, QDialog, QFileDialog, QGroupBox, QHBoxLayout,
                              QLabel, QMainWindow, QPushButton, QSlider, QSpinBox, QVBoxLayout, QWidget)

from .bench_vision import BenchVision, EMPTY, OCCUPIED, UNKNOWN, manual_slot_boxes, stable_observation
from .capture import Camera
from .desk_slot_link import DeskSlotLink
from .detection import DetectorSettings
from .vision import VisionJob, VisionWorker
from .model import (BRIGHTNESS_DEFAULT, BRIGHTNESS_MAX, BRIGHTNESS_MIN, DEFAULT_SETTINGS, REGIONS,
                    Layout, fit_image, image_point, is_fresh, pixel_distance, rectangle)


NAMES = {"PICK": "픽업 받침", "A": "팔레트 A", "B": "팔레트 B"}
COLORS = {"PICK": "#19c6bd", "A": "#f9bf3b", "B": "#c593ff"}


def configure_app(app):
    app.setStyle("Fusion")
    if os.name == "nt":
        # offscreen에서도 한글이 네모로 표시되지 않게 PC의 시스템 글꼴을 사용한다.
        font = Path(os.environ.get("WINDIR", "C:/Windows")) / "Fonts" / "malgun.ttf"
        if font.is_file():
            QFontDatabase.addApplicationFont(str(font))
        app.setFont(QFont("Malgun Gothic", 10))


class ImagePane(QWidget):
    dragged = Signal(object, object)
    clicked = Signal(object)

    def __init__(self, parent=None):
        super().__init__(parent)
        self.image = QImage()
        self.offset = (0, 0)
        self.boxes = {}
        self.detections = []
        self.slot_marks = []
        self.points = []
        self.start = None
        self.drag_enabled = False
        self.setMinimumSize(160, 110)

    def set_frame(self, frame, offset=(0, 0)):
        self.offset = offset
        if frame is None or not frame.size:
            self.image = QImage()
            self.detections = []
        else:
            frame = np.ascontiguousarray(frame)
            h, w = frame.shape[:2]
            self.image = QImage(frame.data, w, h, frame.strides[0], QImage.Format.Format_BGR888).copy()
        self.update()

    def original_point(self, position):
        if self.image.isNull():
            return None
        point = image_point((position.x(), position.y()), (self.width(), self.height()),
                            (self.image.width(), self.image.height()))
        return None if point is None else (point[0] + self.offset[0], point[1] + self.offset[1])

    def mousePressEvent(self, event):
        if event.button() != Qt.MouseButton.LeftButton:
            return
        point = self.original_point(event.position())
        if point is not None:
            if self.drag_enabled:
                self.start = point
            else:
                self.clicked.emit(point)

    def mouseReleaseEvent(self, event):
        if event.button() != Qt.MouseButton.LeftButton:
            return
        point = self.original_point(event.position())
        if self.start is not None and point is not None:
            self.dragged.emit(self.start, point)
        self.start = None

    def paintEvent(self, event):
        painter = QPainter(self)
        painter.fillRect(self.rect(), QColor("#121b2a"))
        if self.image.isNull():
            painter.setPen(QColor("#aebdd1"))
            painter.drawText(self.rect(), Qt.AlignmentFlag.AlignCenter, "영상 대기")
            return
        scale, ox, oy = fit_image((self.width(), self.height()), (self.image.width(), self.image.height()))
        painter.drawImage(QRectF(ox, oy, self.image.width() * scale, self.image.height() * scale), self.image)
        for name, (x, y, w, h) in self.boxes.items():
            painter.setPen(QPen(QColor(COLORS[name]), 2))
            r = QRectF(ox + x * scale, oy + y * scale, w * scale, h * scale)
            painter.drawRect(r)
            painter.drawText(QPointF(r.left() + 5, r.top() + 19), NAMES[name])
        painter.setClipRect(QRectF(ox, oy, self.image.width() * scale, self.image.height() * scale))
        def screen_point(point):
            return QPointF(ox + (float(point[0]) - self.offset[0]) * scale,
                           oy + (float(point[1]) - self.offset[1]) * scale)
        for result in self.detections:
            color = QColor("#34ed99" if result.state == "CANDIDATE" else "#ffb85c")
            painter.setPen(QPen(color, 2))
            if result.pallet is not None:
                painter.drawPolygon(QPolygonF([screen_point(p) for p in result.pallet]))
            for i, circle in enumerate(result.circles, 1):
                painter.drawPolygon(QPolygonF([screen_point(p) for p in circle.outline]))
                center = screen_point(circle.center)
                painter.drawLine(QPointF(center.x() - 6, center.y()), QPointF(center.x() + 6, center.y()))
                painter.drawLine(QPointF(center.x(), center.y() - 6), QPointF(center.x(), center.y() + 6))
                painter.drawText(QPointF(center.x() + 7, center.y() - 8), f"원형 {i}")
        for number, center, color in self.slot_marks:
            pt = screen_point(center)
            painter.setBrush(QColor("#142033"))
            painter.setPen(QPen(QColor(color), 2))
            painter.drawEllipse(pt, 11, 11)
            painter.drawText(QRectF(pt.x() - 10, pt.y() - 10, 20, 20), Qt.AlignmentFlag.AlignCenter, str(number))
        painter.setBrush(Qt.BrushStyle.NoBrush)
        local = [(p[0] - self.offset[0], p[1] - self.offset[1]) for p in self.points]
        painter.setPen(QPen(QColor("#ff5a75"), 2))
        visible = []
        for x, y in local:
            if 0 <= x < self.image.width() and 0 <= y < self.image.height():
                pt = QPointF(ox + x * scale, oy + y * scale)
                painter.drawEllipse(pt, 5, 5)
                visible.append(pt)
        if len(visible) == 2:
            painter.drawLine(visible[0], visible[1])


class PalletCentersDialog(QDialog):
    def __init__(self, parent, frame, region, result):
        super().__init__(parent)
        self.setWindowTitle("빈 팔레트 · 네 칸 중심 지정")
        self.resize(500, 500)
        self.frame = frame
        self.quad = None if result is None else result.pallet
        self.centers = []
        column = QVBoxLayout(self)
        self.hint = QLabel()
        self.hint.setWordWrap(True)
        column.addWidget(self.hint)
        self.pane = ImagePane()
        x, y, w, h = region
        self.pane.set_frame(frame[y:y+h, x:x+w], (x, y))
        self.pane.clicked.connect(self.add_center)
        column.addWidget(self.pane, 1)
        row = QHBoxLayout()
        row.addWidget(MainWindow.button("다시 찍기", self.clear_centers))
        row.addWidget(MainWindow.button("취소", self.reject))
        self.save = MainWindow.button("네 칸 저장", self.accept)
        row.addWidget(self.save)
        column.addLayout(row)
        self.refresh()

    def clear_centers(self):
        self.centers.clear()
        self.refresh()

    def add_center(self, point):
        if len(self.centers) < 4:
            self.centers.append(point)
            self.refresh()

    def refresh(self):
        self.pane.slot_marks = [(i, point, "#59dfff") for i, point in enumerate(self.centers, 1)]
        self.pane.update()
        self.save.setEnabled(False)
        if len(self.centers) == 4:
            try:
                manual_slot_boxes(self.quad, self.centers, self.frame.shape)
            except ValueError as exc:
                self.hint.setText(str(exc) + " 다시 찍기를 눌러 주세요.")
                return
            self.save.setEnabled(True)
            self.hint.setText("번호가 맞으면 네 칸 저장을 누르세요.")
        else:
            directions = ("왼쪽 위", "오른쪽 위", "왼쪽 아래", "오른쪽 아래")
            number = len(self.centers) + 1
            self.hint.setText(f"{number}번 {directions[number - 1]}의 원형 받침 가운데를 클릭하세요.")


def demo_frame():
    """실제 대상의 인식 성능과 무관한 화면 조작용 합성 영상."""
    import cv2
    frame = np.full((720, 1280, 3), (73, 84, 91), np.uint8)
    cv2.rectangle(frame, (45, 80), (380, 620), (42, 45, 48), -1)
    cv2.putText(frame, "PICKUP", (100, 120), cv2.FONT_HERSHEY_SIMPLEX, 1, (210, 210, 210), 2)
    for x0 in (470, 880):
        cv2.rectangle(frame, (x0, 170), (x0 + 310, 530), (212, 212, 212), -1)
        for dx, dy in ((80, 95), (230, 95), (80, 265), (230, 265)):
            center = (x0 + dx, 170 + dy)
            cv2.circle(frame, center, 62, (225, 225, 225), -1)
            cv2.circle(frame, center, 62, (186, 186, 186), 2)
            cv2.circle(frame, center, 55, (212, 212, 212), -1)
            cv2.circle(frame, center, 54, (199, 199, 199), 1)
    cv2.circle(frame, (210, 350), 60, (240, 240, 240), -1)
    cv2.circle(frame, (270, 350), 8, (42, 45, 48), -1)
    return frame


class MainWindow(QMainWindow):
    def __init__(self, camera_factory=Camera):
        super().__init__()
        self.camera_factory = camera_factory
        self.vision = VisionWorker()
        self.vision.start()
        self.vision_epoch = 0
        self.vision_results = {}
        self.vision_frame = None
        self.vision_requested = None
        self.vision_sampled_at = None
        self.vision_submit_at = -100.0
        self.frame_counter = 0
        self.frozen_frame_id = None
        self.sampled_at = None
        self.source = None
        self.source_id = ""
        self.raw = None
        self.frozen = None
        self.layout = None
        self.mode = None
        self.measurements = []
        self.sequence = -1
        self.demo = False
        self.capture_healthy = False
        self.brightness_lut = None
        self.bench_vision = BenchVision()
        self.bench_context = None
        self.bench_frames = deque(maxlen=3)
        self.bench_marks = []
        try:
            self.desk_slot_link = DeskSlotLink.load()
            self.desk_slot_link_error = False
        except (OSError, TypeError, ValueError):
            self.desk_slot_link = None
            self.desk_slot_link_error = True
        self.setWindowTitle("R4 · CAM3 웨이퍼·팔레트 받침 검출")
        self.resize(1200, 920)
        root = QWidget()
        self.setCentralWidget(root)
        column = QVBoxLayout(root)
        title = QLabel("CAM3 형상 검출  |  웨이퍼 원형 + 팔레트 사각 틀·원형 받침")
        title.setStyleSheet("font-size:20px; font-weight:700; padding:8px")
        column.addWidget(title)
        row = QHBoxLayout()
        self.device = QSpinBox()
        self.device.setRange(0, 9)
        self.backend = QComboBox()
        self.backend.addItem("기본 연결 (Windows)", "dshow")
        self.backend.addItem("대체 연결 (Windows)", "msmf")
        self.backend.addItem("자동 연결", "any")
        self.backend.setCurrentIndex(0 if os.name == "nt" else 2)
        self.resolution = QComboBox()
        self.resolution.addItems(["1280 × 720", "1920 × 1080", "640 × 480"])
        row.addWidget(QLabel("카메라 번호"))
        row.addWidget(self.device)
        row.addWidget(self.backend)
        row.addWidget(self.resolution)
        row.addWidget(self.button("웹캠 연결", self.connect_camera))
        row.addWidget(self.button("연결 끊기", self.disconnect))
        row.addWidget(self.button("모의 영상", self.start_demo))
        column.addLayout(row)
        self.status = QLabel("웹캠 연결 또는 모의 영상을 눌러 시작하세요")
        self.status.setWordWrap(True)
        self.status.setStyleSheet("background:#e7eef9; color:#18324e; padding:8px; font-weight:600")
        column.addWidget(self.status)
        row = QHBoxLayout()
        for name in REGIONS:
            row.addWidget(self.button(NAMES[name] + " 영역 지정", lambda checked=False, n=name: self.select_region(n)))
        self.freeze_button = self.button("화면 멈춤", self.toggle_freeze)
        row.addWidget(self.freeze_button)
        row.addWidget(self.button("홈 크기 재기", self.start_measurement))
        row.addWidget(self.button("구역 초기화", self.clear_regions))
        column.addLayout(row)
        options = QHBoxLayout()
        self.auto_detect = QCheckBox("형상 자동 찾기")
        self.auto_detect.setChecked(True)
        self.min_diameter = QSpinBox()
        self.min_diameter.setRange(4, 500)
        self.min_diameter.setValue(16)
        self.min_diameter.setSuffix(" px")
        self.min_diameter.setToolTip("원본 영상 기준. 글자 등 작은 원을 함께 찾으면 값을 올려 보세요.")
        self.edge_threshold = QSpinBox()
        self.edge_threshold.setRange(15, 160)
        self.edge_threshold.setValue(65)
        self.edge_threshold.setToolTip("낮추면 약한 윤곽도 찾지만 잡음이 늘 수 있습니다.")
        options.addWidget(self.auto_detect)
        options.addWidget(QLabel("최소 원 지름"))
        options.addWidget(self.min_diameter)
        options.addWidget(QLabel("윤곽 기준"))
        options.addWidget(self.edge_threshold)
        options.addWidget(QLabel("초록: 형상 후보 / 주황: 일부·여러 후보. 빈 칸 판정은 별도입니다."), 1)
        column.addLayout(options)
        self.auto_detect.toggled.connect(self.settings_changed)
        self.min_diameter.valueChanged.connect(self.settings_changed)
        self.edge_threshold.valueChanged.connect(self.settings_changed)
        brightness_row = QHBoxLayout()
        self.brightness_slider = QSlider(Qt.Orientation.Horizontal)
        self.brightness = QSpinBox()
        for control in (self.brightness_slider, self.brightness):
            control.setRange(BRIGHTNESS_MIN, BRIGHTNESS_MAX)
            control.setSingleStep(10)
            control.setValue(BRIGHTNESS_DEFAULT)
            control.setToolTip("카메라에서 받은 영상을 밝히거나 어둡게 합니다. 100%는 원본입니다.")
        self.brightness.setSuffix(" %")
        self.brightness_slider.valueChanged.connect(self.brightness.setValue)
        self.brightness.valueChanged.connect(self.brightness_slider.setValue)
        self.brightness.valueChanged.connect(self.brightness_changed)
        brightness_row.addWidget(QLabel("영상 밝기"))
        brightness_row.addWidget(self.brightness_slider, 1)
        brightness_row.addWidget(self.brightness)
        brightness_row.addWidget(self.button("100%로 복원", lambda: self.brightness.setValue(BRIGHTNESS_DEFAULT)))
        column.addLayout(brightness_row)
        self.hint = QLabel("세 구역을 지정하면 윤곽과 중심을 찾습니다. 사각 틀 전체에 주변 여유를 포함하세요.")
        self.hint.setWordWrap(True)
        column.addWidget(self.hint)
        self.setup_bench_controls(column)
        self.overview = ImagePane()
        self.overview.setMinimumHeight(300)
        self.overview.dragged.connect(self.set_region)
        self.overview.clicked.connect(self.measure_point)
        column.addWidget(self.overview, 3)
        crops = QHBoxLayout()
        self.crops, self.region_labels = {}, {}
        for name in REGIONS:
            group = QGroupBox(NAMES[name])
            box = QVBoxLayout(group)
            pane = ImagePane()
            pane.clicked.connect(self.measure_point)
            label = QLabel("영역 미지정")
            label.setWordWrap(True)
            box.addWidget(pane, 1)
            box.addWidget(label)
            crops.addWidget(group, 1)
            self.crops[name], self.region_labels[name] = pane, label
        column.addLayout(crops, 2)
        row = QHBoxLayout()
        row.addWidget(self.button("구역 설정 저장", self.save_settings))
        row.addWidget(self.button("구역 설정 불러오기", self.load_settings))
        row.addWidget(QLabel("확대는 화면 표시용입니다. 원본에 없는 홈 정보를 복원하지 않습니다."), 1)
        column.addLayout(row)
        note = QLabel("형상 결과와 책상 기준 비교는 원본 픽셀 기준입니다. 물리적 칸 번호·홈 방향·로봇 좌표 보정은 별도입니다.")
        note.setWordWrap(True)
        column.addWidget(note)
        self.timer = QTimer(self)
        self.timer.timeout.connect(self.poll)
        self.timer.start(50)

    def setup_bench_controls(self, column):
        switch = QCheckBox("로봇 연동 준비 · 픽업 기준 및 빈 칸 비교")
        column.addWidget(switch)
        self.bench_box = QGroupBox("책상 시험 · 카메라와 팔레트 위치 고정")
        self.bench_box.setVisible(False)
        box = QVBoxLayout(self.bench_box)
        row = QHBoxLayout()
        self.bench_pallet = QComboBox()
        self.bench_pallet.addItems(("A", "B"))
        self.bench_slot = QSpinBox()
        self.bench_slot.setRange(1, 4)
        row.addWidget(self.button("픽업 기준 저장", lambda: self.remember_bench("pick")))
        row.addWidget(QLabel("팔레트"))
        row.addWidget(self.bench_pallet)
        row.addWidget(self.button("전체 빈 팔레트 저장", lambda: self.remember_bench("empty")))
        row.addWidget(QLabel("화면 칸 번호"))
        row.addWidget(self.bench_slot)
        row.addWidget(self.button("웨이퍼 넣은 칸 저장", lambda: self.remember_bench("occupied")))
        row.addStretch()
        box.addLayout(row)
        self.bench_status = QLabel("픽업 기준점과 빈 팔레트 등록을 기다립니다.")
        self.bench_status.setWordWrap(True)
        box.addWidget(self.bench_status)
        column.addWidget(self.bench_box)
        switch.toggled.connect(self.bench_box.setVisible)
        switch.toggled.connect(self.reset_bench_observations)
        self.bench_pallet.currentIndexChanged.connect(self.reset_bench_observations)

    def reset_bench_observations(self, *_args):
        self.bench_frames.clear()
        self.bench_marks = []
        self.bench_status.setText("최근 영상에서 픽업 위치와 팔레트를 확인하는 중입니다.")

    def sync_bench_context(self):
        if self.layout is None:
            return
        context = (self.source_id, self.layout.size, tuple(sorted(self.layout.regions.items())),
                   self.brightness.value(), tuple(self.detector_options().items()))
        if context != self.bench_context:
            self.bench_vision = BenchVision()
            self.bench_context = context
            self.reset_bench_observations()

    def remember_bench(self, kind):
        if (self.demo or self.frozen is not None or not self.capture_healthy
                or self.vision_frame is None or self.vision_sampled_at is None
                or not is_fresh(self.vision_sampled_at, time.monotonic(), True)):
            self.hint.setText("실시간 검출 화면에서 손을 치우고 다시 등록하세요.")
            return
        self.sync_bench_context()
        name = self.bench_pallet.currentText()
        result = self.vision_results.get(name)
        try:
            if kind == "pick":
                x, y = self.bench_vision.remember_pick(self.vision_results.get("PICK"))
                message = f"픽업 기준 저장 완료 · ({x:.1f}, {y:.1f}) px"
            elif kind == "empty":
                frame = self.vision_frame
                centers = None
                region = self.layout.regions.get(name)
                if region is None:
                    raise ValueError(f"먼저 팔레트 {name} 영역을 지정하고 실시간으로 돌아가세요.")
                if result is None or result.pallet is None or result.state != "CANDIDATE" or len(result.circles) != 4:
                    dialog = PalletCentersDialog(self, frame, region, result)
                    if dialog.exec() != QDialog.DialogCode.Accepted:
                        return
                    centers = dialog.centers
                self.bench_vision.remember_empty(name, frame, result, centers)
                message = f"팔레트 {name}의 전체 빈 기준 저장 완료"
            else:
                index = self.bench_slot.value() - 1
                self.bench_vision.remember_occupied(name, index, self.vision_frame, result)
                message = f"팔레트 {name} 화면 {index + 1}번의 채운 기준 저장 완료"
        except ValueError as exc:
            self.hint.setText(str(exc))
            return
        self.reset_bench_observations()
        self.hint.setText(message)

    def observe_bench(self, job, results):
        if self.bench_box.isHidden() or job.frozen or self.demo:
            return
        self.sync_bench_context()
        if self.bench_frames and job.frame_id <= self.bench_frames[-1][0]:
            return
        name = self.bench_pallet.currentText()
        sample = self.bench_vision.observe(name, job.frame, results)
        self.bench_frames.append((job.frame_id, job.sampled_at, sample))
        stable = stable_observation([item[2] for item in self.bench_frames if job.sampled_at - item[1] <= 1.0])
        if stable.pick_center is None:
            pick = "픽업 위치 미확인"
        else:
            x, y = stable.pick_center
            pick = f"웨이퍼 중심 ({x:.1f}, {y:.1f}) px"
            if stable.pick_offset is not None:
                dx, dy = stable.pick_offset
                pick += f" · 기준 대비 ({dx:+.1f}, {dy:+.1f}) px"
        words = {EMPTY: "빈 칸 후보", OCCUPIED: "원판 있음 후보", UNKNOWN: "미확인"}
        colors = {EMPTY: "#34ed99", OCCUPIED: "#ffb85c", UNKNOWN: "#59dfff"}
        reference = self.bench_vision.pallets.get(name)
        self.bench_marks = []
        if reference is not None and sample.pallet_visible:
            for number, (slot, state) in enumerate(zip(reference.slots, stable.slot_states), 1):
                x, y, width, height = slot.box
                self.bench_marks.append((number, (x + width // 2, y + height // 2), colors[state]))
        slots = []
        for index, state in enumerate(stable.slot_states):
            label = words[state]
            if reference is None or reference.slots[index].occupied is None:
                label = "등록 전"
            slots.append(f"{index + 1}번 {label}")
        summary = f"{pick} | 팔레트 {name}  " + " · ".join(slots)
        if self.desk_slot_link is not None:
            preview = self.desk_slot_link.preview(name, self.layout, stable)
            summary += "\n책상 이송 미리보기 · " + preview
        elif self.desk_slot_link_error:
            summary += "\n책상 이송 미리보기 · 슬롯 연결 설정을 확인하세요"
        self.bench_status.setText(summary)

    @staticmethod
    def button(text, callback):
        button = QPushButton(text)
        button.setMinimumHeight(32)
        button.clicked.connect(callback)
        return button

    def reset_scene(self, source_id):
        self.invalidate_detection()
        self.bench_vision = BenchVision()
        self.bench_context = None
        self.frame_counter = 0
        self.frozen_frame_id = None
        self.sampled_at = None
        self.source_id = source_id
        self.raw, self.frozen, self.layout = None, None, None
        self.mode = None
        self.measurements = []
        self.capture_healthy = False
        self.sequence = -1
        self.freeze_button.setText("화면 멈춤")
        self.overview.drag_enabled = False
        self.overview.boxes = {}
        self.overview.points = []
        self.overview.set_frame(None)
        for name in REGIONS:
            self.crops[name].set_frame(None)
            self.region_labels[name].setText("영역 미지정")

    def stop_source(self):
        if self.source is not None:
            if not self.source.close():
                self.hint.setText("카메라 읽기가 종료 대기 중입니다. 드라이버가 반환되면 다시 연결하세요.")
                return False
            self.source = None
        self.demo = False
        return True

    def connect_camera(self):
        if not self.stop_source():
            return
        size = tuple(map(int, self.resolution.currentText().split(" × ")))
        self.reset_scene(f"camera:{self.device.value()}:{self.backend.currentData()}:{size[0]}x{size[1]}")
        self.source = self.camera_factory(self.device.value(), self.backend.currentData(), size)
        self.source.start()
        self.status.setText("카메라 연결 중 — 다른 카메라 앱을 닫아 주세요")

    def disconnect(self):
        if self.stop_source():
            self.reset_scene("")
            self.status.setText("연결 종료 — 대상 상태 미확인")

    def start_demo(self):
        if not self.stop_source():
            return
        self.reset_scene("demo")
        self.demo = True
        self.accept_frame(demo_frame())
        for name, region in {"PICK": (40, 70, 350, 560), "A": (440, 140, 370, 420),
                             "B": (850, 140, 370, 420)}.items():
            self.layout.set_region(name, region)
        self.render()
        self.status.setText("모의 영상 — 실제 카메라·대상 인식 시험 결과가 아닙니다")

    def accept_frame(self, frame, received_at=None):
        size = (frame.shape[1], frame.shape[0])
        if self.layout is None or self.layout.size != size:
            if self.layout is not None:
                self.hint.setText("영상 크기가 바뀌어 구역을 초기화했습니다. 다시 지정하세요.")
            self.invalidate_detection()
            self.layout = Layout(self.source_id, size)
            self.layout.detector_settings = self.detector_options()
            self.layout.brightness_percent = self.brightness.value()
            self.frozen, self.mode, self.measurements = None, None, []
            self.overview.drag_enabled = False
            self.freeze_button.setText("화면 멈춤")
        self.raw = frame
        self.frame_counter += 1
        self.sampled_at = time.monotonic() if received_at is None else received_at
        self.capture_healthy = True
        self.render()

    def poll(self):
        if self.demo:
            self.detection_tick()
            return
        if self.source is None:
            return
        frame, received_at, sequence, healthy, reason = self.source.snapshot()
        self.capture_healthy = is_fresh(received_at, time.monotonic(), healthy)
        if not self.capture_healthy:
            self.invalidate_detection()
            self.status.setText("영상 미확인 · " + reason + " — 오래된 화면으로 상태를 판단하지 마세요")
            # 정지 화면은 측정용으로만 유지하고 실시간/확대 화면의 오래된 영상은 지운다.
            if self.frozen is None:
                self.overview.set_frame(None)
                for name in REGIONS:
                    self.crops[name].set_frame(None)
            else:
                self.render()
            for name in REGIONS:
                if self.layout and name in self.layout.regions:
                    self.region_labels[name].setText("현재 영상 미확인 · 형상 관측 보류")
            return
        if frame is not None and sequence != self.sequence:
            self.sequence = sequence
            self.accept_frame(frame, received_at)
        self.detection_tick()
        if self.layout:
            prefix = "정지 화면 · 측정용" if self.frozen is not None else "실시간 수신"
            raw = self.frozen if self.frozen is not None else self.raw
            dark = raw is not None and raw[::16, ::16].max() <= 12
            note = ("원본 영상이 매우 어두움 · 조명과 렌즈 확인" if dark else
                    "카메라/로봇/팔레트를 옮기면 구역과 보정을 다시 확인하세요")
            self.status.setText(f"{prefix} · 실제 해상도 {self.layout.size[0]} × {self.layout.size[1]} · {note}")

    def ensure_frozen(self):
        if self.raw is None or not (self.demo or self.capture_healthy):
            self.hint.setText("새 영상을 수신하거나 모의 영상으로 시작하세요.")
            return False
        if self.frozen is None:
            self.frozen = self.raw.copy()
            self.frozen_frame_id = self.frame_counter
            self.invalidate_detection()
            self.freeze_button.setText("실시간으로 돌아가기")
        return True

    def toggle_freeze(self):
        if self.frozen is None:
            self.ensure_frozen()
        else:
            self.frozen, self.mode, self.measurements = None, None, []
            self.frozen_frame_id = None
            self.invalidate_detection()
            self.overview.drag_enabled = False
            self.freeze_button.setText("화면 멈춤")
        self.render()

    def select_region(self, name):
        if not self.ensure_frozen():
            return
        self.mode = name
        self.measurements = []
        self.overview.drag_enabled = True
        self.hint.setText(NAMES[name] + ": 위쪽 전체 영상에서 사각형을 드래그하세요. 영상은 잠시 멈춥니다.")
        self.render()

    def set_region(self, start, end):
        if self.mode not in REGIONS or self.layout is None:
            return
        try:
            self.layout.set_region(self.mode, rectangle(start, end, self.layout.size))
        except ValueError as exc:
            self.hint.setText(str(exc))
            return
        self.invalidate_detection()
        name = self.mode
        self.mode = None
        self.overview.drag_enabled = False
        self.hint.setText(NAMES[name] + " 지정 완료. 다음 구역을 지정하거나 실시간으로 돌아가세요.")
        self.render()

    def start_measurement(self):
        if not self.ensure_frozen():
            return
        self.mode = "measure"
        self.measurements = []
        self.overview.drag_enabled = False
        self.hint.setText("전체 또는 확대 영상에서 홈 양끝을 차례로 클릭하세요. 원본 픽셀 간격만 측정합니다.")
        self.render()

    def measure_point(self, point):
        if self.mode != "measure" or self.frozen is None:
            return
        if len(self.measurements) == 2:
            self.measurements = []
        self.measurements.append(point)
        distance = pixel_distance(self.measurements)
        self.hint.setText("두 번째 점을 클릭하세요" if distance is None else
                         f"원본 영상의 두 점 간격: {distance:.2f} px · mm/각도 정확도 판정이 아닙니다")
        self.render()

    def clear_regions(self):
        self.invalidate_detection()
        if self.layout is not None:
            self.layout.regions.clear()
        self.mode, self.measurements = None, []
        self.overview.drag_enabled = False
        self.hint.setText("구역 초기화 완료. 픽업·팔레트 A·B를 다시 지정하세요.")
        self.render()

    def render(self):
        frame = self.vision_frame
        if frame is None:
            raw = self.frozen if self.frozen is not None else self.raw
            if raw is not None:
                frame = self.adjust_brightness(raw)
        if frame is None or self.layout is None:
            return
        if not self.demo and not self.capture_healthy and self.frozen is None:
            return
        self.overview.detections = list(self.vision_results.values())
        self.overview.slot_marks = self.bench_marks
        self.overview.boxes = self.layout.regions.copy()
        self.overview.points = self.measurements[:]
        self.overview.set_frame(frame)
        for name in REGIONS:
            pane = self.crops[name]
            pane.slot_marks = self.bench_marks if name == self.bench_pallet.currentText() else []
            pane.points = self.measurements[:]
            result = self.vision_results.get(name)
            pane.detections = [result] if result is not None else []
            region = self.layout.regions.get(name)
            if region is None:
                pane.set_frame(None)
                self.region_labels[name].setText("영역 미지정")
            else:
                x, y, w, h = region
                pane.set_frame(frame[y:y+h, x:x+w], (x, y))
                if not self.auto_detect.isChecked():
                    observation = "자동 찾기 꺼짐"
                elif not self.demo and not self.capture_healthy:
                    observation = "현재 영상 미확인"
                elif result is None:
                    observation = "형상 분석 대기"
                else:
                    observation = result.message
                    if name == "PICK" and len(result.circles) == 1:
                        cx, cy = result.circles[0].center
                        observation += f" · 중심 ({cx:.1f}, {cy:.1f}) px"
                prefix = "정지 영상" if self.frozen is not None else "관측 영상"
                self.region_labels[name].setText(f"{prefix} · 원본 {w} × {h} px\n" + observation)

    def detector_options(self):
        return {"edgeThreshold": self.edge_threshold.value(), "minDiameterPx": self.min_diameter.value()}

    def invalidate_detection(self):
        self.vision_epoch += 1
        self.vision_results = {}
        self.vision_frame = None
        self.vision_requested = None
        self.vision_sampled_at = None
        self.reset_bench_observations()
        if hasattr(self, "overview"):
            self.overview.detections = []
            for pane in self.crops.values():
                pane.detections = []

    def settings_changed(self, *args):
        self.invalidate_detection()
        if self.layout is not None:
            self.layout.detector_settings = self.detector_options()
        self.render()

    def brightness_changed(self, value):
        self.brightness_lut = (None if value == BRIGHTNESS_DEFAULT else
                               np.clip(np.rint(np.arange(256) * (value / 100)), 0, 255).astype(np.uint8))
        if self.layout is not None:
            self.layout.brightness_percent = value
        self.settings_changed()

    def adjust_brightness(self, frame):
        return frame if self.brightness_lut is None else cv2.LUT(frame, self.brightness_lut)

    def detection_tick(self):
        now = time.monotonic()
        packet = self.vision.take_latest()
        if packet is not None:
            job, results = packet
            if (job.epoch == self.vision_epoch and self.auto_detect.isChecked()
                    and job.frozen == (self.frozen is not None)
                    and (self.demo or self.capture_healthy)
                    and (job.frozen or self.demo or now - job.sampled_at <= 1.0)):
                self.vision_results = results
                self.vision_frame = job.frame
                self.vision_sampled_at = job.sampled_at
                self.observe_bench(job, results)
                self.render()
        if (self.frozen is None and not self.demo and self.vision_sampled_at is not None
                and now - self.vision_sampled_at > 1.0):
            self.invalidate_detection()
            self.render()
        if (not self.auto_detect.isChecked() or self.layout is None or not self.layout.regions
                or not (self.demo or self.capture_healthy)):
            return
        frame = self.frozen if self.frozen is not None else self.raw
        if frame is None:
            return
        frame_id = self.frozen_frame_id if self.frozen is not None else self.frame_counter
        key = (self.vision_epoch, frame_id, self.frozen is not None)
        if key == self.vision_requested:
            return
        if self.vision_requested is not None and now - self.vision_submit_at < 0.15:
            return
        settings = DetectorSettings(self.edge_threshold.value(), self.min_diameter.value())
        adjusted = self.adjust_brightness(frame)
        if adjusted is frame:
            adjusted = frame.copy()
        job = VisionJob(self.vision_epoch, frame_id, self.frozen is not None, adjusted,
                        self.layout.regions.copy(), settings, self.sampled_at or now)
        if self.vision.submit(job):
            self.vision_requested = key
            self.vision_submit_at = now

    def save_settings(self):
        if self.layout is None or not self.layout.regions:
            self.hint.setText("먼저 영상을 열고 구역을 지정하세요.")
            return
        DEFAULT_SETTINGS.parent.mkdir(parents=True, exist_ok=True)
        path, _ = QFileDialog.getSaveFileName(self, "구역 설정 저장 — 영상은 저장하지 않음",
                                             str(DEFAULT_SETTINGS), "JSON 설정 (*.json)")
        if path:
            try:
                self.layout.detector_settings = self.detector_options()
                self.layout.brightness_percent = self.brightness.value()
                self.layout.save(path)
                self.hint.setText("구역·검출·밝기 설정을 저장했습니다. 영상은 저장하지 않았습니다: " + path)
            except (OSError, ValueError) as exc:
                self.hint.setText("저장 실패: " + str(exc))

    def load_settings(self):
        if self.layout is None:
            self.hint.setText("먼저 웹캠 또는 모의 영상을 여세요.")
            return
        path, _ = QFileDialog.getOpenFileName(self, "현재 카메라의 구역 설정 불러오기",
                                             str(DEFAULT_SETTINGS), "JSON 설정 (*.json)")
        if path:
            try:
                layout = Layout.load(path, self.source_id, self.layout.size)
                # 첫 위젯 변경 신호가 layout 설정을 갱신하므로 먼저 불러온 값을 복사한다.
                options = dict(layout.detector_settings)
                self.layout = layout
                self.invalidate_detection()
                self.edge_threshold.setValue(options["edgeThreshold"])
                self.min_diameter.setValue(options["minDiameterPx"])
                self.brightness.setValue(layout.brightness_percent)
                self.mode, self.measurements = None, []
                self.overview.drag_enabled = False
                self.hint.setText("구역을 불러왔습니다. 실제 배치와 맞는지 확인하세요. 이동한 팔레트는 다시 지정해야 합니다.")
                self.render()
            except (OSError, ValueError, TypeError) as exc:
                self.hint.setText("불러오기 실패: " + str(exc))

    def closeEvent(self, event):
        self.timer.stop()
        self.vision.close()
        if self.source is not None:
            self.source.close()
        event.accept()


def main():
    parser = argparse.ArgumentParser(description="CAM3 세 구역 시야 확인 · 카메라는 연결 버튼을 눌러 엽니다")
    parser.add_argument("--demo", action="store_true", help="실제 카메라 없이 합성 영상으로 시작")
    args = parser.parse_args()
    app = QApplication([])
    configure_app(app)
    window = MainWindow()
    if args.demo:
        window.start_demo()
    window.show()
    return app.exec()


if __name__ == "__main__":
    raise SystemExit(main())
