import io
import json
import queue
import threading
import time
from types import SimpleNamespace

import pytest

from test_r1_field_session import station,command,core
from test_status_service import until,TinyBroker
from r4_remote_stop import RemoteStop
from r4_link_transport import CommandWriter


class Link:
    def __init__(self):self.sent=[]
    def send(self,body):self.sent.append(body)


def make_control(tmp_path):
    link=Link();replies=[]
    control=RemoteStop(replies.append,lambda:link,tmp_path/'stop.json')
    control.attach(link)
    return control,link,replies


def submit(control,replies,cmd_id='stop',stop_id='token',cmd='SOFTWARE_STOP'):
    control.submit(dict(cmdId=cmd_id,cmd=cmd,stopId=stop_id))
    until(lambda:any(r.get('cmdId')==cmd_id for r in replies))


def terminal(replies,cmd_id):
    return next((r for r in reversed(replies) if r.get('cmdId')==cmd_id and r['status']!='ACK'),None)


def test_stop_requires_real_feedback_and_reset_never_moves(tmp_path):
    c,link,replies=make_control(tmp_path)
    try:
        submit(c,replies)
        assert c.locked.is_set() and not terminal(replies,'stop')
        assert link.sent==[dict(action='software_stop',stopId='token')]
        c.offer_event(dict(event='STOPPED',stopId='token',stopped=True,stopLocked=True))
        until(lambda:terminal(replies,'stop'))
        assert terminal(replies,'stop')['stopLocked'] is True
        submit(c,replies,'reset',cmd='SOFTWARE_STOP_RESET')
        assert link.sent[-1]['action']=='software_stop_reset'
        assert c.locked.is_set()
        c.offer_event(dict(event='STOP_RESET_DONE',stopId='token',stopped=True))
        until(lambda:terminal(replies,'reset'))
        assert not c.locked.is_set() and terminal(replies,'reset')['stopped'] is True
        assert not any(x['action'] in ('center','manual','pick') for x in link.sent)
        # A redelivery of the old stop command cannot unexpectedly relock/reset.
        submit(c,replies)
        time.sleep(.07)
        assert not c.locked.is_set() and len(link.sent)==2
    finally:c.close()


def test_latch_survives_restart_but_stopped_is_not_inferred_from_disk(tmp_path):
    c,link,replies=make_control(tmp_path)
    submit(c,replies)
    c.offer_event(dict(event='STOPPED',stopId='token',stopped=True,stopLocked=True))
    until(lambda:terminal(replies,'stop'))
    c.close()
    restored=RemoteStop(replies.append,lambda:link,tmp_path/'stop.json')
    try:
        assert restored.snapshot()==dict(stopId='token',stopped=False,stopLocked=True)
        submit(restored,replies,'reset-without-feedback',cmd='SOFTWARE_STOP_RESET')
        assert terminal(replies,'reset-without-feedback')['status']=='ERR'
        restored.attach(link)
        until(lambda:len(link.sent)==2)
        assert link.sent[-1]['action']=='software_stop'
    finally:restored.close()


def test_old_reset_cannot_unlock_new_stop_and_stop_preempts_pending_pick(station,tmp_path):
    s,arrival=station
    s.enable_remote_controls(tmp_path/'stop.json')
    c=s.stop_control
    try:
        s.records['A'].scene.wafer_alignment=None
        command(s,.5,dict(cmdId='pick',cmd='PICK_OK',arrivalId=arrival,slot='A1',targetAngleDeg=0))
        assert s.pending_pick is not None
        c.submit(dict(cmdId='stop1',cmd='SOFTWARE_STOP',stopId='one'))
        until(lambda:any(x['action']=='software_stop' for x in s.link.sent))
        s.tick(None,.6)
        assert s.pending_pick is None and s.motion_locked()
        assert not any(x['action'] in ('pick','ng_pick') for x in s.link.sent)
        c.offer_event(dict(event='STOPPED',stopId='one',stopped=True,stopLocked=True))
        until(lambda:c.snapshot()['stopped'])
        c.submit(dict(cmdId='stop2',cmd='SOFTWARE_STOP',stopId='two'))
        until(lambda:c.stop_id=='two')
        c.submit(dict(cmdId='old-reset',cmd='SOFTWARE_STOP_RESET',stopId='one'))
        until(lambda:any(b.get('cmdId')=='old-reset' and b.get('status')=='ERR' for _,b in s.broker.messages))
        assert c.locked.is_set() and c.stop_id=='two'
        with pytest.raises(ValueError,match='stop locked'):s.request_center()
    finally:c.close()


