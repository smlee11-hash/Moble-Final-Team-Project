from __future__ import annotations
from dataclasses import dataclass, asdict
import queue
import re
import threading
import time
import uuid
import numpy as np


class MotionError(RuntimeError):pass
class Cancelled(MotionError):pass


@dataclass
class Profile:
    pen_up: str = ''
    pen_down: str = ''
    xmin: float = 0
    xmax: float = 0
    ymin: float = 0
    ymax: float = 0
    park_x: float = 0
    park_y: float = 0
    feed: float = 900
    dwell: float = .15
    pen_settle: float = .35
    verified: bool = False

    def validate(self):
        numeric=[self.xmin,self.xmax,self.ymin,self.ymax,self.park_x,self.park_y,self.feed,self.dwell,self.pen_settle]
        if not np.isfinite(numeric).all() or not self.xmin<self.xmax or not self.ymin<self.ymax:
            raise MotionError('실측한 작업 범위 X/Y를 설정하세요.')
        if not 0 < self.feed <= 6000 or not 0 <= self.dwell <= 3 or not .05 <= self.pen_settle <= 3:
            raise MotionError('이송속도/펜 시간을 확인하세요.')
        for cmd in (self.pen_up,self.pen_down):
            # Only explicit servo/spindle-style commands or vertical pen lifts. No XY motion/raw reset.
            if not re.fullmatch(r'(?:M[35](?:\s*S\d+(?:\.\d+)?)?|G[01]\s*Z-?\d+(?:\.\d+)?(?:\s*F\d+(?:\.\d+)?)?)',cmd.strip(),re.I):
                raise MotionError('확인된 펜 한 줄 명령을 입력하세요. 예: M3 S값 / M5 / G1 Z값 F값. 실제 문법은 판매 설명서를 따르세요.')
        if not self.verified:raise MotionError('실제 펜 명령·높이·작업 범위를 확인한 뒤 프로필 확인란을 체크하세요.')
        self.bounds([self.park_x,self.park_y])

    def bounds(self,xy):
        if len(xy)<2 or not np.isfinite(xy[:2]).all() or not self.xmin <= xy[0] <= self.xmax or not self.ymin <= xy[1] <= self.ymax:
            raise MotionError('목표/현재/대기 위치가 설정한 작업 범위 밖입니다.')


def parse_status(line, previous_wco=None):
    if not line.startswith('<') or not line.endswith('>'):raise ValueError('status expected')
    fields=line[1:-1].split('|');data={'state':fields[0].split(':')[0],'raw':line}
    for f in fields[1:]:
        if f.startswith(('MPos:','WPos:','WCO:')):
            try:data[f.split(':')[0]]=[float(v) for v in f.split(':',1)[1].split(',')]
            except ValueError:pass
    wco=data.get('WCO',previous_wco)
    if wco is not None:data['wco']=wco
    if 'WPos' in data:data['xy']=data['WPos'][:2]
    elif 'MPos' in data and wco is not None and len(wco)>=2:data['xy']=[a-b for a,b in zip(data['MPos'],wco)][:2]
    return data


