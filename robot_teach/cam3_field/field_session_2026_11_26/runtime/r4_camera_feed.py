"""Latest-frame capture for the R1 window; no robot or broker dependencies."""
import queue
import threading
import time


class LatestCameraFrames:
    def __init__(self,camera,on_frame):
        self.camera,self.on_frame=camera,on_frame
        self.frames=queue.Queue(maxsize=1)
        self.done=threading.Event()
        self.started=False
        self.lock=threading.Lock()
        self.last_capture=None
        self.error='USB camera has no fresh frame.'
        self.thread=threading.Thread(target=self.capture,daemon=True)
        self.thread.start()

    def capture(self):
        while not self.done.is_set():
            try:
                ok,frame=self.camera.read()
                stamp=time.monotonic()
                valid=ok and frame is not None
                with self.lock:
                    self.error=None if valid else 'USB camera read failed.'
                    if valid:self.last_capture=stamp
                if valid:self.on_frame()
            except Exception as error:
                ok,frame,stamp=False,None,time.monotonic()
                with self.lock:self.error='USB camera read exception: '+str(error)
            try:self.frames.get_nowait()
            except queue.Empty:pass
            try:self.frames.put_nowait((ok,frame,stamp))
            except queue.Full:pass
            if not ok:self.done.wait(.2)

    def status(self, now):
        with self.lock:
            stamp,error=self.last_capture,self.error
        if error:return False,error
        if stamp is None or now-stamp>1.0:return False,'USB camera frames stalled.'
        return True,None

    def read(self):
        try:item=self.frames.get(timeout=1 if self.started else 5)
        except queue.Empty:raise RuntimeError('USB camera frame unavailable')
        self.started=True
        return item

    def close(self):
        self.done.set()
        self.thread.join(timeout=2)
