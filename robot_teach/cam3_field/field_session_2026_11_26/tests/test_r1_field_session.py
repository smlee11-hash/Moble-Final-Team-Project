"""Exercise R1 against the final runtime with an in-memory broker and Pi link."""
from collections import deque
from pathlib import Path
import queue
import sys
from types import SimpleNamespace

import pytest

from robot_teach.cam3_field import r1_trial

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "runtime"))
import r4_auto_cycle_pallet as core
from r4_pallets_ab import load_alignment_marks, load_records, paint, read_json
from r1_session import R1Session
from r4_slot_recovery import PendingSlot, PocketEmptyCheck, RecoveryStore, pocket_quad


class Broker:
    def __init__(self):
        self.commands = queue.Queue()
        self.generation = 1
        self.connected = True
        self.messages = []

    def publish(self, topic, body):
        self.messages.append((topic, body))


class Link:
    def __init__(self, _args, profile, checks, line_routes):
        self.inbox = queue.Queue()
        self.sent = []
        self.stopped = False
        self.field = core.Field(profile)
        assert self.field.certified(checks)
        self.routes = line_routes

    def send(self, command):
        self.sent.append(command)
        if command["action"] == "status":
            self.inbox.put({"event": "STATUS", "atStandby": True})

    def stop(self):
        self.stopped = True

    def close(self):
        self.stop()


@pytest.fixture
def station(monkeypatch):
    args = r1_trial.parser().parse_args(["--field-session"])
    r1_trial.field_session_checks(args)
    folder, _, records = load_records(args)
    alignment = {"notchAngleDeg": 20, "cameraAxes": [[1, 0], [0, 1]]}
    for record in records.values():
        record.scene = SimpleNamespace(
            pick_center=(300, 947), pick_cleared=False, pallet_visible=True,
            slot_states=(core.EMPTY,) * 4, pallet_offsets=[[21, -16]] * 4,
            wafer_alignment=alignment, wafer_alignment_enabled=True,
        )
        record.vision.history = deque(["old frame"])
    monkeypatch.setattr(core, "find_wafer", lambda *_: ((300, 947), object()))
    for record in records.values():
        monkeypatch.setattr(record.vision, "adjust", lambda frame: frame)
    broker = Broker()
    session = R1Session(args, records, read_json(folder / "r4_ng_conveyor_teaching.json"),
                        broker, lambda *_: 7, link_factory=Link)
    session.arm()
    for now in (0.0, 0.01, 0.17, 0.34):
        session.tick(None, now)
    arrival = session.station.arrival
    assert arrival["discNo"] == 7 and not any(cmd["action"] == "pick" for cmd in session.link.sent)
    return session, arrival["arrivalId"]


def command(session, now, body):
    session.broker.commands.put((session.broker.generation, body))
    session.tick(None, now)


def event(session, now, name):
    body={"event":name}
    if session.job is not None and session.job.slot is None and name in ('NG_RELEASED','NG_ABOVE_REACHED','AT_CENTER'):
        body['cmdId']=session.job.cmd_id
    session.link.inbox.put(body)
    session.tick(None, now)


def messages(session, cmd_id):
    return [body.get("status") or body["type"] for _, body in session.broker.messages
            if body.get("cmdId") == cmd_id]


@pytest.mark.parametrize("slot", [dock + slot for dock in ("A", "B") for slot in core.SLOTS])
def test_exact_pocket_final_offset_wrist_and_fresh_result(station, slot):
    session, arrival_id = station
    move = {"cmdId": "place", "cmd": "PICK_OK", "arrivalId": arrival_id,
            "slot": slot, "targetAngleDeg": 0}
    command(session, 0.5, move)
    command(session, 0.55, move)
    picks = [cmd for cmd in session.link.sent if cmd["action"] == "pick"]
    assert len(picks) == 1
    assert picks[0]["lineDock"] == slot[0] and picks[0]["plannedSlot"] == slot[1]
    assert picks[0]["plannedOffset"] == [21, -16]
    assert picks[0]["waferAlignment"]["notchAngleDeg"] == 20
    dock = session.records[slot[0]]
    assert not dock.scene.pick_cleared  # The raised gripper occludes the pickup station.
    event(session, 10.0, "AT_PICK_ABOVE")
    assert not any(cmd["action"] == "place" for cmd in session.link.sent)
    assert not dock.vision.history
    states = list(dock.scene.slot_states)
    states[int(slot[1])-1] = core.UNKNOWN
    dock.scene.slot_states = tuple(states)
    session.tick(None, 10.1)
    assert not any(cmd["action"] == "place" for cmd in session.link.sent)
    states[int(slot[1])-1] = core.EMPTY
    dock.scene.slot_states = tuple(states)
    session.tick(None, 10.2)
    assert session.link.sent[-1] == {"action": "place", "slot": slot[1], "offset": [21, -16]}
    states[int(slot[1])-1] = core.OCCUPIED
    dock.scene.slot_states = tuple(states)
    session.broker.commands.put((1, {"cmd": "STATE?", "cmdId": "question"}))
    event(session, 20, "AT_CENTER")
    assert messages(session, "place") == ["ACK", "ACK", "DONE"]
    session.tick(None, 20.1)
    assert messages(session, "place")[-1] == "SLOT_VERIFIED"
    result = next(body for _, body in session.broker.messages if body.get("type") == "SLOT_VERIFIED")
    assert (result["slot"], result["state"], result["angleResult"]) == (slot, "OCCUPIED", "UNKNOWN")


