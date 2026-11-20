"""카메라 스레드는 영상과 수신 상태만 보관한다. Qt·로봇·MQTT 호출 없음."""
import threading
import time


class Camera:
    def __init__(self, index, backend, size, factory=None):
        self.index, self.backend, self.size = index, backend, size
        self.factory = factory
        self.lock = threading.Lock()
        self.done = threading.Event()
        self.frame = None
        self.received_at = None
        self.sequence = 0
        self.healthy = False
        self.reason = "카메라 연결 중"
        self.thread = threading.Thread(target=self.run, name="cam3-capture", daemon=True)

    def start(self):
        self.thread.start()

    def run(self):
        cap = None
        try:
            import cv2
            backend = {"dshow": cv2.CAP_DSHOW, "msmf": cv2.CAP_MSMF, "any": cv2.CAP_ANY}[self.backend]
            cap = (self.factory or cv2.VideoCapture)(self.index, backend)
            if not cap.isOpened():
                raise RuntimeError("카메라를 열 수 없습니다. 카메라 앱을 닫고 장치 번호를 확인하세요")
            cap.set(cv2.CAP_PROP_FRAME_WIDTH, self.size[0])
            cap.set(cv2.CAP_PROP_FRAME_HEIGHT, self.size[1])
            while not self.done.is_set():
                ok, frame = cap.read()
                usable = bool(ok and frame is not None and frame.ndim == 3 and frame.shape[2] == 3 and frame.size)
                with self.lock:
                    if usable:
                        self.frame = frame.copy()
                        self.received_at = time.monotonic()
                        self.sequence += 1
                        self.healthy, self.reason = True, "영상 수신 중"
                    else:
                        self.healthy, self.reason = False, "영상 수신 실패 — 대상 상태 미확인"
                if not usable:
                    self.done.wait(0.1)
        except Exception as exc:
            with self.lock:
                self.healthy, self.reason = False, str(exc)
        finally:
            if cap is not None:
                cap.release()
            with self.lock:
                self.healthy = False

    def snapshot(self):
        with self.lock:
            return (None if self.frame is None else self.frame.copy(), self.received_at,
                    self.sequence, self.healthy, self.reason)

    def close(self):
        self.done.set()
        self.thread.join(timeout=1)
        return not self.thread.is_alive()
