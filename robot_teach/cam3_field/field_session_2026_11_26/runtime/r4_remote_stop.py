"""H-018 software stop latch. MQTT/serial callbacks only enqueue; no SDK IO here."""
import json
import os
from pathlib import Path
import queue
import tempfile
import threading
import time

from r4_slot_recovery import RecoveryStore


COMMANDS = ('SOFTWARE_STOP', 'SOFTWARE_STOP_RESET')


class RemoteStop:
    def __init__(self, publish, link, path=None, timeout=5.0):
        self.publish, self.link, self.path, self.timeout = publish, link, path, timeout
        self.locked = threading.Event()
        self.guard = threading.RLock()
        self.queue = queue.Queue()
        self.done = threading.Event()
        self.stop_id = None
        self.stopped = False
        self.last_feedback = -float('inf')
        self.retired = set()
        self.cache = {}
        self.pending = {}
        self.stop_epoch = 0
        self.active_epoch = 0
        self.confirmed_epoch = -1
        self.submitted_stops = {}
        self.reset_epochs = {}
        self.attached = None
        if path is not None and path.exists():
            data=json.loads(path.read_text(encoding='utf-8'))
            if data.get('schema') != 1 or type(data.get('locked')) is not bool:
                raise ValueError('Invalid saved R4 stop latch; inspect before starting.')
            self.stop_id=data['stopId']
            self.retired=set(data['retired'])
            self.cache=data['cache']
            if data['locked']:
                if not self.valid_id(self.stop_id):
                    raise ValueError('Saved stopId missing; keep robot stopped.')
                self.locked.set()
            # A saved stop is a lock, never proof of the current physical state.
        self.thread=threading.Thread(target=self.run,daemon=True)
        self.thread.start()

    @classmethod
    def for_line(cls, publish, link, config, broker, port):
        old=RecoveryStore.for_line(config,broker,port).path
        return cls(publish,link,old.parent.parent/'r4_stop_latch'/old.name)

    @staticmethod
    def valid_id(value):
        return isinstance(value,str) and 0<len(value)<=256

    def save(self):
        if self.path is None:return
        self.path.parent.mkdir(parents=True,exist_ok=True)
        temporary=None
        try:
            with tempfile.NamedTemporaryFile('w',encoding='utf-8',dir=self.path.parent,
                                             suffix='.tmp',delete=False) as output:
                temporary=Path(output.name)
                json.dump(dict(schema=1,locked=self.locked.is_set(),stopId=self.stop_id,
                               retired=sorted(self.retired),cache=self.cache),output)
                output.flush();os.fsync(output.fileno())
            temporary.replace(self.path)
        finally:
            if temporary is not None:temporary.unlink(missing_ok=True)

    def snapshot(self):
        with self.guard:
            return dict(stopId=self.stop_id,stopped=self.stopped and self.confirmed_epoch==self.stop_epoch
                        and time.monotonic()-self.last_feedback<=5,
                        stopLocked=self.locked.is_set())

    def submit(self, body):
        if body.get('cmd') not in COMMANDS:return False
        if not self.valid_id(body.get('cmdId')):return True
        # Immediately prevent new motion even while the camera/UI loop is slow.
        if body['cmd']=='SOFTWARE_STOP' and self.valid_id(body.get('stopId')):
            with self.guard:
                if (body['cmdId'] not in self.cache and body['cmdId'] not in self.submitted_stops
                        and body['stopId'] not in self.retired):
                    self.locked.set()
                    self.stop_epoch+=1
                    self.submitted_stops[body['cmdId']]=self.stop_epoch
        if body['cmd']=='SOFTWARE_STOP_RESET':
            with self.guard:self.reset_epochs.setdefault(body['cmdId'],self.stop_epoch)
        self.queue.put(('command',dict(body)))
        return True

    def attach(self, link):
        link.motion_locked=self.locked
        link.control_event=lambda event:self.offer_event(event,link)
        with self.guard:self.attached=link
        self.queue.put(('attach',link))

    def offer_event(self, event, source=None):
        if source is not None and source is not self.attached:return
        if event.get('event') in ('READY','STOPPED','STOP_REJECTED','STOP_RESET_DONE','FAULT','STATUS'):
            self.queue.put(('event',dict(event)))

    def note_motion(self):
        with self.guard:self.stopped=False

    def reply(self, body, status, **fields):
        result=dict(cmdId=body['cmdId'],stopId=body.get('stopId'),status=status,**fields)
        self.cache[body['cmdId']]=dict(request=body,reply=result)
        self.save()
        self.publish(result)

    def send(self, action):
        link=self.link()
        if link is None:raise RuntimeError('Pi is not connected; stop remains locked, stopped unconfirmed.')
        link.motion_locked=self.locked
        link.control_event=lambda event:self.offer_event(event,link)
        ready=getattr(link,'ready_received',None)
        if ready is not None and not ready.is_set():return
        link.send(dict(action=action,stopId=self.stop_id))

    def command(self, body):
        cmd_id, stop_id=body['cmdId'],body.get('stopId')
        old=self.cache.get(cmd_id)
        if old is not None:
            if old['request']==body:
                # Replayed replies must never acknowledge a reset of a newer stop.
                if body['cmd']=='SOFTWARE_STOP_RESET' and stop_id!=self.stop_id:
                    self.publish(dict(cmdId=cmd_id,stopId=stop_id,status='ERR',reason='Stale reset; newer stop remains locked.'))
                else:self.publish(old['reply'])
            else:self.publish(dict(cmdId=cmd_id,stopId=stop_id,status='ERR',reason='Command ID payload changed.'))
            return
        if not self.valid_id(stop_id):
            self.reply(body,'ERR',reason='Nonempty stopId required.')
            return
        if body['cmd']=='SOFTWARE_STOP':
            if stop_id in self.retired:
                self.reply(body,'ERR',reason='Old stopId retired; current stop remains unchanged.')
                return
            if self.stop_id is not None and stop_id!=self.stop_id:self.retired.add(self.stop_id)
            self.stop_id=stop_id
            self.active_epoch=self.submitted_stops.get(cmd_id,self.stop_epoch)
            self.locked.set();self.stopped=False
            self.send('software_stop')  # Physical stop does not wait for disk IO.
            self.save()  # Persist before acknowledging acceptance/completion.
        elif not self.locked.is_set() or stop_id!=self.stop_id or not self.snapshot()['stopped']:
            self.reply(body,'ERR',reason='Matching current stop and actual stopped feedback required; no motion sent.')
            return
        self.reply(body,'ACK')
        self.pending[cmd_id]=(body,time.monotonic()+self.timeout)
        if body['cmd']=='SOFTWARE_STOP_RESET':self.send('software_stop_reset')

    def event(self, event):
        kind=event['event']
        if kind=='READY':
            if self.locked.is_set() and self.valid_id(self.stop_id):self.send('software_stop')
            return
        if kind=='FAULT':
            self.stopped=False
            return
        if event.get('stopId')!=self.stop_id:return
        self.last_feedback=time.monotonic()
        if kind=='STATUS':
            self.stopped=event.get('stopped') is True
            if self.stopped:self.confirmed_epoch=self.active_epoch
            return
        if kind=='STOPPED':
            self.stopped=event.get('stopped') is True and event.get('stopLocked') is True
            if self.stopped:self.confirmed_epoch=self.active_epoch
        elif kind=='STOP_RESET_DONE':
            if not self.locked.is_set() or not self.stopped or event.get('stopped') is not True:return
            with self.guard:
                matching=[body for body,_ in self.pending.values()
                          if body['cmd']=='SOFTWARE_STOP_RESET' and body['stopId']==self.stop_id
                          and self.reset_epochs.get(body['cmdId'])==self.stop_epoch]
                if not matching:return  # A newer STOP was submitted before its queued command was processed.
                self.locked.clear()
            self.retired.add(self.stop_id)
            try:self.save()
            except OSError:
                self.locked.set()
                self.send('software_stop')
                raise
        for cmd_id,(body,_) in list(self.pending.items()):
            expected='STOPPED' if body['cmd']=='SOFTWARE_STOP' else 'STOP_RESET_DONE'
            if body['stopId']==self.stop_id and kind==expected and self.stopped:
                self.reply(body,'DONE',stopped=True,stopLocked=self.locked.is_set())
                self.pending.pop(cmd_id,None)
            elif kind=='STOP_REJECTED' and body['stopId']==self.stop_id:
                self.reply(body,'ERR',reason=event.get('detail','Actual stop unconfirmed.'),
                           stopped=False,stopLocked=True)
                self.pending.pop(cmd_id,None)

    def run(self):
        # One worker owns mutable request/cache state. No disk/pipe IO is done
        # under the short lock used by MQTT submit/snapshot/reset arbitration.
        while not self.done.is_set():
            body=None
            try:
                kind,value=self.queue.get(timeout=.05)
                if kind=='command':body=value;self.command(body)
                elif kind=='event':self.event(value)
                elif kind=='attach':
                    self.attached=value;self.stopped=False
                    if self.locked.is_set() and self.valid_id(self.stop_id):self.send('software_stop')
            except queue.Empty:pass
            except Exception as error:
                self.locked.set();self.stopped=False
                if self.valid_id(self.stop_id):
                    try:self.send('software_stop')
                    except (OSError,RuntimeError):pass
                try:self.save()
                except OSError:pass
                if body:
                    self.pending.pop(body['cmdId'],None)
                    result=dict(cmdId=body['cmdId'],stopId=body.get('stopId'),status='ERR',
                                reason=str(error),stopped=False,stopLocked=True)
                    self.cache[body['cmdId']]=dict(request=body,reply=result)
                    self.publish(result)
            for cmd_id,(body,deadline) in list(self.pending.items()):
                if time.monotonic()>=deadline:
                    try:self.reply(body,'ERR',reason='Pi stop/reset confirmation timed out; lock retained.',
                                   stopped=False,stopLocked=self.locked.is_set())
                    except OSError:pass
                    self.pending.pop(cmd_id,None)

    def close(self):
        self.done.set();self.thread.join(timeout=.3)
