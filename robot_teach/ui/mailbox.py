"""작업 스레드의 결과를 보관하고 화면 스레드에서만 처리하는 Python 큐."""
from __future__ import annotations

import queue
import threading


class UiMailbox:
    """post는 어느 스레드에서나, drain/close는 생성한 화면 스레드에서 호출한다.

    작업 스레드는 이 객체만 캡처하므로 Qt 객체나 Signal에 접근하지 않는다.
    닫힌 화면으로 늦게 도착한 결과는 버리고, 한 번의 화면 갱신 처리량을 제한한다.
    """

    def __init__(self):
        self._queue = queue.Queue()
        self._lock = threading.Lock()
        self._owner = threading.get_ident()
        self._closed = False

    def post(self, kind: str, *args) -> bool:
        with self._lock:
            if self._closed:
                return False
            self._queue.put_nowait((kind, args))
            return True

    def _check_owner(self):
        if threading.get_ident() != self._owner:
            raise RuntimeError("화면 결과 처리는 화면 스레드에서만 가능합니다")

    def drain(self, handler, limit: int = 128):
        self._check_owner()
        for _ in range(limit):
            if self._closed:
                break
            try:
                kind, args = self._queue.get_nowait()
            except queue.Empty:
                break
            handler(kind, *args)

    def close(self):
        self._check_owner()
        with self._lock:
            self._closed = True
            while True:
                try:
                    self._queue.get_nowait()
                except queue.Empty:
                    break
