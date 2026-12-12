"""Measure matched coordinates and draw circles at G54 targets."""
from __future__ import annotations

import argparse
from dataclasses import dataclass, replace
from pathlib import Path
import csv
import json
import math
import os
import re
import sqlite3
import sys
from tempfile import NamedTemporaryFile
import threading
import time

if not getattr(sys, 'frozen', False):
    sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import cv2
import numpy as np
from PySide6.QtCore import Qt, QStandardPaths, QTimer, QUrl, Signal
from PySide6.QtGui import QDesktopServices, QFont, QFontDatabase, QImage, QPixmap
from PySide6.QtWidgets import (
    QApplication, QCheckBox, QComboBox, QDoubleSpinBox, QFileDialog, QFormLayout,
    QGridLayout, QHBoxLayout, QHeaderView, QLabel, QLineEdit, QMainWindow, QMessageBox,
    QPlainTextEdit, QPushButton, QSizePolicy, QSpinBox, QTabWidget, QTableWidget, QTableWidgetItem,
    QVBoxLayout, QWidget,
)

from aligned_mark import (
    CIRCLE_DIAMETER_MM, circle_targets, draw_planned_rings, mark_defects, mark_point, mark_wafer_map,
    scan_wafer_map, work_ring_pixels,
)
from alignment_profile import AlignmentProfile
from camera_settings import CameraSettings
from engine import BenchCamera, BenchPlotter, G54Plotter, check_status, fresh_frame, manual_step, ready_session, work_xyz
from r1_link import MarkSetup, R1Link
from standalone_mark import StandaloneMarker
from r5.camera import Camera
from r5.geometry import Calibration, DIES, transform
from r5.plotter import MANUAL_JOG_MAX_MM, MAX_XY_FEED_MM_MIN, MIN_XY_FEED_MM_MIN, MotionError
from r5.vision import detect
from r5.workflow import stable_capture


POINTS = {**DIES, '확인점': (0., 0.),
          '좌상 모서리': (-10.5, 10.5), '우상 모서리': (10.5, 10.5),
          '우하 모서리': (10.5, -10.5), '좌하 모서리': (-10.5, -10.5)}
CHECK_ROW = len(DIES)
OUTER_ROWS = range(CHECK_ROW+1, len(POINTS))
DEFAULT_BELT_ROWS = (365, 750)  # 1920×1080 원본 화면에서 추정한 초기 위치
PREVIEW_TONE = np.rint(255 * (np.arange(256) / 255) ** 1.15).astype(np.uint8)
PREVIEW_SHARPEN = np.array([[0., -.10, 0.], [-.10, 1.40, -.10], [0., -.10, 0.]], dtype=np.float32)
COM_PORT = re.compile(r'COM[1-9][0-9]*')


def load_mark_offsets(path, default):
    try:
        data = json.loads(path.read_text(encoding='utf-8'))
        offsets = data['x_mm'], data['y_mm']
        if all(type(value) in (int, float) and abs(value) <= MANUAL_JOG_MAX_MM for value in offsets):
            return offsets
    except (OSError, ValueError, TypeError, KeyError):
        pass
    return default


@dataclass
class Reference:
    pose: object
    binding: dict
    pixels: list
    belt_rows: tuple[int, int] | None = None
    belt_x_padding: tuple[int, int] = (0, 0)

    @classmethod
    def from_pose(cls, pose, binding, belt_rows=None, belt_x_padding=(0, 0)):
        pixels = transform(pose, list(POINTS.values()))
        if belt_rows is not None:
            height, width = binding['height'], binding['width']
            top, bottom = belt_rows
            tl, tr, br, bl = pixels[OUTER_ROWS]
            if not 0 <= top < bottom < height:
                raise ValueError(f'벨트 위·아래 Y를 원본 영상의 0~{height - 1} px 안에서 입력하세요.')
            if not top <= min(tl[1], tr[1]) < max(bl[1], br[1]) <= bottom:
                raise ValueError('벨트 위·아래 Y가 스티커 P1~P4를 위아래로 감싸도록 입력하세요.')

            def side_at_y(upper, lower, y):
                delta = lower - upper
                if delta[1] <= 0:
                    raise ValueError('시험용 원판의 P1·P2가 화면 위쪽을 향하도록 놓으세요.')
                return upper[0] + (y - upper[1]) * delta[0] / delta[1]

            top_left, top_right = side_at_y(tl, bl, top), side_at_y(tr, br, top)
            bottom_left, bottom_right = side_at_y(tl, bl, bottom), side_at_y(tr, br, bottom)
            if not (top_left < top_right and bottom_left < bottom_right):
                raise ValueError('보정점의 좌우 순서가 올바르지 않습니다. 원판 방향을 확인하세요.')
            pad_left, pad_right = belt_x_padding
            top_left -= pad_left
            bottom_left -= pad_left
            top_right += pad_right
            bottom_right += pad_right
            if not (0 <= top_left < top_right < width and 0 <= bottom_left < bottom_right < width):
                raise ValueError('확장한 보정점이 화면을 벗어납니다. 원판 방향과 벨트 경계를 확인하세요.')
            pixels[OUTER_ROWS] = [(top_left, top), (top_right, top),
                                  (bottom_right, bottom), (bottom_left, bottom)]
        return cls(pose, binding, pixels.tolist(), belt_rows, belt_x_padding)


def calibration_rows(reference, work):
    if (reference is not None and reference.belt_rows is not None) or all(i in work for i in OUTER_ROWS):
        return OUTER_ROWS
    return range(CHECK_ROW)


@dataclass
class PendingPair:
    row: int
    status: dict
    origin: tuple


def planned_ring_pixels(calibration, plan):
    targets = [dict(target) for target in plan.targets]
    circle_targets(calibration, plan.detection, targets)
    return work_ring_pixels(calibration, targets)


