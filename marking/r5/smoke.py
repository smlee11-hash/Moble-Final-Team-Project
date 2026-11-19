"""Explicit --self-test: only virtual devices, including in the frozen EXE."""
from pathlib import Path
import tempfile
import time
import json
from . import __version__
from .gui import MainWindow


def run(app,out):
    out=Path(out);out.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory() as folder:
        window=MainWindow(folder);window.show()
        def wait(condition,timeout=8):
            deadline=time.monotonic()+timeout
            while time.monotonic()<deadline:
                app.processEvents()
                if condition():return
                time.sleep(.02)
            raise RuntimeError('Self-test UI timeout')
        window.connect_camera();window.connect_plotter()
        wait(lambda:window.detection is not None and window.plotter is not None and bool(window.calibration.matrix))
        window.permit.setChecked(True);window.start_mark();wait(lambda:not window.busy)
        if not window.last_result or window.last_result['state']!='VERIFIED':raise RuntimeError(window.banner.text())
        window.banner.setText('가상 장치 테스트 완료 · 실장비 연결 없음 · D2/D4 마킹·새 점 영상 검증 통과')
        app.processEvents();window.grab().save(str(out/'R5Station_실행화면.png'))
        result={'app_version':__version__,'frozen_executable_smoke':True,'simulated':True,'real_hardware_used':False,
                'state':window.last_result['state'],'die_results':window.last_result['verified_marks']}
        (out/'executable_smoke.json').write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf-8')
        window.open_sample();app.processEvents()
        if window.detection is None:raise RuntimeError('Bundled sample04 detection failed')
        window.pick_mark(126,125);app.processEvents()
        if [t['die'] for t in window.current_targets]!=['D1']:raise RuntimeError('Bundled D1 click selection failed')
        window.banner.setText('시편04 · D1 가운데 선의 끊긴 틈을 클릭한 예시 / 수동 마킹 위치 지정')
        window.grab().save(str(out/'R5Station_클릭지정화면.png'));window.view.grab().save(str(out/'시편04_D1_표시.png'))
        result['sample04_click']={'die':'D1','target':window.current_targets[0],'manual_selection':True}
        (out/'executable_smoke.json').write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf-8')
        window.close();app.processEvents()
    return 0
