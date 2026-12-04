import json
from pathlib import Path
import sys

import pytest

sys.path.insert(0,str(Path(__file__).resolve().parents[1]/'runtime'))
from r4_session_trace import SessionTrace
from test_r1_field_session import station,command,messages


def test_trace_is_local_bounded_and_failure_does_not_escape(tmp_path):
    trace=SessionTrace(tmp_path/'trace.jsonl',max_bytes=400)
    assert trace.record('STATE_REPLY',healthy=True,cmdId='poll')
    assert not trace.record('TOO_LARGE',detail='x'*1000)
    assert not trace.record('IGNORED')
    trace.close()
    rows=[json.loads(x) for x in trace.path.read_text(encoding='utf-8').splitlines()]
    assert [r['event'] for r in rows]==['STATE_REPLY']
    assert 'ts' in rows[0] and trace.path.stat().st_size<=400


def test_phase_keeps_exception_type_and_does_not_hide_it(tmp_path):
    trace=SessionTrace(tmp_path/'error.jsonl')
    with pytest.raises(RuntimeError,match='camera failure'):
        with trace.phase('CAMERA'):raise RuntimeError('camera failure')
    trace.close()
    rows=[json.loads(x) for x in trace.path.read_text(encoding='utf-8').splitlines()]
    assert rows[0]['event']=='PHASE_ERROR'
    assert rows[0]['errorType']=='RuntimeError' and rows[-1]['event']=='SESSION_CLOSED'


def test_r408_transient_unknown_number_is_rejected_before_motion_and_diagnosed(station,tmp_path):
    session,arrival=station;trace=SessionTrace(tmp_path/'number.jsonl');session.diagnostics=trace
    # Arrival remains known, but the very latest frame could not decode it.
    session.disc_reader=lambda *_:None
    command(session,.5,{'cmd':'PICK_OK','cmdId':'unknown-latest','arrivalId':arrival,'slot':'A1','targetAngleDeg':0})
    assert messages(session,'unknown-latest')==['ACK']
    assert not any(c['action']=='pick' for c in session.link.sent)
    command(session,.6,{'cmd':'STATE?','cmdId':'r1-poll'})
    session.tick(None,1.5)
    assert messages(session,'unknown-latest')==['ACK','ERR']
    trace.close()
    rows=[json.loads(x) for x in trace.path.read_text(encoding='utf-8').splitlines()]
    check=next(r for r in rows if r['event']=='PICK_IDENTITY_CHECK')
    assert check['arrival']['discNo']==7 and check['latestNumbers'][-1] is None
    assert check['pickupVisible'] and not check['identityMatches']
    assert any(r['event']=='PICK_RECHECK_REJECTED' for r in rows)
    assert any(r['event']=='STATE_REPLY' and r['healthy'] for r in rows)
