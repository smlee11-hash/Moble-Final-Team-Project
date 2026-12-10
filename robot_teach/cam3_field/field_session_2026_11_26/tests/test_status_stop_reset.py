"""Stop/reset status responses must not leave an obsolete query pending."""
import io
import json
import queue
import threading
from types import SimpleNamespace
import pytest
from test_r1_field_session import station,core


def test_reset_discards_pre_reset_query_and_requires_new_status(station):
    s,_=station
    while not s.link.inbox.empty():s.link.inbox.get_nowait()
    s.status_pending=True;s.last_query=0.;s.standby=False
    s.handle_event(dict(event='STOP_RESET_DONE',stopId='one',stopped=True,stopLocked=False),11.9)
    assert not s.status_pending and not s.standby
    before=len(s.link.sent)
    s.tick(None,12.1)
    assert not s.faulted
    assert s.link.sent[before:]==[{'action':'status'}]
    assert not s.snapshot(12.1)['ready']
    s.tick(None,12.2)
    assert not s.faulted and s.standby and not s.status_pending
    assert s.snapshot(12.2)['ready']


def test_stop_locked_uses_stop_feedback_without_idle_query_timeout(station):
    s,_=station
    while not s.link.inbox.empty():s.link.inbox.get_nowait()
    gate=threading.Event();gate.set()
    s.stop_control=SimpleNamespace(locked=gate,snapshot=lambda:dict(stopped=True,stopLocked=True))
    s.status_pending=True;s.last_query=0.
    before=list(s.link.sent)
    s.tick(None,20.)
    assert not s.faulted and s.link.sent==before and not s.snapshot(20.)['ready']
    with pytest.raises(ValueError,match='stop locked'):s.request_center()


def test_unanswered_post_reset_status_still_holds_after_existing_timeout(station):
    s,_=station
    while not s.link.inbox.empty():s.link.inbox.get_nowait()
    sent=[];s.link.send=sent.append
    s.handle_event(dict(event='STOP_RESET_DONE',stopId='one',stopped=True,stopLocked=False),1.)
    s.tick(None,1.1)
    assert sent==[{'action':'status'}] and not s.faulted
    s.tick(None,13.2)
    assert s.faulted and 'Pi status reply timed out' in s.message
    assert not any(c['action'] in ('center','pick','ng_pick','manual') for c in sent)


def test_pi_stop_status_query_gets_response_before_reset(monkeypatch):
    monkeypatch.setattr(core.time,'sleep',lambda _:None)
    cancel=threading.Event();cancel.software_stop='one';cancel.set()
    calls=[]
    sdk=SimpleNamespace(stop=lambda:calls.append('stop') or 1,
        clear_queue=lambda:calls.append('clear') or 1,is_moving=lambda:0,is_all_servo_enable=lambda:1)
    robot=SimpleNamespace(robot=sdk,engaged=True)
    inbox=queue.Queue()
    inbox.put(dict(action='status'))
    inbox.put(dict(action='software_stop_reset',stopId='one'))
    output=io.StringIO()
    assert core.software_stop_loop(robot,inbox,cancel,output)
    rows=[json.loads(s) for s in output.getvalue().splitlines()]
    statuses=[r for r in rows if r['event']=='STATUS']
    assert len(statuses)==2 and all(r['stopLocked'] and not r['atStandby'] for r in statuses)
    assert rows[-1]['event']=='STOP_RESET_DONE' and calls==['stop','clear','clear']