def test_ng_uses_taught_route_and_waits_for_confirmed_center(station):
    session, arrival_id = station
    assert session.link.routes["NG"] == session.ng_data["poses"]
    command(session, 0.5, {"cmdId": "reject", "cmd": "PICK_NG", "arrivalId": arrival_id})
    assert session.link.sent[-1]["action"] == "ng_pick"
    event(session, 8.0, "AT_PICK_ABOVE")
    assert messages(session, "reject") == ["ACK"]
    session.records["A"].scene.pick_cleared = True
    session.tick(None, 8.1)
    assert session.link.sent[-1] == {"action": "ng_place", "cmdId":"reject"}
    event(session, 14.0, "NG_RELEASED")
    assert messages(session, "reject") == ["ACK", "RELEASED"]
    event(session, 15.0, 'NG_ABOVE_REACHED')
    assert messages(session, 'reject')==['ACK','RELEASED','CLEAR_AUX']
    assert session.job is not None and session.snapshot(15.)['busy']
    event(session, 18.0, "AT_CENTER")
    assert messages(session, "reject") == ["ACK", "RELEASED", "CLEAR_AUX", "DONE"]


def test_ng_transfers_while_pickup_is_occluded_without_false_empty_or_done(station):
    session, arrival_id = station
    command(session, 0.5, {"cmd": "PICK_NG", "cmdId": "blocked", "arrivalId": arrival_id})
    assert messages(session, "blocked") == ["ACK"]

    event(session, 8.0, "AT_PICK_ABOVE")
    assert not session.records['A'].scene.pick_cleared
    assert session.link.sent[-1]=={'action':'ng_place','cmdId':'blocked'}
    session.tick(None, 12.99)
    assert not session.link.stopped
    assert messages(session, "blocked") == ["ACK"]
    session.tick(None, 13.01)
    assert not session.link.stopped
    assert messages(session,'blocked')==['ACK']
    assert len([c for c in session.link.sent if c['action']=='ng_place'])==1
    assert not any(b.get('type')=='STATION_EMPTY' for _,b in session.broker.messages)
    event(session,14.,'NG_RELEASED')
    assert messages(session,'blocked')==['ACK','RELEASED']
    event(session,15.,'NG_ABOVE_REACHED')
    event(session,18.,'AT_CENTER')
    assert messages(session,'blocked')==['ACK','RELEASED','CLEAR_AUX','DONE']


def test_latest_teaching_is_the_default_and_paths_are_logged(capsys):
    args=r1_trial.parser().parse_args(['--field-session'])
    r1_trial.field_session_checks(args)
    _,_,records=load_records(args)
    output=capsys.readouterr().out
    assert '12-01-12' in output and 'R1_TEACHING: A' in output and 'R1_TEACHING: B' in output
    assert args.camera==0
    for dock,record in records.items():
        assert '12-01-12' in str(record.profile_path)
        assert record.field.pick_joints==[113.2,-2.02,-105.73,20.21,3.51,62.66]
        assert record.field.above==[115.66,-2.9,-64.51,-22.06,2.1,64.68]
        assert record.field.pallet_limit==30
        assert record.field.certified(record.checks)
        assert record.offset_baseline.shape==(4,2)
        changed=dict(record.field.data,pickJoints=[0]*6)
        assert not core.Field(changed).certified(record.checks)


