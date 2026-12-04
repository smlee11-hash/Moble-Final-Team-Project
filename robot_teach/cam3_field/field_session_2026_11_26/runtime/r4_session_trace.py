"""Bounded local-only R1/CAM3 diagnostics; never a motion or MQTT source."""
from contextlib import contextmanager
from datetime import datetime, timezone
import json
from pathlib import Path
import time
from uuid import uuid4


class SessionTrace:
    def __init__(self, path, max_bytes=10_000_000):
        self.path = Path(path)
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self.output = self.path.open('x', encoding='utf-8')
        self.max_bytes, self.written = max_bytes, 0
        self.disabled = False

    @classmethod
    def start(cls):
        path = (Path(__file__).resolve().parents[4]/'local_data'/'r4_diagnostics'
                /(datetime.now().strftime('%Y%m%d_%H%M%S')+'_'+uuid4().hex[:8]+'.jsonl'))
        try:
            result = cls(path)
            print('R4_DIAGNOSTICS: '+str(path), flush=True)
            return result
        except OSError as error:
            print('R4_DIAGNOSTICS unavailable: '+str(error), flush=True)
            return None

    def record(self, event, **fields):
        if self.disabled:
            return False
        try:
            row = dict(event=event, ts=datetime.now(timezone.utc).isoformat(), **fields)
            text = json.dumps(row, ensure_ascii=False, allow_nan=False)+'\n'
            size = len(text.encode('utf-8'))
            if self.written+size > self.max_bytes:
                raise OSError('Session trace size limit reached')
            self.output.write(text)
            self.output.flush()
            self.written += size
            return True
        except (OSError, ValueError) as error:
            self.disabled = True
            print('R4_DIAGNOSTICS stopped: '+str(error), flush=True)
            return False

    @contextmanager
    def phase(self, name):
        started = time.monotonic()
        try:
            yield
        except BaseException as error:
            self.record('PHASE_ERROR', phase=name, errorType=type(error).__name__, detail=str(error))
            raise
        finally:
            elapsed = time.monotonic()-started
            if elapsed >= .25:
                self.record('SLOW_PHASE', phase=name, elapsedMs=round(elapsed*1000, 1))

    def close(self):
        self.record('SESSION_CLOSED')
        self.output.close()
