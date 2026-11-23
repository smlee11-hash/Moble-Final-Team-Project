"""Check that R3 cannot certify an unobserved, occupied first frame as empty."""

import json
import time
from types import SimpleNamespace

from inspection.r3.mqtt_service import COMMAND_TOPIC, REPLY_TOPIC, R3Mqtt
from inspection.settings import CONFIG_DIR, load_config, with_overrides
from inspection.sim.scene import Conditions, render_frame
from inspection.sources.base import Frame


class RecordingMqttClient:
    def __init__(self):
        self.replies = []

    def publish(self, topic, payload, *, qos, retain):
        if topic == REPLY_TOPIC:
            self.replies.append(json.loads(payload))
        return SimpleNamespace(rc=0)


class FirstFrameSource:
    def __init__(self, frame):
        self.frame = frame
        self.latest_time = frame.t

    def read(self, *, ordered=False):
        frame, self.frame = self.frame, None
        return frame


def step_with_pending_command(tmp_path, command):
    cfg = with_overrides(
        load_config(CONFIG_DIR / "inspection.example.yaml"),
        output={"results_dir": str(tmp_path)},
    )
    client = RecordingMqttClient()
    service = R3Mqtt(client, cfg)
    image, _ = render_frame(4, {}, Conditions())
    source = FirstFrameSource(Frame(image, time.monotonic(), 0))

    message = SimpleNamespace(
        topic=COMMAND_TOPIC, payload=json.dumps(command).encode("utf-8"), retain=False,
    )
    client.on_message(client, None, message)
    service.step(source)

    assert service.coordinator.zone_occupied, "the synthetic first frame contains a visible disc"
    return [reply for reply in client.replies if reply["cmdId"] == command["cmdId"]]


def test_state_cannot_report_first_occupied_frame_as_ready_and_empty(tmp_path):
    replies = step_with_pending_command(tmp_path, {"cmd": "STATE?", "cmdId": "first-state"})

    assert replies
    assert all(not (reply["ready"] and reply["zoneEmpty"]) for reply in replies), replies


def test_recipe_cannot_be_applied_before_first_occupied_frame_is_checked(tmp_path):
    replies = step_with_pending_command(tmp_path, {
        "cmd": "APPLY_RECIPE",
        "cmdId": "first-recipe",
        "lotNo": "L-002",
        "recipeId": 1,
        "recipeVersion": 3,
        "params": {"inspect": {"min_defect_mm2": 0.30, "open_px": 3}},
    })

    assert all(reply.get("status") != "DONE" for reply in replies), replies
