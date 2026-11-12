"""화면 뒤에서 도는 라인 실행 스레드. 화면이 멈추지 않게 판정은 여기서 한다."""
from __future__ import annotations

import threading
import time

import cv2
from PySide6.QtCore import QThread, Signal

from ..core.pipeline import debug_image
from ..line import LineRunner


class LineWorker(QThread):
    stepped = Signal(object)   # dict
    failed = Signal(str)
    done = Signal()

    def __init__(self, runner: LineRunner, view_width: int):
        super().__init__()
        self.runner = runner
        self.view_width = view_width
        self._lock = threading.Lock()
        self._paused = False
        self._step_once = False
        self._reset = False
        self._stop = False
        self._fps_t = []

    # ---- 화면에서 부르는 조작 (스레드 안전) ----
    def toggle_pause(self) -> bool:
        with self._lock:
            self._paused = not self._paused
            return self._paused

    def step_once(self):
        with self._lock:
            self._paused = True
            self._step_once = True

    def request_reset(self):
        with self._lock:
            self._reset = True

    def stop(self):
        with self._lock:
            self._stop = True

    @property
    def paused(self) -> bool:
        return self._paused

    def run(self):
        try:
            while True:
                with self._lock:
                    if self._stop:
                        break
                    if self._reset:
                        self.runner.reset_tracking()
                        self._reset = False
                    go = (not self._paused) or self._step_once
                    self._step_once = False
                if not go:
                    self.runner.resume_clock()
                    self.msleep(15)
                    continue
                r = self.runner.step()
                if r.finished:
                    self.stepped.emit({"events": r.events, "finished": True, "stats": self.runner.stats.summary()})
                    break
                payload = {"events": r.events, "tracks": r.tracks, "proc_ms": r.proc_ms, "camera_ok": r.camera_ok,
                           "stats": self.runner.stats.summary()}
                if r.frame is not None:
                    now = time.monotonic()
                    self._fps_t = [t for t in self._fps_t if now - t < 2.0] + [now]
                    img = r.frame.image
                    s = min(1.0, self.view_width / img.shape[1])
                    small = cv2.resize(img, (int(img.shape[1] * s), int(img.shape[0] * s)),
                                       interpolation=cv2.INTER_AREA) if s < 1 else img
                    payload.update(image=small, scale=s, frame_index=r.frame.index, frame_name=r.frame.name,
                                   fps=(len(self._fps_t) - 1) / max(now - self._fps_t[0], 1e-3) if len(self._fps_t) > 1 else 0.0,
                                   full_shape=img.shape)
                    # 이번 프레임에 판정한 원판의 펴진 스티커 + 차이 이미지
                    for t in r.tracks:
                        ev = t[6]
                        if ev and any(e is ev for e in r.events) and self.runner.tracker:
                            tr = next((x for x in self.runner.tracker.tracks if x.id == t[0]), None)
                            if tr and tr.result is not None and tr.result.ok:
                                payload["debug"] = debug_image(tr.result)
                    if self.runner.source.independent_frames and r.events:
                        res = getattr(self.runner, "last_result", None)
                        if res is not None and res.ok:
                            payload["debug"] = debug_image(res)
                self.stepped.emit(payload)
        except Exception as e:  # 화면에 한국어로 알림
            import traceback
            self.failed.emit(f"{type(e).__name__}: {e}\n\n{traceback.format_exc()}")
        finally:
            self.done.emit()
