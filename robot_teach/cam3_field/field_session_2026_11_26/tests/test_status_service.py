import json
from pathlib import Path
import socket
import struct
import sys
import threading
import time
from types import SimpleNamespace

import numpy as np
import pytest

sys.path.insert(0,str(Path(__file__).resolve().parents[1]/'runtime'))
from test_r1_field_session import station
from r4_camera_feed import LatestCameraFrames
from r4_status_service import StatusMirror
from robot_teach.cam3_field.r1_link import Broker,CMD,REPLY


def until(check, timeout=8):
    end=time.monotonic()+timeout
    while time.monotonic()<end:
        value=check()
        if value:return value
        time.sleep(.01)
    raise AssertionError('Timed out waiting for isolated MQTT test')


def healthy(busy=False):
    return dict(healthy=True,ready=not busy,atStandby=not busy,busy=busy,
                gripperEmpty=not busy,activeCmdId='active' if busy else None)


class TinyBroker:
    """Only MQTT 3.1.1 packets needed by Paho tests; loopback test endpoint."""
    def __init__(self,port=0):
        self.sock=socket.socket();self.sock.setsockopt(socket.SOL_SOCKET,socket.SO_REUSEADDR,1)
        self.sock.bind(('127.0.0.1',port));self.port=self.sock.getsockname()[1]
        self.sock.listen();self.sock.settimeout(.1)
        self.done=threading.Event();self.client=None;self.messages=[];self.lock=threading.Lock()
        self.thread=threading.Thread(target=self.run,daemon=True);self.thread.start()

    def exact(self,n):
        data=b''
        while len(data)<n:
            part=self.client.recv(n-len(data))
            if not part:raise ConnectionError('closed')
            data+=part
        return data

    def send(self,kind,payload):
        n=len(payload);length=bytearray()
        while True:
            value=n%128;n//=128;length.append(value|(128 if n else 0))
            if not n:break
        with self.lock:self.client.sendall(bytes([kind])+length+payload)

    def publish(self,body):
        topic=CMD.encode();payload=json.dumps(body).encode()
        self.send(0x30,struct.pack('!H',len(topic))+topic+payload)

    def run(self):
        try:
            while not self.done.is_set():
                try:self.client,_=self.sock.accept();break
                except socket.timeout:continue
            if self.client is None:return
            while not self.done.is_set():
                kind=self.exact(1)[0];n=0;multiplier=1
                while True:
                    value=self.exact(1)[0];n+=(value&127)*multiplier;multiplier*=128
                    if not value&128:break
                payload=self.exact(n)
                if kind>>4==1:self.send(0x20,b'\x00\x00')
                elif kind>>4==8:self.send(0x90,payload[:2]+b'\x00')
                elif kind>>4==12:self.send(0xd0,b'')
                elif kind>>4==3:
                    size=int.from_bytes(payload[:2],'big');topic=payload[2:2+size].decode()
                    at=2+size
                    if (kind>>1)&3:at+=2
                    self.messages.append((topic,json.loads(payload[at:])))
        except (OSError,ConnectionError):pass

    def close(self):
        self.done.set()
        if self.client:
            try:self.client.shutdown(socket.SHUT_RDWR)
            except OSError:pass
            self.client.close()
        self.sock.close();self.thread.join(timeout=1)


def test_mqtt_reconnect_automatically_publishes_state_and_never_arms_robot():
    first=TinyBroker();second=None;broker=Broker('127.0.0.1',first.port)
    mirror=StatusMirror(lambda _: (True,None),max_age=20)
    try:
        until(lambda:broker.connected)
        mirror.update(healthy(),broker.generation)
        broker.set_state_provider(lambda:mirror.snapshot(broker.generation))
        until(lambda:first.messages)
        generation=broker.generation;port=first.port
        first.close();until(lambda:not broker.connected)
        second=TinyBroker(port)
        until(lambda:broker.connected and broker.generation>generation)
        state=until(lambda:next((b for topic,b in second.messages if topic==REPLY and b.get('type')=='STATE'),None))
        assert not state['healthy'] and not state['ready']
        assert 'reconnected' in state['reason'] and broker.commands.empty()
        second.publish({'cmd':'STATE?','cmdId':'after-reconnect'})
        state=until(lambda:next((b for _,b in second.messages if b.get('cmdId')=='after-reconnect'),None))
        assert state['type']=='STATE' and not state['healthy']
    finally:
        broker.close();first.close()
        if second:second.close()


def test_state_replies_within_two_seconds_during_three_second_camera_stall():
    entered=threading.Event();release=threading.Event()
    class Camera:
        calls=0
        def read(self):
            self.calls+=1
            if self.calls>1:entered.set();release.wait(3)
            return True,np.zeros((8,8,3),dtype=np.uint8)
    feed=LatestCameraFrames(Camera(),lambda:None);server=TinyBroker();broker=Broker('127.0.0.1',server.port)
    mirror=StatusMirror(feed.status)
    try:
        feed.read();assert entered.wait(1)
        capture_stopped=time.monotonic()
        until(lambda:broker.connected)
        mirror.update(healthy(busy=True),broker.generation)
        broker.set_state_provider(lambda:mirror.snapshot(broker.generation))
        time.sleep(1.05)  # Capture is still blocked in read; no engine tick.
        began=time.monotonic();server.publish({'cmd':'STATE?','cmdId':'during-stall'})
        state=until(lambda:next((b for _,b in server.messages if b.get('cmdId')=='during-stall'),None),timeout=2)
        assert time.monotonic()-began<2
        assert not state['healthy'] and not state['ready'] and state['busy']
        assert state['activeCmdId']=='active' and 'camera' in state['reason'].lower()
        assert broker.commands.empty()  # STATE never waited in the camera queue.
        time.sleep(max(0,3.05-(time.monotonic()-capture_stopped)))
        assert time.monotonic()-capture_stopped>=3
    finally:
        release.set();broker.close();server.close();feed.close()


