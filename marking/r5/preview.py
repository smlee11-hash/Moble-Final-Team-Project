"""Latest-frame-only preview detection. Production marking still uses stable_capture."""
import threading
import time
import cv2
import numpy as np
from .vision import detect, Detection


def detect_preview(frame, max_dimension=1600):
    h,w=frame.shape[:2]
    if max(h,w)<=max_dimension:return detect(frame)
    scale=max_dimension/max(h,w)
    small=cv2.resize(frame,(round(w*scale),round(h*scale)),interpolation=cv2.INTER_AREA)
    found=detect(small)
    if found is None:return None
    # Account for rounded width/height separately. Return ORIGINAL pixel units.
    back=np.diag([w/small.shape[1],h/small.shape[0],1.])
    return Detection(back@found.pose,found.fiducials*np.diag(back)[:2],found.score)


class PreviewDetector:
    def __init__(self, detector=detect_preview):
        self.detector=detector;self.condition=threading.Condition()
        self.pending=None;self.result=None;self.generation=0;self.stopped=False
        self.result_observer=None
        self.thread=threading.Thread(target=self._loop,daemon=True,name='R5-preview-detector')
        self.thread.start()

    def submit(self,frame,stamp):
        with self.condition:
            if self.stopped:return
            self.pending=(frame,stamp,self.generation)
            self.condition.notify()

    def invalidate(self):
        with self.condition:
            self.generation+=1;self.pending=None;self.result=None

    def latest(self):
        with self.condition:return self.result

    def _loop(self):
        while True:
            with self.condition:
                self.condition.wait_for(lambda:self.stopped or self.pending is not None)
                if self.stopped:return
                frame,stamp,generation=self.pending;self.pending=None
            start=time.monotonic()
            try:found=self.detector(frame);error=''
            except Exception as exc:found=None;error=str(exc)
            result=(stamp,found,(time.monotonic()-start)*1000,error,generation)
            with self.condition:
                if generation==self.generation and not self.stopped:self.result=result
            observer = self.result_observer
            if observer is not None:
                observer(result)

    def close(self):
        with self.condition:self.stopped=True;self.pending=None;self.condition.notify_all()
        self.thread.join(timeout=1.5)