def test_center_recovery_keeps_reservation_and_never_reports_transfer_done(station,tmp_path):
    session,_=station
    store=RecoveryStore(tmp_path/'pending.json')
    pending=PendingSlot('old-failed','A2')
    store.save(pending);session.recovery_store=store;session.set_recovery(pending)
    session.request_center()
    assert session.link.sent[-1]=={'action':'center','allow_unrecognized':True}
    with pytest.raises(ValueError,match='active transfer'):session.request_center()
    assert not session.snapshot(.5)['ready']
    event(session,.6,'CENTER_RECOVERED')
    assert not session.maintenance
    assert store.load()==pending
    assert not messages(session,'old-failed')


def test_rearm_preserves_duplicate_reply_and_failed_request(station,tmp_path):
    session,_=station
    session.reply('completed','DONE')
    store=RecoveryStore(tmp_path/'pending.json')
    pending=PendingSlot('failed','B3');store.save(pending)
    session.recovery_store=store;session.set_recovery(pending)
    old=session.link
    session.faulted=True
    session.resume()
    assert old.stopped and session.link is not old
    assert session.replies['completed']['status']=='DONE'
    assert session.recovery==pending and store.load()==pending
    assert not any(c['action'] in ('pick','ng_pick') for c in session.link.sent)
    command(session,1.,{'cmdId':'completed','cmd':'PICK_OK','slot':'A1'})
    assert messages(session,'completed')[-1]=='DONE'
    assert not any(c['action']=='pick' for c in session.link.sent)


def test_local_keys_cannot_interrupt_an_active_r1_transfer(station):
    session,arrival=station
    command(session,.5,{'cmd':'PICK_NG','cmdId':'busy','arrivalId':arrival})
    with pytest.raises(ValueError,match='active transfer'):session.request_center()
    with pytest.raises(ValueError,match='active transfer'):session.resume()


def test_r1_alignment_marks_keep_hole_centers_and_raw_frame_visible(tmp_path):
    import cv2
    import numpy as np

    args = r1_trial.parser().parse_args(["--field-session"])
    r1_trial.field_session_checks(args)
    _, (width, height), records = load_records(args)
    points = load_alignment_marks(tmp_path, (width, height))
    assert points == [[992, 828], [1075, 835]]
    raw = np.zeros((height, width, 3), dtype=np.uint8)
    marked = paint(cv2, raw, records, "A", "Ready", "R1", points)
    assert not raw.any()
    for x, y in points:
        x, y = round(x / 2), round(y / 2)
        assert tuple(marked[y, x]) == (0, 0, 0)
        assert tuple(marked[y, x+8]) == (0, 225, 255)


def test_guard_rejects_stale_arrival_large_offset_or_occupied_slot(station):
    session, arrival_id = station
    request = {"cmd": "PICK_OK", "slot": "B1", "targetAngleDeg": 0}
    command(session, 0.4, dict(request, cmdId="stale", arrivalId="wrong"))
    scene = session.records["B"].scene
    scene.pallet_offsets = [[30.1, 0]] * 4
    command(session, 0.45, dict(request, cmdId="offset", arrivalId=arrival_id))
    scene.pallet_offsets = [[0, 0]] * 4
    scene.slot_states = (core.OCCUPIED,) + (core.EMPTY,) * 3
    command(session, 0.5, dict(request, cmdId="occupied", arrivalId=arrival_id))
    assert all(messages(session, cmd_id) == ["ERR"] for cmd_id in ("stale", "offset", "occupied"))
    assert not any(cmd["action"] == "pick" for cmd in session.link.sent)