class AlignmentWindow(QMainWindow):
    completed = Signal(object, object)
    progress = Signal(str)

    def __init__(self, settings_path, stream=None, *, mark_x_offset_mm=0., disc_entry_inset_px=None):
        super().__init__()
        self.stream = stream            # WPF 운전 화면용 영상 내보내기 (기본 None = 꺼짐, --stream-port)
        self.streamed_stamp = None
        self.settings = CameraSettings.load(settings_path)
        self.settings_folder = settings_path.parent
        self.mark_offsets_path = self.settings_folder / 'plotter_mark_offsets.json'
        self.mark_x_offset_mm, self.mark_y_offset_mm = load_mark_offsets(self.mark_offsets_path,
                                                                        (mark_x_offset_mm, 0.))
        self.disc_entry_inset_px = disc_entry_inset_px
        self.plotter_port_path = self.settings_folder / 'plotter_port.txt'
        self.preview_key = None
        self.camera = self.plotter = None
        self.reference = self.origin = None
        self.pending_pair = None
        self.work = {}
        self.heights = {}
        self.height_origin = None
        self.park = self.park_origin = None
        self.current_xy = None
        self.busy = False
        self.recovering_plotter = False
        self.standalone = None
        self.prepared_map = None
        self.planned_rings = ()
        self.r1 = R1Link(settings_path.parent, self.log_r1, self.show_r1_state,
                         self.set_position, self.progress.emit, get_plotter=lambda: self.plotter,
                         simulated=True, disc_entry_inset_px=disc_entry_inset_px)
        self.stop_locked = False
        self.update_mark_title()
        self.resize(1090, 750)
        self.build()
        self.completed.connect(self.finish)
        self.progress.connect(self.status.setText)
        self.timer = QTimer(self)
        self.timer.timeout.connect(self.preview)
        self.timer.setTimerType(Qt.TimerType.PreciseTimer)
        self.timer.start(33)
        self.mqtt_timer = QTimer(self)
        self.mqtt_timer.timeout.connect(self.update_r1)
        if disc_entry_inset_px is not None:
            self.mqtt_timer.setTimerType(Qt.TimerType.PreciseTimer)
        self.mqtt_timer.start(16 if disc_entry_inset_px is not None else 80)
        self.refresh()

    @property
    def simulated(self):
        return self.mode.currentIndex() == 0

    def build(self):
        root = QWidget()
        self.setCentralWidget(root)
        layout = QVBoxLayout(root)
        connection = QHBoxLayout()
        self.mode = QComboBox()
        self.mode.addItems(['가상 시험', '실제 장치'])
        self.mode.currentIndexChanged.connect(lambda: self.r1.set_stop_mode(self.simulated))
        self.mode.currentIndexChanged.connect(self.refresh)
        self.mode.currentIndexChanged.connect(self.set_mqtt_host)
        connection.addWidget(self.mode)
        connection.addWidget(QLabel('CAM2 번호'))
        self.camera_number = QSpinBox()
        self.camera_number.setRange(0, 15)
        self.camera_number.setValue(self.settings.index)
        connection.addWidget(self.camera_number)
        self.camera_button = QPushButton('CAM2 연결')
        self.camera_button.clicked.connect(self.toggle_camera)
        connection.addWidget(self.camera_button)
        try:
            saved_port = self.plotter_port_path.read_text(encoding='utf-8').strip().upper()
        except (OSError, UnicodeError):
            saved_port = ''
        connection.addWidget(QLabel('플로터 포트'))
        self.port = QLineEdit(saved_port if COM_PORT.fullmatch(saved_port) else '')
        self.port.setPlaceholderText('COM 번호')
        self.port.setToolTip('장치 관리자에서 확인한 플로터의 COM 번호를 입력하세요.')
        self.port.setMaximumWidth(80)
        connection.addWidget(self.port)
        self.plotter_button = QPushButton('플로터 연결')
        self.plotter_button.clicked.connect(self.toggle_plotter)
        connection.addWidget(self.plotter_button)
        self.recover_plotter_button = QPushButton('플로터 정지 복구')
        self.recover_plotter_button.clicked.connect(self.recover_plotter)
        connection.addWidget(self.recover_plotter_button)
        connection.addStretch()
        self.stop_button = QPushButton('즉시 정지')
        self.stop_button.clicked.connect(self.stop)
        connection.addWidget(self.stop_button)
        layout.addLayout(connection)
        self.status = QLabel('CAM2를 연결해 웨이퍼 중심을 측정하세요.')
        self.status.setWordWrap(True)
        self.status.setStyleSheet('background: #e1eef4; padding: 8px;')
        layout.addWidget(self.status)
        body = QHBoxLayout()
        left = QVBoxLayout()
        self.video = QLabel('CAM2 영상 대기')
        self.video.setStyleSheet('background: #182b35; color: white;')
        self.video.setAlignment(Qt.AlignmentFlag.AlignCenter)
        self.video.setMinimumSize(430, 310)
        self.video.setSizePolicy(QSizePolicy.Policy.Ignored, QSizePolicy.Policy.Ignored)
        left.addWidget(self.video, 1)
        image_bar = QHBoxLayout()
        self.image_size = QLabel('사진 좌표 단위 px')
        image_bar.addWidget(self.image_size, 1)
        self.sharp_preview = QCheckBox('선명하게')
        self.sharp_preview.setChecked(True)
        image_bar.addWidget(self.sharp_preview)
        self.zoom = QComboBox()
        for name, factor in [('전체', 1), ('선택한 점 2배', 2), ('선택한 점 4배', 4)]:
            self.zoom.addItem(name, factor)
        image_bar.addWidget(self.zoom)
        left.addLayout(image_bar)
        self.table = QTableWidget(len(POINTS), 5)
        self.table.setHorizontalHeaderLabels(['점', '사진 X (px)', '사진 Y (px)', '작업 X (mm)', '작업 Y (mm)'])
        self.table.horizontalHeader().setSectionResizeMode(QHeaderView.ResizeMode.Stretch)
        self.table.setSelectionBehavior(QTableWidget.SelectionBehavior.SelectRows)
        self.table.setEditTriggers(QTableWidget.EditTrigger.NoEditTriggers)
        self.table.setMaximumHeight(188)
        for i, name in enumerate(POINTS):
            self.table.setItem(i, 0, QTableWidgetItem(name))
        self.table.selectRow(0)
        self.table.currentCellChanged.connect(self.refresh_selection)
        left.addWidget(self.table)
        profile_bar = QHBoxLayout()
        self.save_profile_button = QPushButton('마킹 설정 저장')
        self.save_profile_button.clicked.connect(self.save_alignment)
        profile_bar.addWidget(self.save_profile_button)
        self.load_profile_button = QPushButton('저장한 설정 불러오기')
        self.load_profile_button.clicked.connect(self.load_alignment)
        profile_bar.addWidget(self.load_profile_button)
        profile_bar.addStretch()
        left.addLayout(profile_bar)
        body.addLayout(left, 1)

        self.controls = QTabWidget()
        self.controls.setMaximumWidth(390)
        panel = QWidget()
        self.controls.addTab(panel, 'XY 좌표')
        right = QVBoxLayout(panel)
        self.measure = QPushButton('다이 중심 4개 측정')
        self.measure.clicked.connect(self.capture_centres)
        right.addWidget(self.measure)
        self.belt_extension = QCheckBox('P1~P4를 벨트 범위로 확장')
        self.belt_extension.setToolTip('위·아래 Y와 좌우 여유는 다음에 다이 중심 4개 측정을 누를 때 적용됩니다.')
        right.addWidget(self.belt_extension)
        self.belt_inputs = QWidget()
        belt_fields = QGridLayout(self.belt_inputs)
        belt_fields.setContentsMargins(0, 0, 0, 0)
        self.belt_top, self.belt_bottom = QSpinBox(), QSpinBox()
        self.belt_left_padding, self.belt_right_padding = QSpinBox(), QSpinBox()
        fields = (
            (self.belt_top, '위 Y (px)', DEFAULT_BELT_ROWS[0]),
            (self.belt_bottom, '아래 Y (px)', DEFAULT_BELT_ROWS[1]),
            (self.belt_left_padding, '왼쪽 여유 (px)', 0),
            (self.belt_right_padding, '오른쪽 여유 (px)', 0),
        )
        for index, (box, label, value) in enumerate(fields):
            row, column = divmod(index, 2)
            box.setRange(0, 9999)
            box.setValue(value)
            belt_fields.addWidget(QLabel(label), row, 2 * column)
            belt_fields.addWidget(box, row, 2 * column + 1)
        self.belt_inputs.setVisible(False)
        self.belt_extension.toggled.connect(self.belt_inputs.setVisible)
        self.mode.currentIndexChanged.connect(lambda index: self.belt_extension.setChecked(index == 1))
        right.addWidget(self.belt_inputs)
        note = QLabel('웨이퍼와 카메라를 고정하세요. 표에서 점을 고른 다음 홀더의 펜촉 위치를 해당 십자에 맞춰 기록합니다.')
        note.setWordWrap(True)
        right.addWidget(note)
        self.coords = QLabel('현재 G54 —')
        right.addWidget(self.coords)
        jog = QFormLayout()
        self.dx, self.dy = QDoubleSpinBox(), QDoubleSpinBox()
        for box in (self.dx, self.dy):
            box.setRange(-MANUAL_JOG_MAX_MM, MANUAL_JOG_MAX_MM)
            box.setSingleStep(.1)
            box.setDecimals(2)
        self.dx.setValue(1.)
        self.feed = QSpinBox()
        self.feed.setRange(MIN_XY_FEED_MM_MIN, MAX_XY_FEED_MM_MIN)
        self.feed.setValue(60)
        jog.addRow('X 이동량 (mm)', self.dx)
        jog.addRow('Y 이동량 (mm)', self.dy)
        jog.addRow('속도 (mm/min)', self.feed)
        right.addLayout(jog)
        self.clear = QCheckBox('펜을 뺐고 작업대와 이동 경로를 비웠습니다.')
        self.clear.toggled.connect(self.refresh)
        right.addWidget(self.clear)
        self.move = QPushButton('입력한 만큼 XY 이동')
        self.move.clicked.connect(self.jog)
        right.addWidget(self.move)
        self.record = QPushButton('선택한 행에 현재 G54 기록')
        self.record.clicked.connect(self.record_pair)
        right.addWidget(self.record)
        self.verify_pending = QPushButton('홀더를 비킨 뒤 기준점 확인 · 저장')
        self.verify_pending.clicked.connect(self.verify_pending_pair)
        right.addWidget(self.verify_pending)
        self.pending_status = QLabel()
        self.pending_status.setWordWrap(True)
        right.addWidget(self.pending_status)
        self.cancel_pending = QPushButton('임시 기록 취소')
        self.cancel_pending.clicked.connect(self.discard_pending)
        right.addWidget(self.cancel_pending)
        self.export = QPushButton('측정표 CSV 저장')
        self.export.clicked.connect(self.save_pairs)
        right.addWidget(self.export)
        self.validation = QLabel('확인점은 네 다이 사이 중앙입니다. 불량 자동 마킹은 바깥 모서리 보정을 권장합니다.')
        self.validation.setWordWrap(True)
        right.addWidget(self.validation)
        right.addStretch()
        self.controls.addTab(self.build_mark_panel(), 'Z · 마킹')
        self.controls.addTab(self.build_standalone_panel(), 'CAM2 단독')
        self.controls.addTab(self.build_r1_panel(), 'R1 · MQTT')
        body.addWidget(self.controls)
        layout.addLayout(body, 1)

    def build_mark_panel(self):
        panel = QWidget()
        layout = QVBoxLayout(panel)
        offsets = QHBoxLayout()
        self.mark_offset_x, self.mark_offset_y = QDoubleSpinBox(), QDoubleSpinBox()
        for axis, box, value in (('X', self.mark_offset_x, self.mark_x_offset_mm),
                                 ('Y', self.mark_offset_y, self.mark_y_offset_mm)):
            box.setDecimals(2)
            box.setRange(-MANUAL_JOG_MAX_MM, MANUAL_JOG_MAX_MM)
            box.setSingleStep(.1)
            box.setSuffix(' mm')
            box.setValue(value)
            box.setAccessibleName(f'플로터 마킹 {axis} 보정량')
            offsets.addWidget(QLabel(f'{axis} 보정'))
            offsets.addWidget(box)
        self.save_mark_offsets_button = QPushButton('XY 보정 저장')
        self.save_mark_offsets_button.setToolTip('G54 마킹 좌표에 더할 X·Y 보정량을 저장합니다. 자동 운전을 끈 뒤 수정하세요.')
        self.save_mark_offsets_button.clicked.connect(self.save_mark_offsets)
        offsets.addWidget(self.save_mark_offsets_button)
        layout.addLayout(offsets)
        self.current_z = QLabel('현재 G54 Z —')
        layout.addWidget(self.current_z)
        read = QPushButton('현재 Z 높이 읽기')
        self.read_z = read
        read.clicked.connect(lambda: self.read_height())
        layout.addWidget(read)
        form = QFormLayout()
        self.dz = QDoubleSpinBox()
        self.dz.setDecimals(2)
        self.dz.setRange(-1., 1.)
        self.dz.setSingleStep(.1)
        form.addRow('Z 이동량 (mm)', self.dz)
        layout.addLayout(form)
        self.z_clear = QCheckBox('Z 이동 구역을 비웠고 펜 높이를 지켜봅니다.')
        self.z_clear.toggled.connect(self.refresh)
        layout.addWidget(self.z_clear)
        self.z_move = QPushButton('입력한 만큼 Z 이동')
        self.z_move.clicked.connect(self.jog_z)
        layout.addWidget(self.z_move)
        self.height_record = {}
        self.height_labels = {}
        for key, name in [('up', '올림'), ('down', '접촉')]:
            row = QHBoxLayout()
            button = QPushButton(f'현재 Z를 {name} 높이로 기록')
            button.clicked.connect(lambda checked=False, key=key: self.read_height(key))
            self.height_record[key] = button
            row.addWidget(button)
            status = QLabel('—')
            self.height_labels[key] = status
            row.addWidget(status)
            layout.addLayout(row)
        instruction = QLabel('원판과 같은 높이의 연습지에서 펜이 충분히 뜨는 높이와 살짝 닿는 높이를 각각 기록하세요.')
        instruction.setWordWrap(True)
        layout.addWidget(instruction)
        self.park_button = QPushButton('현재 XY를 대기 위치로 기록')
        self.park_button.clicked.connect(lambda: self.read_height('park'))
        layout.addWidget(self.park_button)
        self.park_label = QLabel('대기 G54 —')
        layout.addWidget(self.park_label)
        self.mark_choice = QLabel('기록한 다이 행을 선택하세요.')
        self.mark_choice.setWordWrap(True)
        layout.addWidget(self.mark_choice)
        self.mark_clear = QCheckBox('펜 높이·서보 동작·XY 경로와 원판 고정을 확인했습니다.')
        self.mark_clear.toggled.connect(self.refresh)
        layout.addWidget(self.mark_clear)
        self.mark_button = QPushButton('선택한 좌표에 원형 마킹 · 복귀')
        self.mark_button.clicked.connect(lambda: self.start_mark())
        layout.addWidget(self.mark_button)
        self.auto_mark_button = QPushButton('CAM2 불량 자동 마킹 · 1장')
        self.auto_mark_button.clicked.connect(lambda: self.start_mark(automatic=True))
        layout.addWidget(self.auto_mark_button)
        layout.addStretch()
        return panel

    def update_mark_title(self):
        title = ('CAM2 · 다이 중심과 플로터 좌표 맞춤 시험 · 마킹 '
                 f'X {self.mark_x_offset_mm:+.2f} / Y {self.mark_y_offset_mm:+.2f} mm')
        if self.disc_entry_inset_px is not None:
            title += ' · R1 외곽 감지'
        self.setWindowTitle(title)

    def save_mark_offsets(self):
        if self.busy or self.r1.armed:
            return
        x_mm, y_mm = self.mark_offset_x.value(), self.mark_offset_y.value()
        temporary = None
        try:
            self.mark_offsets_path.parent.mkdir(parents=True, exist_ok=True)
            with NamedTemporaryFile(mode='w', encoding='utf-8', dir=self.mark_offsets_path.parent,
                                    suffix='.tmp', delete=False) as handle:
                temporary = Path(handle.name)
                json.dump({'x_mm': x_mm, 'y_mm': y_mm}, handle, indent=2, allow_nan=False)
                handle.write('\n')
            temporary.replace(self.mark_offsets_path)
        except OSError as error:
            self.status.setText(f'플로터 XY 보정 저장 실패 · {error}')
            return
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)
        self.mark_x_offset_mm, self.mark_y_offset_mm = x_mm, y_mm
        if self.plotter is not None:
            self.plotter.mark_x_offset_mm, self.plotter.mark_y_offset_mm = x_mm, y_mm
        self.mark_clear.setChecked(False)
        self.standalone_clear.setChecked(False)
        self.r1_clear.setChecked(False)
        self.update_mark_title()
        self.status.setText(f'플로터 마킹 보정 저장 · G54 X {x_mm:+.2f} / Y {y_mm:+.2f} mm')

    def refresh_selection(self):
        if hasattr(self, 'mark_choice'):
            self.refresh()

    def build_standalone_panel(self):
        panel = QWidget()
        layout = QVBoxLayout(panel)
        instructions = QLabel('벨트를 멈추고 원판 한 장을 보정 영역에 놓으세요. G54 좌표는 플로터 기준 mm입니다.')
        instructions.setWordWrap(True)
        layout.addWidget(instructions)
        self.compute_map_button = QPushButton('웨이퍼맵 좌표 계산')
        self.compute_map_button.clicked.connect(self.compute_wafer_map)
        layout.addWidget(self.compute_map_button)
        self.wafer_map_table = QTableWidget(len(DIES), 4)
        self.wafer_map_table.setHorizontalHeaderLabels(['다이', '판정', '중심 X, Y', '마킹 X, Y'])
        header = self.wafer_map_table.horizontalHeader()
        header.setSectionResizeMode(QHeaderView.ResizeMode.Stretch)
        for column, width in ((0, 48), (1, 78)):
            header.setSectionResizeMode(column, QHeaderView.ResizeMode.Fixed)
            self.wafer_map_table.setColumnWidth(column, width)
        self.wafer_map_table.verticalHeader().hide()
        self.wafer_map_table.setEditTriggers(QTableWidget.EditTrigger.NoEditTriggers)
        self.wafer_map_table.setMaximumHeight(165)
        self.show_wafer_map()
        layout.addWidget(self.wafer_map_table)
        self.standalone_clear = QCheckBox('벨트 정지·원판 고정·펜 경로를 확인했습니다.')
        self.standalone_clear.toggled.connect(self.refresh)
        layout.addWidget(self.standalone_clear)
        layout.addWidget(QLabel(f'원 지름 {CIRCLE_DIAMETER_MM:g} mm · 이동·복귀는 XY 좌표 탭의 속도를 사용합니다.'))
        self.mark_map_button = QPushButton('계산 좌표 마킹')
        self.mark_map_button.clicked.connect(self.mark_prepared_map)
        layout.addWidget(self.mark_map_button)
        continuous_note = QLabel('연속 마킹은 펜을 올리고 작업대를 비워 시작하세요. 원판은 매번 고정하세요.')
        continuous_note.setWordWrap(True)
        layout.addWidget(continuous_note)
        self.standalone_button = QPushButton('CAM2 단독 자동 마킹 시작')
        self.standalone_button.clicked.connect(self.toggle_standalone)
        layout.addWidget(self.standalone_button)
        self.standalone_virtual_wafer = QPushButton('가상 원판 넣기 / 빼기')
        self.standalone_virtual_wafer.clicked.connect(self.toggle_standalone_wafer)
        layout.addWidget(self.standalone_virtual_wafer)
        layout.addStretch()
        return panel

    def show_wafer_map(self, plan=None):
        inspected = {row['id']: row['label'] for row in plan.inspection.rows} if plan else {}
        targets = {item['die']: item['work_mm'] for item in plan.targets} if plan else {}
        for index, die in enumerate(DIES):
            centre = plan.centres[index] if plan else None
            target = targets.get(die)
            self.wafer_map_table.setItem(index, 0, QTableWidgetItem(die))
            self.wafer_map_table.setItem(index, 1, QTableWidgetItem(inspected.get(die, '—')))
            for column, point in ((2, centre), (3, target)):
                text = f'{point[0]:.3f}, {point[1]:.3f}' if point is not None else '—'
                item = QTableWidgetItem(text)
                if point is not None:
                    item.setToolTip(f'G54 X {point[0]:.3f} mm · Y {point[1]:.3f} mm')
                self.wafer_map_table.setItem(index, column, item)

    def invalidate_wafer_map(self):
        self.prepared_map = None
        self.planned_rings = ()
        self.show_wafer_map()

    def toggle_standalone_wafer(self):
        self.camera.toggle_virtual_wafer()
        if self.prepared_map is not None:
            self.invalidate_wafer_map()
            self.refresh()

    def compute_wafer_map(self):
        if not self.compute_map_button.isEnabled():
            return
        self.invalidate_wafer_map()
        try:
            setup = self.mark_setup()
        except (MotionError, ValueError) as error:
            self.status.setText(str(error))
            self.refresh()
            return

        def done(result):
            plan, _ = result
            try:
                self.planned_rings = planned_ring_pixels(setup.calibration, plan)
            except (MotionError, ValueError, np.linalg.LinAlgError) as error:
                self.status.setText(str(error))
                return
            self.show_wafer_map(plan)
            self.prepared_map = (setup, plan) if plan.targets else None
            self.status.setText('예정 원 표시 · 마킹 버튼을 누르면 이동합니다.'
                                if plan.targets else '정상 원판 · 마킹할 불량이 없습니다.')

        self.execute('CAM2 웨이퍼맵과 G54 좌표 계산 중', lambda: scan_wafer_map(setup), done)

    def mark_prepared_map(self):
        if not self.mark_map_button.isEnabled():
            return
        setup, plan = self.prepared_map
        setup = replace(setup, feed=self.feed.value())
        self.prepared_map = None
        self.planned_rings = ()
        self.standalone_clear.setChecked(False)
        self.mark_clear.setChecked(False)
        self.r1_clear.setChecked(False)

        def done(result):
            self.set_position(result.status)
            self.show_wafer_map(plan)
            if result.state == 'VERIFIED':
                self.status.setText(f'{", ".join(result.dies)} 마킹 확인 · 펜 상승 및 대기 위치 복귀')
            else:
                detail = result.reason or '목표 위치에 새 원형 자국을 확인하지 못했습니다.'
                self.status.setText(f'NG · 마킹 검증 실패 · 대기 위치 복귀 · {detail}')

        self.execute('원판의 판정과 좌표를 새 영상에서 확인 중',
                     lambda: mark_wafer_map(setup, plan, self.progress.emit), done)

    def toggle_standalone(self):
        if self.standalone is not None:
            self.standalone.stop()
            self.status.setText('CAM2 단독 자동 마킹 종료 요청')
            self.refresh()
            return
        if self.busy or self.r1.armed or not (self.simulated or self.standalone_clear.isChecked()):
            return
        try:
            marker = StandaloneMarker(self.mark_setup())
        except (MotionError, ValueError) as error:
            self.status.setText(str(error))
            return
        self.standalone = marker
        self.mark_clear.setChecked(False)
        self.r1_clear.setChecked(False)
        self.standalone_clear.setChecked(False)
        self.execute('플로터 대기 위치와 빈 작업대 확인 중', lambda: marker.run(self.progress.emit),
                     self.status.setText)

    def build_r1_panel(self):
        panel = QWidget()
        layout = QVBoxLayout(panel)
        broker = QFormLayout()
        self.mqtt_host = QLineEdit('127.0.0.1')
        self.mqtt_port = QSpinBox()
        self.mqtt_port.setRange(1, 65535)
        self.mqtt_port.setValue(1883)
        broker.addRow('MQTT 브로커', self.mqtt_host)
        broker.addRow('포트', self.mqtt_port)
        layout.addLayout(broker)
        self.mqtt_button = QPushButton('MQTT 연결')
        self.mqtt_button.clicked.connect(self.toggle_mqtt)
        layout.addWidget(self.mqtt_button)
        self.mqtt_state = QLabel('MQTT 연결 대기')
        self.mqtt_state.setWordWrap(True)
        layout.addWidget(self.mqtt_state)
        self.r1_clear = QCheckBox('펜 대기, 이동 경로와 R1·R2 고정부 연동을 확인했습니다.')
        self.r1_clear.setStyleSheet('QCheckBox {spacing: 6px;}')
        layout.addWidget(self.r1_clear)
        self.r1_button = QPushButton('R1 자동 운전 켜기')
        self.r1_button.clicked.connect(self.toggle_r1)
        layout.addWidget(self.r1_button)
        self.arrival_diagnostic_button = QPushButton('도착 진단 시작')
        self.arrival_diagnostic_button.clicked.connect(self.toggle_arrival_diagnostic)
        layout.addWidget(self.arrival_diagnostic_button)
        photos = QPushButton('마킹 사진 폴더 열기')
        photos.clicked.connect(self.open_r1_photos)
        layout.addWidget(photos)
        self.virtual_wafer = QPushButton('가상 원판 넣기 / 빼기')
        self.virtual_wafer.clicked.connect(lambda: self.camera.toggle_virtual_wafer())
        layout.addWidget(self.virtual_wafer)
        self.r1_log = QPlainTextEdit()
        self.r1_log.setReadOnly(True)
        self.r1_log.setMaximumBlockCount(200)
        layout.addWidget(self.r1_log, 1)
        return panel

    def log_r1(self, message):
        self.r1_log.appendPlainText(time.strftime('%H:%M:%S  ') + message)

    def toggle_arrival_diagnostic(self):
        if self.r1.arrival_diagnostic is not None:
            self.r1.stop_arrival_diagnostic()
        else:
            try:
                self.r1.start_arrival_diagnostic()
            except MotionError as error:
                self.log_r1(str(error))
        self.refresh()

    def open_r1_photos(self):
        try:
            folder = self.r1.photo_root
            folder.mkdir(parents=True, exist_ok=True)
            if not QDesktopServices.openUrl(QUrl.fromLocalFile(str(folder))):
                raise OSError('사진 폴더를 열 수 없습니다.')
        except OSError as error:
            self.log_r1(f'마킹 사진 폴더 · {error}')

    def show_r1_state(self, message):
        self.mqtt_state.setText(message)
        self.log_r1(message)

    def set_mqtt_host(self):
        if hasattr(self, 'mqtt_host') and self.r1.client is None:
            self.mqtt_host.setText('127.0.0.1' if self.simulated else '')

    def toggle_mqtt(self):
        try:
            if self.r1.client is not None:
                self.r1.disconnect()
            else:
                host = self.mqtt_host.text().strip()
                if not host:
                    raise ValueError('MQTT 브로커 주소를 입력하세요.')
                self.r1.connect(host, self.mqtt_port.value(), self.simulated)
        except (ImportError, OSError, RuntimeError, sqlite3.Error, ValueError) as error:
            self.show_r1_state(f'MQTT 연결 실패 · {error}')
        self.refresh()

    def toggle_r1(self):
        if self.r1.setup:
            self.r1.disarm('R1 자동 운전 해제')
        else:
            try:
                if not self.simulated and not self.r1_clear.isChecked():
                    raise MotionError('실물 펜 높이, 이동 경로와 R1·R2 고정부 연동을 확인하세요.')
                self.r1.arm(self.mark_setup())
                self.invalidate_wafer_map()
            except (MotionError, ValueError) as error:
                self.show_r1_state(str(error))
        self.r1_clear.setChecked(False)
        self.refresh()

    def mark_setup(self):
        if (not self.camera or not self.plotter or self.pending_pair or not self.park or not self.reference
                or set(self.heights) != {'up', 'down'} or not self.origin):
            raise MotionError('CAM2, 플로터, 보정점, 펜 높이와 대기 위치를 준비하세요.')
        calibration = self.build_calibration()
        if not calibration.usable(self.camera.binding(), self.origin[1]):
            raise MotionError('카메라 보정과 중앙 확인점 오차가 1 mm 이내인지 확인하세요.')
        if any(item is None or item[0] != self.origin[0] or math.dist(item[1], self.origin[1]) > .02
               for item in (self.height_origin, self.park_origin)):
            raise MotionError('작업점, Z 높이, 대기 위치를 같은 G54 기준으로 기록하세요.')
        if abs(self.heights['up'] - self.heights['down']) < .05:
            raise MotionError('펜 올림과 접촉 높이가 구분되어야 합니다.')
        return MarkSetup(self.camera, self.plotter, calibration, self.origin, tuple(self.park),
                         self.heights['up'], self.heights['down'], self.feed.value())

    def profile_path(self):
        return self.settings_folder / ('alignment-virtual.json' if self.simulated else 'alignment.json')

    def profile_camera_settings(self):
        # Exposure changes image brightness, not the calibrated camera geometry.
        settings = vars(self.settings).copy()
        settings.pop('exposure')
        return {**settings, 'index': self.camera_number.value()}

    def save_alignment(self):
        try:
            setup = self.mark_setup()
        except (ValueError, MotionError) as error:
            self.status.setText(str(error))
            return
        path = self.profile_path()
        names = list(POINTS)
        profile = AlignmentProfile(
            self.reference.binding, self.profile_camera_settings(), '' if self.simulated else self.port.text(),
            self.reference.pose.tolist(), {names[row]: list(point) for row, point in self.work.items()},
            list(setup.origin[1]), setup.up, setup.down, list(setup.park), self.feed.value(),
            self.reference.belt_rows, self.reference.belt_x_padding,
        )

        def save():
            with ready_session(setup.plotter, setup.origin):
                profile.save(path)

        self.execute('마킹 설정 저장 중', save,
                     lambda _: self.status.setText('마킹 설정을 저장했습니다. 다음 실행에서 불러올 수 있습니다.'))

    def load_alignment(self):
        path, camera, plotter = self.profile_path(), self.camera, self.plotter
        camera_settings = self.profile_camera_settings()
        simulated = self.simulated
        port = self.port.text()
        if not simulated and QMessageBox.question(
                self, '저장한 마킹 설정 확인',
                '플로터 원점 복귀가 끝났고 카메라·플로터의 설치 위치와 카메라 초점이 보정 당시와 같은지 확인하세요.\n'
                '빈 벨트에서도 불러올 수 있습니다. 시험용 원판이 있다면 보정한 자리와 방향에 놓으세요.'
        ) != QMessageBox.StandardButton.Yes:
            return

        def load():
            profile = AlignmentProfile.load(path, POINTS)
            if profile.camera_settings != camera_settings or (not simulated and profile.port != port):
                raise MotionError('저장할 때와 같은 카메라 설정과 플로터 포트로 연결하세요.')
            if profile.camera != camera.binding():
                raise MotionError('저장한 카메라와 현재 영상 설정이 다릅니다. 영상 연결을 확인하세요.')
            pose = np.asarray(profile.pose)
            reference = Reference.from_pose(pose, profile.camera, profile.belt_rows, profile.belt_x_padding)
            work = {index: profile.work[name] for index, name in enumerate(POINTS) if name in profile.work}
            calibration = self.calibration_for(reference, work, profile.wco)
            if not calibration.usable(profile.camera, profile.wco):
                raise MotionError('저장한 보정의 중앙 확인점 오차가 1 mm를 넘습니다.')
            frame = fresh_frame(camera, plotter, newer_than=time.monotonic())
            if detect(frame) is not None:
                try:
                    stable_capture(camera, timeout=4, reference=pose, stop=plotter.cancel,
                                   newer_than=time.monotonic())
                except MotionError as error:
                    raise MotionError('저장한 영상 기준점과 맞지 않습니다. 보정 당시 원판 위치와 카메라를 확인하세요.') from error
            if camera.binding() != profile.camera:
                raise MotionError('확인 중 카메라 영상 설정이 바뀌었습니다.')
            with ready_session(plotter, (plotter.epoch, profile.wco)) as (status, origin):
                minimum, maximum = plotter.servo_z_range()
                if not all(minimum <= z + origin[1][2] <= maximum for z in (profile.up, profile.down)):
                    raise MotionError('저장한 펜 높이가 현재 서보 범위를 벗어났습니다.')
            return profile, reference, work, status, origin

        def done(result):
            profile, self.reference, self.work, status, origin = result
            self.origin = self.height_origin = self.park_origin = origin
            self.belt_extension.setChecked(profile.belt_rows is not None)
            if profile.belt_rows is not None:
                self.belt_top.setValue(profile.belt_rows[0])
                self.belt_bottom.setValue(profile.belt_rows[1])
            self.belt_left_padding.setValue(profile.belt_x_padding[0])
            self.belt_right_padding.setValue(profile.belt_x_padding[1])
            self.heights = {'up': profile.up, 'down': profile.down}
            self.park = profile.park
            for key, height in self.heights.items():
                self.height_labels[key].setText(f'{height:.3f} mm')
            self.park_label.setText(f'대기 G54 X {self.park[0]:.3f} / Y {self.park[1]:.3f} mm')
            self.feed.setValue(profile.feed)
            self.set_position(status)
            self.update_table()
            self.update_validation()
            self.mark_clear.setChecked(False)
            self.r1_clear.setChecked(False)
            self.status.setText('마킹 설정 불러오기 완료 · 펜 높이와 대기 경로를 실물로 확인하세요.')

        self.standalone_clear.setChecked(False)
        self.execute('저장한 보정과 G54 확인 중', load, done)

    def update_r1(self):
        previous = self.r1.armed, self.r1.online, self.r1.task is not None
        recording = self.r1.arrival_diagnostic is not None
        self.r1.tick()
        locked = self.r1.software_stop.locked.is_set()
        changed = locked != self.stop_locked
        self.stop_locked = locked
        if changed and locked:
            self.invalidate_wafer_map()
            for checkbox in (self.clear, self.z_clear, self.mark_clear, self.standalone_clear, self.r1_clear):
                checkbox.setChecked(False)
            if self.standalone is not None:
                self.standalone.stop_requested.set()
            self.status.setText('소프트웨어 운전 정지 · 펜과 플로터 이동 잠금')
        elif changed:
            self.status.setText('잠금 해제 · 펜과 원판을 확인한 뒤 [플로터 정지 복구]를 누르세요.'
                                if self.r1.software_stop.needs_recovery else
                                '소프트웨어 정지 잠금 해제 · 장치 상태를 확인하고 별도로 작업을 시작하세요.')
        if (changed or recording != (self.r1.arrival_diagnostic is not None)
                or previous != (self.r1.armed, self.r1.online, self.r1.task is not None)):
            self.refresh()

    def refresh(self):
        idle = not self.busy and not self.r1.armed
        locked = self.r1.software_stop.locked.is_set()
        needs_recovery = self.r1.software_stop.needs_recovery
        ready = (self.plotter is not None and not locked and not needs_recovery and not self.plotter.cancel.is_set()
                 and not self.plotter.fault)
        pending = self.pending_pair is not None
        self.mode.setEnabled(idle and self.camera is None and self.plotter is None and self.r1.client is None)
        self.camera_number.setEnabled(idle and self.camera is None and not self.simulated)
        self.port.setReadOnly(not idle or self.plotter is not None or self.simulated)
        self.camera_button.setEnabled(idle)
        self.plotter_button.setEnabled(idle)
        self.recover_plotter_button.setVisible(needs_recovery)
        self.recover_plotter_button.setEnabled(idle and not locked and self.plotter is not None and not self.simulated)
        self.camera_button.setText('CAM2 연결 해제' if self.camera else 'CAM2 연결')
        self.plotter_button.setText('플로터 연결 해제' if self.plotter else '플로터 연결')
        self.measure.setEnabled(idle and self.camera is not None and not pending)
        self.belt_extension.setEnabled(idle and not pending)
        self.belt_inputs.setEnabled(idle and not pending)
        self.move.setEnabled(idle and ready and (self.simulated or self.clear.isChecked()))
        self.record.setEnabled(idle and ready and self.reference is not None and not pending)
        self.verify_pending.setVisible(pending)
        self.verify_pending.setEnabled(idle and ready and pending)
        self.pending_status.setVisible(pending)
        self.cancel_pending.setVisible(pending)
        self.cancel_pending.setEnabled(idle and pending)
        self.export.setEnabled(idle and bool(self.work) and not pending)
        self.stop_button.setEnabled(self.plotter is not None and
                                    (self.recovering_plotter or not self.plotter.cancel.is_set()))
        self.read_z.setEnabled(idle and ready)
        self.mark_offset_x.setEnabled(idle)
        self.mark_offset_y.setEnabled(idle)
        self.save_mark_offsets_button.setEnabled(idle)
        self.park_button.setEnabled(idle and ready and not pending)
        self.z_move.setEnabled(idle and ready and (self.simulated or self.z_clear.isChecked()))
        for button in self.height_record.values():
            button.setEnabled(idle and ready)
        row = self.table.currentRow()
        target = self.work.get(row) if 0 <= row < len(DIES) else None
        self.mark_choice.setText(f'{list(POINTS)[row]} · G54 X {target[0]:.3f} / Y {target[1]:.3f} mm' if target else
                                 'G54 좌표를 기록한 D1~D4 행을 선택하세요.')
        can_mark = (idle and ready and not pending and self.park is not None and len(self.heights) == 2
                    and self.camera is not None and self.reference is not None and
                    (self.simulated or self.mark_clear.isChecked()))
        complete_points = all(i in self.work for i in calibration_rows(self.reference, self.work))
        self.mark_button.setEnabled(can_mark and target is not None and complete_points and CHECK_ROW in self.work)
        self.auto_mark_button.setEnabled(can_mark and complete_points and CHECK_ROW in self.work)
        standalone = self.standalone
        self.standalone_clear.setEnabled(idle and not self.simulated)
        can_compute = bool(idle and ready and self.camera and self.reference and not pending
                           and self.park is not None and len(self.heights) == 2
                           and complete_points and CHECK_ROW in self.work)
        confirmed = self.simulated or self.standalone_clear.isChecked()
        self.compute_map_button.setEnabled(can_compute)
        self.mark_map_button.setEnabled(can_compute and self.prepared_map is not None and confirmed)
        self.standalone_button.setText('CAM2 단독 자동 마킹 종료' if standalone
                                       else 'CAM2 단독 자동 마킹 시작')
        self.standalone_button.setEnabled(
            not standalone.stop_requested.is_set() if standalone
            else can_compute and confirmed
        )
        self.standalone_virtual_wafer.setVisible(self.simulated)
        self.standalone_virtual_wafer.setEnabled(self.camera is not None and (idle or standalone is not None))
        self.save_profile_button.setEnabled(idle and ready and self.camera is not None and not pending
                                            and complete_points and CHECK_ROW in self.work
                                            and self.park is not None and len(self.heights) == 2)
        self.load_profile_button.setEnabled(idle and ready and self.camera is not None and not pending
                                            and self.profile_path().is_file())
        self.mqtt_host.setEnabled(self.r1.client is None)
        self.mqtt_port.setEnabled(self.r1.client is None)
        self.mqtt_button.setText('MQTT 연결 해제' if self.r1.client else 'MQTT 연결')
        self.mqtt_button.setEnabled(not self.busy and not self.r1.armed)
        self.r1_clear.setEnabled(idle and not self.simulated)
        self.r1_button.setText('R1 자동 운전 끄기' if self.r1.setup else 'R1 자동 운전 켜기')
        self.r1_button.setEnabled(not self.busy and (self.r1.setup is not None or
                                  (not locked and not needs_recovery and not self.r1.armed and self.r1.online)))
        recording = self.r1.arrival_diagnostic is not None
        self.arrival_diagnostic_button.setText('도착 진단 저장' if recording else '도착 진단 시작')
        self.arrival_diagnostic_button.setEnabled(recording or (not self.busy and self.r1.setup is not None))
        self.virtual_wafer.setVisible(self.simulated)
        self.virtual_wafer.setEnabled(self.camera is not None and not self.busy and
                                     (not self.r1.task or self.r1.task[0] == 'poll'))

    def execute(self, message, function, done):
        self.invalidate_wafer_map()
        self.busy = True
        self.done = done
        self.status.setText(message)
        self.refresh()

        def work():
            try:
                self.completed.emit(function(), None)
            except Exception as error:
                self.completed.emit(None, error)

        threading.Thread(target=work, daemon=True).start()

    def finish(self, result, error):
        self.busy = False
        self.recovering_plotter = False
        self.standalone = None
        if error is None:
            self.done(result)
        else:
            self.status.setText(str(error))
        self.refresh()

    def toggle_camera(self):
        if self.camera is not None:
            if (self.work or self.pending_pair) and QMessageBox.question(
                    self, 'CAM2 연결 해제', '연결을 해제하면 화면의 좌표 짝을 지웁니다. 계속할까요?'
            ) != QMessageBox.StandardButton.Yes:
                return
            self.standalone_clear.setChecked(False)
            self.execute('카메라 연결 해제 중', self.camera.close, self.camera_closed)
            return
        simulated = self.simulated
        settings = CameraSettings(**{**vars(self.settings), 'index': self.camera_number.value()})

        def connect():
            if simulated:
                return BenchCamera()
            camera = Camera()
            try:
                settings.start(camera)
                return camera
            except Exception:
                camera.close()
                raise

        def done(camera):
            self.camera = camera
            self.preview_key = None
            if not simulated:
                self.zoom.setCurrentIndex(self.zoom.findData(2))
                self.sharp_preview.setChecked(True)
            self.status.setText('영상이 뜨면 웨이퍼를 정지시키고 다이 중심을 측정하세요.')

        self.standalone_clear.setChecked(False)
        self.execute('CAM2 연결 중', connect, done)

    def camera_closed(self, _):
        self.camera = None
        self.reference = None
        self.clear_records()
        self.video.setText('CAM2 영상 대기')
        self.status.setText('카메라 연결을 해제했습니다.')

    def toggle_plotter(self):
        if self.plotter is not None:
            if (self.work or self.pending_pair) and QMessageBox.question(
                    self, '플로터 연결 해제', '연결을 해제하면 기록한 G54 좌표를 화면에서 지웁니다. 계속할까요?'
            ) != QMessageBox.StandardButton.Yes:
                return
            self.standalone_clear.setChecked(False)
            self.execute('플로터 연결 해제 중', self.plotter.close, self.plotter_closed)
            return
        simulated = self.simulated
        port = self.port.text().strip().upper()
        if not simulated and not COM_PORT.fullmatch(port):
            self.status.setText('장치 관리자에서 확인한 플로터의 COM 번호를 입력하세요.')
            self.port.setFocus()
            return

        def connect():
            plotter = BenchPlotter() if simulated else G54Plotter(port, 115200)
            plotter.mark_x_offset_mm = self.mark_x_offset_mm
            plotter.mark_y_offset_mm = self.mark_y_offset_mm
            stop = self.r1.software_stop
            plotter.motion_locked = stop.locked
            try:
                status = plotter.read_status()
                if (not simulated and stop.stop_id and not stop.locked.is_set() and not stop.needs_recovery
                        and status['raw'].startswith(('<Hold:0|', '<Hold:0>'))):
                    stop.require_recovery()
                if stop.needs_recovery:
                    plotter.cancel.set()
                    return plotter, status
                if stop.locked.is_set():
                    return plotter, status
                with ready_session(plotter) as (status, _):
                    return plotter, status
            except Exception:
                plotter.close()
                raise

        def done(result):
            self.plotter, status = result
            if self.r1.software_stop.locked.is_set():
                self.status.setText('플로터 연결됨 · 소프트웨어 정지 잠금 중')
                return
            if self.r1.software_stop.needs_recovery:
                self.status.setText('플로터 연결됨 · 펜과 원판을 확인한 뒤 [플로터 정지 복구]를 누르세요.')
                return
            self.set_position(status)
            if not simulated:
                self.port.setText(port)
                try:
                    self.settings_folder.mkdir(parents=True, exist_ok=True)
                    self.plotter_port_path.write_text(port + '\n', encoding='utf-8')
                except OSError:
                    self.status.setText('플로터 Idle · COM 번호 설정 저장 실패')
                    return
            self.status.setText('플로터 Idle · 수동 XY 이동 준비')

        self.standalone_clear.setChecked(False)
        self.execute('플로터 상태 확인 중', connect, done)

    def plotter_closed(self, _):
        self.plotter = None
        self.clear_plotter_records()
        self.status.setText('플로터 연결을 해제했습니다.')

    def clear_plotter_records(self):
        self.clear_records()
        self.current_xy = None
        self.clear.setChecked(False)
        self.coords.setText('현재 G54 —')
        self.current_z.setText('현재 G54 Z —')
        self.heights.clear()
        self.height_origin = None
        self.park = self.park_origin = None
        self.park_label.setText('대기 G54 —')
        for label in self.height_labels.values():
            label.setText('—')
        self.mark_clear.setChecked(False)
        self.z_clear.setChecked(False)

    def recover_plotter(self):
        plotter, stop = self.plotter, self.r1.software_stop
        if (self.busy or self.r1.armed or plotter is None or self.simulated or
                stop.locked.is_set() or not stop.needs_recovery):
            return
        if QMessageBox.question(
                self, '중단된 마킹 폐기 및 원점 복귀',
                '펜이 원판에서 떨어져 있고 원판·고정부·케이블이 XYZ 원점 복귀 경로를 막지 않는지 확인하세요.\n'
                '확인하면 컨트롤러를 초기화해 중단된 명령을 폐기한 뒤 XYZ 원점 복귀를 시작합니다.'
        ) != QMessageBox.StandardButton.Yes:
            return
        sequence = stop.sequence

        def recover():
            try:
                status = plotter.recover_interrupted_job()
                check_status(status)
                with plotter.home_lock:
                    plotter.check()
                    if not stop.finish_recovery(sequence):
                        raise MotionError('새 정지 요청으로 플로터 복구를 중단했습니다.')
                return status
            except Exception:
                plotter.cancel.set()
                raise

        def done(status):
            self.set_position(status)
            self.status.setText('원점 복귀 완료 · 저장한 설정을 불러오고 펜을 올려 G54 대기 위치를 맞추세요.')

        self.clear_plotter_records()
        self.recovering_plotter = True
        self.execute('중단 명령 폐기 및 XYZ 원점 복귀 중', recover, done)

    def set_position(self, status):
        self.current_xy = list(status['xy'])
        self.coords.setText(f'현재 G54 X {status["xy"][0]:.3f} / Y {status["xy"][1]:.3f} mm')
        xyz = work_xyz(status)
        if xyz is not None:
            self.current_z.setText(f'현재 G54 Z {xyz[2]:.3f} mm')

    def jog_z(self):
        plotter, dz = self.plotter, self.dz.value()
        if abs(dz) < .01:
            self.status.setText('Z 이동량을 0.01~1 mm로 입력하세요.')
            return
        self.clear.setChecked(False)
        self.mark_clear.setChecked(False)

        def done(status):
            self.set_position(status)
            self.status.setText('Z 이동 완료 · 실제 펜 높이를 확인하세요.')

        self.execute('Z 이동 중', lambda: manual_step(plotter,'z',dz), done)

    def read_height(self, key=None):
        plotter, origin = self.plotter, self.origin or self.height_origin or self.park_origin

        def read():
            with ready_session(plotter, origin) as (status, current_origin):
                xyz = work_xyz(status)
                if xyz is None:
                    raise MotionError('G54 Z를 읽지 못했습니다.')
                return status, current_origin, xyz[2]

        def done(result):
            status, current_origin, value = result
            self.set_position(status)
            if key == 'park':
                self.park = list(status['xy'])
                self.park_origin = current_origin
                x, y = self.park
                self.park_label.setText(f'대기 G54 X {x:.3f} / Y {y:.3f} mm')
                self.mark_clear.setChecked(False)
                self.status.setText('이 위치를 마킹 후 복귀점으로 기록했습니다.')
                return
            if key is not None:
                self.heights[key] = value
                self.height_origin = current_origin
                self.height_labels[key].setText(f'{value:.3f} mm')
                self.mark_clear.setChecked(False)
            self.status.setText(f'G54 Z {value:.3f} mm'+(' 기록 완료' if key else ''))

        self.execute('현재 G54 Z 확인 중', read, done)

    def start_mark(self, automatic=False):
        row = self.table.currentRow()
        xy = self.work.get(row)
        name = 'CAM2 불량 자동 마킹' if automatic else list(POINTS)[row]
        up, down = self.heights['up'], self.heights['down']
        park = self.park
        if not self.simulated and QMessageBox.question(
                self, '실제 마킹',
                (f'{name}\n' if automatic else
                 f'{name}의 G54 X {xy[0]:.3f} / Y {xy[1]:.3f}를 중심으로 원을 그립니다.\n') +
                f'펜을 올린 뒤 대기 X {park[0]:.3f} / Y {park[1]:.3f}로 돌아갑니다.\n'
                '원판이 고정됐고 마킹과 복귀 경로가 비었나요?'
        ) != QMessageBox.StandardButton.Yes:
            return
        plotter, camera, reference = self.plotter, self.camera, self.reference
        speed, origin, height_origin = self.feed.value(), self.origin, self.height_origin
        park_origin = self.park_origin
        try:
            calibration = self.build_calibration()
        except (MotionError, ValueError) as error:
            self.status.setText(str(error))
            return
        self.clear.setChecked(False)
        self.mark_clear.setChecked(False)

        def apply():
            if any(item[0] != origin[0] or math.dist(item[1],origin[1]) > .02
                   for item in (height_origin,park_origin)):
                raise MotionError('작업점, Z 높이, 대기점의 좌표 기준이 달라졌습니다. 다시 기록하세요.')
            if automatic:
                return mark_defects(camera,plotter,calibration,park,up,down,origin,speed,self.progress.emit,
                                    verify_before_approach=True)
            return mark_point(camera,plotter,calibration,reference,name,xy,park,up,down,origin,speed,self.progress.emit)

        def done(result):
            self.set_position(result.status)
            if result.state == 'NO_DEFECT':
                self.status.setText('정상 원판 · 마킹 대상 없음')
            elif result.state == 'REVIEW_REQUIRED':
                self.status.setText(f'불량 판정 보류 · {result.reason}')
            else:
                dies = ', '.join(result.dies)
                verified = 'CAM2 원형 자국 확인' if result.state == 'VERIFIED' else '실제 원형 자국 확인 필요'
                self.status.setText(f'{dies} 마킹 · 펜 올림 확인 · 대기 위치 복귀 · {verified}')

        self.execute(f'{name} 원형 마킹 중',apply,done)

    def capture_centres(self):
        if self.work and QMessageBox.question(
                self, '중심 다시 측정', '다시 측정하면 현재 좌표 짝을 지웁니다. 계속할까요?'
        ) != QMessageBox.StandardButton.Yes:
            return
        camera = self.camera
        belt_rows = (self.belt_top.value(), self.belt_bottom.value()) if self.belt_extension.isChecked() else None
        belt_x_padding = (self.belt_left_padding.value(), self.belt_right_padding.value()) if belt_rows else (0, 0)

        def capture():
            _, _, detection = stable_capture(camera, timeout=5)
            return Reference.from_pose(detection.pose, camera.binding(), belt_rows, belt_x_padding)

        def done(reference):
            self.reference = reference
            self.clear_records()
            if reference.belt_rows is None:
                self.table.selectRow(0)
                self.status.setText('다이 중심 4개를 찾았습니다. D1부터 홀더를 맞추고 G54를 기록하세요.')
            else:
                self.table.selectRow(OUTER_ROWS.start)
                self.status.setText('다이 중심과 벨트 보정점 P1~P4를 표시했습니다. 네 점과 중앙 확인점의 G54를 기록하세요.')

        self.execute('고리와 검은 점을 찾는 중', capture, done)

    def jog(self):
        dx, dy, speed = self.dx.value(), self.dy.value(), self.feed.value()
        if max(abs(dx), abs(dy)) < .1:
            self.status.setText('이동량을 0.10 mm 이상 입력하세요.')
            return
        if not self.simulated and max(abs(dx), abs(dy)) > 2 and QMessageBox.question(
                self, 'XY 이동 확인', f'X {dx:+.2f} / Y {dy:+.2f} mm 이동합니다. 전체 경로가 비어 있나요?'
        ) != QMessageBox.StandardButton.Yes:
            return
        plotter = self.plotter

        def done(status):
            self.set_position(status)
            self.status.setText('홀더를 비켰으면 기준점 확인 버튼을 누르세요.' if self.pending_pair else
                                '이동 완료. 홀더가 선택한 십자와 맞으면 현재 G54를 기록하세요.')

        self.execute('XY 이동 중', lambda: manual_step(plotter, 'xy', dx, dy, speed), done)

    def record_pair(self):
        row = self.table.currentRow()
        reference, camera, plotter, origin = self.reference, self.camera, self.plotter, (
            self.origin or self.height_origin or self.park_origin)
        if row < 0:
            return

        def read():
            if camera.binding() != reference.binding:
                raise MotionError('카메라 설정이 바뀌었습니다. 중심을 다시 측정하세요.')
            with ready_session(plotter, origin) as (status, current_origin):
                pending = PendingPair(row, status, current_origin)
            try:
                stable_capture(camera, timeout=1.1, reference=reference.pose, stop=plotter.cancel)
            except MotionError:
                if plotter.cancel.is_set():
                    raise
                return pending, False
            return pending, True

        def done(result):
            pending, verified = result
            self.set_position(pending.status)
            if any(index != row and math.dist(point, pending.status['xy']) < .10 for index, point in self.work.items()):
                self.status.setText('이미 다른 행에 같은 G54 좌표가 있습니다. 해당 점으로 이동한 뒤 다시 기록하세요.')
                return
            if verified:
                self.commit_pair(pending)
                return
            self.pending_pair = pending
            x, y = pending.status['xy']
            name = list(POINTS)[row]
            self.pending_status.setText(f'{name} 임시 G54 X {x:.3f} / Y {y:.3f} mm')
            self.status.setText('G54 좌표를 임시 기록했습니다. 홀더만 비켜 기준점 3개를 보이게 한 뒤 확인 · 저장을 누르세요.')

        self.execute('웨이퍼 위치와 현재 G54 확인 중', read, done)

    def verify_pending_pair(self):
        pending, reference = self.pending_pair, self.reference
        camera, plotter = self.camera, self.plotter

        def verify():
            if camera.binding() != reference.binding:
                raise MotionError('카메라 설정이 바뀌었습니다. 임시 기록을 취소하고 다이 중심을 다시 측정하세요.')
            try:
                stable_capture(camera, timeout=3, reference=reference.pose, stop=plotter.cancel,
                               newer_than=time.monotonic())
            except MotionError as error:
                if plotter.cancel.is_set():
                    raise
                raise MotionError(f'{error} 홀더를 더 비켜 확인하세요. 원판이 실제로 움직였으면 '
                                  '임시 기록을 취소하고 중심을 다시 측정하세요.') from error
            with ready_session(plotter, pending.origin) as (current, _):
                return current

        def done(current):
            self.set_position(current)
            self.commit_pair(pending)

        self.execute('홀더를 비킨 화면으로 기준점 재확인 중', verify, done)

    def discard_pending(self):
        self.pending_pair = None
        self.status.setText('임시 기록을 취소했습니다.')
        self.refresh()

    def commit_pair(self, pair):
        self.pending_pair = None
        self.origin = pair.origin
        self.work[pair.row] = list(pair.status['xy'])
        self.update_table()
        self.update_validation()
        self.status.setText(f'{list(POINTS)[pair.row]} 좌표를 기록했습니다.')
        if pair.row < len(POINTS)-1:
            self.table.selectRow(pair.row+1)

    def clear_records(self):
        self.origin = None
        self.pending_pair = None
        self.work.clear()
        self.mark_clear.setChecked(False)
        self.update_table()
        self.update_validation()

    def update_table(self):
        for index in range(len(POINTS)):
            pixel = [f'{v:.2f}' for v in self.reference.pixels[index]] if self.reference else ['—', '—']
            work = [f'{v:.3f}' for v in self.work[index]] if index in self.work else ['—', '—']
            for col, value in enumerate(pixel+work, 1):
                self.table.setItem(index, col, QTableWidgetItem(value))

    def build_calibration(self):
        return self.calibration_for(self.reference, self.work, self.origin[1])

    @staticmethod
    def calibration_for(reference, work, wco):
        rows = calibration_rows(reference, work)
        if not all(i in work for i in rows) or CHECK_ROW not in work:
            raise MotionError('보정점 4개와 중앙 확인점을 기록하세요.')
        calibration = Calibration.fit([reference.pixels[i] for i in rows], [work[i] for i in rows],
                                      reference.binding, wco)
        calibration.check(reference.pixels[CHECK_ROW], work[CHECK_ROW])
        return calibration

    def update_validation(self):
        if not all(i in self.work for i in calibration_rows(self.reference, self.work)):
            self.validation.setText('확장한 P1~P4의 G54 좌표를 먼저 기록하세요.' if
                                    self.reference and self.reference.belt_rows is not None else
                                    '다이 중심 또는 바깥 모서리 네 점을 먼저 기록하세요.')
            return
        if CHECK_ROW not in self.work:
            self.validation.setText('네 점 기록 완료. 중앙 확인점을 기록하면 오차가 표시됩니다.')
            return
        try:
            error = self.build_calibration().check_error_mm
            verdict = '통과' if error <= 1. else '다시 맞춰야 함'
            self.validation.setText(f'중앙 확인점 오차 {error:.3f} mm · {verdict}')
        except (MotionError, ValueError) as error:
            self.validation.setText(str(error))

    def save_pairs(self):
        path, _ = QFileDialog.getSaveFileName(self, '측정표 저장', 'CAM2_다이좌표.csv', 'CSV (*.csv)')
        if path:
            try:
                self.write_csv(Path(path))
                self.status.setText(f'측정표 저장 완료 · {path}')
            except OSError as error:
                self.status.setText(str(error))

    def write_csv(self, path):
        with path.open('w', encoding='utf-8-sig', newline='') as handle:
            writer = csv.writer(handle)
            writer.writerow(['점', '사진 X (px)', '사진 Y (px)', 'G54 X (mm)', 'G54 Y (mm)',
                             'WCO X', 'WCO Y', 'WCO Z', '가상 시험','올림 G54 Z (mm)','접촉 G54 Z (mm)'])
            for i, name in enumerate(POINTS):
                writer.writerow([name, *self.reference.pixels[i], *self.work.get(i, ('', '')),
                                 *self.origin[1], self.simulated,self.heights.get('up',''),self.heights.get('down','')])

    def stop(self):
        self.invalidate_wafer_map()
        if self.r1.setup:
            self.r1.disarm('즉시 정지 · R1 자동 운전 해제', stop=False)
        if self.standalone is not None:
            self.standalone.stop()
        # Always stop, even when already stopped: the stop number must rise so no automatic
        # recovery can clear an operator stop (R5-07).
        self.plotter.stop()
        self.status.setText('정지를 요청했습니다. 장치를 확인하고 다시 연결하세요.')
        self.refresh()

    def preview(self):
        if self.plotter is not None and not self.plotter.simulated:
            current = self.plotter.status
            if current.get('xy') and self.plotter.reports_g54_mm() and current['state'] in ('Idle','Jog'):
                self.set_position(current)
        if self.camera is None:
            return
        frame, stamp = self.camera.snapshot(False)
        now = time.monotonic()
        if self.camera.error or frame is None or now - stamp > .8:
            message = self.camera.error or '최신 CAM2 영상 대기'
            if self.video.text() != message:
                self.video.setText(message)
            self.preview_key = None
            return
        self.offer_stream(frame, stamp)
        height, width = frame.shape[:2]
        valid = self.reference is not None and self.reference.binding == self.camera.binding()
        zoom = self.zoom.currentData()
        selected = self.table.currentRow()
        sharpen = self.sharp_preview.isChecked()
        view_width, view_height = self.video.width(), self.video.height()
        rings = self.r1.planned_rings if self.r1.setup is not None else self.planned_rings
        key = (stamp, view_width, view_height, zoom, selected,
               id(self.reference) if valid else None, sharpen, rings)
        if key == self.preview_key:
            return
        self.preview_key = key
        cx, cy = self.reference.pixels[selected] if valid and selected >= 0 else (width/2, height/2)
        crop_w, crop_h = width // zoom, height // zoom
        x0 = min(max(0, round(cx-crop_w/2)), width-crop_w)
        y0 = min(max(0, round(cy-crop_h/2)), height-crop_h)
        scale = min(view_width/crop_w, view_height/crop_h)
        small = cv2.resize(frame[y0:y0+crop_h, x0:x0+crop_w],
                           (max(1, int(crop_w*scale)), max(1, int(crop_h*scale))),
                           interpolation=cv2.INTER_AREA if scale <= 1 else cv2.INTER_LINEAR)
        if sharpen:
            cv2.LUT(small, PREVIEW_TONE, dst=small)
            cv2.filter2D(small, -1, PREVIEW_SHARPEN, dst=small)
        if valid:
            if self.reference.belt_rows is not None:
                corners = np.asarray(self.reference.pixels[OUTER_ROWS.start:])
                polygon = np.rint((corners - [x0, y0]) * scale).astype(np.int32)
                cv2.polylines(small, [polygon], True, (189, 170, 47), 1, cv2.LINE_AA)
            for i, (name, point) in enumerate(zip(POINTS, self.reference.pixels)):
                x, y = round((point[0]-x0)*scale), round((point[1]-y0)*scale)
                color = (38, 212, 253) if selected == i else (189, 170, 47)
                cv2.drawMarker(small, (x,y), color, cv2.MARKER_CROSS, 13, 2, cv2.LINE_AA)
                label = name if i < CHECK_ROW else 'V' if i == CHECK_ROW else f'P{i-CHECK_ROW}'
                cv2.putText(small, label, (x+9, y-6),
                            cv2.FONT_HERSHEY_SIMPLEX, .58, color, 2, cv2.LINE_AA)
            draw_planned_rings(small, rings, (x0, y0), scale)
        h, w = small.shape[:2]
        self.video.setPixmap(QPixmap.fromImage(QImage(small.data,w,h,small.strides[0],QImage.Format.Format_BGR888)))
        size_text = f'원본 {width}×{height} · 좌표 px'
        if self.image_size.text() != size_text:
            self.image_size.setText(size_text)

    def offer_stream(self, frame, stamp):
        """이미 받은 CAM2 프레임을 영상 내보내기에 넘기기만 함 (새 프레임만, 복사·인코딩은 내보내기 쪽, 실패해도 화면은 계속)."""
        if self.stream is None or stamp == self.streamed_stamp:
            return
        self.streamed_stamp = stamp
        try:
            self.stream.offer(frame)
        except Exception:  # noqa: BLE001
            pass

    def closeEvent(self,event):
        if self.busy or self.r1.armed:
            self.status.setText('진행 중인 작업을 마치거나 정지한 뒤 닫으세요.')
            event.ignore()
            return
        self.timer.stop()
        self.mqtt_timer.stop()
        self.r1.close()
        if self.plotter is not None:
            self.plotter.close()
        if self.camera is not None:
            self.camera.close()
        if self.stream is not None:
            self.stream.close()
        event.accept()


