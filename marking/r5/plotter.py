from __future__ import annotations
from dataclasses import dataclass, asdict
import queue
import re
import threading
import time
import uuid
import numpy as np


Y_TRIAL_TRAVEL_MM=50
Y_TRIAL_MAX_SEEK_SCALER=1.1
Y_TRIAL_MAX_SEEK_MM=Y_TRIAL_TRAVEL_MM*Y_TRIAL_MAX_SEEK_SCALER
MANUAL_JOG_MAX_MM=50
MIN_XY_FEED_MM_MIN=30
MAX_XY_FEED_MM_MIN=600
PEN_Z_FEED_MM_MIN=100
LIMIT_RELEASE_MM=.5
LIMIT_RELEASE_FEED=30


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
    if not re.fullmatch(r'<(?:Idle|Run|Hold|Jog|Alarm|Door|Check|Home|Homing|Sleep|ConfigAlarm)(?::\d+)?(?:\|[^<>|]+)*>',line):
        raise ValueError('status expected')
    fields=line[1:-1].split('|');data={'state':fields[0].split(':')[0],'raw':line}
    for f in fields[1:]:
        if f.startswith('Pn:'):data['pins']=f[3:]
        if f.startswith(('MPos:','WPos:','WCO:')):
            key,values=f.split(':',1)
            axes=[float(v) for v in values.split(',')]
            if len(axes)<2 or not np.isfinite(axes).all():raise ValueError('invalid position')
            data[key]=axes
    if 'MPos' not in data and 'WPos' not in data:raise ValueError('position expected')
    wco=data.get('WCO',previous_wco)
    if wco is not None:data['wco']=wco
    if 'WPos' in data:data['xy']=data['WPos'][:2]
    elif 'MPos' in data and wco is not None and len(wco)>=2:data['xy']=[a-b for a,b in zip(data['MPos'],wco)][:2]
    return data