def test_failed_pick_reports_same_slot_only_after_restart_and_fresh_empty_view(station, tmp_path):
    session, arrival_id = station
    store = RecoveryStore(tmp_path / "recovery.json")
    session.recovery_store = store
    request = {"cmd": "PICK_OK", "cmdId": "actual-failed-pick", "arrivalId": arrival_id,
               "slot": "B2", "targetAngleDeg": 0}
    command(session, .5, request)
    assert store.load() == PendingSlot("actual-failed-pick", "B2")
    session.link.inbox.put({"event": "FAULT", "detail": "Correction requires a different arm configuration."})
    session.tick(None, .6)
    assert messages(session, "actual-failed-pick") == ["ACK", "ERR"]
    assert session.link.stopped
    assert session.recovery == store.load()

    seen = []
    broker = Broker()
    recovered = R1Session(session.args, session.records, session.ng_data, broker, lambda *_: None,
                          link_factory=Link, recovery_store=store,
                          recovery_pocket_empty=lambda frame, record, index: (
                              seen.append((record.name, index)) or frame == "empty"))
    recovered.records["A"].scene.pick_center = None
    recovered.records["A"].scene.pick_cleared = True
    recovered.tick("empty", 0)
    assert not seen
    recovered.arm()
    for now, frame in ((.01, "occluded"), (.1, "occluded"), (.2, "empty"), (.3, "empty")):
        recovered.tick(frame, now)
    assert all(pair == ("B", 1) for pair in seen)
    assert messages(recovered, "actual-failed-pick") == []
    recovered.tick("empty", .4)
    state = [body for _, body in broker.messages if body.get("type") == "SLOT_VERIFIED"]
    assert state == [{"type": "SLOT_VERIFIED", "cmdId": "actual-failed-pick", "slot": "B2",
                      "state": "EMPTY", "angleResult": "UNKNOWN"}]
    assert any(body.get("type") == "STATION_EMPTY" for _, body in broker.messages)
    assert recovered.snapshot(.4)["atStandby"] and recovered.snapshot(.4)["gripperEmpty"]
    assert store.load().empty_seen
    recovered.tick("occluded", .45)
    assert [b['state'] for _,b in broker.messages if b.get('type')=='SLOT_VERIFIED']==['EMPTY']
    for now in (1.,2.1,4.2,6.3):
        event(recovered,now,'HEALTH')
        recovered.tick('empty' if now>2 else 'occluded',now+.01)
    assert [b['state'] for _,b in broker.messages if b.get('type')=='SLOT_VERIFIED']==['EMPTY']
    command(recovered, .5, request)
    assert messages(recovered, "actual-failed-pick")[-1] == "ERR"
    assert all(sent["action"] == "status" for sent in recovered.link.sent)


def test_successful_pick_removes_the_restart_record(station, tmp_path):
    session, arrival_id = station
    store = RecoveryStore(tmp_path / "recovery.json")
    session.recovery_store = store
    command(session, .5, {"cmd": "PICK_OK", "cmdId": "normal", "arrivalId": arrival_id,
                          "slot": "A1", "targetAngleDeg": 0})
    assert store.load() == PendingSlot("normal", "A1")
    event(session, 1, "AT_PICK_ABOVE")
    session.tick(None, 1.1)
    event(session, 2, "AT_CENTER")
    session.records["A"].scene.slot_states = (core.OCCUPIED,) + (core.EMPTY,) * 3
    session.tick(None, 2.1)
    assert store.load() is None
    assert messages(session, "normal") == ["ACK", "DONE", "SLOT_VERIFIED"]


def test_rejected_numbered_request_is_kept_and_disk_failure_does_not_move(station, tmp_path, monkeypatch):
    session, arrival_id = station
    store = RecoveryStore(tmp_path / "recovery.json")
    session.recovery_store = store
    request = {"cmd": "PICK_OK", "cmdId": "before-ack", "arrivalId": arrival_id,
               "slot": "A1", "targetAngleDeg": 0}
    session.records["A"].scene.wafer_alignment = None
    command(session, .5, request)
    assert messages(session, "before-ack") == ["ACK"]
    event(session,1.5,"HEALTH")
    assert messages(session,"before-ack")==["ACK","ERR"]
    assert store.load() == PendingSlot("before-ack", "A1")
    session.set_recovery(None)
    session.records["A"].scene.wafer_alignment = {"notchAngleDeg": 0}

    def unwritable(_):
        raise OSError("disk unavailable")

    monkeypatch.setattr(store, "save", unwritable)
    command(session, 1.6, dict(request, cmdId="not-started"))
    assert messages(session, "not-started") == ["ERR"]
    assert session.faulted and all(sent["action"] == "status" for sent in session.link.sent)


def test_whole_pocket_rejects_obstruction_at_rim_even_if_center_reports_empty():
    import cv2
    import numpy as np

    args = r1_trial.parser().parse_args(["--field-session"])
    r1_trial.field_session_checks(args)
    folder, (width, height), records = load_records(args)
    checker = PocketEmptyCheck(folder, (width, height), records)
    record = records["A"]
    centers, patches = checker.references["A"]
    patch = patches[0]
    last = patch.shape[0] - 1
    corners = np.float32(((0, 0), (last, 0), (last, last), (0, last)))
    placement = cv2.getPerspectiveTransform(corners, pocket_quad(centers, 0))
    track = SimpleNamespace(corners=4, points=lambda points: points)
    record.scene = SimpleNamespace(pallet_visible=True, pallet_motion=track,
                                   pallet_offsets=[[0,0]] * 4, slot_states=(core.EMPTY,) * 4)
    empty = cv2.warpPerspective(patch, placement, (width, height))
    assert checker(empty, record, 0)
    obscured = patch.copy()
    cv2.circle(obscured, (14, 44), 12, (25, 45, 70), -1)
    assert not checker(cv2.warpPerspective(obscured, placement, (width, height)), record, 0)
    track.points = lambda points: points - (0, 250)
    assert not checker(empty, record, 0)


