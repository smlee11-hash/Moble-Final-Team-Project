"""Local evidence for early EMPTY; wire format and real image guards stay intact."""
import json
from pathlib import Path
import queue
from types import SimpleNamespace

import cv2
import numpy as np
import pytest

from test_r1_field_session import station,command,event,messages
from test_station_clearance import View,observer,empties
from r4_station_clearance import StationClearance
from robot_teach.cam3_field.r1_link import Broker,EVENT


def collect(session):
    rows=[]
    session.diagnostics=SimpleNamespace(record=lambda name,**fields:rows.append(dict(event=name,**fields)))
    return rows


@pytest.mark.parametrize('destination',['A1','NG'])
def test_early_publish_log_keeps_busy_id_and_precedes_done(station,destination):
    session,arrival=station;rows=collect(session)
    view=View();session.station_clearance=view
    session.set_early_station_empty(True,.34)
    body=dict(cmdId='transfer',cmd='PICK_NG' if destination=='NG' else 'PICK_OK',arrivalId=arrival)
    if destination=='A1':body.update(slot='A1',targetAngleDeg=0)
    command(session,.5,body)
    event(session,1.,'AT_PICK_ABOVE')
    if destination=='A1':session.tick(None,1.01)
    view.values=[True,True]
    event(session,1.1,'HEALTH');event(session,3.2,'HEALTH')
    published=[r for r in rows if r['event']=='STATION_EMPTY_PUBLISH']
    assert len(published)==2
    assert all(r['basis']=='early' and r['busy'] and r['activeCmdId']=='transfer' for r in published)
    assert all(r['cmdId']=='transfer' for r in published)
    assert published[0]['afterLiftMs']==100
    assert any(r['event']=='PICKUP_LIFT_CONFIRMED' for r in rows)
    assert messages(session,'transfer')==['ACK']
    assert session.snapshot(3.2)['busy'] and session.snapshot(3.2)['activeCmdId']=='transfer'
    assert all(set(b)=={'type'} for b in empties(session))  # Correlation is local, not new MQTT fields.
    assert not session.link.stopped


def test_image_captured_before_lift_confirmation_cannot_emit_early_empty(station):
    session,arrival=station;rows=collect(session)
    view=View();session.station_clearance=view;session.set_early_station_empty(True,.34)
    command(session,.5,dict(cmdId='ng',cmd='PICK_NG',arrivalId=arrival))
    event(session,1.,'AT_PICK_ABOVE')
    view.values=[True]
    session.tick(None,1.05,captured=.99)
    assert not view.samples and not empties(session)
    assert any('after lift confirmation' in r.get('reason','') for r in rows)
    session.tick(None,1.1,captured=1.1)
    assert empties(session)


def test_image_metrics_explain_obstruction_and_frame_continuity():
    view,frame=observer()
    view.observe(frame,0,0);view.observe(frame,.1,.1)
    blocked=frame.copy();blocked[10:70,10:70]=230
    assert not view.observe(blocked,.2,.2)
    assert view.metrics['hold']=='tray_occupied_obscured_or_reference_difference'
    assert view.metrics['meanError']>5
    view.observe(frame,.3,.3)
    assert not view.observe(frame,.6,.6)
    assert view.metrics['continuityReset'] and view.metrics['freshFrames']==1
    assert view.metrics['sampleGapMs']==300
    assert not view.observe(frame,.7,2)
    assert view.metrics['hold']=='stale_duplicate_or_invalid_frame_time'


def test_mqtt_publish_logs_local_result_without_changing_event_payload():
    broker=Broker.__new__(Broker)
    broker.connected=True;broker.generation=3
    broker.state_reports=queue.Queue(maxsize=128);broker.dropped_state_logs=0
    packets=[]
    def send(topic,payload,**options):
        packets.append((topic,json.loads(payload),options))
        return SimpleNamespace(rc=0,mid=42)
    broker.client=SimpleNamespace(publish=send)
    broker.publish(EVENT,dict(type='STATION_EMPTY'))
    topic,body,options=packets[0]
    assert topic==EVENT and set(body)=={'type','ts'}
    assert options==dict(qos=0,retain=False)
    log=broker.state_reports.get_nowait()
    assert log['_trace_event']=='MQTT_STATION_EMPTY_PUBLISH'
    assert log['mqttResult']==0 and log['publishedAtUTC']==body['ts']


def test_recorded_ng_empty_images_replay_before_done_with_optical_mismatch(station):
    session,arrival=station;rows=collect(session)
    fixture=Path(__file__).resolve().parents[2]/'field_session_2026_12_01/evidence/h011_20261203'
    archive=Path(__file__).resolve().parents[1]/'runtime/r4_station_clearance.npz'
    with np.load(archive,allow_pickle=False) as data:metadata=json.loads(str(data['metadata'].item()))
    view=StationClearance.load(archive,SimpleNamespace(regions={'PICK':metadata['roi']}),
                               metadata['frame'],metadata['camera'],metadata['backend'])
    assert view.validate_camera(SimpleNamespace(get=lambda _:0)) and not view.camera_settings_match
    session.station_clearance=view;session.set_early_station_empty(True,.34)
    command(session,.5,dict(cmdId='replay-ng',cmd='PICK_NG',arrivalId=arrival))
    event(session,1.,'AT_PICK_ABOVE')
    x,y,w,h=metadata['roi']
    for sample in json.loads((fixture/'sample_frames.json').read_text())['NG']:
        frame=np.zeros((1080,1920,3),dtype=np.uint8)
        frame[y:y+h,x:x+w]=cv2.imread(str(fixture/sample['file']))
        session.link.inbox.put({'event':'HEALTH'})
        session.tick(frame,sample['captureSeconds'],captured=sample['captureSeconds'])
    assert len(empties(session))==1
    assert messages(session,'replay-ng')==['ACK'] and session.snapshot(sample['captureSeconds'])['busy']
    assert next(r for r in rows if r['event']=='STATION_EMPTY_PUBLISH')['basis']=='early'


def test_identical_clearance_hold_logs_are_bounded(station):
    session,_=station;rows=collect(session)
    for i in range(1000):session.trace_clearance(i*.001,i*.001,False,False,'Early reporting OFF')
    assert len(rows)==1
