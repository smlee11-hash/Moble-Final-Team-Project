from __future__ import annotations
from dataclasses import asdict
from pathlib import Path
import json
import queue
import threading
import time
import numpy as np
import cv2
from PySide6.QtCore import Qt,QTimer,Signal,QPointF
from PySide6.QtGui import QImage,QPixmap,QPainter,QPen,QColor,QFont,QFontDatabase
from PySide6.QtWidgets import (QApplication,QMainWindow,QWidget,QLabel,QPushButton,QComboBox,QSpinBox,
    QDoubleSpinBox,QCheckBox,QLineEdit,QPlainTextEdit,QTableWidget,QTableWidgetItem,QTabWidget,
    QVBoxLayout,QHBoxLayout,QGridLayout,QFormLayout,QSplitter,QGroupBox,QFileDialog,QMessageBox,QScrollArea)
from .camera import Camera
from .plotter import Profile,SerialPlotter,FakePlotter,MotionError
from .geometry import Calibration,DIES,die_polygon,targets_for,transform,validate_target
from .vision import detect
from .preview import PreviewDetector
from collections import deque
from .workflow import Runner,write_image


class ImageView(QWidget):
    clicked=Signal(float,float)
    def __init__(self):
        super().__init__();self.frame=None;self.pose=None;self.targets=[];self.setMinimumSize(500,380);self.draw_box=None
        self.zoom=1.;self.center=(.5,.5)
    def set_zoom(self,value):self.zoom=float(value);self.update()
    def paintEvent(self,event):
        p=QPainter(self);p.fillRect(self.rect(),QColor('#e6eeed'))
        if self.frame is None:
            p.setPen(QColor('#56736f'));p.drawText(self.rect(),Qt.AlignCenter,'CAM2 연결 또는 사진 열기');return
        h,w=self.frame.shape[:2];fit=min(self.width()/w,self.height()/h)
        scale=1. if self.zoom==0 else fit*self.zoom
        cw=min(w,max(1,int(self.width()/scale)));ch=min(h,max(1,int(self.height()/scale)))
        x0=max(0,min(w-cw,round(self.center[0]*w-cw/2)));y0=max(0,min(h-ch,round(self.center[1]*h-ch/2)))
        dw,dh=max(1,round(cw*scale)),max(1,round(ch*scale))
        crop=self.frame[y0:y0+ch,x0:x0+cw]
        if (dw,dh)!=(cw,ch):crop=cv2.resize(crop,(dw,dh),interpolation=cv2.INTER_AREA if scale<1 else cv2.INTER_LINEAR)
        rgb=cv2.cvtColor(crop,cv2.COLOR_BGR2RGB)
        image=QImage(rgb.data,dw,dh,rgb.strides[0],QImage.Format_RGB888).copy()
        ix=(self.width()-cw*scale)/2;iy=(self.height()-ch*scale)/2
        ox,oy=ix-x0*scale,iy-y0*scale
        self.draw_box=(ox,oy,scale)
        p.drawImage(round(ix),round(iy),image)
        def at(xy):return QPointF(ox+xy[0]*scale,oy+xy[1]*scale)
        if self.pose is not None:
            p.setFont(QFont(QApplication.font().family(),11,QFont.Bold))
            for die in DIES:
                poly=transform(self.pose,die_polygon(die));selected=any(t['die']==die for t in self.targets)
                p.setPen(QPen(QColor('#e33359' if selected else '#008c80'),2))
                for i in range(4):p.drawLine(at(poly[i]),at(poly[(i+1)%4]))
                center=at(transform(self.pose,[DIES[die]])[0]);p.drawText(center+QPointF(-12,-13),die)
        for t in self.targets:
            pt=at(t['pixel']);p.setPen(QPen(QColor('#ffffff'),2));p.setBrush(QColor('#e33359'));p.drawEllipse(pt,5,5)
            p.setPen(QPen(QColor('#e33359'),1));p.drawLine(pt+QPointF(-12,0),pt+QPointF(12,0));p.drawLine(pt+QPointF(0,-12),pt+QPointF(0,12))
    def mousePressEvent(self,event):
        if self.draw_box and self.frame is not None:
            x,y,s=self.draw_box;pos=event.position();px,py=(pos.x()-x)/s,(pos.y()-y)/s
            if 0<=px<self.frame.shape[1] and 0<=py<self.frame.shape[0]:
                if event.button()==Qt.RightButton:
                    self.center=(px/self.frame.shape[1],py/self.frame.shape[0]);self.update()
                elif event.button()==Qt.LeftButton:self.clicked.emit(px,py)


def spin(value=0,lo=-10000,hi=10000,decimals=3):
    w=QDoubleSpinBox();w.setRange(lo,hi);w.setDecimals(decimals);w.setValue(value);return w