def test_reconnect_after_ng_release_holds_without_clear(station):
    session, arrival_id = station
    command(session, 0.5, {"cmdId": "reject", "cmd": "PICK_NG", "arrivalId": arrival_id})
    event(session, 3.0, "AT_PICK_ABOVE")
    session.records["A"].scene.pick_cleared = True
    session.tick(None, 3.1)
    event(session, 4.0, "NG_RELEASED")
    session.broker.generation += 1
    session.link.inbox.put({"event": "AT_CENTER"})
    session.tick(None, 5.0)
    assert session.link.stopped
    assert messages(session, "reject") == ["ACK", "RELEASED", "ERR"]


def test_pi_uses_one_serial_worker_for_saved_b_and_ng(station, monkeypatch, tmp_path, capsys):
    session, _ = station
    link = session.link
    history = []

    class Robot:
        def __init__(self, field, _cancel, _heartbeat, serial_device, _progress):
            history.append(("open", serial_device))
            self.field = field
            self.helper = SimpleNamespace(validate_pose=lambda _: None)

        def at_line_standby(self):
            return True

        def shifted_joints(self, seed, _offset):
            return seed

        def aligned_wrist(self, _seed, alignment):
            history.append(("notch", alignment["notchAngleDeg"]))

        def pick(self, pixel, dry=False):
            history.append(("pick", self.field.data.get("palletName", "A"), pixel))

        def place(self, slot, _dry, offset):
            history.append(("place", self.field.slots[slot][1], offset))

        def place_ng(self, above, drop, released, cleared):
            history.append(("ng", above, drop))
            released()
            cleared()

        def stop(self):
            return True

    a = session.records["A"]
    commands = [
        {"action": "init", "profile": a.field.data, "checks": a.checks, "dry": False,
         "lineRoutes": link.routes},
        {"action": "status"},
        {"action": "pick", "cmdId":"pallet-test", "pixel": [300, 947], "lineDock": "B", "plannedSlot": "4",
         "plannedOffset": [15, 20], "waferAlignment": {"notchAngleDeg": 20}},
        {"action": "place", "slot": "4", "offset": [18, 21]},
        {"action": "ng_pick", "cmdId":"ng-test", "pixel": [300, 947]},
        {"action": "ng_place", "cmdId":"ng-test"},
        None,
    ]
    def load_commands(inbox, *_):
        for cmd in commands:
            inbox.put(cmd)

    monkeypatch.chdir(tmp_path)
    monkeypatch.setitem(sys.modules, "fcntl", SimpleNamespace(LOCK_EX=1, LOCK_NB=2, flock=lambda *_: None))
    monkeypatch.setattr(core.signal, "signal", lambda *_: None)
    monkeypatch.setattr(core, "read_commands", load_commands)
    monkeypatch.setattr(core, "PiRobot", Robot)
    core.pi_worker("/dev/test-serial")
    b4 = session.records["B"].field.slots["4"][1]
    ng = session.ng_data["poses"]
    assert history == [
        ("open", "/dev/test-serial"), ("notch", 20), ("notch", 20),
        ("pick", "B", [300, 947]), ("place", b4, [18, 21]),
        ("pick", "A", [300, 947]), ("ng", ng["ABOVE"], ng["PLACE"]),
    ]
    emitted=[core.json.loads(row) for row in capsys.readouterr().out.splitlines()]
    assert [row['cmdId'] for row in emitted if row['event']=='AT_PICK_ABOVE']==['pallet-test','ng-test']
    assert [row["event"] for row in emitted] == [
        "READY", "STATUS", "AT_PICK_ABOVE", "AT_CENTER", "AT_PICK_ABOVE", "NG_RELEASED", "NG_ABOVE_REACHED", "AT_CENTER",
    ]


