"""영상 처리 작업은 Python 큐로만 전달한다. Qt 객체에는 접근하지 않는다."""
from dataclasses import dataclass
import queue
import threading

from .detection import DetectorSettings, Detection, detect_regions


@dataclass
class VisionJob:
    epoch: int
    frame_id: int
    frozen: bool
    frame: object
    regions: dict
    settings: DetectorSettings
    sampled_at: float


class VisionWorker:
    def __init__(self, detector=detect_regions):
        self.detector = detector
        self.inputs = queue.Queue(maxsize=1)
        self.outputs = queue.Queue(maxsize=1)
        self.stopped = threading.Event()
        self.thread = threading.Thread(target=self.run, name="cam3-shapes", daemon=True)

    def start(self):
        self.thread.start()

    @staticmethod
    def _replace_latest(target, value):
        try:
            target.get_nowait()
        except queue.Empty:
            pass
        try:
            target.put_nowait(value)
        except queue.Full:
            pass

    def submit(self, job):
        if self.stopped.is_set():
            return False
        self._replace_latest(self.inputs, job)
        return True

    def take_latest(self):
        try:
            return self.outputs.get_nowait()
        except queue.Empty:
            return None

    def run(self):
        while not self.stopped.is_set():
            try:
                job = self.inputs.get(timeout=0.1)
            except queue.Empty:
                continue
            try:
                results = self.detector(job.frame, job.regions, job.settings)
            except Exception as exc:
                results = {name: Detection("UNKNOWN", "형상 처리 실패: " + str(exc)) for name in job.regions}
            if not self.stopped.is_set():
                self._replace_latest(self.outputs, (job, results))

    def close(self):
        self.stopped.set()
        if self.thread.is_alive():
            self.thread.join(timeout=0.5)
