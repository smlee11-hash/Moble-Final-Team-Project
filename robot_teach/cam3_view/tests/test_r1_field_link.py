from queue import SimpleQueue
from types import SimpleNamespace

import cv2
import numpy as np

from robot_teach.cam3_field.r1_link import CMD, EVENT, REPLY, LineTest, Station
from robot_teach.cam3_field.r4_auto_cycle_pallet import Cycle, fixed_pick_empty_distance, track_relative_pallet
from robot_teach.cam3_view import bench_vision, pallet_tracking


def test_one_obscured_corner_is_unknown_in_static_and_moving_views():
    rng = np.random.default_rng(5)
    image = np.zeros((500, 500, 3), dtype=np.uint8)
    patches = []
    for x, y in ((90, 90), (350, 90), (350, 350), (90, 350)):
        shape = (24, 24)
        sample = rng.integers(0, 255, shape, dtype=np.uint8)
        image[y:y+24, x:x+24, :] = sample[:, :, None]
        patches.append((x, y, sample, np.ones(shape, dtype=np.uint8)))
    anchors = bench_vision.PalletAnchors(tuple(patches))
    pallet = SimpleNamespace(anchors=anchors)
    assert anchors.matches(image)
    assert pallet_tracking.track_pallet(pallet, image) is not None
    assert track_relative_pallet(pallet_tracking, pallet, image) is not None
    covered = image.copy()
    covered[42:163, 42:163] = 0
    assert not anchors.matches(covered)
    assert pallet_tracking.track_pallet(pallet, covered) is None
    assert track_relative_pallet(pallet_tracking, pallet, covered) is None
    assert not bench_vision.PalletAnchors(tuple(patches[1:])).matches(image)


def test_arrival_duration_and_empty_only_from_clear_frames():
    messages = []
    station = Station(lambda topic, body: messages.append((topic, body)))
    station.observe(0.0, None, None, True)
    station.observe(2.1, None, None, False)
    assert [e["type"] for _, e in messages] == ["STATION_EMPTY"]
    center = (31, 36)
    for t in (2.2, 2.3, 2.49):
        station.observe(t, center, 7, False)
    assert len(messages) == 1
    station.observe(2.51, center, 7, False)
    arrived = messages[-1][1]
    assert arrived["type"] == "STATION_ARRIVED" and arrived["discNo"] == 7
    assert station.matches(arrived["arrivalId"])
    station.observe(2.6, None, None, False)
    assert not station.matches(arrived["arrivalId"])
    station.observe(2.7, center, 8, False)
    assert not station.matches(arrived["arrivalId"])
    assert len(messages) == 2
    station.observe(2.8, None, None, True)
    assert messages[-1][1]["type"] == "STATION_EMPTY"


def test_old_frame_gap_does_not_complete_arrival_and_unread_number_is_null():
    reports = []
    station = Station(lambda _topic, body: reports.append(body))
    center = (50, 50)
    for t in (0.0, 0.1, 0.5, 0.65, 0.7):
        station.observe(t, center, 4, False)
    assert not reports
    station.observe(0.81, center, 4, False)
    assert reports[-1]["discNo"] == 4
    station.observe(0.95, None, None, True)
    for i in range(12):
        station.observe(1 + i/10, center, None, False)
    assert reports[-1]["type"] == "STATION_ARRIVED"
    assert reports[-1]["discNo"] is None
    assert not station.matches(reports[-1]["arrivalId"])


def test_r1_a1_request_preserves_id_and_duplicate_never_restarts_robot():
    reports, sent = [], []
    broker = SimpleNamespace(connected=True, generation=1, commands=SimpleQueue(),
                             publish=lambda topic, body: reports.append((topic, body)))
    link = SimpleNamespace(send=lambda body: sent.append(body), stop=lambda: None)
    field = SimpleNamespace(pick=SimpleNamespace(offset=lambda *_: (0, 0)), direct_transfer=True)
    line = LineTest(broker)
    line.attach(link, Cycle(field, link))
    scene = SimpleNamespace(pick_center=(31, 36), pick_cleared=False,
                            pallet_visible=True, slot_states=("EMPTY",)*4)
    line.step(scene, {"event":"STATUS", "atStandby":True}, 1.0, True, 7)
    for t in (1.11, 1.23, 1.31):
        line.step(scene, None, t, True, 7)
    arrival = line.station.arrival["arrivalId"]
    cmd = {"cmd":"PICK_OK", "cmdId":"pick-007", "slot":"A1", "arrivalId":arrival, "targetAngleDeg":0}
    broker.commands.put((1, cmd))
    broker.commands.put((1, cmd))
    line.step(scene, None, 1.4, True, 7)
    assert sum(m.get("action") == "pick" for m in sent) == 1
    assert (REPLY, {"cmdId":"pick-007", "status":"ACK"}) in reports
    assert line.snapshot(1.4, True)["activeCmdId"] == "pick-007"
    line.step(scene, {"event":"AT_PICK_ABOVE"}, 1.5, True, None)
    line.step(scene, None, 1.6, True, None)
    assert {"action":"place", "slot":"1"} in sent
    line.step(scene, {"event":"AT_CENTER"}, 2, True, None)
    assert (REPLY, {"cmdId":"pick-007", "status":"DONE"}) in reports
    assert not line.snapshot(2, True)["busy"]
    assert not any(event.get("type") == "SLOT_VERIFIED" for _, event in reports)
    scene.slot_states = ("OCCUPIED", "EMPTY", "EMPTY", "EMPTY")
    scene.pick_center = None
    scene.pick_cleared = True
    line.step(scene, None, 2.1, True, None)
    assert (EVENT, {"type":"SLOT_VERIFIED", "cmdId":"pick-007", "slot":"A1",
                    "state":"OCCUPIED", "angleResult":"UNKNOWN"}) in reports
    broker.commands.put((1, cmd))
    line.step(scene, None, 2.2, True, None)
    assert sum(m.get("action") == "pick" for m in sent) == 1
    assert reports[-1] == (REPLY, {"cmdId":"pick-007", "status":"DONE"})

def test_pickup_small_occlusion_is_not_empty_but_global_light_change_is():
    ramp = np.tile(np.arange(80, 240, dtype=np.uint8), (160, 1))
    assert fixed_pick_empty_distance(ramp, ramp - 13) == 0
    covered = ramp.copy()
    covered[0:30, 0:30] = 20
    assert fixed_pick_empty_distance(ramp, covered) > bench_vision.MIN_REFERENCE_DISTANCE