def test_pi_stop_loop_never_opens_gripper_or_returns_home_and_discards_queued_moves(monkeypatch):
    calls=[];cancel=threading.Event();cancel.software_stop='one';cancel.set()
    sdk=SimpleNamespace(stop=lambda:calls.append('stop') or 1,
                        clear_queue=lambda:calls.append('clear') or 1,
                        is_moving=lambda:0,is_all_servo_enable=lambda:1)
    robot=SimpleNamespace(robot=sdk,engaged=True)
    inbox=queue.Queue()
    for body in (dict(action='pick'),dict(action='place'),dict(action='center'),
                 dict(action='software_stop_reset',stopId='old'),
                 dict(action='software_stop_reset',stopId='one')):inbox.put(body)
    output=io.StringIO()
    assert core.software_stop_loop(robot,inbox,cancel,output)
    events=[json.loads(line) for line in output.getvalue().splitlines()]
    assert events[0]['event']=='STOPPED' and events[-1]['event']=='STOP_RESET_DONE'
    assert calls==['stop','clear','clear'] and not cancel.is_set()


def test_pc_motion_gate_and_stop_priority_drop_pre_stop_motion():
    stream=io.StringIO();faults=[]
    link=core.Link.__new__(core.Link)
    link.motion_locked=threading.Event();link.motion_locked.set()
    link.writer=CommandWriter(stream,faults.append)
    try:
        for action in ('pick','place','center','manual'):
            with pytest.raises(OSError,match='stop locked'):link.send(dict(action=action))
        link.send(dict(action='software_stop',stopId='one'))
        until(lambda:'software_stop' in stream.getvalue())
        assert not faults
    finally:link.writer.close()


@pytest.mark.parametrize('body',[
    dict(cmd='ROBOT_HOME'),dict(cmd='GRIPPER_SET',args=dict(target='OPEN')),
    dict(cmd='GRIPPER_SET',args=dict(target='CLOSED')),
    dict(cmd='ROBOT_MOVE_POSE',args=dict(poseId='B4_ABOVE')),
])
def test_manual_ack_then_actual_done_and_no_duplicate_movement(station,body):
    s,_=station
    body=dict(body,cmdId='manual')
    s.command(body,.5)
    assert s.manual is not None and s.snapshot(.5)['busy']
    s.command(body,.55)
    assert len([x for x in s.link.sent if x['action']=='manual'])==1
    if body['cmd']=='GRIPPER_SET':
        target=body['args']['target']
        value=s.records['A'].field.jaw_references[0 if target=='CLOSED' else 1]
        result=dict(gripperState=target,gripperValue=value,graspConfirmed=None)
    else:result=dict(poseId='CENTER' if body['cmd']=='ROBOT_HOME' else body['args']['poseId'])
    s.handle_event(dict(event='MANUAL_DONE',cmdId='manual',result=result),1)
    assert s.manual is None
    assert s.replies['manual']['status']=='DONE'
    assert not any(x['action']=='center' for x in s.link.sent)


def test_unverified_manual_pose_rejected_without_motion(station):
    s,_=station
    s.command(dict(cmdId='bad',cmd='ROBOT_MOVE_POSE',args=dict(poseId='A1_PLACE')),.5)
    assert s.replies['bad']['status']=='ERR'
    assert not any(x['action']=='manual' for x in s.link.sent)


def test_real_mqtt_stop_and_state_do_not_wait_for_camera_tick(tmp_path):
    from robot_teach.cam3_field.r1_link import Broker
    server=TinyBroker();broker=Broker('127.0.0.1',server.port)
    link=Link()
    c=RemoteStop(lambda body:broker.publish('line/r4/reply',body),lambda:link,tmp_path/'stop.json')
    c.attach(link)
    broker.control_provider=c.submit
    broker.set_state_provider(lambda:dict(healthy=False,ready=False,**c.snapshot()))
    try:
        until(lambda:broker.connected)
        server.publish(dict(cmdId='net-stop',cmd='SOFTWARE_STOP',stopId='network-token'))
        until(lambda:bool(link.sent))
        assert link.sent[-1]['action']=='software_stop'
        c.offer_event(dict(event='STOPPED',stopId='network-token',stopped=True,stopLocked=True))
        until(lambda:any(b.get('cmdId')=='net-stop' and b.get('status')=='DONE' for _,b in server.messages))
        server.publish(dict(cmdId='net-state',cmd='STATE?'))
        state=until(lambda:next((b for _,b in server.messages if b.get('cmdId')=='net-state'),None))
        assert state['stopLocked'] and state['stopped'] and not state['ready']
    finally:c.close();broker.close();server.close()


