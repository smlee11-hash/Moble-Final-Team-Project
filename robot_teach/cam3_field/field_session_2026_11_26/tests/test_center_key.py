"""Local C confirmation, stop interlock, and pending transfer isolation."""
from types import SimpleNamespace
import threading

import pytest

from test_r1_field_session import station, event, command
import r1_session


def centers(session):
    return [c for c in session.link.sent if c['action']=='center']


def test_first_c_does_not_move_or_allow_new_pick_and_status_keeps_prompt(station):
    session,arrival=station
    session.request_center()
    assert not centers(session)
    assert 'C again within 10s' in session.message
    event(session,.5,'STATUS')
    assert 'C again within 10s' in session.message
    assert not session.snapshot(.5)['ready']
    command(session,.6,dict(cmd='PICK_NG',cmdId='blocked',arrivalId=arrival))
    assert session.job is None and not centers(session)
    session.request_center()
    assert centers(session)==[dict(action='center',nearCenterConfirmed=True)]
    assert session.maintenance and not session.snapshot(.6)['ready']


def test_expired_c_confirmation_requires_new_confirmation(station,monkeypatch):
    session,_=station;clock=[100.]
    monkeypatch.setattr(r1_session.time,'monotonic',lambda:clock[0])
    session.request_center();clock[0]=111.
    session.request_center()
    assert not centers(session)
    session.request_center()
    assert len(centers(session))==1


def test_r1_stop_between_c_presses_blocks_and_consumes_confirmation(station):
    session,_=station
    session.request_center()
    stop=SimpleNamespace(locked=threading.Event())
    session.stop_control=stop;stop.locked.set()
    with pytest.raises(ValueError,match='stop locked'):session.request_center()
    assert not centers(session) and session.center_confirm_until is None
    stop.locked.clear()
    session.request_center()
    assert not centers(session)


def test_active_manual_command_never_accepts_c(station):
    session,_=station;session.manual={'cmdId':'manual'}
    with pytest.raises(ValueError,match='Manual command'):session.request_center()
    assert not centers(session)


def test_fault_discards_old_confirmation(station):
    session,_=station
    session.request_center();session.fail('camera stopped')
    assert session.center_confirm_until is None and not centers(session)
