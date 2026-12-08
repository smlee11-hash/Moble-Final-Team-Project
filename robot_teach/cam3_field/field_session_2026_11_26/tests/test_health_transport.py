import json
import queue
import threading
import time
from types import SimpleNamespace

import pytest

from test_r1_field_session import station,command,core
from test_status_service import TinyBroker,until
from r4_link_transport import CommandWriter
from r4_status_service import StatusMirror
from robot_teach.cam3_field.r1_link import Broker


@pytest.mark.parametrize('operation',['correction','notch'])
def test_slow_fk_ik_keeps_real_progress_alive_without_requiring_center(station,operation):
    s,arrival=station
    command(s,.5,{'cmd':'PICK_NG','cmdId':'work','arrivalId':arrival})
    clock=[.6];observed=[];updates=[]
    def sdk_delay():
        clock[0]+=.8
        observed.append(s.snapshot(clock[0])['healthy'])
    class SDK:
        def angles_to_coords(self,a):
            sdk_delay()
            return [a[0],a[1],a[2],180.,0.,-a[5]]
        def solve_inv_kinematics(self,target,seed):
            sdk_delay()
            return target[:3]+seed[3:]
    def progress():
        updates.append(clock[0]);s.handle_event({'event':'HEALTH'},clock[0])
    robot=core.PiRobot.__new__(core.PiRobot)
    robot.robot=SDK();robot.bench=SimpleNamespace(error_check=progress)
    robot.helper=SimpleNamespace(valid=lambda a:len(a)==6,validate_pose=lambda a:None,
                                 delta=lambda a,b:max(abs(x-y) for x,y in zip(a,b)))
    robot.field=SimpleNamespace(pick_joints=[0]*6)
    if operation=='correction':
        assert robot.shifted_joints([0]*6,[1,1])==[1,1,0,0,0,0]
    else:
        core.PiRobot.aligned_wrist(robot,[0]*6,{'notchAngleDeg':0,'cameraAxes':[[1,0],[0,1]]})
    assert clock[0]-.6>2 and all(observed) and len(updates)>=3
    state=s.snapshot(clock[0])
    assert state['healthy'] and state['busy'] and not state['ready'] and not state['atStandby']
    assert s.snapshot(s.last_status+4.99)['healthy']
    assert not s.snapshot(s.last_status+5.01)['healthy']  # Real progress loss is still detected.
    s.fail('SDK error')
    assert not s.snapshot(clock[0])['healthy']


def test_stalled_status_reply_does_not_hide_behind_general_health_or_stop_state_replies(station):
    s,_=station
    s.link.send=lambda body:s.link.sent.append(body)  # Pi accepts writes but never answers STATUS.
    s.tick(None,.6,captured=.6)
    assert s.status_pending
    for now in (1.,2.,3.,5.,8.,12.):
        s.handle_event({'event':'HEALTH'},now)
        s.tick(None,now,captured=now)
        s.command({'cmd':'STATE?','cmdId':'state-'+str(now)},now)
        state=s.broker.messages[-1][1]
        assert state['type']=='STATE'
        if now>=8:
            assert not state['healthy'] and not state['ready'] and 'status' in state['reason']
    s.handle_event({'event':'HEALTH'},12.7);s.tick(None,12.7,captured=12.7)
    assert s.faulted and 'Pi status reply timed out' in s.message
    s.command({'cmd':'STATE?','cmdId':'after-timeout'},12.8)
    assert not s.broker.messages[-1][1]['healthy']


def test_fault_invalidates_network_state_before_slow_log_or_stop(station):
    s,_=station;entered=threading.Event();release=threading.Event()
    mirror=StatusMirror(lambda _: (True,None),max_age=10)
    now=time.monotonic();s.last_status=now
    s.state_mirror=mirror;mirror.update(s.snapshot(now),s.generation)
    assert mirror.snapshot(s.generation)['healthy']
    def blocked_log(*args,**kwargs):entered.set();release.wait(2)
    s.trace=blocked_log
    thread=threading.Thread(target=s.fail,args=('Pi test failure',),daemon=True)
    try:
        thread.start();assert entered.wait(1)
        assert s.faulted
        state=mirror.snapshot(s.generation)
        assert not state['healthy'] and not state['ready'] and state['reason']=='Pi test failure'
    finally:release.set();thread.join(timeout=1)


