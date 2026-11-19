import json
from types import SimpleNamespace
import time

import numpy as np

from inspection.core.tracker import DiscTracker
from inspection.r3.mqtt_service import COMMAND_TOPIC, EVENT_TOPIC, REPLY_TOPIC, R3Mqtt
from inspection.settings import CONFIG_DIR, load_config, with_overrides
from inspection.sim.samples import load_samples
from inspection.sim.scene import Conditions, render_frame
from inspection.sources.base import Frame


class FakeClient:
    def __init__(self):
        self.sent = []
        self.topics = []

    def publish(self, topic, payload, *, qos, retain):
        assert qos == 1 and not retain
        self.sent.append((topic, json.loads(payload)))
        return SimpleNamespace(rc=0)

    def subscribe(self, topics):
        self.topics = topics
        return 0, 1


def _service(tmp_path):
    cfg = with_overrides(
        load_config(CONFIG_DIR / "inspection.example.yaml"),
        tracker={"lost_frames": 3},
        output={"results_dir": str(tmp_path)},
    )
    client = FakeClient()
    return R3Mqtt(client, cfg), client


def _message(topic, payload, *, retain=False):
    return SimpleNamespace(topic=topic, payload=json.dumps(payload).encode(), retain=retain)


def test_camera_waits_for_full_disc_collects_seven_and_latches_until_exit(tmp_path, monkeypatch):
    service, client = _service(tmp_path)
    client.on_connect(client, None, None, SimpleNamespace(is_failure=False), None)
    assert client.topics == [(COMMAND_TOPIC, 1)]

    client.on_message(client, None, _message("tests/r3/d7", {"type": "DISC_ENTERED", "triggerId": "old"}))
    service.drain()
    assert service.coordinator.aggregator.last_pass_seq == 0

    defects = dict(load_samples())[4]
    full, _ = render_frame(4, defects, Conditions())
    clipped, _ = render_frame(4, defects, Conditions(center_px=(220, 600)))
    empty = np.zeros_like(full)
    started_at = time.monotonic()
    assert service.camera.on_frame(Frame(clipped, started_at, 1)) is None
    assert service.coordinator.aggregator.progress == (0, 7)
    assert service.coordinator.zone_occupied
    assert service.camera.on_frame(Frame(full, started_at + 0.03, 2)) is None
    assert service.camera.on_frame(Frame(full, started_at + 0.03, 2)) is None
    assert service.coordinator.aggregator.progress == (1, 7)

    client.on_message(client, None, _message(COMMAND_TOPIC, {"cmdId": "test-state", "cmd": "STATE?"}))
    service.drain()
    reply_topic, reply = client.sent[-1]
    assert reply_topic == REPLY_TOPIC
    assert reply["cmdId"] == "test-state"
    assert reply["ready"] is True and reply["zoneEmpty"] is False and reply["lastPassSeq"] == 1

    for index in range(3, 8):
        assert service.camera.on_frame(Frame(full, started_at + index * 0.03, index)) is None
    with monkeypatch.context() as fallback:
        fallback.setattr(DiscTracker, "observe", lambda self, gray: ([], False))
        event = service.camera.on_frame(Frame(full, started_at + 0.24, 8))
    assert not service.coordinator.aggregator.active
    assert event["discNo"] == 4 and event["dies"]["D1"] == "NG"
    assert event["defects"][0]["type"] == "OPEN"
    assert event["passSeq"] == 1

    # 판정 후 시간이 지나거나 가장자리에 머물러도 같은 원판을 다시 검사하지 않는다.
    assert not service.camera.request_manual()
    assert service.camera.on_frame(Frame(full, started_at + 3, 9)) is None
    for index in range(10, 15):
        assert service.camera.on_frame(Frame(clipped, started_at + index, index)) is None
    for index in (15, 16):
        assert service.camera.on_frame(Frame(empty, started_at + index, index)) is None
    assert service.camera.on_frame(Frame(full, started_at + 17, 17)) is None
    assert service.coordinator.zone_occupied
    assert [event for topic, event in client.sent if topic == EVENT_TOPIC] == [event]

    for index in (18, 19, 20):
        service.camera.on_frame(Frame(empty, started_at + index, index))
    assert not service.coordinator.zone_occupied
    assert service.coordinator.handle_command({"cmd": "STATE?", "cmdId": "exit"}, now=started_at + 20)["zoneEmpty"]
    for index in range(21, 28):
        service.camera.on_frame(Frame(full, started_at + 21 + (index - 21) * 0.03, index))
    assert [(e["discNo"], e["passSeq"]) for topic, e in client.sent if topic == EVENT_TOPIC] == [(4, 1), (4, 2)]


def test_camera_stall_and_short_pass_publish_failure_only_once(tmp_path):
    service, client = _service(tmp_path)
    image, _ = render_frame(4, dict(load_samples())[4], Conditions())
    empty = np.zeros_like(image)
    service.camera.on_frame(Frame(image, 10, 1))
    assert service.camera.expire(now=10.4) is None
    assert service.camera.expire(now=10.6)["reason"] == "CAM1_STALE"
    assert service.camera.expire(now=11) is None

    assert service.camera.on_frame(Frame(image, 11.1, 2)) is None
    for index in (3, 4, 5):
        service.camera.on_frame(Frame(empty, 11 + index * 0.1, index))
    assert not service.coordinator.zone_occupied
    service.camera.on_frame(Frame(image, 12, 6))
    service.camera.on_frame(Frame(empty, 12.1, 7))
    service.camera.on_frame(Frame(empty, 12.2, 8))
    released = service.camera.on_frame(Frame(empty, 12.3, 9))
    assert released["reason"] == "CAPTURE_TIMEOUT"
    assert service.camera.expire(now=13) is None
    assert [p["passSeq"] for topic, p in client.sent if topic == EVENT_TOPIC] == [1, 2]
