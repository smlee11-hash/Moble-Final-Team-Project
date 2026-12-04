import pytest
from robot_teach.cam3_field.r1_link import Station
from test_r1_field_session import station,command,event,messages


@pytest.mark.parametrize('missing',['number','angle'])
def test_arrival_requires_latest_number_and_angle_and_matches_its_own_gate(missing):
    reports=[];s=Station(lambda _,body:reports.append(body))
    for now in (0,.16,.32,.5,1.1,1.2):
        s.observe(now,(10,10),None if missing=='number' else 2,False,
                  angle=None if missing=='angle' else 20,require_alignment=True)
    assert not reports
    for now in (1.3,1.46,1.62):s.observe(now,(10,10),2,False,angle=20,require_alignment=True)
    assert len(reports)==1 and reports[0]['discNo']==2 and reports[0]['angleDeg']==20
    assert s.matches(reports[0]['arrivalId'])


@pytest.mark.parametrize('destination',['A1','NG'])
def test_recheck_fresh_success_within_one_second_moves_once(station,destination):
    s,arrival=station
    s.disc_reader=lambda *_:None
    request={'cmd':'PICK_NG' if destination=='NG' else 'PICK_OK','cmdId':'wait','arrivalId':arrival}
    if destination!='NG':request.update(slot=destination,targetAngleDeg=0)
    command(s,.5,request)
    assert messages(s,'wait')==['ACK'] and s.pending_pick
    assert not any(c['action'] in ('pick','ng_pick') for c in s.link.sent)
    assert s.snapshot(.5)['busy'] and s.snapshot(.5)['activeCmdId']=='wait'
    command(s,.55,dict(request,ts='new-transport-timestamp'))  # Same work; never a duplicate pickup.
    command(s,.6,{'cmd':'STATE?','cmdId':'poll'})
    assert any(b.get('cmdId')=='poll' and b['healthy'] for _,b in s.broker.messages)
    s.disc_reader=lambda *_:7
    s.tick(None,.8,captured=.8)
    assert s.pending_pick is None and s.job is not None
    s.tick(None,.9,captured=.9)
    assert len([c for c in s.link.sent if c['action'] in ('pick','ng_pick')])==1


def test_recheck_rejects_timeout_without_robot_motion_and_replay(station):
    s,arrival=station;s.disc_reader=lambda *_:None
    request={'cmd':'PICK_OK','cmdId':'timeout','arrivalId':arrival,'slot':'A1','targetAngleDeg':0}
    command(s,.5,request)
    s.tick(None,1.5,captured=1.5)
    assert messages(s,'timeout')==['ACK','ERR'] and s.pending_pick is None
    assert not any(c['action']=='pick' for c in s.link.sent)
    s.disc_reader=lambda *_:7;command(s,1.6,request)
    assert messages(s,'timeout')==['ACK','ERR','ERR']
    assert not any(c['action']=='pick' for c in s.link.sent)


def test_recheck_rejects_stale_frame_and_wrong_number_and_blocks_local_keys(station):
    s,arrival=station;s.disc_reader=lambda *_:None
    request={'cmd':'PICK_OK','cmdId':'guard','arrivalId':arrival,'slot':'A1','targetAngleDeg':0}
    command(s,.5,request)
    with pytest.raises(ValueError):s.request_center()
    with pytest.raises(ValueError):s.resume()
    with pytest.raises(ValueError):s.set_early_station_empty(True,.6)
    command(s,.6,dict(request,cmdId='different-request',slot='B1'))  # New work cannot replace pending work.
    assert s.pending_pick.body['slot']=='A1'
    s.disc_reader=lambda *_:7
    s.tick(None,.7,captured=.5)
    assert s.pending_pick and not any(c['action']=='pick' for c in s.link.sent)
    s.disc_reader=lambda *_:8;s.tick(None,.8,captured=.8)
    assert s.pending_pick
    s.tick(None,1.5,captured=1.5)
    assert not any(c['action']=='pick' for c in s.link.sent)


def test_recheck_connection_change_cancels_without_motion(station):
    s,arrival=station;s.disc_reader=lambda *_:None
    command(s,.5,{'cmd':'PICK_NG','cmdId':'disconnect','arrivalId':arrival})
    s.broker.generation+=1
    s.tick(None,.6)
    assert s.faulted and s.pending_pick is None
    assert messages(s,'disconnect')==['ACK','ERR']
    assert not any(c['action']=='ng_pick' for c in s.link.sent)


def test_recheck_durable_save_failure_reports_err_without_ack_or_motion(station,tmp_path,monkeypatch):
    from r4_slot_recovery import RecoveryStore
    s,arrival=station;s.disc_reader=lambda *_:None
    store=RecoveryStore(tmp_path/'precheck.json');s.recovery_store=store
    def broken(_):raise OSError('cannot persist')
    monkeypatch.setattr(store,'save',broken)
    command(s,.5,{'cmd':'PICK_OK','cmdId':'disk','arrivalId':arrival,'slot':'A1','targetAngleDeg':0})
    assert messages(s,'disk')==['ERR'] and s.pending_pick is None and s.faulted
    assert not any(c['action']=='pick' for c in s.link.sent)


def test_pending_pick_is_cancelled_even_if_pi_stop_pipe_is_broken(station,monkeypatch):
    s,arrival=station;s.disc_reader=lambda *_:None
    command(s,.5,{'cmd':'PICK_NG','cmdId':'broken-pipe','arrivalId':arrival})
    def broken_stop():raise OSError('Pi pipe closed')
    monkeypatch.setattr(s.link,'stop',broken_stop)
    s.fail('camera failure')
    assert s.faulted and s.pending_pick is None
    assert messages(s,'broken-pipe')==['ACK','ERR']
    assert not any(c['action']=='ng_pick' for c in s.link.sent)


def test_conflicting_same_id_cancels_pending_before_any_pick(station):
    s,arrival=station;s.disc_reader=lambda *_:None
    request={'cmd':'PICK_OK','cmdId':'collision','arrivalId':arrival,'slot':'A1','targetAngleDeg':0}
    command(s,.5,request);command(s,.6,dict(request,slot='B1'))
    assert s.pending_pick is None and messages(s,'collision')==['ACK','ERR']
    s.disc_reader=lambda *_:7;s.tick(None,.8,captured=.8)
    assert not any(c['action']=='pick' for c in s.link.sent)
