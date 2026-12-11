from pathlib import Path
import sys
from types import SimpleNamespace

import cv2
import numpy as np
import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]/'runtime'))
from r4_station_clearance import StationClearance
from test_r1_field_session import station, command, event, messages


def observer():
    y, x = np.mgrid[:80, :100]
    ref = (30 + x//2 + (y > 40)*45).astype(np.uint8)
    return StationClearance(ref, [0,0,100,80], [100,80]), cv2.cvtColor(ref,cv2.COLOR_GRAY2BGR)


def test_three_fresh_frames_and_duplicate_or_stale_images_do_not_count():
    view, frame = observer()
    assert not view.observe(frame,1,1)
    assert not view.observe(frame,1,1.1)
    assert not view.observe(frame,1.2,1.2)
    assert not view.observe(frame,1.3,1.3)
    assert view.observe(frame,1.4,1.4)
    assert not view.observe(frame,1.5,3)
    assert not view.observe(frame,3.1,3.1)


@pytest.mark.parametrize('kind',['wafer','hand','small_edge','dark','bright'])
def test_obscuration_or_wafer_breaks_streak_and_recovers(kind):
    view, frame = observer()
    assert not view.observe(frame,0,0)
    assert not view.observe(frame,.1,.1)
    blocked=frame.copy()
    if kind=='wafer':cv2.circle(blocked,(45,45),20,(245,245,245),-1)
    elif kind=='hand':blocked[10:70,10:70]=230
    elif kind=='small_edge':blocked[:20,:20]=250
    elif kind=='dark':blocked[:]=0
    else:blocked[:]=255
    assert not view.observe(blocked,.2,.2)
    assert not view.observe(frame,.3,.3)
    assert not view.observe(frame,.4,.4)
    assert view.observe(frame,.5,.5)


def test_large_frame_gap_or_wrong_shape_is_not_fresh_empty():
    view, frame = observer()
    view.observe(frame,0,0);view.observe(frame,.1,.1)
    assert not view.observe(frame,1,1)
    assert not view.observe(frame[:20],1.1,1.1)


class View:
    def __init__(self):self.values=[];self.samples=[]
    def reset(self):self.samples=[]
    def observe(self,frame,captured,now):
        self.samples.append(captured)
        return self.values.pop(0) if self.values else False


def empties(session):
    return [b for _,b in session.broker.messages if b.get('type')=='STATION_EMPTY']


@pytest.mark.parametrize('destination',['A1','NG'])
def test_busy_empty_repeats_without_stopping_or_completing_transfer(station,destination):
    session,arrival=station
    view=View();session.station_clearance=view;session.set_early_station_empty(True,.34)
    body={'cmdId':'move','cmd':'PICK_NG' if destination=='NG' else 'PICK_OK','arrivalId':arrival}
    if destination!='NG':body.update(slot=destination,targetAngleDeg=0)
    command(session,.5,body)
    view.values=[True]
    session.tick(None,.6)
    assert not empties(session) and not view.samples  # No lift confirmation.
    view.values=[]
    event(session,1.,'AT_PICK_ABOVE')
    if destination!='NG':session.tick(None,1.01)
    view.values=[False,False,True,True,False,True]
    before=len(empties(session))
    for now in (1.1,1.2,1.3,3.4,3.5,5.6):
        event(session,now,'HEALTH')
    assert len(empties(session))-before==3
    assert session.snapshot(5.6)['busy']
    assert session.snapshot(5.6)['activeCmdId']=='move'
    assert not session.link.stopped and messages(session,'move')==['ACK']
    command(session,5.61,{'cmdId':'busy-query','cmd':'STATE?'})
    state=next(b for _,b in session.broker.messages if b.get('cmdId')=='busy-query')
    assert state['healthy'] and state['busy'] and state['activeCmdId']=='move'
    assert not state['ready'] and not state['atStandby']
    picks=[c for c in session.link.sent if c['action'] in ('pick','ng_pick')]
    places=[c for c in session.link.sent if c['action'] in ('place','ng_place')]
    assert len(picks)==len(places)==1
    if destination=='NG':
        event(session,5.7,'NG_RELEASED')
        event(session,5.8,'NG_ABOVE_REACHED')
    event(session,6.,'AT_CENTER')
    assert messages(session,'move')[-1]=='DONE'


def test_lost_health_fault_and_rearm_cannot_reuse_clearance(station):
    session,arrival=station;view=View();session.station_clearance=view;session.set_early_station_empty(True,.34)
    command(session,.5,{'cmdId':'ng','cmd':'PICK_NG','arrivalId':arrival})
    event(session,1.,'AT_PICK_ABOVE')
    view.values=[True]
    session.tick(None,6.1)  # Last real Pi feedback exceeds the official 5 s limit.
    assert not empties(session) and not view.samples
    session.fail('test stop')
    session.tick(None,6.2)
    assert not empties(session) and session.link.stopped


def test_settings_mismatch_allows_o_but_requires_actual_fresh_empty_images():
    view,frame=observer();view.metadata={'focus':332,'hardwareBrightness':10}
    camera=SimpleNamespace(get=lambda prop:0)
    assert view.validate_camera(camera)
    assert not view.camera_settings_match
    assert not view.observe(frame,0,0)
    assert not view.observe(frame,.1,.1)
    blocked=frame.copy();blocked[10:70,10:70]=230
    assert not view.observe(blocked,.2,.2)
    assert not view.observe(frame,.3,.3)
    assert not view.observe(frame,.4,.4)
    assert view.observe(frame,.5,.5)


@pytest.mark.parametrize('route',['NG','A1'])
def test_real_recorded_frames_report_ng_empty_and_withhold_obscured_a1(route):
    import json
    fixture=(Path(__file__).resolve().parents[2]/'field_session_2026_12_01'
             /'evidence/h011_20261203')
    samples=json.loads((fixture/'sample_frames.json').read_text())[route]
    archive=Path(__file__).resolve().parents[1]/'runtime/r4_station_clearance.npz'
    with np.load(archive,allow_pickle=False) as data:
        metadata=json.loads(str(data['metadata'].item()))
    view=StationClearance.load(archive,SimpleNamespace(regions={'PICK':metadata['roi']}),
                               metadata['frame'],metadata['camera'],metadata['backend'])
    results=[];x,y,w,h=metadata['roi']
    for item in samples:
        frame=np.zeros((1080,1920,3),dtype=np.uint8)
        crop=cv2.imread(str(fixture/item['file']))
        assert crop.shape==(h,w,3)
        frame[y:y+h,x:x+w]=crop
        results.append(view.observe(frame,item['captureSeconds'],item['captureSeconds']))
    assert results==([False,False,True] if route=='NG' else [False,False,False])


def test_early_empty_is_off_by_default_even_with_valid_reference(station):
    session,arrival=station
    view=View();session.station_clearance=view
    assert not session.early_station_empty
    command(session,.5,{'cmdId':'ng-default','cmd':'PICK_NG','arrivalId':arrival})
    event(session,1.,'AT_PICK_ABOVE')
    view.values=[True,True,True]
    for now in (1.1,1.2,1.3):event(session,now,'HEALTH')
    assert not empties(session) and not view.samples
    assert session.snapshot(1.3)['busy'] and not session.link.stopped
    event(session,1.4,'NG_RELEASED');event(session,1.45,'NG_ABOVE_REACHED');event(session,1.5,'AT_CENTER')
    scene=session.records['A'].scene;scene.pick_center=None;scene.pick_cleared=True
    for now in (1.6,1.8,2.0):event(session,now,'HEALTH')
    assert empties(session)  # Original CENTER reporting still works.


def test_o_toggle_only_at_healthy_idle_center_and_does_not_move_robot(station):
    session,arrival=station;view=View();session.station_clearance=view
    before=list(session.link.sent)
    view.samples=[1,2]
    session.set_early_station_empty(True,.34)
    assert session.early_station_empty and not view.samples
    session.set_early_station_empty(False,.34)
    assert not session.early_station_empty and session.link.sent==before
    command(session,.5,{'cmdId':'ng-busy','cmd':'PICK_NG','arrivalId':arrival})
    with pytest.raises(ValueError,match='CENTER'):
        session.set_early_station_empty(True,.6)
    assert not session.early_station_empty


@pytest.mark.parametrize('state',['stale','maintenance','recovery','faulted','not_center'])
def test_o_refuses_unconfirmed_or_recovery_state(station,state):
    session,_=station;session.station_clearance=View()
    now=.34
    if state=='stale':now=10
    elif state=='maintenance':session.maintenance=True
    elif state=='recovery':session.recovery=object()
    elif state=='faulted':session.faulted=True
    else:session.standby=False
    with pytest.raises(ValueError,match='CENTER'):session.set_early_station_empty(True,now)
    assert not session.early_station_empty


@pytest.mark.parametrize('missing',[True,False])
def test_o_refuses_missing_or_mismatched_reference(station,missing):
    session,_=station
    if not missing:
        session.station_clearance=View();session.station_clearance.camera_valid=False
    with pytest.raises(ValueError,match='camera/reference'):session.set_early_station_empty(True,.34)
    assert not session.early_station_empty


def test_startup_flag_is_explicit_and_new_session_defaults_off(station):
    from robot_teach.cam3_field import r1_trial
    from r1_session import R1Session
    session,_=station;view=View()
    args=r1_trial.parser().parse_args(['--field-session','--early-station-empty'])
    enabled=R1Session(args,session.records,session.ng_data,session.broker,session.disc_reader,station_clearance=view)
    assert enabled.early_station_empty
    defaults=r1_trial.parser().parse_args(['--field-session'])
    restarted=R1Session(defaults,session.records,session.ng_data,session.broker,session.disc_reader,station_clearance=view)
    assert not restarted.early_station_empty
    view.camera_valid=False
    invalid=R1Session(args,session.records,session.ng_data,session.broker,session.disc_reader,station_clearance=view)
    assert not invalid.early_station_empty
