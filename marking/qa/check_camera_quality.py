"""Offline GUI checks for preview mapping, raw capture, and camera controls."""
from pathlib import Path
import json
import os
import sys
import tempfile
import time
from unittest.mock import patch
import cv2
import numpy as np
os.environ['QT_QPA_PLATFORM']='offscreen'
from PySide6.QtWidgets import QApplication
from PySide6.QtCore import QPoint,Qt
from PySide6.QtTest import QTest
from r5.gui import MainWindow

out=Path(sys.argv[1]);out.mkdir(parents=True,exist_ok=True)
app=QApplication([])
checks=[]
with tempfile.TemporaryDirectory() as base:
    w=MainWindow(base);w.show();w.connect_camera()
    deadline=time.monotonic()+6
    while w.detection is None and time.monotonic()<deadline:
        app.processEvents();time.sleep(.03)
    assert w.detection is not None
    assert w.cam_backend.currentData()=='DSHOW' and w.cam_format.currentData()=='MJPG' and w.cam_auto.isChecked() and w.cam_fps.value()==30
    assert w.tabs.count()==4 and not w.af_button.isEnabled()
    checks.append('default DSHOW / verified MJPG negotiation / 30fps request; no virtual camera controls')
    w.timer.stop()
    pixel=np.asarray(w.current_targets[0]['pixel'])
    seen=[];w.view.clicked.connect(lambda x,y:seen.append((x,y)))
    original_pose=w.detection.pose.copy()
    for zoom in [1,2,4,8,0]:
        w.view.center=(pixel[0]/w.frame.shape[1],pixel[1]/w.frame.shape[0])
        w.preview_zoom.setCurrentIndex(w.preview_zoom.findData(zoom));app.processEvents();w.view.repaint();app.processEvents()
        ox,oy,scale=w.view.draw_box
        screen=QPoint(round(ox+pixel[0]*scale),round(oy+pixel[1]*scale))
        QTest.mouseClick(w.view,Qt.RightButton,Qt.NoModifier,screen);app.processEvents()
        assert not seen
        ox,oy,scale=w.view.draw_box
        screen=QPoint(round(ox+pixel[0]*scale),round(oy+pixel[1]*scale))
        QTest.mouseClick(w.view,Qt.LeftButton,Qt.NoModifier,screen);app.processEvents()
        assert np.linalg.norm(np.asarray(seen.pop())-pixel)<2
        assert np.allclose(w.detection.pose,original_pose)
    checks.append('fit / 2x / 4x / 8x / native pixel mapping and right-click never marks')
    # Stop producer so the save comparison uses exactly the same raw image.
    frame,stamp=w.camera.snapshot();w.camera.close()
    with patch.object(w.camera,'snapshot',return_value=(frame,time.monotonic())),patch('r5.gui.QFileDialog.getSaveFileName',return_value=(str(out/'원본.png'),'PNG')):
        w.save_raw()
    raw=cv2.imdecode(np.frombuffer((out/'원본.png').read_bytes(),np.uint8),cv2.IMREAD_COLOR)
    assert np.array_equal(raw,frame)
    assert (out/'원본.json').is_file();checks.append('raw PNG equals unscaled camera frame, no preview zoom/overlay baked in')
    with patch.object(w.camera,'control') as control:
        w.camera_control('focus',33)
        control.assert_called_once_with('focus',33)
    assert not w.calibration.matrix and w.detection is None and not w.session_check.isChecked()
    checks.append('optical control invalidates calibration and current targets')
    w.frame=frame;w.view.frame=frame;w.view.pose=original_pose;w.preview_zoom.setCurrentIndex(0)
    w.tabs.setCurrentIndex(3);w.quality_details.setText('가상 영상 UI 확인 · 실제 카메라 화질은 미검증')
    app.processEvents();w.grab().save(str(out/'카메라화질_화면.png'))
    w.close();app.processEvents()
(out/'quality_ui_checks.json').write_text(json.dumps({'checks':checks,'real_hardware_used':False},ensure_ascii=False,indent=2),encoding='utf-8')
print(json.dumps(checks,ensure_ascii=False))
