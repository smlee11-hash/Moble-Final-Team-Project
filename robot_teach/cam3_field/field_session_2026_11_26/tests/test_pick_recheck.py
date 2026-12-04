import pytest
from robot_teach.cam3_field.r1_link import Station
from test_r1_field_session import station,command,event,messages


def test_arrival_requires_number_but_not_angle():
    reports=[];s=Station(lambda _,body:reports.append(body))
    for now in (0,.16,.32,.5):
        s.observe(now,(10,10),None,False,angle=None,require_number=True)
    assert not reports
    for now in (.6,.76,.92):
        s.observe(now,(10,10),2,False,angle=None,require_number=True)
    assert len(reports)==1 and reports[0]['discNo']==2 and reports[0]['angleDeg'] is None
    assert s.matches(reports[0]['arrivalId'])


@pytest.mark.parametrize('destination',['A1','NG'])
def test_missing_angle_arrives_and_only_ng_picks(station,destination):
    s,_=station
    s.station=Station(s.broker.publish)
    s.records['A'].scene.wafer_alignment=None
    for now in (.5,.66,.82):s.tick(None,now,captured=now)
    arrival=s.station.arrival
    assert arrival and arrival['discNo']==7 and arrival['angleDeg'] is None
    request={'cmd':'PICK_NG' if destination=='NG' else 'PICK_OK',
             'cmdId':'no-angle','arrivalId':arrival['arrivalId']}
    if destination!='NG':request.update(slot=destination,targetAngleDeg=0)
    command(s,.9,request)
    if destination=='NG':
        assert messages(s,'no-angle')==['ACK'] and s.pending_pick is None
        s.tick(None,1,captured=1)
        assert len([c for c in s.link.sent if c['action']=='ng_pick'])==1
    else:
        assert messages(s,'no-angle')==['ACK'] and s.pending_pick
        for now in (1.1,1.3,1.5,1.7,1.91):s.tick(None,now,captured=now)
        assert messages(s,'no-angle')==['ACK','ERR'] and s.pending_pick is None
        assert not any(c['action'] in ('pick','ng_pick') for c in s.link.sent)


@pytest.mark.parametrize('destination',['A1','NG'])
@pytest.mark.parametrize('failure',['wrong_number','stale_frame'])
def test_common_number_and_frame_checks_reject_both_routes(station,destination,failure):
    s,arrival=station
    request={'cmd':'PICK_NG' if destination=='NG' else 'PICK_OK',
             'cmdId':'bad-source','arrivalId':arrival}
    if destination!='NG':request.update(slot=destination,targetAngleDeg=0)
    if failure=='wrong_number':
        s.disc_reader=lambda *_:8
        command(s,.5,request)
        for now in (.7,.9,1.1,1.3,1.51):s.tick(None,now,captured=now)
    else:
        s.broker.commands.put((1,request))
        s.tick(None,1.5,captured=.34)
        for now in (1.7,1.9,2.1,2.3,2.51):s.tick(None,now,captured=.34)
    assert messages(s,'bad-source')[-1]=='ERR'
    assert not any(c['action'] in ('pick','ng_pick') for c in s.link.sent)


def test_old_occupied_recovery_file_survives_restart_and_blocks_new_ng(station,tmp_path):
    from test_r1_field_session import Broker,Link
    from r1_session import R1Session
    from r4_slot_recovery import PendingSlot,RecoveryStore
    original,_=station
    path=tmp_path/'old-a1.json'
    RecoveryStore(path).save(PendingSlot('old-transfer','A1'))
    restarted=R1Session(original.args,original.records,original.ng_data,Broker(),lambda *_:7,
        link_factory=Link,recovery_store=RecoveryStore(path),recovery_pocket_empty=lambda *_:False)
    restarted.arm()
    for now in (0,.01,.17,.34):restarted.tick(None,now,captured=now)
    assert restarted.snapshot(.34)['ready']
    command(restarted,.5,{'cmd':'PICK_NG','cmdId':'new-ng',
                         'arrivalId':restarted.station.arrival['arrivalId']})
    assert messages(restarted,'new-ng')==['ERR']
    assert RecoveryStore(path).load()==PendingSlot('old-transfer','A1')
    assert not any(c['action'] in ('pick','ng_pick') for c in restarted.link.sent)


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
