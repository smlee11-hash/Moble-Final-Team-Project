"""Bounded nonblocking PC-to-Pi writes; never run camera/STATE loops in pipe IO."""
import json
import queue
import threading
import time


class CommandWriter:
    def __init__(self, stream, on_fault, timeout=2.0):
        self.stream, self.on_fault, self.timeout = stream, on_fault, timeout
        self.pending = queue.Queue(maxsize=32)
        self.lock = threading.Lock()
        self.done = threading.Event()
        self.writing = None
        self.heartbeat_pending = False
        self.failed = False
        # STOP generation: a command dequeued before STOP but not yet written is discarded.
        self.stop_epoch = 0
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()
        self.watchdog = threading.Thread(target=self.watch, daemon=True)
        self.watchdog.start()

    def fault(self, reason):
        with self.lock:
            if self.failed or self.done.is_set():
                return
            self.failed = True
            self.done.set()
        self.on_fault(reason)

    def send_raw(self, text, timeout=None, heartbeat=False, stop=False):
        with self.lock:
            if self.done.is_set():
                raise OSError('Pi command writer is closed; no command replay.')
            if heartbeat and self.heartbeat_pending:
                return
            if stop:
                while True:
                    try:self.pending.get_nowait()
                    except queue.Empty:break
                self.heartbeat_pending = False
                self.stop_epoch += 1
            try:
                self.pending.put_nowait((text, timeout or self.timeout, heartbeat, stop, self.stop_epoch))
            except queue.Full:
                raise OSError('Pi command queue is full; no command sent.') from None
            if heartbeat:
                self.heartbeat_pending = True

    def send(self, body):
        self.send_raw(json.dumps(body)+'\n', heartbeat=body.get('action') == 'heartbeat',
                      stop=body.get('action') in ('stop','software_stop'))

    def run(self):
        while not self.done.is_set():
            try:text, timeout, heartbeat, stop, epoch = self.pending.get(timeout=.05)
            except queue.Empty:continue
            with self.lock:
                if self.done.is_set():return
                if heartbeat:self.heartbeat_pending = False
                if not stop and epoch != self.stop_epoch:
                    continue  # STOP arrived after this was dequeued; never write motion after STOP.
                self.writing = (time.monotonic(), timeout)
            try:
                self.stream.write(text)
                self.stream.flush()
            except (OSError, ValueError) as error:
                self.fault('Pi SSH write failed: '+str(error))
                return
            finally:
                with self.lock:self.writing = None

    def watch(self):
        while not self.done.wait(.05):
            with self.lock:writing = self.writing
            if writing is not None and time.monotonic()-writing[0] > writing[1]:
                self.fault('Pi SSH command write timed out; transport stopped, no replay.')
                return

    def close(self):
        self.done.set()
        self.thread.join(timeout=.2)
        self.watchdog.join(timeout=.2)
