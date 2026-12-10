import copy
import pytest

from test_r1_field_session import station,command,event,core
from r4_result_history import ResultHistory


def query(session,target,query_id='query'):
    before=copy.deepcopy(session.link.sent)
    job,pending,recovery=session.job,session.pending_pick,session.recovery
    session.command({'cmd':'RESULT?','cmdId':query_id,'targetCmdId':target},.9)
    assert session.link.sent==before
    assert (session.job,session.pending_pick,session.recovery)==(job,pending,recovery)
    return session.broker.messages[-1][1]


def test_unknown_result_is_read_only_and_does_not_cache_query_as_a_transfer(station):
    s,_=station
    assert query(s,'missing')=={'type':'RESULT','cmdId':'query','targetCmdId':'missing',
        'targetStatus':'UNKNOWN','reason':'No recorded result for this transfer ID.'}
    assert not s.replies and not s.results.records


def test_ng_result_tracks_only_confirmed_release_and_clearance(station,tmp_path):
    s,arrival=station;s.results=ResultHistory(tmp_path/'history.json')
    command(s,.5,{'cmd':'PICK_NG','cmdId':'ng','arrivalId':arrival})
    running=query(s,'ng')
    assert running['targetStatus']=='RUNNING' and 'released' not in running and 'clearAux' not in running
    event(s,.6,'AT_PICK_ABOVE');event(s,.7,'NG_RELEASED')
    released=query(s,'ng')
    assert released['released'] is True and 'clearAux' not in released and released['targetStatus']=='RUNNING'
    event(s,.75,'NG_ABOVE_REACHED')
    returning=query(s,'ng')
    assert returning['clearAux'] is True and returning['targetStatus']=='RUNNING'
    assert s.snapshot(.75)['busy'] and s.snapshot(.75)['activeCmdId']=='ng'
    event(s,.8,'AT_CENTER')
    done=query(s,'ng',query_id='ng')  # A query ID must never overwrite its target's cache.
    assert done=={'type':'RESULT','cmdId':'ng','targetCmdId':'ng','targetStatus':'DONE','released':True,'clearAux':True}
    assert s.replies['ng']['status']=='DONE'
    s.results=ResultHistory(tmp_path/'history.json')
    assert query(s,'ng')['targetStatus']=='DONE'


def test_pallet_result_keeps_actual_slot_and_unknown_angle(station):
    s,arrival=station
    command(s,.5,{'cmd':'PICK_OK','cmdId':'ok','arrivalId':arrival,'slot':'A1','targetAngleDeg':0})
    event(s,10,'AT_PICK_ABOVE');s.tick(None,10.2)
    s.records['A'].scene.slot_states=(core.OCCUPIED,core.EMPTY,core.EMPTY,core.EMPTY)
    event(s,20,'AT_CENTER')
    assert 'slotVerification' not in query(s,'ok')
    s.tick(None,20.1)
    result=query(s,'ok')
    assert result['targetStatus']=='DONE'
    assert result['slotVerification']=={'slot':'A1','state':'OCCUPIED','angleResult':'UNKNOWN'}


def test_failed_transfer_query_works_during_hold(station):
    s,arrival=station
    command(s,.5,{'cmd':'PICK_NG','cmdId':'failed','arrivalId':arrival})
    s.fail('test fault')
    result=query(s,'failed')
    assert result['targetStatus']=='ERR' and result['reason']=='test fault'
    assert s.faulted


def test_query_does_not_replace_pending_pick(station):
    s,arrival=station;s.disc_reader=lambda *_:None
    command(s,.5,{'cmd':'PICK_NG','cmdId':'pending','arrivalId':arrival})
    assert s.pending_pick
    assert query(s,'pending')['targetStatus']=='RUNNING'


@pytest.mark.parametrize('target',[None,'',True,123,'x'*257])
def test_invalid_query_is_not_saved_as_transfer(station,target):
    s,_=station
    assert query(s,target)['status']=='ERR'
    assert not s.results.records and not s.replies


def test_restart_keeps_final_facts_but_never_assumes_old_running_work_is_still_running(station,tmp_path):
    s,arrival=station;path=tmp_path/'results.json'
    history=ResultHistory(path);history.begin('old-running')
    history.begin('old-done');history.update('old-done',targetStatus='DONE',released=True,clearAux=True)
    s.results=ResultHistory(path)
    assert query(s,'old-running')['targetStatus']=='UNKNOWN'
    assert query(s,'old-done')['clearAux'] is True
    before=list(s.link.sent)
    s.command({'cmd':'PICK_NG','cmdId':'old-done','arrivalId':arrival},.5)
    assert s.broker.messages[-1][1]['status']=='ERR' and s.link.sent==before
    assert query(s,'old-done')['targetStatus']=='DONE'


def test_initial_result_save_failure_never_acknowledges_or_moves(station,tmp_path,monkeypatch):
    s,arrival=station;s.results=ResultHistory(tmp_path/'results.json')
    def broken():raise OSError('disk unavailable')
    monkeypatch.setattr(s.results,'_save',broken)
    command(s,.5,{'cmd':'PICK_NG','cmdId':'disk','arrivalId':arrival})
    assert not any(c['action']=='ng_pick' for c in s.link.sent)
    assert not any(b.get('status')=='ACK' and b.get('cmdId')=='disk' for _,b in s.broker.messages)
    assert query(s,'disk')['targetStatus']=='UNKNOWN'


def test_result_save_failure_after_motion_returns_unknown_not_false_done(station,tmp_path,monkeypatch):
    s,arrival=station;s.results=ResultHistory(tmp_path/'results.json')
    command(s,.5,{'cmd':'PICK_NG','cmdId':'disk-late','arrivalId':arrival})
    def broken():raise OSError('disk unavailable')
    monkeypatch.setattr(s.results,'_save',broken)
    event(s,.6,'AT_PICK_ABOVE');event(s,.7,'NG_RELEASED');event(s,.75,'NG_ABOVE_REACHED');event(s,.8,'AT_CENTER')
    assert query(s,'disk-late')['targetStatus']=='UNKNOWN'
    assert ResultHistory(tmp_path/'results.json').query('disk-late')['targetStatus']=='UNKNOWN'


def test_recovery_empty_is_recorded_without_inventing_completion(station):
    from r4_slot_recovery import PendingSlot
    s,_=station
    s.verified(PendingSlot('old','A1'),core.EMPTY)
    result=query(s,'old')
    assert result['targetStatus']=='UNKNOWN'
    assert result['slotVerification']=={'slot':'A1','state':'EMPTY','angleResult':'UNKNOWN'}
