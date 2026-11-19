"""Explicit local USB camera performance check. Never connects a plotter."""
from pathlib import Path
from collections import deque
import json
import os
import sys
import tempfile
import time
os.environ['QT_QPA_PLATFORM']='offscreen'
from PySide6.QtWidgets import QApplication
from r5.gui import MainWindow

out=Path(sys.argv[1]);out.mkdir(parents=True,exist_ok=True)
app=QApplication([])
with tempfile.TemporaryDirectory() as base:
    w=MainWindow(base);w.show();w.mode.setCurrentIndex(1);w.connect_smooth()
    recognitions=[];seen_stamp=0.
    start=time.monotonic();gaps=deque(maxlen=1000);last=start
    try:
        while time.monotonic()-start<9:
            app.processEvents();now=time.monotonic();gaps.append(now-last);last=now;time.sleep(.003)
            if w.camera.error:raise RuntimeError(w.camera.error)
            result=w.detector.latest()
            if result and result[0]!=seen_stamp and time.monotonic()-start>2:
                seen_stamp=result[0];recognitions.append(result[1] is not None)
        meta=w.camera.details()
        shown=(len(w.preview_times)-1)/max(.001,w.preview_times[-1]-w.preview_times[0]) if len(w.preview_times)>1 else 0
        record={'real_camera_used':True,'detections':sum(recognitions),'detection_frames':len(recognitions),'plotter_connected':w.plotter is not None,
                'source_measured_fps':meta.get('measured_fps',0),'preview_delivered_fps':shown,
                'gui_heartbeat_max_ms':max(gaps)*1000,'capture':meta,
                'note':'Local camera stream test; no claim of visual parity with Windows Camera.'}
        (out/'live_camera_performance.json').write_text(json.dumps(record,ensure_ascii=False,indent=2),encoding='utf-8')
        w.grab().save(str(out/'실제카메라_성능확인.png'))
        print(json.dumps(record,ensure_ascii=False))
        assert w.plotter is None
        assert meta.get('fourcc')=='MJPG',meta
        assert meta.get('measured_fps',0)>20,record
        assert shown>20,record
    finally:w.close();app.processEvents()