class SerialPlotter:
    simulated=False
    motion_locked=None
    Y_TRAVEL='$/axes/y/max_travel_mm'
    Y_SEEK_SCALER='$/axes/y/homing/seek_scaler'
    Y_SINGLE_AXIS='$/axes/y/homing/allow_single_axis'
    def __init__(self,port,baud=115200,log=lambda _:None,serial_factory=None):
        if serial_factory is None:
            import serial
            serial_factory=serial.Serial
        self.log=log;self.epoch=uuid.uuid4().hex;self.cancel=threading.Event();self.write_lock=threading.Lock();self.command_lock=threading.Lock()
        self.closed=threading.Event();self.answers=queue.Queue();self.status={};self.status_time=0.;self.status_seq=0;self.fault='';self.modal=set();self.settings={};self.expected_epoch=None
        self.y_homed_count=0
        self.link_error=''
        self.corrupt_replies=0
        self.last_corrupt_notice=0.
        self.home_lock=threading.Lock()
        self.homing_y=False
        self.recovery_homing=False
        self.homed_axes=set()
        self.limit_stop_axis=None
        self.serial=serial_factory(port=None,baudrate=baud,timeout=.1,write_timeout=1)
        self.serial.dtr=False;self.serial.rts=False;self.serial.port=port;self.serial.open()
        self.reader=threading.Thread(target=self._reader,daemon=True);self.reader.start()

    def _reader(self):
        pending=bytearray()
        discard_remainder=False
        try:
            while not self.closed.is_set():
                chunk=self.serial.readline()
                if not chunk:continue
                ended=chunk.endswith(b'\n')
                if discard_remainder:
                    discard_remainder=not ended
                    continue
                pending.extend(chunk)
                if len(pending)>4096:
                    self._note_corrupt_reply()
                    pending.clear()
                    discard_remainder=not ended
                    continue
                if not ended:continue
                try:line=pending.decode('ascii').strip()
                except UnicodeDecodeError:
                    self._note_corrupt_reply()
                    continue
                finally:pending.clear()
                if not line:continue
                if not line.isprintable():
                    self._note_corrupt_reply()
                    continue
                if line.startswith('<'):
                    try:status=parse_status(line,self.status.get('wco'))
                    except ValueError:
                        self._note_corrupt_reply()
                        continue
                    self.log('RX '+line)
                    if status['state'] in ('Alarm','Door','Sleep') and not self.fault:
                        self.fault=line
                    self.status=status;self.status_time=time.monotonic();self.status_seq+=1
                    continue
                self.log('RX '+line)
                if line=='ok' or line.startswith('error:'):self.answers.put(line)
                elif line.startswith('ALARM:'):self.fault=line;self.answers.put(line)
                elif line.startswith('[GC:'):self.modal=set(line[4:-1].split())
                elif match := re.fullmatch(r'\[MSG:Homed:([XYZABC]+)\]', line):
                    axes = match.group(1)
                    self.homed_axes.update(axes)
                    if 'Y' in axes:
                        self.y_homed_count += 1
                elif re.match(r'^\$(?:\d+|/report_inches|/axes/z/[\w/]+|/axes/[xy]/motor0/(?:hard_limits|limit_(?:all|neg|pos)_pin))=',line) or line.startswith(
                        (self.Y_TRAVEL+'=',self.Y_SEEK_SCALER+'=',self.Y_SINGLE_AXIS+'=')):
                    key,value=line.split('=',1)
                    self.settings[key]=value.split(maxsplit=1)[0] if value.strip() else ''
                elif line.lower().startswith(('grbl','fluidnc')):
                    # A controller reset invalidates outstanding commands and saved session acknowledgement.
                    self.epoch=uuid.uuid4().hex;self.modal=set();self.settings={};self.status={};self.status_seq+=1
        except Exception as e:
            self._fail_link('USB 읽기 실패',e)

    def _fail_link(self,message,error):
        if not self.closed.is_set() and not self.link_error:
            self.link_error=f'{message}: {error}'
            self.fault=self.link_error
            self.cancel.set()

    def _note_corrupt_reply(self):
        self.corrupt_replies+=1
        now=time.monotonic()
        if now-self.last_corrupt_notice>=1:
            self.last_corrupt_notice=now
            self.log('USB에서 손상된 응답을 받아 무시했습니다.')

    def _write(self,payload):
        if self.closed.is_set():raise MotionError('플로터가 닫혀 있습니다.')
        with self.write_lock:
            if self.link_error:raise MotionError(self.link_error)
            try:
                count=self.serial.write(payload)
                if count!=len(payload):raise OSError('명령 일부를 보내지 못했습니다.')
            except OSError as error:
                self._fail_link('USB 쓰기 실패',error)
                raise MotionError(self.link_error or str(error)) from error

    def check(self):
        if self.motion_locked is not None and self.motion_locked.is_set():
            raise Cancelled('소프트웨어 운전 정지 잠금 중입니다.')
        if self.link_error:raise MotionError(self.link_error)
        if self.cancel.is_set():raise Cancelled('중지됨. 펜/축 상태를 확인한 뒤 재연결하세요.')
        if self.fault:raise MotionError(self.fault)
        if self.expected_epoch is not None and self.expected_epoch!=self.epoch:raise MotionError('플로터 재시작 감지. 원점·보정을 다시 확인하세요.')

    def send(self,command,timeout=5):
        self._send(command,timeout,self.check)

    def _send(self,command,timeout,check):
        if '\n' in command or '\r' in command or not command or not command.isascii():raise MotionError('한 줄 ASCII 명령만 허용됩니다.')
        with self.command_lock:
            check()
            while not self.answers.empty():self.answers.get_nowait()
            with self.home_lock:
                check()
                self.log('TX '+command)
                self._write((command+'\n').encode('ascii'))
            deadline=time.monotonic()+timeout
            while time.monotonic()<deadline:
                check()
                try:answer=self.answers.get(timeout=.05)
                except queue.Empty:continue
                if answer!='ok':self.fault=answer;raise MotionError(answer)
                return
            self.fault='ACK 시간 초과: '+command
            raise MotionError(self.fault)

    def query(self,timeout=2):
        return self._query_status(timeout,self.check)

    def read_status(self,timeout=2):
        """Read the controller state even when motion is locked."""
        return self._query_status(timeout,self._check_link)

    def _check_link(self):
        if self.closed.is_set():raise MotionError('플로터가 닫혀 있습니다.')
        if self.link_error:raise MotionError(self.link_error)
        if not self.reader.is_alive():raise MotionError(self.fault or 'USB 상태 수신이 종료되었습니다.')

    def _check_trial(self):
        self._check_link()
        if self.motion_locked is not None and self.motion_locked.is_set():
            raise Cancelled('소프트웨어 운전 정지 잠금 중입니다.')
        if self.cancel.is_set():raise Cancelled('중지됨. 장치 상태를 확인한 뒤 재연결하세요.')

    def _query_status(self,timeout,check):
        started=time.monotonic()
        deadline=started+timeout
        interval=min(.4,timeout/3)
        next_query=started
        attempts=0
        seq=self.status_seq
        corrupt_before=self.corrupt_replies
        while time.monotonic()<deadline:
            check()
            if attempts and self.status_seq>seq and self.status:return dict(self.status)
            if attempts<3 and time.monotonic()>=next_query:
                self._write(b'?')
                attempts+=1
                next_query=time.monotonic()+interval
            time.sleep(.01)
        if self.corrupt_replies>corrupt_before:
            raise MotionError('USB 응답이 손상되어 플로터 상태를 확인하지 못했습니다. 케이블과 USB 포트를 확인하세요.')
        raise MotionError('플로터 상태 조회 응답이 없습니다. USB 연결을 확인하세요.')

    def _read_trial_setting(self,key):
        self.settings.pop(key,None)
        self._send(key,2,self._check_link)
        if key not in self.settings:raise MotionError('FluidNC Y축 설정을 읽지 못했습니다.')
        return self.settings[key]

    def read_y_trial(self):
        status=self.read_status()
        if status['state'] not in ('Idle','Alarm'):
            raise MotionError('축이 정지한 Idle 또는 Alarm에서 Y축 설정을 읽으세요.')
        travel=float(self._read_trial_setting(self.Y_TRAVEL))
        scaler=float(self._read_trial_setting(self.Y_SEEK_SCALER))
        return status,travel,scaler

    def apply_y_trial(self):
        self._check_trial()
        self.read_y_trial()
        self._send(f'{self.Y_TRAVEL}={Y_TRIAL_TRAVEL_MM}',2,self._check_trial)
        result=self.read_y_trial()
        if result[1]!=Y_TRIAL_TRAVEL_MM:
            raise MotionError(f'설정이 {Y_TRIAL_TRAVEL_MM} mm로 적용되지 않았습니다.')
        return result

    def home_y_trial(self):
        self._check_trial()
        _,travel,scaler=self.read_y_trial()
        if travel!=Y_TRIAL_TRAVEL_MM or not 1.0<=scaler<=Y_TRIAL_MAX_SEEK_SCALER:
            raise MotionError(f'최대 이동 {Y_TRIAL_TRAVEL_MM} mm와 탐색 거리 {Y_TRIAL_MAX_SEEK_MM:g} mm 이내를 확인하세요.')
        if self._read_trial_setting(self.Y_SINGLE_AXIS)!='true':
            raise MotionError('컨트롤러의 Y축 단독 복귀 설정을 확인하세요.')
        status=self.read_status()
        if status['state'] not in ('Alarm','Idle') or '|Pn:' in status['raw']:
            raise MotionError('스위치가 해제되고 축이 정지한 상태에서 복귀를 시작하세요.')
        epoch=self.epoch
        homed_count=self.y_homed_count
        try:
            with self.command_lock:
                with self.home_lock:
                    self._check_trial()
                    while not self.answers.empty():self.answers.get_nowait()
                    self.homing_y=True
                    self.log('TX $HY')
                    self._write(b'$HY\n')
                deadline=time.monotonic()+12
                while time.monotonic()<deadline:
                    self._check_trial()
                    if self.epoch!=epoch:raise MotionError('복귀 중 컨트롤러가 다시 시작됐습니다.')
                    status=self.read_status(timeout=.75)
                    while not self.answers.empty():
                        answer=self.answers.get_nowait()
                        if answer=='ok':continue
                        if re.match(r'^ALARM:\s*9(?:\s|$)',answer):
                            raise MotionError(f'{answer} · Y 스위치를 정해진 탐색 거리 안에서 확인하지 못했습니다.')
                        raise MotionError(answer)
                    pins=status.get('pins','')
                    if any(pin in pins for pin in 'XZ'):
                        raise MotionError('Y축 복귀 중 다른 축의 스위치가 눌렸습니다.')
                    if status['state'] in ('Idle','Alarm') and self.y_homed_count>homed_count and not pins:
                        return status
                    time.sleep(.08)
            raise MotionError('Y축 복귀 완료를 확인하지 못했습니다.')
        except Exception:
            if self.homing_y and not self.cancel.is_set():self.stop()
            raise
        finally:
            with self.home_lock:
                self.homing_y=False

    def ready(self):
        # Read-only setup queries; no unlocking, homing, servo command, or reset on connection.
        self.settings.pop('$13',None)
        self.settings.pop('$/report_inches',None)
        self.send('$$')
        units=self.settings.get('$13')
        if units is None:
            # FluidNC reports the unit as a YAML setting rather than GRBL's $13.
            try:self.send('$/report_inches')
            except MotionError as error:
                raise MotionError('플로터 좌표 보고 단위를 확인하지 못했습니다. '+str(error)) from error
            is_mm=self.settings.get('$/report_inches')=='false'
        else:
            is_mm=units in ('0','0.0')
        if not is_mm:raise MotionError('플로터 좌표 보고 단위를 mm로 확인해야 합니다 (GRBL $13=0 / FluidNC report_inches: false).')
        self.send('$G')
        if 'G54' not in self.modal:raise MotionError('현재 작업 좌표계가 G54가 아닙니다. 원점/오프셋을 확인하세요.')
        # GRBL-compatible status reports include WCO periodically.
        status=self.query()
        deadline=time.monotonic()+2
        while status.get('state')=='Idle' and 'wco' not in status and time.monotonic()<deadline:
            time.sleep(.05)
            status=self.query()
        if status.get('state')!='Idle' or len(status.get('xy',[]))!=2 or len(status.get('wco',[]))<2:
            raise MotionError('Idle·작업 위치·WCO를 읽지 못했습니다. 홈/보고 설정을 확인하세요.')
        return status

    def recover_interrupted_job(self):
        """Discard the paused planner and establish a new XYZ home after local confirmation."""
        stop_count = getattr(self, 'stop_count', 0)

        def check_recovery():
            self._check_link()
            if ((self.motion_locked is not None and self.motion_locked.is_set()) or
                    getattr(self, 'stop_count', 0) != stop_count):
                raise Cancelled('새 정지 요청으로 플로터 복구를 중단했습니다.')

        with self.home_lock:
            check_recovery()
            self.cancel.set()
        status = self._query_status(2., check_recovery)
        paused = status['raw'].startswith(('<Hold:0|', '<Hold:0>'))
        if (status['state'] not in ('Idle', 'Alarm') and not paused) or status.get('pins'):
            raise MotionError('축이 멈추고 리미트 입력이 풀렸는지 확인하세요.')
        epoch = self.epoch
        with self.home_lock:
            check_recovery()
            self._write(b'\x18')
        deadline = time.monotonic() + 4.
        while self.epoch == epoch:
            check_recovery()
            if time.monotonic() >= deadline:
                raise MotionError('컨트롤러 초기화 응답이 없습니다. 정지 상태와 USB를 확인하세요.')
            time.sleep(.02)
        epoch = self.epoch
        status = self._query_status(2., check_recovery)
        if status['state'] not in ('Alarm', 'Idle') or status.get('pins'):
            raise MotionError('초기화 뒤 축 상태나 리미트 입력을 확인하세요.')

        def check_home():
            check_recovery()
            if self.epoch != epoch:
                raise MotionError('원점 복귀 중 컨트롤러가 다시 시작됐습니다.')

        try:
            with self.home_lock:
                check_home()
                self.homed_axes.clear()
                self.recovery_homing = True
            self._send('$H', 60., check_home)
            status = self._query_status(2., check_home)
            if status['state'] != 'Idle' or status.get('pins') or not {'X', 'Y', 'Z'} <= self.homed_axes:
                raise MotionError('XYZ 원점 복귀 완료와 Idle 상태를 확인하지 못했습니다.')
            with self.home_lock:
                check_home()
                self.expected_epoch = epoch
                self.fault = ''
                self.cancel.clear()
                self.recovery_homing = False
            return self.ready()
        except Exception:
            if self.recovery_homing and getattr(self, 'stop_count', 0) == stop_count:
                self.stop()
            self.cancel.set()
            raise
        finally:
            with self.home_lock:
                self.recovery_homing = False

    def home_xyz(self):
        """R1 PLOTTER_HOME: the same $H step as recover_interrupted_job, without the reset.

        No real-time reset, no $X and no setting change. Done only when the controller reports
        X, Y and Z homed, Idle and no limit input.
        """
        stop_count = getattr(self, 'stop_count', 0)
        epoch = self.epoch

        def check_home():
            self.check()
            if getattr(self, 'stop_count', 0) != stop_count:
                raise Cancelled('새 정지 요청으로 원점 복귀를 중단했습니다.')
            if self.epoch != epoch:
                raise MotionError('원점 복귀 중 컨트롤러가 다시 시작됐습니다.')

        status = self._query_status(2., check_home)
        if status['state'] != 'Idle' or status.get('pins'):
            raise MotionError('리미트 입력이 없는 Idle 상태에서 원점 복귀를 시작하세요.')
        try:
            with self.home_lock:
                check_home()
                self.homed_axes.clear()
                # FluidNC ignores Feed Hold during homing; stop() sends a real-time reset instead.
                self.recovery_homing = True
            self._send('$H', 60., check_home)
            status = self._query_status(2., check_home)
            if status['state'] != 'Idle' or status.get('pins') or not {'X', 'Y', 'Z'} <= self.homed_axes:
                raise MotionError('XYZ 원점 복귀 완료와 Idle 상태를 확인하지 못했습니다.')
            return status
        except Exception:
            if self.recovery_homing and getattr(self, 'stop_count', 0) == stop_count:
                self.stop()
            raise
        finally:
            with self.home_lock:
                self.recovery_homing = False

    def jog_xy(self,dx,dy,feed):
        delta=np.asarray([dx,dy],dtype=float)
        if (not np.isfinite(delta).all() or not .1<=np.max(np.abs(delta))<=MANUAL_JOG_MAX_MM or
                not np.isfinite(feed) or not MIN_XY_FEED_MM_MIN<=feed<=MAX_XY_FEED_MM_MIN):
            raise MotionError(f'X/Y 이동량을 축당 ±{MANUAL_JOG_MAX_MM} mm 안에서 최소 0.1 mm 입력하세요. '
                              f'속도는 {MIN_XY_FEED_MM_MIN}~{MAX_XY_FEED_MM_MIN} mm/min입니다.')
        status=self.ready()
        if '|Pn:' in status['raw']:
            raise MotionError('리미트 스위치를 해제한 뒤 XY 이동을 시작하세요.')
        expected=np.asarray(status['xy'])+delta
        travel_seconds=60*float(np.linalg.norm(delta))/feed
        try:
            self.send(f'$J=G91 G21 X{dx:.3f} Y{dy:.3f} F{feed:.2f}')
            return self.idle(timeout=max(8,travel_seconds+5),expected=expected,reject_active_pins=True)
        except MotionError:
            if not self.cancel.is_set():self.stop()
            raise

    def release_limit(self, axis, direction, observed_epoch):
        if axis not in ('X','Y') or direction not in (-1,1):
            raise MotionError('눌린 축과 스위치에서 멀어지는 방향을 확인하세요.')

        def check():
            self._check_link()
            if self.epoch!=observed_epoch:
                raise MotionError('플로터가 다시 시작되었습니다. 상태를 다시 조회하세요.')
            if self.fault:
                raise MotionError('컨트롤러가 이동을 잠갔습니다. '+self.fault)
            if self.cancel.is_set() and self.limit_stop_axis!=axis:
                raise Cancelled('중지 상태입니다. 장치를 확인하고 다시 연결하세요.')

        def read_setting(key):
            self.settings.pop(key,None)
            self._send(key,2,check)
            return self.settings.get(key)

        def read_start():
            status=self._query_status(1,check)
            if status['state']!='Idle' or status.get('pins')!=axis:
                raise MotionError(f'Idle이고 {axis} 스위치만 눌린 상태에서 다시 확인하세요.')
            if len(status.get('MPos',[]))<3:
                raise MotionError('기계 좌표를 읽지 못했습니다.')
            return np.asarray(status['MPos'][:3])

        start=read_start()
        base=f'$/axes/{axis.lower()}/motor0/'
        if read_setting(base+'hard_limits')!='false':
            raise MotionError('하드 리미트가 활성화됐거나 설정을 확인할 수 없습니다. 모터 전원을 끄고 스위치를 해제하세요.')
        if read_setting('$/report_inches')!='false':
            raise MotionError('FluidNC 좌표 단위를 mm로 확인해야 합니다.')
        pins=[read_setting(base+key) for key in ('limit_all_pin','limit_neg_pin','limit_pos_pin')]
        if any(pin is None for pin in pins) or all(pin=='NO_PIN' for pin in pins):
            raise MotionError('눌린 축의 리미트 입력 구성을 확인하지 못했습니다.')
        common, negative, positive=pins
        if common=='NO_PIN' and (negative=='NO_PIN')!=(positive=='NO_PIN'):
            away=1 if negative!='NO_PIN' else -1
            if direction!=away:
                raise MotionError('선택한 방향이 펌웨어에 설정된 리미트 쪽입니다.')
        if not np.allclose(start,read_start(),atol=.05,rtol=0):
            raise MotionError('확인 중 위치가 바뀌었습니다. 다시 조회하세요.')
        delta=direction*LIMIT_RELEASE_MM
        target=start.copy()
        target[0 if axis=='X' else 1]+=delta
        try:
            self._send(f'$J=G91 G21 {axis}{delta:.3f} F{LIMIT_RELEASE_FEED}',2,check)
            deadline=time.monotonic()+4
            while time.monotonic()<deadline:
                status=self._query_status(.75,check)
                if status['state'] not in ('Idle','Jog') or status.get('pins','') not in ('',axis):
                    raise MotionError('후퇴 중 다른 입력 또는 정지 상태를 감지했습니다.')
                position=status.get('MPos',[])
                if status['state']=='Idle' and len(position)>=3 and np.allclose(position[:3],target,atol=.12,rtol=0):
                    with self.home_lock:
                        check()
                        if not status.get('pins') and self.limit_stop_axis==axis:
                            self.limit_stop_axis=None
                            self.cancel.clear()
                    return status
                time.sleep(.04)
            raise MotionError('0.5 mm 후퇴가 완료됐는지 확인하지 못했습니다.')
        except Exception:
            self.stop()
            raise

    def servo_z_range(self):
        self.ready()
        if self.settings.get('$/report_inches')!='false':
            raise MotionError('FluidNC 좌표 단위(mm)를 확인할 수 없습니다.')
        keys=['max_travel_mm','homing/mpos_mm','homing/positive_direction','motor0/rc_servo/output_pin']
        values=[]
        for key in keys:
            setting='$/axes/z/'+key
            self.settings.pop(setting,None)
            self.send(setting)
            values.append(self.settings.get(setting,''))
        travel_value,home_value,direction,servo_pin=values
        try:
            travel,home=float(travel_value),float(home_value)
        except ValueError as error:
            raise MotionError('Z축 서보의 이동 범위를 읽지 못했습니다.') from error
        if (not np.isfinite([travel,home]).all() or travel<=0 or
                direction not in ('true','false') or not re.fullmatch(r'gpio\.\d+(?::\w+)*',servo_pin)):
            raise MotionError('FluidNC Z축 서보 설정을 확인하지 못했습니다.')
        return (home-travel,home) if direction=='true' else (home,home+travel)

    def test_pen_z(self,target):
        if not np.isfinite(target):
            raise MotionError('유효한 기계 Z 좌표를 입력하세요.')
        lower,upper=self.servo_z_range()
        status=self.query()
        position=status.get('MPos',[])
        if (status.get('state')!='Idle' or '|Pn:' in status['raw'] or len(position)<3 or
                not np.isfinite(position[2]) or not lower-.001<=position[2]<=upper+.001):
            raise MotionError('Z축 위치가 설정 범위 안에 있고 스위치가 해제된 Idle 상태에서 시험하세요.')
        if not lower<=target<=upper:
            raise MotionError(f'기계 Z 목표를 {lower:g}~{upper:g} mm 안에서 지정하세요.')
        if abs(position[2]-target)>1.001:
            raise MotionError(f'현재 기계 Z는 {position[2]:g} mm입니다. 한 번에 1 mm 이내로 움직이세요.')
        self.send('G21 G90 G94')
        try:
            self.send(f'G53 G1 Z{target:g} F{PEN_Z_FEED_MM_MIN}')
            status=self.idle(timeout=4,reject_active_pins=True)
            position=status.get('MPos',[])
            if len(position)<3 or not np.isfinite(position[2]) or abs(position[2]-target)>.02:
                raise MotionError('컨트롤러의 Z 위치가 시험 목표와 일치하지 않습니다.')
            return status
        except MotionError:
            if not self.cancel.is_set():self.stop()
            raise

    def idle(self,timeout=20,expected=None,reject_active_pins=False):
        deadline=time.monotonic()+timeout
        while time.monotonic()<deadline:
            status=self.query()
            if reject_active_pins and '|Pn:' in status['raw']:
                pins=status.get('pins')
                self.stop(limit_axis=pins if pins in ('X','Y') else None)
                raise MotionError('리미트 스위치 신호로 이동을 중지했습니다.')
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

    def stop(self,limit_axis=None):
        with self.home_lock:
            # Counted so a later explicit stop is never cleared by an automatic recovery (R5-07).
            self.stop_count=getattr(self,'stop_count',0)+1
            self.limit_stop_axis=limit_axis if not self.cancel.is_set() else None
            self.cancel.set()
            try:
                # FluidNC ignores Feed Hold during homing and requires a real-time reset.
                self._write(b'\x18' if self.homing_y or self.recovery_homing else b'!')
            except Exception:
                pass
            return self.stop_count

    def close(self):
        self.closed.set();self.cancel.set()
        try:self.serial.close()
        finally:
            if self.reader.is_alive():self.reader.join(timeout=1)