@pytest.mark.parametrize('raises',[True,False])
def test_camera_read_exception_or_failure_keeps_capture_service_alive(raises):
    class Camera:
        def read(self):
            if raises:raise RuntimeError('capture fault')
            return False,None
    feed=LatestCameraFrames(Camera(),lambda:None)
    try:
        ok,frame,_=feed.read()
        assert not ok and frame is None and feed.thread.is_alive()
        valid,reason=feed.status(time.monotonic())
        assert not valid and ('fault' in reason or 'failed' in reason)
        mirror=StatusMirror(feed.status);mirror.update(healthy(),1)
        assert not mirror.snapshot(1)['healthy'] and mirror.snapshot(1)['reason']
    finally:feed.close()


def test_status_mirror_expires_vision_state_without_hiding_active_command():
    now=[0.];mirror=StatusMirror(lambda _: (True,None),clock=lambda:now[0])
    mirror.update(healthy(busy=True),1);assert mirror.snapshot(1)['healthy']
    now[0]=3
    state=mirror.snapshot(1)
    assert not state['healthy'] and state['activeCmdId']=='active' and state['busy']
    assert 'loop delayed' in state['reason']
    mirror.invalidate('unexpected exception')
    assert mirror.snapshot(1)['reason']=='unexpected exception'


@pytest.mark.parametrize('failure',['camera_timeout','camera_failure','vision_exception'])
def test_r1_window_keeps_state_service_alive_after_frame_or_vision_fault(station,monkeypatch,failure):
    import queue
    import cv2
    import r4_camera_feed
    import r4_pallets_ab as app
    import r1_session
    import r4_session_trace
    import robot_teach.cam3_field.r1_link as link_module
    session,_=station;args=session.args;args.mqtt_host='isolated-test'
    args.host='unused';args.pi_folder='unused';args.serial_device='unused'
    folder=Path(args.config).parent;records=session.records
    size=tuple(records['A'].vision.bench.frame_size) if hasattr(records['A'].vision.bench,'frame_size') else (1920,1080)
    monkeypatch.setattr(app,'load_records',lambda _: (folder,size,records))
    class Camera:
        def set(self,*_):return True
        def get(self,*_):return 332
        def release(self):pass
    monkeypatch.setattr(cv2,'VideoCapture',lambda *_:Camera())
    for name in ('namedWindow','imshow','destroyAllWindows'):
        monkeypatch.setattr(cv2,name,lambda *_:None)
    monkeypatch.setattr(app,'paint',lambda _,frame,*args,**kwargs:frame)
    monkeypatch.setattr(r4_session_trace.SessionTrace,'start',classmethod(lambda cls:None))
    class Feed:
        def __init__(self,*_):pass
        def status(self,now):return (failure=='vision_exception','camera test failure')
        def read(self):
            if failure=='camera_timeout':raise RuntimeError('USB camera frame unavailable')
            if failure=='camera_failure':return False,None,time.monotonic()
            return True,np.zeros((size[1],size[0],3),dtype=np.uint8),time.monotonic()
        def close(self):pass
    monkeypatch.setattr(r4_camera_feed,'LatestCameraFrames',Feed)
    class Network:
        def __init__(self,*_):
            self.commands=queue.SimpleQueue();self.messages=[];self.generation=1;self.connected=True
        def publish(self,topic,body):self.messages.append((topic,body))
        def set_state_provider(self,provider):self.provider=provider
        def close(self):self.connected=False
    monkeypatch.setattr(link_module,'Broker',Network)
    def factory(*args,**kwargs):
        session.broker=args[3];session.state_mirror=kwargs['state_mirror']
        return session
    monkeypatch.setattr(r1_session,'R1Session',factory)
    if failure=='vision_exception':
        def crash(*_):raise ValueError('unexpected inference failure')
        monkeypatch.setattr(records['A'],'observe',crash)
    polls=[]
    def key(_):
        state=session.broker.provider();polls.append(state)
        assert not state['healthy'] and state['reason'] and session.faulted
        assert session.broker.connected
        if len(polls)==1:
            session.broker.commands.put((1,{'cmd':'PICK_NG','cmdId':'during-camera-fault','arrivalId':'old'}))
        return ord('q') if len(polls)==3 else 0
    monkeypatch.setattr(cv2,'waitKey',key)
    app.camera_window(args)
    assert len(polls)==3
    assert any(b.get('cmdId')=='during-camera-fault' and b.get('status')=='ERR' for _,b in session.broker.messages)
    assert not any(c['action'] in ('pick','ng_pick') for c in session.link.sent)
