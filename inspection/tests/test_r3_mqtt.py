import json
from types import SimpleNamespace
import time

from inspection.core.tracker import DiscTracker
from inspection.r3.mqtt_service import COMMAND_TOPIC, EVENT_TOPIC, REPLY_TOPIC, R3Mqtt
from inspection.settings import CONFIG_DIR, load_config, with_overrides
from inspection.sim.samples import load_samples
from inspection.sim.scene import Conditions, render_frame
from inspection.sources.base import Frame


ENTRY_TOPIC = "tests/r3/d7"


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
        r3={"sensor_to_camera_mm": 5, "belt_speed_mm_s": 50,
            "frames_per_pass": 3, "min_consensus_frames": 3, "max_selected_frames": 3},
        output={"results_dir": str(tmp_path)},
    )
    client = FakeClient()
    return R3Mqtt(client, cfg, ENTRY_TOPIC), client


def _message(topic, payload, *, retain=False):
    return SimpleNamespace(topic=topic, payload=json.dumps(payload).encode(), retain=retain)


def test_d7_waits_for_full_disc_and_emits_one_mqtt_result(tmp_path, monkeypatch):
    service, client = _service(tmp_path)
    client.on_connect(client, None, None, SimpleNamespace(is_failure=False), None)
    assert client.topics == [(COMMAND_TOPIC, 1), (ENTRY_TOPIC, 1)]

    payload = {"type": "DISC_ENTERED", "triggerId": "r1-run-7", "source": "r2"}
    client.on_message(client, None, _message(ENTRY_TOPIC, payload, retain=True))
    service.drain()
    assert service.coordinator.aggregator.last_pass_seq == 0
    client.on_message(client, None, _message(ENTRY_TOPIC, {"type": "DISC_ENTERED"}))
    service.drain()
    assert service.coordinator.aggregator.last_pass_seq == 0

    defects = dict(load_samples())[4]
    full, _ = render_frame(4, defects, Conditions())
    clipped, _ = render_frame(4, defects, Conditions(center_px=(220, 600)))
    entry_at = time.monotonic() - 0.2
    service.handle_message(ENTRY_TOPIC, json.dumps(payload).encode(), received_at=entry_at)
    assert service.camera.on_frame(Frame(full, entry_at + 0.05, 1)) is None
    assert service.camera.on_frame(Frame(clipped, entry_at + 0.11, 2)) is None
    assert service.coordinator.aggregator.progress == (0, 3)

    service.coordinator.observe_frame(now=time.monotonic())
    client.on_message(client, None, _message(COMMAND_TOPIC, {"cmdId": "test-state", "cmd": "STATE?"}))
    service.drain()
    reply_topic, reply = client.sent[-1]
    assert reply_topic == REPLY_TOPIC
    assert reply["cmdId"] == "test-state"
    assert reply["ready"] is True and reply["zoneEmpty"] is False and reply["lastPassSeq"] == 1

    for idx in range(2):
        service.camera.on_frame(Frame(full, time.monotonic(), 3 + idx))
    # 실물 반사로 원판 외곽이 빠져도 기준 마크와 화면 여백으로 수집을 이어간다.
    monkeypatch.setattr(DiscTracker, "detect", lambda self, gray: [])
    service.camera.on_frame(Frame(full, time.monotonic(), 5))
    client.on_message(client, None, _message(ENTRY_TOPIC, payload))
    service.drain()
    assert not service.coordinator.controller.active
    (event,) = [event for topic, event in client.sent if topic == EVENT_TOPIC]
    assert event["discNo"] == 4 and event["dies"]["D1"] == "NG"
    assert event["defects"][0]["type"] == "OPEN"
    assert event["passSeq"] == 1


def test_d7_camera_stall_and_capture_timeout_finish_the_pass(tmp_path):
    service, client = _service(tmp_path)
    service.camera.start({"type": "DISC_ENTERED", "triggerId": "1"}, received_at=10)
    assert service.camera.expire(now=10.4) is None
    assert service.camera.expire(now=10.6)["reason"] == "CAM1_STALE"
    assert service.camera.expire(now=11) is None

    service.camera.start({"type": "DISC_ENTERED", "triggerId": "2"}, received_at=11)
    service.coordinator.observe_frame(now=13.25)
    assert service.camera.expire(now=13.25)["reason"] == "CAPTURE_TIMEOUT"
    assert service.camera.expire(now=13.5) is None
    assert [p["passSeq"] for topic, p in client.sent if topic == EVENT_TOPIC] == [1, 2]