def test_storage_failure_still_requests_stop_and_never_reports_done(tmp_path,monkeypatch):
    c,link,replies=make_control(tmp_path)
    try:
        monkeypatch.setattr(c,'save',lambda:(_ for _ in ()).throw(OSError('disk unavailable')))
        submit(c,replies)
        until(lambda:bool(link.sent))
        assert c.locked.is_set() and terminal(replies,'stop')['status']=='ERR'
        assert link.sent[-1]['action']=='software_stop'
        assert not any(r['status']=='DONE' for r in replies)
    finally:c.close()


def test_slow_journal_does_not_block_state_or_delay_physical_stop_request(tmp_path,monkeypatch):
    c,link,replies=make_control(tmp_path)
    entered=threading.Event();release=threading.Event()
    original=c.save
    def slow_save():entered.set();release.wait(2);original()
    monkeypatch.setattr(c,'save',slow_save)
    try:
        c.submit(dict(cmdId='stop',cmd='SOFTWARE_STOP',stopId='one'))
        assert entered.wait(1) and link.sent[-1]['action']=='software_stop'
        start=time.monotonic()
        assert c.snapshot()['stopLocked']
        assert time.monotonic()-start<.2
        c.submit(dict(cmdId='new-stop',cmd='SOFTWARE_STOP',stopId='two'))
        assert time.monotonic()-start<.2
    finally:release.set();c.close()


def test_new_stop_received_before_reset_completion_keeps_gate_locked(tmp_path):
    c,link,replies=make_control(tmp_path)
    try:
        submit(c,replies)
        c.offer_event(dict(event='STOPPED',stopId='token',stopped=True,stopLocked=True))
        until(lambda:terminal(replies,'stop'))
        submit(c,replies,'reset',cmd='SOFTWARE_STOP_RESET')
        # Freeze the service queue to force RESET_DONE before processing the
        # newer STOP, while MQTT submit has already latched its new epoch.
        release=threading.Event();entered=threading.Event()
        original=c.event
        def blocked(event):entered.set();release.wait(1);original(event)
        c.event=blocked
        c.offer_event(dict(event='STOP_RESET_DONE',stopId='token',stopped=True))
        assert entered.wait(1)
        c.submit(dict(cmdId='new',cmd='SOFTWARE_STOP',stopId='new-token'))
        release.set()
        until(lambda:c.stop_id=='new-token')
        assert c.locked.is_set() and terminal(replies,'reset') is None
    finally:c.close()


def test_false_manual_completion_is_rejected(station):
    s,_=station
    s.command(dict(cmdId='manual',cmd='ROBOT_MOVE_POSE',args=dict(poseId='B4_ABOVE')),.5)
    s.handle_event(dict(event='MANUAL_DONE',cmdId='manual',result=dict(poseId='CENTER')),1)
    assert s.replies['manual']['status']=='ERR' and s.faulted


@pytest.mark.parametrize('command,args',[
    ('ROBOT_HOME',{}),('ROBOT_MOVE_POSE',{'poseId':'PICK_ABOVE'}),
    ('GRIPPER_SET',{'target':'OPEN'}),('GRIPPER_SET',{'target':'CLOSED'}),
])
def test_actual_manual_route_function_keeps_home_gripper_and_checks_target(station,command,args):
    from pathlib import Path
    from robot_teach.cam3_field import r1_trial
    namespace={}
    exec((r1_trial.RUNTIME.parents[1]/'field_session_2026_12_01/r4_center_recovery.py').read_text(),namespace)
    s,_=station;fields={d:r.field for d,r in s.records.items()}
    calls=[];current=fields['A'].slots['1'][1][:]
    robot=SimpleNamespace(field=fields['A'],engaged=False,jaw_references=(5,97),
        ready=lambda:None,helper=SimpleNamespace(validate_pose=lambda _:None),
        bench=SimpleNamespace(angles=lambda:current[:]),
        robot=SimpleNamespace(is_all_servo_enable=lambda:1,is_moving=lambda:0,
                              stop=lambda:1,clear_queue=lambda:1,resume=lambda:1),
        stop=lambda:True)
    def move(pose):current[:]=pose;calls.append(('move',pose[:]))
    def jaw(close,contact):calls.append(('jaw',close));return 5 if close else 97
    robot.move=move;robot.fast_gripper=jaw
    ng=tuple(s.ng_data['poses'][k] for k in ('ABOVE','PLACE'))
    result=namespace['manual_command'](robot,fields,ng,command,args)
    if command=='GRIPPER_SET':
        assert calls==[('jaw',args['target']=='CLOSED')]
        assert result['graspConfirmed'] is None
    else:
        assert not any(c[0]=='jaw' for c in calls)
        target='CENTER' if command=='ROBOT_HOME' else args['poseId']
        assert result['poseId']==target and calls[0][1][:5]==fields['A'].slots['1'][0][:5]