def test_recovery_empty_is_terminal_across_r4_restart_and_new_r1_polls(station,tmp_path):
    session,_=station;store=RecoveryStore(tmp_path/'terminal.json')
    pending=PendingSlot('old-r1-failure','A1',empty_seen=True);store.save(pending)
    broker=Broker()
    restored=R1Session(session.args,session.records,session.ng_data,broker,lambda *_:None,
        link_factory=Link,recovery_store=store,recovery_pocket_empty=lambda *_:True)
    restored.arm()
    for now in (0,.1,.2,.4,2.5,4.6):
        event(restored,now,'HEALTH')
        command(restored,now+.01,{'cmd':'STATE?','cmdId':f'new-R1-poll-{now}'})
    assert not any(b.get('type')=='SLOT_VERIFIED' for _,b in broker.messages)
    assert store.load()==pending
    command(restored,4.7,{'cmd':'PICK_OK','cmdId':'old-r1-failure','slot':'A1','targetAngleDeg':0})
    assert messages(restored,'old-r1-failure')==['ERR']
    assert all(c['action']=='status' for c in restored.link.sent)


def test_recovery_requires_unique_fresh_frames_and_waits_silently(station,tmp_path):
    session,_=station;store=RecoveryStore(tmp_path/'fresh.json')
    pending=PendingSlot('fresh-only','A1');store.save(pending)
    session.recovery_store=store;session.set_recovery(pending)
    session.recovery_pocket_empty=lambda *_:True
    for now,capture in ((.4,.3),(.5,.3),(.6,.3),(.7,-1),(.8,1),(.9,.9),(1.,1.),(1.1,1.1)):
        session.observe_recovery('empty',now,capture)
    assert [b['state'] for _,b in session.broker.messages if b.get('type')=='SLOT_VERIFIED']==['EMPTY']
    session.records['A'].scene.pallet_visible=False
    session.observe_recovery('covered',1.2,1.2)
    assert [b['state'] for _,b in session.broker.messages if b.get('type')=='SLOT_VERIFIED']==['EMPTY']


def test_recovery_save_failure_does_not_publish_empty(station,tmp_path,monkeypatch):
    session,_=station;store=RecoveryStore(tmp_path/'unwritable-empty.json')
    pending=PendingSlot('disk-failed','A1');store.save(pending)
    session.recovery_store=store;session.set_recovery(pending)
    session.recovery_pocket_empty=lambda *_:True
    def fail_save(_):raise OSError('disk unavailable')
    monkeypatch.setattr(store,'save',fail_save)
    session.observe_recovery('empty',.4,.4);session.observe_recovery('empty',.5,.5)
    with pytest.raises(OSError,match='disk unavailable'):session.observe_recovery('empty',.6,.6)
    assert not any(b.get('type')=='SLOT_VERIFIED' for _,b in session.broker.messages)
    assert not store.load().empty_seen


class DoneOrderMirror:
    """#139 보완: DONE을 발행하는 순간 STATE 사본이 이미 종료 상태인지 기록한다."""
    def __init__(self, session):
        self.state = None
        self.at_done = {}
        publish = session.broker.publish

        def watch(topic, body):
            if body.get("status") == "DONE":
                self.at_done[body["cmdId"]] = dict(self.state or {})
            publish(topic, body)
        session.broker.publish = watch

    def update(self, state, _generation):
        self.state = dict(state)


def test_ng_done_is_published_after_state_copy_is_idle(station):
    session, arrival_id = station
    mirror = session.state_mirror = DoneOrderMirror(session)
    command(session, 0.5, {"cmdId": "reject", "cmd": "PICK_NG", "arrivalId": arrival_id})
    event(session, 8.0, "AT_PICK_ABOVE")
    session.records["A"].scene.pick_cleared = True
    session.tick(None, 8.1)
    event(session, 14.0, "NG_RELEASED")
    event(session, 15.0, 'NG_ABOVE_REACHED')
    event(session, 18.0, "AT_CENTER")
    seen = mirror.at_done["reject"]
    assert seen["busy"] is False and seen["activeCmdId"] is None


def test_pallet_done_is_published_after_state_copy_is_idle(station):
    session, arrival_id = station
    mirror = session.state_mirror = DoneOrderMirror(session)
    command(session, 0.5, {"cmdId": "place", "cmd": "PICK_OK", "arrivalId": arrival_id,
                           "slot": "A1", "targetAngleDeg": 0})
    event(session, 10.0, "AT_PICK_ABOVE")
    session.tick(None, 10.2)
    event(session, 20, "AT_CENTER")
    seen = mirror.at_done["place"]
    assert seen["busy"] is False and seen["activeCmdId"] is None
