"""Offscreen Qt functional check; never opens real cameras or serial ports."""
from pathlib import Path
import os
import sys
import tempfile
import time
import json
import numpy as np
os.environ['QT_QPA_PLATFORM']='offscreen'
from PySide6.QtWidgets import QApplication
from r5.gui import MainWindow
from PySide6.QtCore import Qt,QPoint
from PySide6.QtTest import QTest

out=Path(sys.argv[1]);out.mkdir(parents=True,exist_ok=True)
app=QApplication([])
checks=[]
with tempfile.TemporaryDirectory() as d:
    window=MainWindow(d);window.show()
    def wait(predicate,timeout=6):
        until=time.monotonic()+timeout
        while time.monotonic()<until:
            app.processEvents()
            if predicate():return
            time.sleep(.025)
        raise AssertionError('UI timeout')
    window.connect_camera();window.connect_plotter()
    wait(lambda:window.detection is not None and bool(window.calibration.matrix) and window.plotter is not None)
    assert len(window.current_targets)==2
    assert [t['die'] for t in window.current_targets]==['D2','D4'];checks.append('live simulated camera auto fiducials / die identities / work coords')
    window.permit.setChecked(True);window.start_mark()
    wait(lambda:window.busy)
    app.processEvents();assert window.stop_button.isEnabled();assert not window.tabs.isEnabled();checks.append('stop remains enabled while configuration is locked')
    wait(lambda:not window.busy,10)
    assert window.last_result and window.last_result['state']=='VERIFIED',window.banner.text()
    checks.append('GUI marking -> park -> fresh camera verification -> evidence')
    window.grab().save(str(out/'R5Station_운전화면.png'))
    window.tabs.setCurrentIndex(2);app.processEvents();window.grab().save(str(out/'R5Station_보정화면.png'))
    window.custom_mode.setChecked(True);window.custom_spins['D2'][0].setValue(50);app.processEvents()
    assert not window.current_targets;checks.append('invalid custom die target disables plan')
    window.custom_spins['D2'][0].setValue(5.25);window.custom_mode.setChecked(False)
    window.open_sample();app.processEvents()
    assert window.detection is not None and window.targets_table.rowCount()==0
    assert not window.current_targets and not window.calibration.matrix and window.last_result is None
    assert not any(c.isChecked() for c in window.die_checks.values());checks.append('new photo clears all prior fake coordinates / selection / calibration / verification')
    ox,oy,scale=window.view.draw_box
    QTest.mouseClick(window.view,Qt.LeftButton,Qt.NoModifier,QPoint(round(ox+126*scale),round(oy+125*scale)))
    app.processEvents()
    assert [t['die'] for t in window.current_targets]==['D1']
    assert np.linalg.norm(np.asarray(window.current_targets[0]['pixel'])-[126,125])<2
    assert window.targets_table.item(0,3).text()=='미보정';checks.append('real mouse click on sample04 gap selects D1 and exact clicked target')
    # Shift-click adds a different die; a normal click replaces previous choices.
    QTest.mouseClick(window.view,Qt.LeftButton,Qt.ShiftModifier,QPoint(round(ox+307*scale),round(oy+126*scale)))
    app.processEvents();assert [t['die'] for t in window.current_targets]==['D1','D2'];checks.append('shift-click adds another die')
    window.pick_mark(126,125);app.processEvents();assert [t['die'] for t in window.current_targets]==['D1']
    QTest.qWait(150);app.processEvents();assert not window.mark_button.isEnabled();checks.append('photo clicks never enable physical motion')
    window.banner.setText('시편04 · D1 가운데 선의 끊긴 틈을 클릭한 예시 / 수동 마킹 위치 지정')
    window.view.grab().save(str(out/'시편04_D1_표시.png'));window.grab().save(str(out/'R5Station_클릭지정화면.png'))
    window.pick_mark(5,5);assert [t['die'] for t in window.current_targets]==['D1'];checks.append('click outside die preserves prior valid target')
    window.tabs.setCurrentIndex(2);window.image_click(126,125);assert [t['die'] for t in window.current_targets]==['D1'];checks.append('calibration click does not add marking target')
    window.detection=None;window.update_targets();assert window.targets_table.rowCount()==0;checks.append('failed detection cannot leave stale target rows')
    window.mode.setCurrentIndex(1);app.processEvents()
    assert window.plotter is None and window.camera.source=='none' and window.profile.pen_up=='' and not window.calibration.matrix
    checks.append('real mode has no guessed pen commands, fake calibration, or automatic hardware connection')
    window.close();app.processEvents()
(out/'ui_verification.json').write_text(json.dumps({'checks':checks,'real_hardware_used':False},ensure_ascii=False,indent=2),encoding='utf-8')
print(json.dumps(checks,ensure_ascii=False))