class FakePlotter:
    simulated=True
    motion_locked=None
    def __init__(self,log=lambda _:None):
        self.log=log;self.cancel=threading.Event();self.epoch=uuid.uuid4().hex;self.xy=[0.,0.];self.wco=[0.,0.,0.];self.commands=[];self.fault=''
        self.link_error=''
    def check(self):
        if self.motion_locked is not None and self.motion_locked.is_set():
            raise Cancelled('소프트웨어 운전 정지 잠금 중입니다.')
        if self.cancel.is_set():raise Cancelled('가상 장치 중지됨')
    def ready(self):self.check();return self.query()
    def query(self,timeout=2):self.check();return self.read_status(timeout)
    def read_status(self,timeout=2):return {'state':'Idle','xy':self.xy[:],'wco':self.wco[:],'raw':'SIMULATED'}
    def send(self,command,timeout=5):self.check();self.commands.append(command);self.log('SIM TX '+command)
    def idle(self,timeout=20,expected=None):self.check();return self.query()
    def move(self,xy,profile):profile.bounds(xy);self.send(f'G1 X{xy[0]:.4f} Y{xy[1]:.4f} F{profile.feed}');self.pause(.1);self.xy=list(xy);return self.query()
    def pen(self,up,profile):self.send(profile.pen_up if up else profile.pen_down);self.pause(.05)
    def home_xyz(self):self.send('$H');self.pause(.05);self.xy=[0.,0.];return self.query()
    def pause(self,seconds):
        if self.cancel.wait(seconds):raise Cancelled('가상 장치 중지됨')
    def stop(self):
        self.stop_count=getattr(self,'stop_count',0)+1;self.cancel.set();self.log('SIM HOLD')
        return self.stop_count
    def close(self):self.cancel.set()
