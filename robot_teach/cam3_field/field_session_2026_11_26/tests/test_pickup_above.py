"""H-022 proposed AT_PICK_ABOVE wire event; no physical device access."""
import json
from pathlib import Path
import queue
import threading
from types import SimpleNamespace

import pytest

from test_r1_field_session import station,command,event
from robot_teach.cam3_field.r1_link import Broker,EVENT

STAMP='2026-12-10T07:00:00.123456+00:00'


def reports(session):
    return [b for topic,b in session.broker.messages if topic==EVENT and b.get('type')=='AT_PICK_ABOVE']


def start(session,arrival,destination):
    body=dict(cmdId='current-pick',cmd='PICK_NG' if destination=='NG' else 'PICK_OK',arrivalId=arrival)
    if destination!='NG':body.update(slot=destination,targetAngleDeg=0)
    command(session,.5,body)
    assert session.job is not None
    if destination!='NG':session.tick(None,.51)
    picks=[c for c in session.link.sent if c['action'] in ('pick','ng_pick')]
    assert picks[-1]['cmdId']=='current-pick'


def above(session,now=1.,**overrides):
    payload=dict(event='AT_PICK_ABOVE',cmdId='current-pick',_receivedAtUTC=STAMP)
    payload.update(overrides)
    session.link.inbox.put(payload);session.tick(None,now)


@pytest.mark.parametrize('destination',['A1','B4','NG'])
def test_proposed_report_once_before_done_even_with_camera_occluded_and_o_off(station,destination):
    session,arrival=station
    assert not session.early_station_empty
    start(session,arrival,destination)
    session.records['A'].scene.pick_cleared=False
    above(session)
    assert reports(session)==[dict(type='AT_PICK_ABOVE',cmdId='current-pick',ts=STAMP)]
    state=session.snapshot(1.)
    assert state['busy'] and state['activeCmdId']=='current-pick' and not state['atStandby']
    assert not any(b.get('status')=='DONE' for _,b in session.broker.messages if b.get('cmdId')=='current-pick')
    ng_places=sum(c['action']=='ng_place' for c in session.link.sent)
    above(session,1.01)
    assert len(reports(session))==1 and not session.faulted
    assert sum(c['action']=='ng_place' for c in session.link.sent)==ng_places


@pytest.mark.parametrize('cmd_id',['previous-pick','other-pick','',None])
def test_wrong_pickup_id_cannot_report_or_advance(station,cmd_id):
    session,arrival=station;start(session,arrival,'NG')
    before=list(session.link.sent)
    above(session,cmdId=cmd_id)
    assert not reports(session) and session.link.sent==before
    above(session,1.01)
    assert len(reports(session))==1


@pytest.mark.parametrize('stamp',[None,'bad-time','2026-12-10T07:00:00','2026-12-10T07:00:00+09:00'])
def test_invalid_receipt_time_never_invents_wire_confirmation(station,stamp):
    session,arrival=station;start(session,arrival,'NG')
    above(session,_receivedAtUTC=stamp)
    assert not reports(session)


def test_legacy_unkeyed_waypoint_uses_old_transfer_without_new_report(station):
    session,arrival=station;start(session,arrival,'NG')
    event(session,1.,'AT_PICK_ABOVE')
    assert not reports(session) and session.link.sent[-1]['action']=='ng_place'


def test_center_hold_and_general_busy_are_not_above(station):
    session,arrival=station;start(session,arrival,'A1')
    above(session,event='AT_HOLD')
    assert not reports(session)
    event(session,1.1,'HEALTH')
    assert not reports(session)


@pytest.mark.parametrize('block',['fault','disconnect','generation','stop','maintenance'])
def test_no_above_report_after_fault_stop_disconnect_or_during_manual_recovery(station,block):
    session,arrival=station;start(session,arrival,'NG')
    if block=='fault':session.faulted=True
    elif block=='disconnect':session.broker.connected=False
    elif block=='generation':session.broker.generation+=1
    elif block=='maintenance':session.maintenance=True
    else:
        session.stop_control=SimpleNamespace(locked=threading.Event())
        session.stop_control.locked.set()
    session.handle_event(dict(event='AT_PICK_ABOVE',cmdId='current-pick',_receivedAtUTC=STAMP),1.)
    assert not reports(session)


def test_no_job_or_failed_pickup_has_no_report(station):
    session,_=station
    above(session)
    assert not reports(session)
    session.handle_event(dict(event='FAULT',detail='Grip failed'),1.1)
    assert not reports(session)


def test_actual_broker_preserves_receipt_utc_with_existing_one_shot_qos():
    b=Broker.__new__(Broker);b.connected=True;b.generation=2
    b.state_reports=queue.Queue(maxsize=128);b.dropped_state_logs=0;packets=[]
    def send(topic,payload,**kw):
        packets.append((topic,json.loads(payload),kw));return SimpleNamespace(rc=0,mid=3)
    b.client=SimpleNamespace(publish=send)
    b.publish(EVENT,dict(type='AT_PICK_ABOVE',cmdId='current-pick',ts=STAMP))
    assert packets==[(EVENT,dict(type='AT_PICK_ABOVE',cmdId='current-pick',ts=STAMP),dict(qos=1,retain=False))]
    log=b.state_reports.get_nowait()
    assert log['_trace_event']=='MQTT_PICKUP_ABOVE_PUBLISH' and log['confirmedAtUTC']==STAMP


def test_link_stamps_receipt_at_reader_not_later_motion_handler():
    import r4_auto_cycle_pallet as core
    link=core.Link.__new__(core.Link)
    link.inbox=queue.Queue();link.ready_received=threading.Event();link.control_event=None
    link.process=SimpleNamespace(stdout=[json.dumps(dict(event='AT_PICK_ABOVE',cmdId='current-pick'))])
    link.read()
    body=link.inbox.get_nowait()
    assert body['cmdId']=='current-pick' and body['_receivedAtUTC'].endswith('+00:00')
