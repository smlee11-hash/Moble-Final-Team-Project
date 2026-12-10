"""Read-only recovery before any command; no physical serial device."""
from types import SimpleNamespace
import pytest
from test_r1_field_session import station,command
import r4_auto_cycle_pallet as core


def fixture(monkeypatch,values,*,ack=1):
    clock=[0.];cancelled=[False];calls=[];rows=[];values=iter(values)
    monkeypatch.setattr(core.time,'monotonic',lambda:clock[0])
    def wait(t):clock[0]+=t
    def check():
        if cancelled[0]:raise RuntimeError('Stop requested')
    def get():calls.append('read');return next(values)
    def send(*a):calls.append('COMMAND');return ack
    r=core.PiRobot.__new__(core.PiRobot)
    r.robot=SimpleNamespace(get_gripper_value=get,set_gripper_state=send,is_gripper_moving=lambda:0)
    r.check_cancel=check;r.bench=SimpleNamespace(error_check=check,commanded=False)
    r.cancelled=SimpleNamespace(wait=wait);r.field=SimpleNamespace(gripper_speed=40,fast_transitions=True);r.jaw_references=(5,97)
    r.diagnostic=lambda event,**fields:rows.append(dict(event=event,**fields))
    return r,clock,cancelled,calls,rows


@pytest.mark.parametrize('bad',[-1,None,[],True,111])
def test_transient_invalid_read_needs_two_fresh_consistent_values_before_command(monkeypatch,bad):
    r,_,_,calls,rows=fixture(monkeypatch,[bad,98,98]+[50]*20)
    assert r.fast_gripper(True,contact=True)==50
    assert calls[:4]==['read','read','read','COMMAND']
    assert calls.count('COMMAND')==1
    assert rows[0]['valid'] is False and rows[0]['commandSent'] is False


def test_normal_valid_read_has_no_added_recovery_wait(monkeypatch):
    r,clock,_,calls,_=fixture(monkeypatch,[98])
    assert r.initial_gripper_value(False)==98 and clock[0]==0 and calls==['read']


@pytest.mark.parametrize('value',[101,103,105,110])
def test_feedback_above_100_allows_one_close_without_clamping(monkeypatch,value):
    r,_,_,calls,rows=fixture(monkeypatch,[value]+[50]*20)
    assert r.fast_gripper(True,contact=True)==50
    assert calls[:2]==['read','COMMAND'] and calls.count('COMMAND')==1
    assert rows[0]['valid'] and rows[0]['returned']==str(value)
    r,_,_,_,_=fixture(monkeypatch,[value]*3)
    assert r.jaw_value()==value


def test_feedback_111_is_rejected_without_gripper_command(monkeypatch):
    r,_,_,calls,_=fixture(monkeypatch,[111]*3)
    with pytest.raises(RuntimeError,match='no gripper command sent'):r.fast_gripper(True)
    assert 'COMMAND' not in calls
    r,_,_,_,_=fixture(monkeypatch,[111]*3)
    with pytest.raises(RuntimeError,match='Gripper feedback unconfirmed'):r.jaw_value()
    core.validate_jaw_references(5,110)
    with pytest.raises(ValueError):core.validate_jaw_references(5,111)


def test_feedback_upper_bound_does_not_relax_measured_open_position(monkeypatch):
    r,_,_,calls,_=fixture(monkeypatch,[98]+[110]*30)
    r.field.fast_transitions=True;r.robot.is_paused=lambda:0
    with pytest.raises(RuntimeError,match='measured open position'):r.gripper(False)
    assert calls.count('COMMAND')==1


def test_open_at_center_recovers_before_sending_one_open_command(monkeypatch):
    r,_,_,calls,rows=fixture(monkeypatch,[-1,98,98]+[98]*30)
    r.gripper_context='PICK_OPEN_AT_CENTER'
    assert r.fast_gripper(False)==98
    assert calls[:4]==['read','read','read','COMMAND'] and calls.count('COMMAND')==1
    assert all(row['phase']=='BEFORE_OPEN' and row['context']=='PICK_OPEN_AT_CENTER' for row in rows)


@pytest.mark.parametrize('close,context',[(False,'PICK_OPEN_AT_CENTER'),(True,'PICK_CLOSE_AT_PICK')])
def test_unavailable_at_center_or_pick_is_distinguished_and_never_actuates(monkeypatch,close,context):
    r,_,_,calls,rows=fixture(monkeypatch,[-1]*3)
    r.gripper_context=context
    with pytest.raises(RuntimeError,match='no gripper command sent'):r.fast_gripper(close)
    assert 'COMMAND' not in calls and all(row['context']==context for row in rows)


@pytest.mark.parametrize('values',[[-1,-1,-1],[-1,90,98],[-1,98,-1]])
def test_failure_or_inconsistent_reads_never_send_gripper_command(monkeypatch,values):
    r,_,_,calls,rows=fixture(monkeypatch,values)
    with pytest.raises(RuntimeError,match='no gripper command sent'):r.fast_gripper(True,contact=True)
    assert 'COMMAND' not in calls and len(rows)==3


def test_stop_during_recovery_prevents_command(monkeypatch):
    r,_,cancelled,calls,_=fixture(monkeypatch,[-1,98,98])
    r.cancelled.wait=lambda t:cancelled.__setitem__(0,True)
    with pytest.raises(RuntimeError,match='Stop requested'):r.fast_gripper(True)
    assert calls==['read']


def test_sdk_retries_share_read_budget_and_raw_packets_are_logged(monkeypatch):
    r,clock,_,calls,rows=fixture(monkeypatch,[])
    def read(genre,**kw):clock[0]+=kw['timeout'];return b''
    r.robot._read=read
    def get():
        calls.append('read')
        for _ in range(3):r.robot._read(101)
        return -1
    r.robot.get_gripper_value=get
    with pytest.raises(RuntimeError):r.initial_gripper_value(True)
    assert clock[0]<=2.001 and r.robot._read is read and 'COMMAND' not in calls
    assert rows[0]['packets'] and rows[0]['packets'][0]['hex']==''


def test_actuation_ack_failure_never_resends_close(monkeypatch):
    r,_,_,calls,_=fixture(monkeypatch,[98],ack=-1)
    with pytest.raises(RuntimeError,match='will not resend'):r.fast_gripper(True)
    assert calls.count('COMMAND')==1


def test_bad_poll_breaks_consecutive_confirmation(monkeypatch):
    r,_,_,calls,rows=fixture(monkeypatch,[98]+[50]*4+[-1]+[50]*20)
    assert r.fast_gripper(True,contact=True)==50
    assert calls.count('COMMAND')==1
    assert any(row.get('phase')=='AFTER_CLOSE' for row in rows)
    assert calls.count('read')>=9


def test_pi_diagnostic_does_not_advance_or_fail_transfer(station):
    session,arrival=station
    command(session,.5,dict(cmd='PICK_NG',cmdId='pick',arrivalId=arrival))
    rows=[];session.diagnostics=SimpleNamespace(record=lambda event,**fields:rows.append(dict(event=event,**fields)))
    sent=list(session.link.sent);job=session.job
    session.handle_event(dict(event='GRIPPER_FEEDBACK',cmdId='pick',phase='BEFORE_CLOSE',returned='-1',valid=False),.6)
    assert session.job is job and session.link.sent==sent and not session.faulted
    assert rows[-1]['returned']=='-1'