class MainWindow(QMainWindow):
    def __init__(self,base):
        font_file=Path('C:/Windows/Fonts/malgun.ttf')
        if font_file.is_file():
            font_id=QFontDatabase.addApplicationFont(str(font_file))
            families=QFontDatabase.applicationFontFamilies(font_id)
            if families:QApplication.setFont(QFont(families[0],10))
        super().__init__();self.base=Path(base);self.data=self.base/'data';self.data.mkdir(exist_ok=True)
        self.setWindowTitle('R5 Station v0.4.2 · 원판 영역 검출 / 회전 인식 개선');self.resize(1440,970)
        self.camera=Camera();self.plotter=None;self.calibration=Calibration();self.profile=Profile();self.events=queue.Queue();self.busy=False
        self.frame=None;self.detection=None;self.current_targets=[];self.last_click=None;self.cached_error='';self.config={};self.last_result=None
        self.detector=PreviewDetector();self.last_submit=0.;self.last_detection_stamp=0.;self.preview_stamp=0.;self.preview_times=deque(maxlen=61);self.detection_ms=0.
        try:self.config=json.loads((self.data/'settings.json').read_text(encoding='utf-8'))
        except (OSError,ValueError):pass
        self._build();self._load_mode()
        self.timer=QTimer(self);self.timer.timeout.connect(self.tick);self.timer.start(16)

    def _build(self):
        root=QWidget();self.setCentralWidget(root);layout=QVBoxLayout(root);layout.setContentsMargins(18,14,18,14)
        bar=QHBoxLayout();title=QLabel('R5  |  NG 마킹 + CAM2');title.setStyleSheet('font-size:23px;font-weight:700;color:#163f44');bar.addWidget(title);bar.addStretch()
        self.mode=QComboBox();self.mode.addItems(['가상 장치로 시험','실제 CAM2 + USB 플로터']);bar.addWidget(self.mode);self.mode.currentIndexChanged.connect(self.change_mode);layout.addLayout(bar)
        self.banner=QLabel('장치 연결 → 기준 마크 자동 검출 → 보정 확인 → 마킹 실행');self.banner.setStyleSheet('background:#e4f2ec;padding:12px;color:#195b50;border-radius:6px');self.banner.setWordWrap(True);layout.addWidget(self.banner)
        split=QSplitter();layout.addWidget(split,1);left=QWidget();ll=QVBoxLayout(left);ll.setContentsMargins(0,0,0,0)
        self.view=ImageView();ll.addWidget(self.view,1);self.view.clicked.connect(self.image_click)
        self.info=QLabel('영상 없음');self.info.setWordWrap(True);ll.addWidget(self.info)
        buttons=QHBoxLayout();self.photo_button=QPushButton('사진 열기(좌표 확인)');self.photo_button.clicked.connect(self.open_photo);buttons.addWidget(self.photo_button)
        b=QPushButton('현재 표시 화면 저장');b.clicked.connect(self.save_overlay);buttons.addWidget(b)
        self.clear_ink=QPushButton('가상 잉크 지우기');self.clear_ink.clicked.connect(self.camera.clear_ink);buttons.addWidget(self.clear_ink);ll.addLayout(buttons)
        preview=QHBoxLayout();preview.addWidget(QLabel('영상 보기'))
        self.preview_zoom=QComboBox()
        for label,value in [('전체',1),('2배',2),('4배',4),('8배',8),('원본 1:1',0)]:self.preview_zoom.addItem(label,value)
        self.preview_zoom.currentIndexChanged.connect(lambda:self.view.set_zoom(self.preview_zoom.currentData()));preview.addWidget(self.preview_zoom)
        preview.addWidget(QLabel('우클릭: 확대 중심 변경 · 원본 좌표 유지'))
        b=QPushButton('원본 PNG 저장');b.clicked.connect(self.save_raw);preview.addWidget(b);ll.addLayout(preview)
        self.preview_detect=QCheckBox('기준 마크 검출 켜기 · 해제하면 영상만 표시');self.preview_detect.setChecked(True);self.preview_detect.toggled.connect(self.toggle_detection);ll.addWidget(self.preview_detect)
        picking=QHBoxLayout();self.point_pick=QCheckBox('클릭으로 마킹점 지정');self.point_pick.setChecked(True);picking.addWidget(self.point_pick)
        picking.addWidget(QLabel('클릭: 한 점 / Shift+클릭: 다른 다이 추가'))
        example=QPushButton('예제 시편04 열기');example.clicked.connect(self.open_sample);picking.addWidget(example);ll.addLayout(picking)
        self.targets_table=QTableWidget(0,5);self.targets_table.setHorizontalHeaderLabels(['다이','스티커 X/Y mm','사진 X/Y px','플로터 G54 X/Y mm','직전 작업 검증']);self.targets_table.setMaximumHeight(165);self.targets_table.horizontalHeader().setStretchLastSection(True)
        for i,width in enumerate([55,155,165,190,220]):self.targets_table.setColumnWidth(i,width)
        ll.addWidget(self.targets_table)
        self.log_box=QPlainTextEdit();self.log_box.setReadOnly(True);self.log_box.setMaximumHeight(145);ll.addWidget(self.log_box)
        split.addWidget(left)
        self.tabs=QTabWidget();self.tabs.setMinimumWidth(410);self.tabs.setMaximumWidth(520);split.addWidget(self.tabs);split.setStretchFactor(0,1)
        self.device_tab=QWidget();dev=QVBoxLayout(self.device_tab)
        cam=QGroupBox('1. CAM2');cf=QFormLayout(cam)
        self.cam_index=QSpinBox();self.cam_index.setRange(0,15);self.cam_index.setValue(self.config.get('camera_index',0));cf.addRow('카메라 번호',self.cam_index)
        res=QHBoxLayout();self.cam_w=QSpinBox();self.cam_h=QSpinBox();self.cam_w.setRange(320,4096);self.cam_h.setRange(240,4096);self.cam_w.setValue(self.config.get('camera_width',1920));self.cam_h.setValue(self.config.get('camera_height',1080));res.addWidget(self.cam_w);res.addWidget(QLabel('×'));res.addWidget(self.cam_h);cf.addRow('요청 해상도',res)
        self.cam_backend=QComboBox()
        for label,value in [('Windows Media Foundation','MSMF'),('DirectShow (드라이버 설정 창)','DSHOW'),('자동 (실패 시 다른 방식 시도)','AUTO')]:self.cam_backend.addItem(label,value)
        self.cam_backend.setCurrentIndex(max(0,self.cam_backend.findData(self.config.get('camera_backend','DSHOW'))));cf.addRow('연결 방식',self.cam_backend)
        self.cam_format=QComboBox()
        for label,value in [('자동 협상 (기본)','AUTO'),('MJPEG','MJPG'),('YUY2','YUY2')]:self.cam_format.addItem(label,value)
        self.cam_format.setCurrentIndex(max(0,self.cam_format.findData(self.config.get('camera_format','MJPG'))));cf.addRow('영상 형식',self.cam_format)
        self.cam_fps=QSpinBox();self.cam_fps.setRange(0,60);self.cam_fps.setSpecialValueText('드라이버 유지');self.cam_fps.setValue(self.config.get('camera_fps',30));cf.addRow('요청 FPS',self.cam_fps)
        self.cam_auto=QCheckBox('연결 시 자동 초점 켜기 요청');self.cam_auto.setChecked(self.config.get('camera_autofocus',True));cf.addRow(self.cam_auto)
        self.cam_button=QPushButton('카메라 연결');self.cam_button.clicked.connect(self.connect_camera);cf.addRow(self.cam_button);dev.addWidget(cam)
        self.smooth_button=QPushButton('권장 1080p · MJPEG · 30fps로 연결');self.smooth_button.clicked.connect(self.connect_smooth);cf.addRow(self.smooth_button)
        self.camera_disconnect=QPushButton('카메라 연결 해제');self.camera_disconnect.clicked.connect(self.disconnect_camera);cf.addRow(self.camera_disconnect)
        pl=QGroupBox('2. 플로터 USB');pf=QFormLayout(pl)
        portrow=QHBoxLayout();self.port=QComboBox();self.port.setEditable(True);portrow.addWidget(self.port);b=QPushButton('검색');b.clicked.connect(self.scan_ports);portrow.addWidget(b);pf.addRow('포트',portrow)
        self.baud=QComboBox();self.baud.addItems(['115200','9600','57600','230400']);pf.addRow('통신 속도(실물 확인)',self.baud)
        self.plotter_button=QPushButton('플로터 연결');self.plotter_button.clicked.connect(self.connect_plotter);pf.addRow(self.plotter_button)
        self.position_label=QLabel('미연결');self.position_label.setWordWrap(True);pf.addRow(self.position_label)
        b=QPushButton('현재 상태 조회');b.clicked.connect(self.query_status);pf.addRow(b);dev.addWidget(pl)
        work=QGroupBox('3. 마킹 작업');wf=QVBoxLayout(work)
        die_note=QLabel('불량 다이는 R3 결과를 수동 지정\nD3 오른쪽 아래 · D4 왼쪽 아래');die_note.setWordWrap(True);wf.addWidget(die_note)
        grid=QGridLayout();self.die_checks={}
        for i,die in enumerate(['D1','D2','D4','D3']):
            c=QCheckBox(die);c.setChecked(die in ('D2','D4'));self.die_checks[die]=c;grid.addWidget(c,i//2,i%2);c.toggled.connect(self.update_targets)
        wf.addLayout(grid)
        self.custom_mode=QCheckBox('클릭 위치 / R3 스티커 mm 좌표 사용');wf.addWidget(self.custom_mode);self.custom_mode.toggled.connect(self.update_targets)
        g=QGridLayout();self.custom_spins={}
        for i,(die,xy) in enumerate(DIES.items()):
            g.addWidget(QLabel(die),i,0);x,y=spin(xy[0]),spin(xy[1]);g.addWidget(x,i,1);g.addWidget(y,i,2);self.custom_spins[die]=(x,y);x.valueChanged.connect(self.update_targets);y.valueChanged.connect(self.update_targets)
        self.custom_panel=QWidget();self.custom_panel.setLayout(g);self.custom_panel.setVisible(False);self.custom_mode.toggled.connect(self.custom_panel.setVisible);wf.addWidget(self.custom_panel)
        self.job_id=QLineEdit();self.job_id.setPlaceholderText('투입 고유 번호 / 작업 메모');wf.addWidget(self.job_id)
        self.permit=QCheckBox('벨트 정지·로봇 이탈 확인 (단독 시험)');wf.addWidget(self.permit)
        self.session_check=QCheckBox('이번 연결에서 원점·별도 보정점 확인');wf.addWidget(self.session_check)
        self.mark_button=QPushButton('선택한 다이 실제 마킹');self.mark_button.setMinimumHeight(42);self.mark_button.clicked.connect(self.start_mark);wf.addWidget(self.mark_button)
        self.stop_button=QPushButton('■ 중지 / Feed Hold');self.stop_button.setStyleSheet('background:#b62f42;color:white;padding:8px');self.stop_button.clicked.connect(self.stop);layout.insertWidget(2,self.stop_button);dev.addWidget(work);dev.addStretch()
        self._scroll_tab(self.device_tab,'장치 · 마킹')
        self._profile_tab();self._calibration_tab();self._camera_quality_tab();self.scan_ports()
        self.setStyleSheet('QMainWindow{background:#f4f7f7} QGroupBox{font-weight:600;border:1px solid #ccdcd9;border-radius:7px;margin-top:12px;padding-top:12px} QGroupBox::title{subcontrol-origin:margin;left:10px;padding:0 4px} QPushButton{padding:7px;border:1px solid #bdceca;border-radius:5px;background:white} QPushButton:disabled{color:#9aabaa;background:#edf1f0} QLineEdit,QSpinBox,QDoubleSpinBox,QComboBox{padding:5px;background:white;border:1px solid #c5d4d0;border-radius:4px} QTabWidget::pane{border:1px solid #cfddda} QTabBar::tab{padding:9px} QPlainTextEdit{background:#163138;color:#d9ece4;border:0;border-radius:5px} QTableWidget{background:white;gridline-color:#e2e9e7}')

    def _scroll_tab(self,widget,title):
        scroll=QScrollArea();scroll.setWidgetResizable(True);scroll.setWidget(widget);self.tabs.addTab(scroll,title)

    def _profile_tab(self):
        page=QWidget();v=QVBoxLayout(page);note=QLabel('판매 설명서·실물로 확인한 값을 입력합니다. 연결할 때 원점복귀/펜 동작을 자동 실행하지 않습니다.');note.setWordWrap(True);v.addWidget(note)
        form=QFormLayout();self.fields={}
        for key,label in [('pen_up','펜 올림 한 줄 명령'),('pen_down','펜 내림 한 줄 명령')]:
            w=QLineEdit();w.setPlaceholderText('기종별 명령 확인 후 입력');self.fields[key]=w;form.addRow(label,w)
        for key,label in [('xmin','작업 X 최소(mm)'),('xmax','작업 X 최대'),('ymin','작업 Y 최소'),('ymax','작업 Y 최대'),('park_x','대기 X'),('park_y','대기 Y'),('feed','이송속도(mm/min)'),('dwell','점 접촉 시간(s)'),('pen_settle','펜 동작 대기(s)')]:
            w=spin();self.fields[key]=w;form.addRow(label,w)
        v.addLayout(form);self.profile_verified=QCheckBox('펜 명령·높이·작업 범위를 실물로 확인함');v.addWidget(self.profile_verified)
        b=QPushButton('프로필 적용 · 저장');b.clicked.connect(self.apply_profile);v.addWidget(b)
        v.addWidget(QLabel('단독 설정 시험 (상승/이동도 실제 장치를 움직입니다)'))
        row=QHBoxLayout();b=QPushButton('펜 상승 시험');b.clicked.connect(lambda:self.bench('pen'));row.addWidget(b);b=QPushButton('대기 위치 이동');b.clicked.connect(lambda:self.bench('park'));row.addWidget(b);v.addLayout(row)
        row=QHBoxLayout();self.jog_x,self.jog_y=spin(),spin();row.addWidget(self.jog_x);row.addWidget(self.jog_y);v.addLayout(row)
        b=QPushButton('펜 올리고 지정 X/Y로 이동');b.clicked.connect(lambda:self.bench('jog'));v.addWidget(b)
        note=QLabel('모든 위치는 G54 작업 좌표입니다. G92/홈/작업 오프셋이 바뀌면 보정도 재확인하세요. 중지 후에는 펜이 올라갔다고 가정하지 않습니다.');note.setWordWrap(True);v.addWidget(note);v.addStretch();self._scroll_tab(page,'플로터 설정')

    def _calibration_tab(self):
        page=QWidget();v=QVBoxLayout(page)
        note=QLabel('실제 스티커 표면 높이에서 시험점4개 이상을 준비하세요. 화면 점을 클릭해 px를 채우고, 그 점의 알려진 G54 X/Y(mm)를 입력합니다. 클릭만으로 실물 원점을 알아내지는 않습니다.');note.setWordWrap(True);v.addWidget(note)
        self.cal_table=QTableWidget(8,4);self.cal_table.setHorizontalHeaderLabels(['사진 X px','사진 Y px','작업 X mm','작업 Y mm']);self.cal_table.setMinimumHeight(260);self.cal_table.setMaximumHeight(300);v.addWidget(self.cal_table)
        self.click_to_cal=QCheckBox('영상 클릭 → 선택한 보정 행의 사진 좌표 입력');self.click_to_cal.setChecked(True);v.addWidget(self.click_to_cal)
        b=QPushButton('변환 계산 (4점 이상)');b.clicked.connect(self.fit_calibration);v.addWidget(b)
        self.cal_label=QLabel('보정 없음');self.cal_label.setWordWrap(True);v.addWidget(self.cal_label)
        v.addWidget(QLabel('별도 확인점: 영상에서 클릭한 점 + 알려진 작업좌표'))
        f=QFormLayout();self.check_px=QLabel('영상에서 점을 클릭하세요.');f.addRow('클릭한 사진점',self.check_px)
        self.check_x,self.check_y=spin(),spin();f.addRow('확인점 작업 X',self.check_x);f.addRow('확인점 작업 Y',self.check_y);v.addLayout(f)
        b=QPushButton('별도 확인점 오차 계산');b.clicked.connect(self.check_calibration);v.addWidget(b)
        b=QPushButton('보정 파일 불러오기');b.clicked.connect(self.import_calibration);v.addWidget(b)
        b=QPushButton('보정 파일 저장');b.clicked.connect(self.export_calibration);v.addWidget(b)
        note=QLabel('카메라 번호·실제 해상도·WCO가 달라지면 실행을 막습니다. 카메라 이동/초점/높이 변화는 소프트웨어가 알 수 없으므로 별도 확인점으로 재확인하세요.');note.setWordWrap(True);v.addWidget(note);v.addStretch();self._scroll_tab(page,'카메라 ↔ 플로터 보정')

    @property
    def simulated(self):return self.mode.currentIndex()==0

    def _camera_quality_tab(self):
        page=QWidget();v=QVBoxLayout(page)
        note=QLabel('우선 장치 탭의 권장 1080p · MJPEG · 30fps로 연결 버튼을 사용하세요. 다른 카메라 앱은 종료해야 합니다. 수신 FPS와 표시 FPS를 비교하면 카메라 입력과 화면 처리 중 어디가 느린지 구분할 수 있습니다.');note.setWordWrap(True);v.addWidget(note)
        row=QHBoxLayout();self.af_button=QPushButton('자동 초점 다시 켜기');self.af_button.clicked.connect(lambda:self.camera_control('autofocus',1));row.addWidget(self.af_button)
        self.af_off=QPushButton('자동 초점 끄기');self.af_off.clicked.connect(lambda:self.camera_control('autofocus',0));row.addWidget(self.af_off);v.addLayout(row)
        row=QHBoxLayout();self.focus_value=QSpinBox();self.focus_value.setRange(0,10000);row.addWidget(self.focus_value)
        self.focus_button=QPushButton('수동 초점 적용');self.focus_button.clicked.connect(lambda:self.camera_control('focus',self.focus_value.value()));row.addWidget(self.focus_button);v.addLayout(row)
        self.driver_button=QPushButton('드라이버 설정 창 (DirectShow 연결 시)');self.driver_button.clicked.connect(lambda:self.camera_control('settings'));v.addWidget(self.driver_button)
        note=QLabel('수동 초점의 실제 범위는 장치별로 다릅니다. 입력 범위가 장치의 지원 범위는 아닙니다. 설정 창의 초점/노출 항목을 우선 확인하세요. 자동 초점을 끄는 것만으로 선명해지지는 않습니다.');note.setWordWrap(True);v.addWidget(note)
        self.quality_details=QLabel('실제 카메라 연결 후 수신 설정과 초점 요청 결과를 표시합니다.');self.quality_details.setWordWrap(True);self.quality_details.setTextInteractionFlags(Qt.TextSelectableByMouse);v.addWidget(self.quality_details)
        note=QLabel('원판의 ○를 우클릭한 뒤 왼쪽 영상 보기에서 4배 또는 원본 1:1을 선택하세요. 확대는 화면 표시만 바꾸며 검출·마킹 좌표는 원본 영상 기준입니다.\n초점·해상도·연결 방식 변경 후에는 좌표 보정과 별도 확인점을 다시 확인하세요.');note.setWordWrap(True);v.addWidget(note);v.addStretch();self._scroll_tab(page,'카메라 화질')

    def camera_control(self,action,value=0):
        if self.busy:return
        try:
            self.camera.control(action,value)
            self.reset_preview()
            self.session_check.setChecked(False);self.calibration=Calibration();self.update_cal_label()
            self.frame=None;self.detection=None;self.update_targets()
            self.banner.setText('카메라 설정 요청 전송. 초점·영상 변화를 확인하고 좌표 보정을 다시 확인하세요. 요청 성공이 실제 렌즈 동작을 보장하지는 않습니다.')
        except Exception as e:self.banner.setText(str(e))

    def reset_preview(self):
        self.detector.invalidate();self.last_submit=0.;self.last_queued=0.;self.last_detection_stamp=0.;self.preview_stamp=0.;self.preview_times.clear()

    def toggle_detection(self):
        self.reset_preview();self.detection=None;self.update_targets();self.view.pose=None;self.view.targets=[];self.view.update()

    def connect_smooth(self):
        if self.busy:return
        if self.simulated:self.banner.setText('오른쪽 위에서 실제 CAM2 모드를 먼저 선택하세요.');return
        self.cam_backend.setCurrentIndex(self.cam_backend.findData('DSHOW'));self.cam_format.setCurrentIndex(self.cam_format.findData('MJPG'))
        self.cam_w.setValue(1920);self.cam_h.setValue(1080);self.cam_fps.setValue(30);self.cam_auto.setChecked(True);self.connect_camera()

    def disconnect_camera(self):
        if self.busy:return
        try:
            self.camera.close();self.reset_preview();self.frame=None;self.detection=None;self.update_targets()
            self.calibration=Calibration();self.update_cal_label();self.session_check.setChecked(False);self.cam_button.setText('카메라 연결')
            self.banner.setText('카메라 연결 해제됨. 다른 카메라 앱을 사용할 수 있습니다.')
        except Exception as e:self.banner.setText(str(e))

    def log(self,text):self.events.put(('log',str(text)))
    def submit(self,fn,done=None):
        if self.busy:return
        self.busy=True;self.tabs.setEnabled(False);self.mode.setEnabled(False);self.photo_button.setEnabled(False)
        def run():
            try:self.events.put(('done',(done,fn())))
            except Exception as e:self.events.put(('error',str(e)))
        threading.Thread(target=run,daemon=True).start()

    def tick(self):
        while not self.events.empty():
            kind,value=self.events.get()
            if kind=='log':self.log_box.appendPlainText(value)
            elif kind=='done':
                self.busy=False;callback,result=value
                if callback:callback(result)
            else:
                self.busy=False;self.banner.setText(value);self.log_box.appendPlainText('오류: '+value)
                if self.plotter and self.plotter.cancel.is_set():self.session_check.setChecked(False)
        if self.camera.error and self.camera.error!=self.cached_error:
            self.cached_error=self.camera.error;self.banner.setText(self.camera.error)
        frame,stamp=self.camera.snapshot(copy_frame=False)
        if frame is not None:
            now=time.monotonic();self.frame=frame
            if stamp!=self.preview_stamp:self.preview_times.append(now);self.preview_stamp=stamp
            if self.preview_detect.isChecked() and stamp!=self.last_submit and now-getattr(self,'last_queued',0)>=.1:
                self.detector.submit(frame,stamp);self.last_submit=stamp;self.last_queued=now
            result=self.detector.latest()
            if self.preview_detect.isChecked() and result and now-result[0]<.65 and now-stamp<.65 and not self.camera.error:
                if result[0]!=self.last_detection_stamp:
                    self.last_detection_stamp=result[0];self.detection=result[1];self.detection_ms=result[2];self.update_targets()
            elif self.detection is not None or self.current_targets:
                self.detection=None;self.update_targets()
            meta=self.camera.details()
            shown=(len(self.preview_times)-1)/max(.001,self.preview_times[-1]-self.preview_times[0]) if len(self.preview_times)>1 else 0
            if now-stamp>.65:shown=0
            if now-getattr(self,'last_info_update',0)>.25:
                self.last_info_update=now
                self.info.setText(f'{self.camera.source} · {frame.shape[1]}×{frame.shape[0]} · {meta.get("backend", "가상")} {meta.get("fourcc", "")} · 수신 {meta.get("measured_fps",0):.1f}fps / 표시 {shown:.1f}fps · 영상 {max(0,now-stamp):.2f}s 전 · 검출 {self.detection_ms:.0f}ms · '+('기준 마크3점 검출' if self.detection else '기준 마크/영상 확인 필요'))
        meta=self.camera.details();live=self.camera.source=='usb' and bool(meta) and not self.camera.error
        for control in (self.af_button,self.af_off,self.focus_button):control.setEnabled(live and not self.busy)
        self.driver_button.setEnabled(live and meta.get('backend')=='DSHOW' and not self.busy)
        if live and time.monotonic()-getattr(self,'last_quality_update',0)>.25:
            self.last_quality_update=time.monotonic()
            actual=meta.get('actual_resolution',[]);requested=meta.get('requested_resolution',[])
            text=f'실제 연결: {meta.get("backend")} / 형식: {meta.get("fourcc")}\n요청 해상도: {requested} / 실제 수신: {actual}\n수신 실측: {meta.get("measured_fps",0):.1f}fps / FPS 요청: {meta.get("requested_fps",0)} / 드라이버 값: {meta.get("fps_read",0):.1f}\n자동 초점 읽힌 값: {meta.get("autofocus_read")} / 초점 읽힌 값: {meta.get("focus_read")}\n'
            if meta.get('requested_format')=='MJPG' and meta.get('fourcc')!='MJPG':text+='주의: MJPEG가 실제 적용되지 않았습니다. 원본 설정 JSON으로 확인하세요.\n'
            if actual!=requested:text+='주의: 카메라가 요청 해상도를 그대로 적용하지 않았습니다.\n'
            af=meta.get('startup_settings',{}).get('autofocus')
            if af:text+=f'연결 시 자동 초점 요청 결과: {af}\n'
            if meta.get('control_results'):text+='마지막 설정 결과: '+str(meta['control_results'][-1])+'\n'
            text+='읽힌 값 0은 미지원일 수도 있습니다. 원본 확대 영상으로 실제 초점을 확인하세요.'
            self.quality_details.setText(text)
        pose=self.detection.pose if self.detection else None
        redraw=self.view.frame is not self.frame or self.view.pose is not pose or self.view.targets is not self.current_targets
        self.view.frame=self.frame;self.view.pose=pose;self.view.targets=self.current_targets
        if redraw:self.view.update()
        if self.simulated and self.plotter and self.camera.source=='simulated' and self.frame is not None and not self.calibration.matrix:self.setup_fake_calibration()
        # Camera-only functions stay usable when no plotter is attached.
        self.mark_button.setText('가상 장치 마킹·영상 검증' if self.simulated else '선택한 다이 실제 마킹')
        self.mark_button.setEnabled(not self.busy and self.plotter is not None and self.detection is not None and bool(self.current_targets) and self.camera.source in ('simulated','usb'))
        self.mode.setEnabled(not self.busy)
        self.preview_detect.setEnabled(not self.busy)
        self.tabs.setEnabled(not self.busy)
        # Stop stays available even while tabs/configuration are disabled.
        self.stop_button.setEnabled(True)
        for w in (self.cam_button,self.plotter_button,self.photo_button,self.smooth_button,self.camera_disconnect):w.setEnabled(not self.busy)

    def _load_mode(self):
        if self.simulated:
            self.profile=Profile('M5','M3 S90',-50,50,-50,50,-40,-35,900,.15,.15,True)
            self.profile_verified.setText('가상 프로필 (실제 기종용 설정 아님)')
        else:
            try:self.profile=Profile(**self.config.get('real_profile',{}))
            except TypeError:self.profile=Profile()
            self.profile_verified.setText('펜 명령·높이·작업 범위를 실물로 확인함')
        for key,w in self.fields.items():
            value=getattr(self.profile,key)
            if isinstance(w,QLineEdit):w.setText(value)
            else:w.setValue(value)
        self.profile_verified.setChecked(self.profile.verified);self.clear_ink.setVisible(self.simulated);self.session_check.setChecked(False);self.calibration=Calibration();self.update_cal_label()

    def change_mode(self):
        if self.busy:return
        try:
            self.camera.close()
            self.reset_preview()
            if self.plotter:self.plotter.close()
            self.plotter=None;self.frame=None;self.detection=None;self.current_targets=[];self.targets_table.setRowCount(0);self.last_result=None;self.cam_button.setText('카메라 연결');self.plotter_button.setText('플로터 연결');self.position_label.setText('미연결');self._load_mode()
        except Exception as e:self.banner.setText(str(e))

    def scan_ports(self):
        from serial.tools import list_ports
        old=self.port.currentText() or self.config.get('port','');self.port.clear()
        for p in list_ports.comports():self.port.addItem(p.device)
        self.port.setCurrentText(old)

    def connect_camera(self):
        if self.busy:return
        try:
            self.reset_preview()
            self.camera.start(self.simulated,self.cam_index.value(),self.cam_w.value(),self.cam_h.value(),backend=self.cam_backend.currentData(),pixel_format=self.cam_format.currentData(),autofocus=self.cam_auto.isChecked(),fps=self.cam_fps.value());self.frame=None;self.detection=None;self.current_targets=[];self.targets_table.setRowCount(0);self.last_result=None;self.session_check.setChecked(False);self.calibration=Calibration();self.update_cal_label();self.cached_error='';self.cam_button.setText('카메라 다시 연결');self.banner.setText('영상 대기 중 · 장치 연결만으로 원점 이동/마킹을 실행하지 않습니다.')
            self.view.center=(.5,.5);self.preview_zoom.setCurrentIndex(0);self.save_config()
        except Exception as e:self.banner.setText(str(e))

    def connect_plotter(self):
        if self.plotter:
            self.plotter.close();self.plotter=None;self.plotter_button.setText('플로터 연결');self.session_check.setChecked(False);self.position_label.setText('미연결');return
        sim=self.simulated;port=self.port.currentText();baud=int(self.baud.currentText())
        def connect():
            p=FakePlotter(self.log) if sim else SerialPlotter(port,baud,self.log)
            try:return p,p.ready()
            except Exception:p.close();raise
        def done(result):
            self.plotter,status=result;self.plotter_button.setText('플로터 연결 해제');self.set_status(status);self.session_check.setChecked(False);self.banner.setText('연결 완료. 실제 운전 전 프로필·표면 높이 보정·원점 재확인이 필요합니다.')
        self.submit(connect,done)

    def set_status(self,status):self.position_label.setText(f"{status.get('state')} · G54 X/Y {status.get('xy')}\nWCO {status.get('wco')}")
    def query_status(self):
        if self.plotter:self.submit(self.plotter.ready,self.set_status)
        else:self.banner.setText('플로터를 먼저 연결하세요.')

    def update_targets(self,*_):
        self.current_targets=[]
        self.targets_table.setRowCount(0)
        if not self.detection:return
        try:
            dies=[d for d in DIES if self.die_checks[d].isChecked()]
            custom={d:[x.value(),y.value()] for d,(x,y) in self.custom_spins.items()} if self.custom_mode.isChecked() else None
            if not dies:return
            self.current_targets=targets_for(self.detection.pose,dies,custom)
            self.targets_table.setRowCount(len(self.current_targets))
            for i,t in enumerate(self.current_targets):
                work='미보정'
                if self.calibration.matrix:
                    try:work=', '.join(f'{v:.2f}' for v in self.calibration.project([t['pixel']])[0])
                    except ValueError:work='보정 영역 밖'
                values=[t['die'],', '.join(f'{v:.2f}' for v in t['sticker_mm']),', '.join(f'{v:.1f}' for v in t['pixel']),work,'미실행']
                if self.last_result:
                    check=next((c for c in self.last_result.get('verified_marks',[]) if c['die']==t['die']),None)
                    if check:values[-1]=('확인' if check['verified'] else '실패')+' '+str(check.get('error_mm'))[:6]
                for j,v in enumerate(values):self.targets_table.setItem(i,j,QTableWidgetItem(v))
        except Exception as e:self.banner.setText(str(e));self.current_targets=[]

    def apply_profile(self):
        try:
            kwargs={k:w.text().strip() if isinstance(w,QLineEdit) else w.value() for k,w in self.fields.items()};kwargs['verified']=self.profile_verified.isChecked()
            profile=Profile(**kwargs);profile.validate();self.profile=profile;self.session_check.setChecked(False)
            if not self.simulated:self.config['real_profile']=asdict(profile)
            self.save_config();self.banner.setText('프로필 적용 완료. 이번 연결의 원점·별도 보정점을 재확인하세요.')
        except Exception as e:self.banner.setText(str(e))

    def save_config(self):
        self.config.update(port=self.port.currentText(),camera_index=self.cam_index.value(),camera_width=self.cam_w.value(),camera_height=self.cam_h.value(),camera_backend=self.cam_backend.currentData(),camera_format=self.cam_format.currentData(),camera_autofocus=self.cam_auto.isChecked(),camera_fps=self.cam_fps.value())
        (self.data/'settings.json').write_text(json.dumps(self.config,ensure_ascii=False,indent=2),encoding='utf-8')

    def setup_fake_calibration(self):
        pixels=np.array([[120,80],[880,80],[880,720],[120,720],[500,400.]])
        matrix=np.array([[1/17,0,-500/17],[0,-1/17,400/17],[0,0,1.]])
        self.calibration=Calibration.fit(pixels,transform(matrix,pixels),self.camera.binding(),[0,0,0]);self.calibration.check([600,400],transform(matrix,[[600,400]])[0]);self.session_check.setChecked(True);self.update_cal_label()

    def image_click(self,x,y):
        if self.busy:return
        self.last_click=[x,y];self.check_px.setText(f'{x:.2f}, {y:.2f} px')
        if self.tabs.currentIndex()==2:
            if self.click_to_cal.isChecked():
                row=self.cal_table.currentRow();row=max(row,0)
                self.cal_table.setItem(row,0,QTableWidgetItem(f'{x:.3f}'));self.cal_table.setItem(row,1,QTableWidgetItem(f'{y:.3f}'))
                self.cal_table.setCurrentCell(min(row+1,7),0)
            return
        if self.point_pick.isChecked():self.pick_mark(x,y,bool(QApplication.keyboardModifiers() & Qt.ShiftModifier))

    def pick_mark(self,x,y,append=False):
        if self.busy:return
        if self.detection is None:
            self.banner.setText('기준 마크3개가 인식되지 않았습니다. 고리와 채운 원2개가 선명한 사진을 사용하세요.');return
        xy=transform(np.linalg.inv(self.detection.pose),[[x,y]])[0]
        die=next((d for d,center in DIES.items() if np.max(np.abs(xy-center))<=4.25),None)
        if die is None:self.banner.setText('다이 밖입니다. 끊어진 선이 있는 다이 안을 클릭하세요.');return
        try:validate_target(die,xy)
        except ValueError:
            self.banner.setText('점이 다이 경계에 너무 가깝습니다. 점 반경0.5mm가 다이 안에 들어오도록 지정하세요.');return
        self.last_result=None
        for d,check in self.die_checks.items():
            check.blockSignals(True);check.setChecked(d==die or (append and check.isChecked()));check.blockSignals(False)
        for field,value in zip(self.custom_spins[die],xy):
            field.blockSignals(True);field.setValue(float(value));field.blockSignals(False)
        self.custom_mode.blockSignals(True);self.custom_mode.setChecked(True);self.custom_mode.blockSignals(False);self.custom_panel.setVisible(True)
        self.update_targets();self.view.pose=self.detection.pose;self.view.targets=self.current_targets;self.view.update()
        self.banner.setText(f'{die} 마킹점 지정: 스티커 X={xy[0]:.3f}, Y={xy[1]:.3f} mm · 클릭한 수동 위치이며 자동 불량 판정이 아닙니다.')

    def fit_calibration(self):
        if not self.plotter:return self.banner.setText('플로터와 카메라를 연결하세요.')
        pixels=[];work=[]
        try:
            for row in range(8):
                values=[self.cal_table.item(row,c).text().strip() if self.cal_table.item(row,c) else '' for c in range(4)]
                if not any(values):continue
                if not all(values):raise ValueError(f'{row+1}행의 네 좌표를 모두 입력하세요.')
                nums=list(map(float,values));pixels.append(nums[:2]);work.append(nums[2:])
            binding=self.camera.binding()
            if binding['source']=='none':raise ValueError('실시간 카메라를 연결하세요.')
            def calculate():
                status=self.plotter.ready();return Calibration.fit(pixels,work,binding,status['wco'])
            def done(cal):self.calibration=cal;self.session_check.setChecked(False);self.update_cal_label()
            self.submit(calculate,done)
        except Exception as e:self.banner.setText(str(e))

    def update_cal_label(self):
        c=self.calibration;self.cal_label.setText('보정 없음' if not c.matrix else f'보정 {len(c.pixel_points)}점 · RMS {c.rms_mm:.3f}mm\n별도 확인점: '+('미검증' if c.check_error_mm is None else f'{c.check_error_mm:.3f}mm'))

    def check_calibration(self):
        try:
            if not self.calibration.matrix or self.last_click is None:raise ValueError('보정 계산 후 별도 확인점을 영상에서 클릭하세요.')
            e=self.calibration.check(self.last_click,[self.check_x.value(),self.check_y.value()]);self.update_cal_label();self.session_check.setChecked(False);self.banner.setText(f'별도 확인점 오차 {e:.3f}mm · '+('1mm 이하' if e<=1 else '보정/입력 재확인 필요'))
        except Exception as e:self.banner.setText(str(e))

    def export_calibration(self):
        path,_=QFileDialog.getSaveFileName(self,'보정 저장',str(self.data/'calibration.json'),'JSON (*.json)')
        if path:
            try:Path(path).write_text(json.dumps(asdict(self.calibration),ensure_ascii=False,indent=2),encoding='utf-8')
            except Exception as e:self.banner.setText(str(e))

    def import_calibration(self):
        path,_=QFileDialog.getOpenFileName(self,'보정 불러오기',str(self.data),'JSON (*.json)')
        if not path:return
        try:
            o=json.loads(Path(path).read_text(encoding='utf-8'));c=Calibration.fit(o['pixel_points'],o['work_points'],o['binding'],o['wco'])
            # Previously stored check result is intentionally not trusted for a new installation/session.
            self.calibration=c;self.session_check.setChecked(False);self.update_cal_label();self.banner.setText('보정 불러옴. 현재 카메라/원점에서 별도 확인점을 다시 측정하세요.')
        except Exception as e:self.banner.setText('보정 파일 오류: '+str(e))

    def bench(self,operation):
        if not self.plotter:return self.banner.setText('플로터를 연결하세요.')
        if not self.permit.isChecked() or not self.session_check.isChecked():return self.banner.setText('장치·로봇 이탈 및 이번 연결 원점 확인을 먼저 체크하세요.')
        pr=self.profile;p=self.plotter;xy=[pr.park_x,pr.park_y] if operation=='park' else [self.jog_x.value(),self.jog_y.value()]
        def run():
            pr.validate();status=p.ready();pr.bounds(status['xy']);p.send('G21 G90');p.pen(True,pr)
            if operation!='pen':p.move(xy,pr)
            return p.query()
        self.submit(run,self.set_status)

    def start_mark(self):
        if not self.plotter or not self.current_targets:return
        dies=[t['die'] for t in self.current_targets];custom={t['die']:t['sticker_mm'] for t in self.current_targets}
        runner=Runner(self.camera,self.plotter,self.profile,self.calibration,self.data/'jobs',self.log)
        permit,confirmed=self.permit.isChecked(),self.session_check.isChecked();tracking_id=self.job_id.text().strip()
        self.last_result=None
        def done(result):
            record,folder=result;self.last_result=record;self.banner.setText(('가상: ' if record['simulated'] else '')+record['state']+' · 결과 저장: '+str(folder));self.update_targets()
        self.submit(lambda:runner.run(dies,custom,permit=permit,session_confirmed=confirmed,tracking_id=tracking_id),done)

    def stop(self):
        if self.plotter:self.plotter.stop()
        self.session_check.setChecked(False);self.banner.setText('Feed Hold 요청. 펜 상승을 보장하지 않습니다. 원판 배출 금지, 상태 확인 후 재연결하세요.')

    def open_photo(self):
        if self.busy:return
        path,_=QFileDialog.getOpenFileName(self,'원판 사진 열기','','Images (*.png *.jpg *.jpeg *.bmp *.webp)')
        if not path:return
        self.load_photo_file(path)

    def open_sample(self):
        import sys
        assets=Path(getattr(sys,'_MEIPASS',Path(__file__).resolve().parents[1]))/'samples'
        self.load_photo_file(assets/'sample04_photo.png')

    def load_photo_file(self,path):
        if self.busy:return
        try:
            frame=cv2.imdecode(np.fromfile(path,dtype=np.uint8),cv2.IMREAD_COLOR)
            if frame is None:raise ValueError('사진을 읽지 못했습니다.')
            self.camera.close();self.reset_preview();self.frame=frame;self.detection=detect(frame);self.last_result=None;self.current_targets=[];self.targets_table.setRowCount(0)
            self.calibration=Calibration();self.update_cal_label();self.session_check.setChecked(False)
            for die,check in self.die_checks.items():
                check.blockSignals(True);check.setChecked(False);check.blockSignals(False)
                for field,value in zip(self.custom_spins[die],DIES[die]):field.blockSignals(True);field.setValue(value);field.blockSignals(False)
            self.custom_mode.blockSignals(True);self.custom_mode.setChecked(False);self.custom_mode.blockSignals(False);self.custom_panel.setVisible(False)
            self.update_targets();self.info.setText('정지 사진 / 클릭으로 마킹점 지정 가능 / 실제 마킹 실행 불가')
            self.point_pick.setChecked(True);self.tabs.setCurrentIndex(0)
            self.view.frame=frame;self.view.pose=self.detection.pose if self.detection else None;self.view.targets=[];self.view.update()
            self.banner.setText('끊어진 선의 빈틈을 클릭하세요. 해당 다이와 스티커 좌표가 자동으로 선택됩니다.' if self.detection else '기준 마크3개를 인식하지 못했습니다. 고리·채운 원2개가 모두 보이는지 확인하세요.')
        except Exception as e:self.banner.setText(str(e))

    def save_overlay(self):
        path,_=QFileDialog.getSaveFileName(self,'현재 표시 저장',str(self.data/'overlay.png'),'PNG (*.png)')
        if path:self.view.grab().save(path)

    def save_raw(self):
        frame,stamp=self.camera.snapshot()
        if frame is None or time.monotonic()-stamp>.65:
            self.banner.setText('최신 카메라 원본 영상이 없습니다.');return
        path,_=QFileDialog.getSaveFileName(self,'축소 전 원본 PNG 저장',str(self.data/'CAM2_original.png'),'PNG (*.png)')
        if not path:return
        try:
            path=Path(path).with_suffix('.png');write_image(path,frame)
            path.with_suffix('.json').write_text(json.dumps({'binding':self.camera.binding(),'capture':self.camera.details(),'age_seconds':time.monotonic()-stamp},ensure_ascii=False,indent=2),encoding='utf-8')
            self.banner.setText('원본 PNG와 촬영 설정 저장: '+str(path))
        except Exception as e:self.banner.setText('원본 저장 실패: '+str(e))

    def closeEvent(self,event):
        if self.busy:
            self.stop();self.banner.setText('중지 처리 중입니다. 작업 종료 후 창을 닫으세요.');event.ignore();return
        try:
            self.camera.close()
            self.detector.close()
            if self.plotter:self.plotter.close()
            self.save_config()
        except Exception:pass
        event.accept()
