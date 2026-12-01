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
        self.thread=threading.Thread(target=self.capture,daemon=True)
        self.thread.start()

    def capture(self):
        while not self.done.is_set():
            ok,frame=self.camera.read()
            stamp=time.monotonic()
            if ok:self.on_frame()
            try:self.frames.get_nowait()
            except queue.Empty:pass
            self.frames.put((ok,frame,stamp))
            if not ok:return

    def read(self):
        try:item=self.frames.get(timeout=1 if self.started else 5)
        except queue.Empty:raise RuntimeError('USB camera frame unavailable')
        self.started=True
        return item

    def close(self):
        self.done.set()
        self.thread.join(timeout=2)
