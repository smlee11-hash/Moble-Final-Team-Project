"""H-018 motion lock and fresh controller confirmation for the R1 MQTT link."""

from concurrent.futures import ThreadPoolExecutor
import json
import math
from queue import Empty, SimpleQueue
from threading import Event, RLock
import time


STOP = 'SOFTWARE_STOP'
RESET = 'SOFTWARE_STOP_RESET'


def confirmed_position(status):
    if status['state'] != 'Idle' and not status['raw'].startswith(('<Hold:0|', '<Hold:0>')):
        return None
    for key in ('MPos', 'WPos'):
        xyz = status.get(key, ())[:3]
        if len(xyz) == 3 and all(map(math.isfinite, xyz)):
            return status['state'], key, xyz
    return None


class SoftwareStop:
    def __init__(self, folder):
        self.path = folder / 'software-stop.json' if folder is not None else None
        self.locked = Event()
        self.gate = RLock()
        self.incoming = SimpleQueue()
        self.worker = ThreadPoolExecutor(max_workers=1, thread_name_prefix='R5-stop')
        self.stop_id = None
        self.needs_recovery = False
        self.retired = set()
        self.sequence = 0
        self.requests = {}
        self.replies = {}
        self.job = None
        self.waiting = []
        self.confirmed = None
        self.issued_to = None
        self.next_poll = 0.
        self.saved = True
        if self.path is not None:
            self.restore()

    def restore(self):
        try:
            record = json.loads(self.path.read_text(encoding='utf-8'))
            stop_id, locked, retired = record['stopId'], record['locked'], record['retired']
            needs_recovery = record.get('needsRecovery', False)
            if (not isinstance(stop_id, str) or type(locked) is not bool or
                    type(needs_recovery) is not bool or
                    not isinstance(retired, list) or not all(isinstance(item, str) for item in retired)):
                raise ValueError('Invalid software stop record')
            self.stop_id, self.retired = stop_id, set(retired)
            self.needs_recovery = needs_recovery
            if locked:
                self.locked.set()
        except FileNotFoundError:
            pass
        except (OSError, ValueError, KeyError, TypeError):
            self.saved = False
            self.locked.set()

    def save(self, locked, *, needs_recovery=None):
        if self.path is None:
            return
        self.path.parent.mkdir(parents=True, exist_ok=True)
        pending = self.path.with_suffix('.tmp')
        recover = self.needs_recovery if needs_recovery is None else needs_recovery
        pending.write_text(json.dumps(dict(stopId=self.stop_id, locked=locked,
                                           retired=sorted(self.retired), needsRecovery=recover)),
                           encoding='utf-8')
        pending.replace(self.path)

    def require_recovery(self):
        with self.gate:
            self.needs_recovery = True
            self.save(self.locked.is_set())

    def finish_recovery(self, sequence):
        with self.gate:
            if self.locked.is_set() or self.sequence != sequence:
                return False
            self.save(False, needs_recovery=False)
            self.needs_recovery = False
            return True

    def offer(self, body):
        action, cmd_id, stop_id = body.get('cmd'), body.get('cmdId'), body.get('stopId')
        if action not in (STOP, RESET):
            return False
        if not isinstance(cmd_id, str) or not cmd_id.strip() or len(cmd_id) > 192:
            return True
        if not isinstance(stop_id, str) or not stop_id.strip() or len(stop_id) > 192:
            self.incoming.put((cmd_id, action, None, 0, 'INVALID_STOP_ID'))
            return True
        with self.gate:
            previous = self.requests.get(cmd_id)
            if previous is not None:
                reason = 'DUPLICATE' if previous == (action, stop_id) else 'CMD_ID_CONFLICT'
            elif stop_id in self.retired or (stop_id == self.stop_id and not self.locked.is_set()):
                reason = 'STOP_ID_MISMATCH'
            else:
                reason = None
                self.requests[cmd_id] = (action, stop_id)
                if action == STOP:
                    if stop_id != self.stop_id:
                        if self.stop_id is not None:
                            self.retired.add(self.stop_id)
                        self.stop_id = stop_id
                    self.sequence += 1
                    self.confirmed = None
                    self.locked.set()
            self.incoming.put((cmd_id, action, stop_id, self.sequence, reason))
        return True

    def snapshot(self, plotter):
        with self.gate:
            proof = self.confirmed
            closed = getattr(plotter, 'closed', None)
            stopped = bool(proof and plotter is not None and proof[:3] == (plotter, plotter.epoch, self.sequence)
                           and self.saved and not plotter.link_error and not (closed and closed.is_set())
                           and time.monotonic() - proof[3] <= 2.)
            return dict(stopId=self.stop_id, stopped=stopped, stopLocked=self.locked.is_set())

    def reply(self, publish, cmd_id, stop_id, status, *, cache=True, **details):
        body = dict(cmdId=cmd_id, stopId=stop_id, status=status, **details)
        if cache:
            self.replies[cmd_id] = body
        publish(body)

    def reset(self, plotter, publish, cmd_id, stop_id, sequence):
        with self.gate:
            state = self.snapshot(plotter)
            if stop_id != self.stop_id or sequence != self.sequence or not state['stopLocked']:
                reason = 'STOP_ID_MISMATCH'
            elif not state['stopped']:
                reason = 'STOP_UNCONFIRMED'
            else:
                try:
                    needs_recovery = self.needs_recovery or (self.confirmed[4] == 'Hold' and not plotter.simulated)
                    self.save(False, needs_recovery=needs_recovery)
                    self.needs_recovery = needs_recovery
                    self.locked.clear()
                    reason = None
                except OSError:
                    reason = 'STOP_RECORD_UNCONFIRMED'
        if reason:
            self.reply(publish, cmd_id, stop_id, 'ERR', reason=reason)
        else:
            # Leave the controller and its cancellation latch untouched. No resume or queued motion.
            self.reply(publish, cmd_id, stop_id, 'DONE', stopped=True, stopLocked=False)

    def confirm(self, plotter, epoch, sequence, issue_stop):
        if issue_stop:
            plotter.stop()
        deadline = time.monotonic() + 2.
        previous = None
        while self.locked.is_set() and self.sequence == sequence and plotter.epoch == epoch:
            if time.monotonic() >= deadline:
                break
            current = confirmed_position(plotter.read_status(timeout=.60))
            if current is not None and current == previous:
                return plotter, epoch, sequence, time.monotonic(), current[0]
            previous = current
            time.sleep(.08)
        return None

    def tick(self, plotter, publish, disarm):
        for _ in range(40):
            try:
                cmd_id, action, stop_id, sequence, reason = self.incoming.get_nowait()
            except Empty:
                break
            if reason == 'DUPLICATE':
                if cmd_id in self.replies:
                    publish(self.replies[cmd_id])
            elif reason:
                self.reply(publish, cmd_id, stop_id, 'ERR', cache=False, reason=reason)
            elif action == RESET:
                self.reset(plotter, publish, cmd_id, stop_id, sequence)
            elif stop_id != self.stop_id:
                self.reply(publish, cmd_id, stop_id, 'ERR', reason='STOP_ID_MISMATCH')
            else:
                self.waiting.append((cmd_id, stop_id))
                self.next_poll = 0.
                self.reply(publish, cmd_id, stop_id, 'ACK')
                self.saved = False
                self.poll(plotter)
                disarm()
                try:
                    self.save(True)
                    self.saved = True
                except OSError:
                    pass

        if self.job is not None and self.job.done():
            try:
                proof = self.job.result()
            except Exception:
                proof = None
            self.job = None
            if self.job_sequence == self.sequence:
                self.confirmed = proof
                self.respond(publish, plotter)
        if self.locked.is_set():
            if plotter is None:
                self.respond(publish, plotter)
            self.poll(plotter)

    def poll(self, plotter):
        if plotter is None or self.job is not None or time.monotonic() < self.next_poll:
            return
        controller = (plotter, plotter.epoch)
        # Recheck a repeated stop request without restarting an already stopped controller.
        issue_stop = (controller != self.issued_to or not plotter.cancel.is_set()
                      or getattr(plotter, 'recovery_homing', False))
        self.issued_to = controller
        self.job_sequence = self.sequence
        self.job = self.worker.submit(self.confirm, *controller, self.job_sequence, issue_stop)
        self.next_poll = time.monotonic() + .65

    def respond(self, publish, plotter):
        state = self.snapshot(plotter)
        for cmd_id, stop_id in self.waiting:
            if stop_id != self.stop_id:
                self.reply(publish, cmd_id, stop_id, 'ERR', reason='STOP_ID_MISMATCH')
            elif not state['stopped']:
                reason = 'STOP_UNCONFIRMED' if self.saved else 'STOP_RECORD_UNCONFIRMED'
                self.reply(publish, cmd_id, stop_id, 'ERR', reason=reason)
            else:
                self.reply(publish, cmd_id, stop_id, 'DONE', stopped=True, stopLocked=True)
        self.waiting.clear()

    def close(self):
        self.worker.shutdown(wait=False)