class SerialPlotter:
    simulated=False
    def __init__(self,port,baud=115200,log=lambda _:None,serial_factory=None):
        if serial_factory is None:
            import serial
            serial_factory=serial.Serial
        self.log=log;self.epoch=uuid.uuid4().hex;self.cancel=threading.Event();self.write_lock=threading.Lock();self.command_lock=threading.Lock()
        self.closed=threading.Event();self.answers=queue.Queue();self.status={};self.status_time=0.;self.status_seq=0;self.fault='';self.modal=set();self.settings={};self.expected_epoch=None
        self.serial=serial_factory(port=None,baudrate=baud,timeout=.1,write_timeout=1)
        self.serial.dtr=False;self.serial.rts=False;self.serial.port=port;self.serial.open()
        self.reader=threading.Thread(target=self._reader,daemon=True);self.reader.start()

    def _reader(self):
        try:
            while not self.closed.is_set():
                line=self.serial.readline().decode('ascii',errors='replace').strip()
                if not line:continue
                self.log('RX '+line)
                if line.startswith('<'):
                    self.status=parse_status(line,self.status.get('wco'));self.status_time=time.monotonic();self.status_seq+=1
                    if self.status['state'] in ('Alarm','Door','Sleep'):self.fault=line
                elif line=='ok' or line.startswith('error:'):self.answers.put(line)
                elif line.startswith('ALARM:'):self.fault=line;self.answers.put(line)
                elif line.startswith('[GC:'):self.modal=set(line[4:-1].split())
                elif re.match(r'^\$\d+=',line):
                    key,value=line.split('=',1);self.settings[key]=value.split()[0]
                elif line.lower().startswith('grbl'):
                    # A controller reset invalidates outstanding commands and saved session acknowledgement.
                    self.epoch=uuid.uuid4().hex;self.modal=set();self.settings={};self.status={};self.status_seq+=1
        except Exception as e:
            if not self.closed.is_set():self.fault='USB 읽기 실패: '+str(e)

    def _write(self,payload):
        if self.closed.is_set():raise MotionError('플로터가 닫혀 있습니다.')
        with self.write_lock:
            count=self.serial.write(payload)
            if count!=len(payload):raise MotionError('USB 쓰기가 완료되지 않았습니다.')

    def check(self):
        if self.cancel.is_set():raise Cancelled('중지됨. 펜/축 상태를 확인한 뒤 재연결하세요.')
        if self.fault:raise MotionError(self.fault)
        if self.expected_epoch is not None and self.expected_epoch!=self.epoch:raise MotionError('플로터 재시작 감지. 원점·보정을 다시 확인하세요.')

    def send(self,command,timeout=5):
        if '\n' in command or '\r' in command or not command or not command.isascii():raise MotionError('한 줄 ASCII 명령만 허용됩니다.')
        with self.command_lock:
            self.check()
            while not self.answers.empty():self.answers.get_nowait()
            self.log('TX '+command);self._write((command+'\n').encode('ascii'));deadline=time.monotonic()+timeout
            while time.monotonic()<deadline:
                self.check()
                try:answer=self.answers.get(timeout=.05)
                except queue.Empty:continue
                if answer!='ok':self.fault=answer;raise MotionError(answer)
                return
            self.fault='ACK 시간 초과: '+command
            raise MotionError(self.fault)

    def query(self,timeout=2):
        self.check();seq=self.status_seq;self._write(b'?');deadline=time.monotonic()+timeout
        while time.monotonic()<deadline:
            self.check()
            if self.status_seq>seq and self.status:return dict(self.status)
            time.sleep(.01)
        raise MotionError('GRBL 상태 조회 응답 없음')

    def ready(self):
        # Read-only setup queries; no unlocking, homing, servo command, or reset on connection.
        self.send('$$');self.send('$G');status=self.query()
        if self.settings.get('$13') not in ('0','0.0'):raise MotionError('GRBL 보고 단위를 mm($13=0)로 확인해야 합니다. 프로그램은 설정을 자동 변경하지 않습니다.')
        if 'G54' not in self.modal:raise MotionError('현재 작업 좌표계가 G54가 아닙니다. 원점/오프셋을 확인하세요.')
        if status.get('state')!='Idle' or len(status.get('xy',[]))!=2 or len(status.get('wco',[]))<2:
            raise MotionError('Idle·작업 위치·WCO를 읽지 못했습니다. 홈/보고 설정을 확인하세요.')
        return status

    def idle(self,timeout=20,expected=None):
        deadline=time.monotonic()+timeout
        while time.monotonic()<deadline:
            status=self.query()
            if status.get('state')=='Idle':
                if expected is not None and (len(status.get('xy',[]))!=2 or np.linalg.norm(np.asarray(status['xy'])-expected)>.2):
                    raise MotionError('컨트롤러 작업 위치가 목표와 일치하지 않습니다.')
                return status
            time.sleep(.05)
        self.stop();raise MotionError('이동 완료 시간 초과')

    def move(self,xy,profile):
        self.check();profile.bounds(xy);self.send(f'G1 X{xy[0]:.4f} Y{xy[1]:.4f} F{profile.feed:.2f}');return self.idle(expected=xy)

    def pen(self,up,profile):
        self.send(profile.pen_up if up else profile.pen_down);self.idle();self.pause(profile.pen_settle)

    def pause(self,seconds):
        if self.cancel.wait(seconds):raise Cancelled('중지됨')
        self.check()

    def stop(self):
        self.cancel.set()
        try:self._write(b'!')  # GRBL real-time feed hold. Does not imply physical pen-up.
        except Exception:pass

    def close(self):
        self.closed.set();self.cancel.set()
        try:self.serial.close()
        finally:
            if self.reader.is_alive():self.reader.join(timeout=1)


class FakePlotter:
    simulated=True
    def __init__(self,log=lambda _:None):
        self.log=log;self.cancel=threading.Event();self.epoch=uuid.uuid4().hex;self.xy=[0.,0.];self.wco=[0.,0.,0.];self.commands=[];self.fault=''
    def check(self):
        if self.cancel.is_set():raise Cancelled('가상 장치 중지됨')
    def ready(self):self.check();return self.query()
    def query(self,timeout=2):self.check();return {'state':'Idle','xy':self.xy[:],'wco':self.wco[:],'raw':'SIMULATED'}
    def send(self,command,timeout=5):self.check();self.commands.append(command);self.log('SIM TX '+command)
    def idle(self,timeout=20,expected=None):self.check();return self.query()
    def move(self,xy,profile):profile.bounds(xy);self.send(f'G1 X{xy[0]:.4f} Y{xy[1]:.4f} F{profile.feed}');self.pause(.1);self.xy=list(xy);return self.query()
    def pen(self,up,profile):self.send(profile.pen_up if up else profile.pen_down);self.pause(.05)
    def pause(self,seconds):
        if self.cancel.wait(seconds):raise Cancelled('가상 장치 중지됨')
    def stop(self):self.cancel.set();self.log('SIM HOLD')
    def close(self):self.cancel.set()