def test_real_mqtt_state_stays_responsive_while_ssh_write_is_blocked(station):
    s,_=station;entered=threading.Event();release=threading.Event();done=threading.Event()
    class Pipe:
        def write(self,_):entered.set();release.wait(4)
        def flush(self):pass
    link=core.Link.__new__(core.Link);link.inbox=queue.Queue()
    failures=[]
    def failed(reason):failures.append(reason);link.inbox.put({'event':'FAULT','detail':reason})
    link.writer=CommandWriter(Pipe(),failed,timeout=.3)
    s.link=link
    server=TinyBroker();network=Broker('127.0.0.1',server.port)
    mirror=StatusMirror(lambda _: (True,None));s.state_mirror=mirror
    traces=[]
    network.diagnostics=SimpleNamespace(record=lambda event,**fields:traces.append((event,fields)))
    loop=None
    try:
        until(lambda:network.connected)
        s.broker=network;s.generation=network.generation
        s.last_status=time.monotonic();s.last_query=-float('inf');s.status_pending=False
        network.set_state_provider(lambda:mirror.snapshot(network.generation))
        def engine():
            while not done.wait(.02):
                now=time.monotonic();s.tick(None,now,captured=now)
        loop=threading.Thread(target=engine,daemon=True);loop.start()
        assert entered.wait(1)
        until(lambda:s.faulted,timeout=2)
        for index in range(3):
            began=time.monotonic();query='blocked-pi-'+str(index)
            server.publish({'cmd':'STATE?','cmdId':query})
            state=until(lambda:next((b for _,b in server.messages if b.get('cmdId')==query),None),timeout=2)
            assert time.monotonic()-began<2 and not state['healthy'] and state['reason']
            assert network.connected
        assert len(failures)==1 and 'write timed out' in failures[0]
        assert not any(b.get('status')=='DONE' for _,b in server.messages)
        network.drain_state_logs()
        assert len([f for e,f in traces if e=='MQTT_STATE_QUERY'])==3
        assert all('receivedAtUTC' in f for e,f in traces if e=='MQTT_STATE_QUERY')
    finally:
        done.set();release.set()
        if loop:loop.join(timeout=1)
        link.writer.close();network.close();server.close()


def test_blocked_writer_is_bounded_and_never_replays_queued_motion():
    entered=threading.Event();release=threading.Event();writes=[];faults=[]
    class Pipe:
        def write(self,line):
            entered.set();release.wait(3);writes.append(json.loads(line))
        def flush(self):pass
    writer=CommandWriter(Pipe(),faults.append,timeout=.15)
    try:
        began=time.monotonic();writer.send({'action':'status'})
        assert time.monotonic()-began<.2 and entered.wait(1)
        for _ in range(100):writer.send({'action':'heartbeat'})
        assert writer.pending.qsize()<=1
        writer.send({'action':'pick'})
        until(lambda:faults,timeout=2)
        with pytest.raises(OSError):writer.send({'action':'place'})
        release.set();writer.thread.join(timeout=1)
        assert [w['action'] for w in writes]==['status']
    finally:release.set();writer.close()


def test_stop_discards_unsent_motion_without_waiting_for_pipe():
    entered=threading.Event();release=threading.Event();writes=[]
    class Pipe:
        def write(self,line):
            entered.set();release.wait(2);writes.append(json.loads(line))
        def flush(self):pass
    writer=CommandWriter(Pipe(),lambda _:None,timeout=3)
    try:
        writer.send({'action':'status'});assert entered.wait(1)
        writer.send({'action':'pick'});writer.send({'action':'place'})
        writer.send({'action':'stop'});release.set()
        until(lambda:len(writes)==2)
        assert [w['action'] for w in writes]==['status','stop']
    finally:release.set();writer.close()


def test_stop_right_after_dequeue_discards_that_motion():
    """#139 보완: 쓰기 스레드가 이동 명령을 큐에서 꺼낸 직후 STOP이 오면 그 명령은 쓰지 않는다."""
    writes=[]
    class Pipe:
        def write(self,line):writes.append(json.loads(line))
        def flush(self):pass
    writer=CommandWriter(Pipe(),lambda _:None,timeout=3)
    class StopAfterTake(queue.Queue):
        def get(self,*a,**k):
            item=super().get(*a,**k)
            if json.loads(item[0])['action']=='pick':
                writer.send({'action':'stop'})   # STOP between dequeue and write
            return item
    try:
        hooked=StopAfterTake(maxsize=32)
        writer.pending=hooked
        time.sleep(.1)   # the writer thread picks up the new queue on its next poll
        writer.send({'action':'pick'})
        until(lambda:len(writes)==1)
        time.sleep(.1)
        assert [w['action'] for w in writes]==['stop']
    finally:writer.close()