def build_parser():
    parser = argparse.ArgumentParser()
    parser.add_argument('--self-test', type=Path)
    parser.add_argument('--r1-self-test', type=Path, nargs=2, metavar=('OUTPUT', 'LOOPBACK_BROKER'))
    parser.add_argument('--mark-x-offset-mm', type=float, default=0.,
                        help='원형 마킹 XY 명령에 적용할 G54 X 보정량 (mm)')
    parser.add_argument('--r1-disc-entry-inset-px', type=float,
                        help='고정부 연동 R1 외곽 감지에서 우측 보정 경계 안쪽의 도착 기준 (px)')
    parser.add_argument('--stream-port', type=int,
                        help='WPF 운전 화면용 CAM2 영상 내보내기 포트 (생략 = 꺼짐, 번호는 현장에서 정함)')
    return parser


def main():
    args = build_parser().parse_args()
    if not abs(args.mark_x_offset_mm) <= MANUAL_JOG_MAX_MM:
        raise SystemExit(f'마킹 X 보정량은 ±{MANUAL_JOG_MAX_MM} mm 이내여야 합니다.')
    if args.r1_disc_entry_inset_px is not None and not 0 <= args.r1_disc_entry_inset_px < math.inf:
        raise SystemExit('R1 도착 기준은 0 이상의 유한한 픽셀 값이어야 합니다.')
    if args.self_test is not None or args.r1_self_test is not None:
        os.environ['QT_QPA_PLATFORM'] = 'offscreen'
    app = QApplication([sys.argv[0]])
    font = Path(os.environ.get('WINDIR', 'C:/Windows'))/'Fonts'/'malgun.ttf'
    if font.is_file():
        family = QFontDatabase.applicationFontFamilies(QFontDatabase.addApplicationFont(str(font)))
        if family:
            app.setFont(QFont(family[0], 10))
    if args.self_test is not None:
        from align_test_smoke import run
        return run(app, args.self_test, mark_x_offset_mm=args.mark_x_offset_mm)
    if args.r1_self_test is not None:
        from r1_link_smoke import run
        return run(app, *args.r1_self_test, mark_x_offset_mm=args.mark_x_offset_mm,
                   disc_entry_inset_px=args.r1_disc_entry_inset_px)
    app.setApplicationName('CAM2 Auto Marker')
    settings = Path(QStandardPaths.writableLocation(QStandardPaths.StandardLocation.AppLocalDataLocation))
    from mjpeg_stream import from_args as stream_from_args
    window = AlignmentWindow(settings/'camera_settings.json', stream=stream_from_args(args.stream_port, 'CAM2'),
                             mark_x_offset_mm=args.mark_x_offset_mm, disc_entry_inset_px=args.r1_disc_entry_inset_px)
    window.show()
    return app.exec()


if __name__ == '__main__':
    raise SystemExit(main())
