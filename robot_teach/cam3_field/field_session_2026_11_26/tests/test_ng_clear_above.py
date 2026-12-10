"""NG conveyor permission follows actual retreat arrival; DONE follows CENTER."""
import threading
from types import SimpleNamespace
import pytest
from test_r1_field_session import station,command,event,messages,core


def released(s,arrival):
    command(s,.5,dict(cmd='PICK_NG',cmdId='ng',arrivalId=arrival))
    event(s,.6,'AT_PICK_ABOVE')
    event(s,.7,'NG_RELEASED')


def test_clear_aux_precedes_center_but_keeps_job_busy_and_running_result(station):
    s,arrival=station;released(s,arrival)
    before=list(s.link.sent)
    event(s,.8,'NG_ABOVE_REACHED')
    assert messages(s,'ng')==['ACK','RELEASED','CLEAR_AUX']
    assert s.job.cmd_id=='ng' and s.job.stage=='RETURNING' and not s.needs_vision()
    state=s.snapshot(.8)
    assert state['busy'] and state['activeCmdId']=='ng' and not state['atStandby'] and not state['ready']
    assert s.results.query('ng')==dict(targetStatus='RUNNING',released=True,clearAux=True)
    assert s.link.sent==before
    event(s,.9,'AT_CENTER')
    assert messages(s,'ng')==['ACK','RELEASED','CLEAR_AUX','DONE'] and s.job is None
    assert s.results.query('ng')['targetStatus']=='DONE'


@pytest.mark.parametrize('waypoint',['NG_RELEASED','NG_ABOVE_REACHED','AT_CENTER'])
@pytest.mark.parametrize('wrong_id',[None,'previous-pick'])
def test_other_or_unkeyed_ng_events_cannot_clear_or_finish(station,waypoint,wrong_id):
    s,arrival=station;released(s,arrival)
    s.handle_event(dict(event=waypoint,cmdId=wrong_id),.8)
    assert messages(s,'ng')==['ACK','RELEASED'] and s.job.stage=='RELEASED'


def test_duplicate_release_and_clearance_do_not_repeat_permission_or_motion(station):
    s,arrival=station;released(s,arrival)
    event(s,.8,'NG_ABOVE_REACHED');before=list(s.link.sent)
    event(s,.81,'NG_ABOVE_REACHED');event(s,.82,'NG_RELEASED')
    assert messages(s,'ng')==['ACK','RELEASED','CLEAR_AUX'] and s.link.sent==before


@pytest.mark.parametrize('guard',['stop','fault','disconnect','generation','manual_recovery'])
def test_unhealthy_stopped_or_changed_connection_never_grants_clearance(station,guard):
    s,arrival=station;released(s,arrival)
    if guard=='stop':
        gate=threading.Event();gate.set();s.stop_control=SimpleNamespace(locked=gate)
    elif guard=='fault':s.faulted=True
    elif guard=='disconnect':s.broker.connected=False
    elif guard=='generation':s.broker.generation+=1
    else:s.maintenance=True
    s.handle_event(dict(event='NG_ABOVE_REACHED',cmdId='ng'),.8)
    assert messages(s,'ng')==['ACK','RELEASED'] and not s.job.clear_aux_confirmed


@pytest.mark.parametrize('waypoint',['NG_ABOVE_REACHED','AT_CENTER'])
def test_missing_release_or_missing_clearance_cannot_be_substituted(station,waypoint):
    s,arrival=station
    command(s,.5,dict(cmd='PICK_NG',cmdId='ng',arrivalId=arrival));event(s,.6,'AT_PICK_ABOVE')
    if waypoint=='AT_CENTER':event(s,.7,'NG_RELEASED')
    event(s,.8,waypoint)
    assert s.faulted and 'CLEAR_AUX' not in messages(s,'ng') and 'DONE' not in messages(s,'ng')


def test_failure_after_clearance_preserves_fact_but_never_reports_done(station):
    s,arrival=station;released(s,arrival);event(s,.8,'NG_ABOVE_REACHED')
    s.fail('CENTER return failed')
    s.handle_event(dict(event='AT_CENTER',cmdId='ng'),.9)
    result=s.results.query('ng')
    assert result['clearAux'] and result['released'] and result['targetStatus']=='ERR'
    assert messages(s,'ng')==['ACK','RELEASED','CLEAR_AUX','ERR']


@pytest.mark.parametrize('failure',[None,'arrival','stop'])
def test_real_ng_route_notifies_clearance_only_after_confirmed_retreat(failure):
    r=core.PiRobot.__new__(core.PiRobot);calls=[];above=[1]*6;drop=[2]*6;center=[3]*6
    r.field=SimpleNamespace(center=center)
    def move(pose,**kw):
        calls.append(('move',pose))
        if failure=='arrival' and kw.get('near') and pose==above:raise RuntimeError('Arrival unconfirmed')
    def check():
        if failure=='stop':raise RuntimeError('Stop requested')
    r.move=move;r.check_cancel=check;r.gripper=lambda close:calls.append(('jaw',close))
    def run():r.place_ng(above,drop,released=lambda:calls.append('RELEASED'),cleared=lambda:calls.append('CLEAR_AUX'))
    if failure:
        with pytest.raises(RuntimeError):run()
        assert 'RELEASED' in calls and 'CLEAR_AUX' not in calls and ('move',center) not in calls
    else:
        run()
        assert calls==[('move',above),('move',drop),('jaw',False),'RELEASED',('move',above),'CLEAR_AUX',('move',center)]
