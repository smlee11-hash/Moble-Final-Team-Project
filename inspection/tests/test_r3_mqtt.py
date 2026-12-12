import json
import os
from threading import Event
from types import SimpleNamespace
import time

import cv2
import numpy as np
import pytest

from inspection.core.align import mm_to_image_affine, project_mm
from inspection.core.tracker import DiscTracker
from inspection.r3.cpp_pass import _DLL
from inspection.r3.mqtt_service import COMMAND_TOPIC, EVENT_TOPIC, REPLY_TOPIC, R3Mqtt
from inspection.settings import CONFIG_DIR, load_config, with_overrides
from inspection.sim.samples import load_samples
from inspection.sim.scene import Conditions, render_frame
from inspection.sources.base import Frame
from inspection.sources.camera import CameraSource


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


def _service(tmp_path, *, cpp_pass=False):
    cfg = with_overrides(
        load_config(CONFIG_DIR / "inspection.example.yaml"),
        tracker={"lost_frames": 3},
        output={"results_dir": str(tmp_path), "cam1_photo_dir": str(tmp_path / "사진")},
    )
    client = FakeClient()
    return R3Mqtt(client, cfg, cpp_pass=cpp_pass), client


def test_pad_missing_type_matches_mqtt_and_saved_result(tmp_path):
    service, client = _service(tmp_path)
    source = CameraSource(service.coordinator.cfg, pass_buffer=True)
    image, _ = render_frame(14, {3: "패드누락"}, Conditions())

    for index in range(7):
        source._store(Frame(image, time.monotonic(), index))
        service.step(source)

    event, = [payload for topic, payload in client.sent if topic == EVENT_TOPIC]
    assert event["type"] == "INSPECTED" and event["verdict"] == "NG"
    assert event["discNo"] == 14 and event["dies"]["D3"] == "NG"
    defect, = event["defects"]
    assert defect["die"] == "D3" and defect["type"] == "PAD_MISSING"
    assert defect["markMm"]["x"] > 0 and defect["markMm"]["y"] < 0
    saved, = tmp_path.glob("r3_pass_events_*.jsonl")
    assert json.loads(saved.read_text(encoding="utf-8")) == event
    service.close()


def test_same_disc_gets_a_photo_with_its_own_ng_position_each_pass(tmp_path):
    service, client = _service(tmp_path)
    source = CameraSource(service.coordinator.cfg, pass_buffer=True)
    first, _ = render_frame(14, {3: "패드누락"}, Conditions())
    second, _ = render_frame(14, {3: "패드누락"}, Conditions(angle_deg=20, center_px=(1060, 630)))
    start = time.monotonic()
    try:
        for index, image in enumerate([first] * 7 + [np.zeros_like(first)] * 3 + [second] * 7, start=1):
            source._store(Frame(image, start + index / 30, index))
            service.step(source)
    finally:
        service.close()

    events = [payload for topic, payload in client.sent if topic == EVENT_TOPIC]
    assert [event["discNo"] for event in events] == [14, 14]
    assert events[0]["inspectionId"] != events[1]["inspectionId"]
    assert {path.name for path in (tmp_path / "사진").iterdir()} == {
        f"{event['inspectionId']}.jpg" for event in events
    }
    for raw, event in zip((first, second), events, strict=True):
        photo = tmp_path / "사진" / f"{event['inspectionId']}.jpg"
        saved = cv2.imdecode(np.frombuffer(photo.read_bytes(), np.uint8), cv2.IMREAD_COLOR)
        assert saved.shape == raw.shape
        fiducial = service.camera.inspector.inspect(raw).fiducial
        defect, = event["defects"]
        mark = defect["markMm"]
        pixel, = project_mm(mm_to_image_affine(fiducial), [(mark["x"], mark["y"])])
        x, y = (round(value) for value in pixel)
        blue, _, red = (int(channel) for channel in saved[y, x])
        assert red - blue > 90
        assert abs(int(raw[y, x, 2]) - int(raw[y, x, 0])) < 40


def test_delayed_then_failed_photo_does_not_block_mqtt_result(tmp_path, monkeypatch, caplog):
    service, client = _service(tmp_path)
    source = CameraSource(service.coordinator.cfg, pass_buffer=True)
    image, _ = render_frame(14, {3: "패드누락"}, Conditions())
    (tmp_path / "사진").write_bytes(b"file prevents photo directory creation")
    writer_started, release_writer = Event(), Event()
    write_jpeg = service.photos._write_jpeg

    def delayed_write(*args):
        writer_started.set()
        if not release_writer.wait(timeout=5):
            raise OSError("photo test timed out")
        write_jpeg(*args)

    monkeypatch.setattr(service.photos, "_write_jpeg", delayed_write)
    start = time.monotonic()
    try:
        for index in range(7):
            source._store(Frame(image, start + index / 30, index))
            service.step(source)

        assert writer_started.wait(timeout=5)
        assert "CAM1 대표 사진 저장 실패" not in caplog.text
        event, = [payload for topic, payload in client.sent if topic == EVENT_TOPIC]
        assert event["type"] == "INSPECTED" and event["verdict"] == "NG"
    finally:
        release_writer.set()
        service.close()

    assert (EVENT_TOPIC, event) == client.sent[-1]
    assert f"CAM1 대표 사진 저장 실패 · {event['inspectionId']}" in caplog.text
    assert "FileExistsError" in caplog.text
    saved, = tmp_path.glob("r3_pass_events_*.jsonl")
    assert json.loads(saved.read_text(encoding="utf-8")) == event


@pytest.mark.skipif(os.name != "nt" or not _DLL.is_file(), reason="build the optional CAM1 C++ DLL first")
def test_cpp_service_uses_conveyor_path_and_publishes_once(tmp_path, monkeypatch):
    service, client = _service(tmp_path, cpp_pass=True)
    source = CameraSource(service.coordinator.cfg, pass_buffer=True)
    recipe = _recipe(params={"inspect": {"min_defect_mm2": 0.30, "open_px": 3}})
    _confirm_empty_zone(service)
    _send_recipe(service, client, recipe)
    assert client.sent[-1][1]["status"] == "DONE"

    full, _ = render_frame(14, {3: "패드누락"}, Conditions())
    empty = np.zeros_like(full)
    inspector = service.camera.inspector
    original_inspect = inspector.inspect
    rois = []

    def inspect(img, **kwargs):
        rois.append(kwargs.get("roi"))
        return original_inspect(img, **kwargs)

    monkeypatch.setattr(inspector, "inspect", inspect)
    start = time.monotonic()
    for index, image in enumerate([full] * 9 + [empty] * 3 + [full] * 7, start=1):
        source._store(Frame(image, start + index / 30, index))
        service.step(source)

    records = [entry for topic, entry in client.sent if topic == EVENT_TOPIC]
    assert len(rois) == 19 and all(roi is None for roi in rois)
    assert [(entry["discNo"], entry["passSeq"]) for entry in records] == [(14, 1), (14, 2)]
    for entry in records:
        assert [(defect["die"], defect["type"]) for defect in entry["defects"]] == [("D3", "PAD_MISSING")]
    audit = service.coordinator.aggregator.last_audit
    assert audit["passEngine"] == "cpp"
    assert audit["recipe"]["inspect"] == recipe["params"]["inspect"]
    service.close()
    assert {photo.stem for photo in (tmp_path / "사진").glob("*.jpg")} == {
        entry["inspectionId"] for entry in records
    }


def _message(topic, payload, *, retain=False):
    return SimpleNamespace(topic=topic, payload=json.dumps(payload).encode(), retain=retain)


def _recipe(cmd_id="recipe-r3-002", **overrides):
    return {
        "cmdId": cmd_id, "cmd": "APPLY_RECIPE", "lotNo": "L-002", "recipeId": 1, "recipeVersion": 3,
        "params": {"inspect": {"min_defect_mm2": 0.30, "open_px": 7}}, **overrides,
    }


def _send_recipe(service, client, payload, *, retain=False):
    client.on_message(client, None, _message(COMMAND_TOPIC, payload, retain=retain))
    service.drain()


def _state(service, client, cmd_id):
    _send_recipe(service, client, {"cmdId": cmd_id, "cmd": "STATE?"})
    topic, reply = client.sent[-1]
    assert topic == REPLY_TOPIC and reply["cmdId"] == cmd_id and reply["type"] == "STATE"
    return reply


def _recipe_identity(state):
    return state["lotNo"], state["recipeId"], state["recipeVersion"]


def _confirm_empty_zone(service):
    empty = np.zeros((96, 96), dtype=np.uint8)
    service.camera.on_frame(Frame(empty, time.monotonic(), 0))


@pytest.mark.parametrize("cpp_pass", [
    False, pytest.param(True, marks=pytest.mark.skipif(
        os.name != "nt" or not _DLL.is_file(), reason="build the optional CAM1 C++ DLL first")),
])
@pytest.mark.parametrize("occupied", [False, True])
def test_first_frame_determines_zone_and_recipe_reply(tmp_path, cpp_pass, occupied):
    service, client = _service(tmp_path, cpp_pass=cpp_pass)
    source = CameraSource(service.coordinator.cfg, pass_buffer=True)
    full, _ = render_frame(4, dict(load_samples())[4], Conditions())
    source._store(Frame(full if occupied else np.zeros_like(full), time.monotonic(), 0))
    recipe = _recipe()
    for command in ({"cmdId": "first-frame", "cmd": "STATE?"}, recipe):
        client.on_message(client, None, _message(COMMAND_TOPIC, command))
    service.step(source)

    (topic, state), *replies = client.sent
    assert topic == REPLY_TOPIC and state["cmdId"] == "first-frame"
    assert state["ready"] is True and state["zoneEmpty"] is not occupied
    assert _recipe_identity(state) == (None, None, None)
    if occupied:
        assert replies == [(REPLY_TOPIC, {"cmdId": recipe["cmdId"], "status": "ERR", "reason": "ZONE_BUSY"})]
        assert service.camera.inspector.cfg["judge"]["open_px"] == 3
        assert service.coordinator.active_recipe is None
    else:
        assert replies == [
            (REPLY_TOPIC, {"cmdId": recipe["cmdId"], "status": "ACK"}),
            (REPLY_TOPIC, {"cmdId": recipe["cmdId"], "status": "DONE", "lotNo": "L-002",
                           "recipeId": 1, "recipeVersion": 3}),
        ]
        assert service.camera.inspector.cfg["judge"]["open_px"] == 7
        assert _recipe_identity(_state(service, client, "after-apply")) == ("L-002", 1, 3)


@pytest.mark.parametrize("expired_observation", [False, True])
def test_fresh_capture_time_alone_does_not_confirm_empty_zone(tmp_path, expired_observation):
    service, client = _service(tmp_path)
    if expired_observation:
        empty = np.zeros((96, 96), dtype=np.uint8)
        service.camera.on_frame(Frame(empty, time.monotonic() - service.coordinator.stale_timeout_s - 1, 0))
    service.coordinator.observe_frame(now=time.monotonic())

    state = _state(service, client, "unconfirmed")
    assert state["ready"] is True and state["zoneEmpty"] is False
    recipe = _recipe()
    _send_recipe(service, client, recipe)
    assert client.sent[1:] == [
        (REPLY_TOPIC, {"cmdId": recipe["cmdId"], "status": "ERR", "reason": "ZONE_UNCONFIRMED"})
    ]
    assert service.coordinator.active_recipe is None


def test_state_reports_applied_recipe_and_resets_metadata_on_restart(tmp_path):
    service, client = _service(tmp_path)
    first = _recipe()
    _confirm_empty_zone(service)
    _send_recipe(service, client, first)
    before = _state(service, client, "before-restart")
    assert before["ready"] is True and before["zoneEmpty"] is True
    assert before["lastPassSeq"] == 0 and before["lastFrameAt"] is not None
    assert _recipe_identity(before) == ("L-002", 1, 3)

    restarted, client = _service(tmp_path)
    after = _state(restarted, client, "after-restart")
    assert after["sessionId"] != before["sessionId"]
    assert after["ready"] is False and after["lastFrameAt"] is None and after["lastPassSeq"] == 0
    assert after["zoneEmpty"] is False
    assert _recipe_identity(after) == (None, None, None)
    assert restarted.camera.inspector.cfg["judge"]["open_px"] == 3
    _confirm_empty_zone(restarted)
    _send_recipe(restarted, client, {**first, "cmdId": "reapply"})
    assert client.sent[-1][1]["status"] == "DONE"
    assert _recipe_identity(_state(restarted, client, "after-reapply")) == ("L-002", 1, 3)
    assert restarted.camera.inspector.cfg["judge"]["open_px"] == 7


def test_apply_recipe_used_on_first_disc_and_old_retry_does_not_override_new_lot(tmp_path, monkeypatch):
    service, client = _service(tmp_path)
    original = service.camera.inspector
    first = _recipe()
    done = {"cmdId": first["cmdId"], "status": "DONE", "lotNo": "L-002", "recipeId": 1, "recipeVersion": 3}

    _send_recipe(service, client, first, retain=True)
    assert client.sent == []
    assert service.camera.inspector is original

    _confirm_empty_zone(service)
    _send_recipe(service, client, first)
    assert client.sent == [(REPLY_TOPIC, {"cmdId": first["cmdId"], "status": "ACK"}), (REPLY_TOPIC, done)]
    applied = service.camera.inspector
    assert applied is not original and original.cfg["judge"]["open_px"] == 3
    _send_recipe(service, client, first)
    assert client.sent[-1] == (REPLY_TOPIC, done)
    assert service.camera.inspector is applied
    _send_recipe(service, client, {**first, "recipeVersion": 4})
    assert client.sent[-1] == (REPLY_TOPIC, {"cmdId": first["cmdId"], "status": "ERR", "reason": "CMD_ID_CONFLICT"})
    assert service.camera.inspector is applied

    image, _ = render_frame(4, dict(load_samples())[4], Conditions())
    seen_settings = []
    original_inspect = applied.inspect

    def inspect(*args, **kwargs):
        judge = applied.cfg["judge"]
        seen_settings.append((judge["min_defect_area_mm2"], judge["open_px"]))
        return original_inspect(*args, **kwargs)

    monkeypatch.setattr(applied, "inspect", inspect)
    start = time.monotonic()
    for i in range(1, 8):
        event = service.camera.on_frame(Frame(image, start + i * 0.03, i))
    assert seen_settings == [(0.30, 7)] * 7
    assert event["discNo"] == 4 and event["passSeq"] == 1
    audit_path, = tmp_path.glob("r3_pass_audit_*.jsonl")
    assert json.loads(audit_path.read_text(encoding="utf-8"))["recipe"] == {
        "cmdId": first["cmdId"], "lotNo": "L-002", "recipeId": 1, "recipeVersion": 3,
        "inspect": {"min_defect_mm2": 0.30, "open_px": 7},
    }

    empty = np.zeros_like(image)
    for i in range(8, 11):
        service.camera.on_frame(Frame(empty, time.monotonic(), i))
    second = _recipe("next-lot", lotNo="L-003", recipeVersion=4, params={"inspect": {"open_px": 5}})
    _send_recipe(service, client, second)
    new = service.camera.inspector
    assert new.cfg["judge"]["min_defect_area_mm2"] == original.cfg["judge"]["min_defect_area_mm2"]
    assert new.cfg["judge"]["open_px"] == 5
    _send_recipe(service, client, first)
    assert client.sent[-1] == (REPLY_TOPIC, done)
    assert service.camera.inspector is new
    assert _recipe_identity(_state(service, client, "after-old-retry")) == ("L-003", 1, 4)

    _send_recipe(service, client, {**first, "cmdId": "restore-old-lot"})
    assert client.sent[-1] == (REPLY_TOPIC, {**done, "cmdId": "restore-old-lot"})
    assert _recipe_identity(_state(service, client, "after-restore")) == ("L-002", 1, 3)
    assert service.camera.inspector.cfg["judge"]["open_px"] == 7
    assert service.camera.inspector.cfg["judge"]["min_defect_area_mm2"] == 0.30


@pytest.mark.parametrize("overrides,reason", [
    ({"lotNo": " "}, "INVALID_RECIPE_METADATA"),
    ({"recipeVersion": True}, "INVALID_RECIPE_METADATA"),
    ({"params": {"inspect": []}}, "INVALID_INSPECT_PARAMS"),
    ({"params": {"inspect": {"unknown": 1}}}, "INVALID_INSPECT_PARAMS"),
    ({"params": {"inspect": {"open_px": 7.0}}}, "INVALID_INSPECT_PARAMS"),
    ({"params": {"inspect": {"open_px": 16}}}, "INVALID_INSPECT_PARAMS"),
    ({"params": {"inspect": {"min_defect_mm2": True}}}, "INVALID_INSPECT_PARAMS"),
    ({"params": {"inspect": {"min_defect_mm2": 0.01}}}, "INVALID_INSPECT_PARAMS"),
])
def test_invalid_recipe_does_not_change_inspection(tmp_path, overrides, reason):
    service, client = _service(tmp_path)
    original = service.camera.inspector
    payload = _recipe(**overrides)
    _send_recipe(service, client, payload)
    assert client.sent == [(REPLY_TOPIC, {"cmdId": payload["cmdId"], "status": "ERR", "reason": reason})]
    assert service.camera.inspector is original
    assert service.coordinator.active_recipe is None


def test_recipe_busy_and_failed_apply_keep_previous_inspector(tmp_path, monkeypatch):
    service, client = _service(tmp_path)
    original = service.camera.inspector
    service.coordinator.zone_occupied = True
    _send_recipe(service, client, _recipe("busy"))
    assert client.sent[-1] == (REPLY_TOPIC, {"cmdId": "busy", "status": "ERR", "reason": "ZONE_BUSY"})
    service.coordinator.zone_occupied = False
    _confirm_empty_zone(service)

    def missing_reference(cfg, *, parallel_dies=False):
        raise FileNotFoundError("reference")

    monkeypatch.setattr("inspection.r3.camera_run.Inspector", missing_reference)
    _send_recipe(service, client, _recipe("build-error"))
    assert client.sent[-2:] == [
        (REPLY_TOPIC, {"cmdId": "build-error", "status": "ACK"}),
        (REPLY_TOPIC, {"cmdId": "build-error", "status": "ERR", "reason": "RECIPE_APPLY_FAILED"}),
    ]
    assert service.camera.inspector is original
    assert service.coordinator.active_recipe is None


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


def test_camera_step_uses_captured_frames_when_judging_lags(tmp_path):
    service, client = _service(tmp_path)
    src = CameraSource(service.coordinator.cfg, pass_buffer=True)
    full, _ = render_frame(4, dict(load_samples())[4], Conditions(motion_px=8))
    empty = np.zeros_like(full)
    start = time.monotonic() - 1
    src._store(Frame(full, start, 50))
    service.step(src)
    # 최신 영상만 읽으면 여기서 빈 벨트를 보게 된다.
    for i in range(1, 21):
        src._store(Frame(full if i < 7 else empty, start + i / 30, 50 + i))
    for _ in range(6):
        service.step(src)
    event, = [e for topic, e in client.sent if topic == EVENT_TOPIC]
    assert event["discNo"] == 4 and event["defects"][0]["type"] == "OPEN"
    audit = service.coordinator.aggregator.last_audit
    assert [f["cameraFrame"] for f in audit["frames"]] == list(range(50, 57))
    assert audit["frames"][-1]["captureOffsetMs"] == 200
    for _ in range(service.camera.max_frames - 6):
        assert not src.read(ordered=True).sequence_gap
    assert src.read(ordered=True).sequence_gap


def test_buffer_overrun_cannot_mix_two_discs_in_one_pass(tmp_path):
    service, client = _service(tmp_path)
    full, _ = render_frame(2, {}, Conditions())
    result = service.camera.inspector.inspect(full)
    empty = np.zeros_like(full)
    service.camera.on_frame(Frame(full, 10, 0), inspected=result)
    for i in range(5, 12):
        service.camera.on_frame(Frame(full, 10 + i / 30, i, sequence_gap=(i == 5)), inspected=result)
    for i in range(12, 15):
        service.camera.on_frame(Frame(empty, 10 + i / 30, i))
    event, = [e for topic, e in client.sent if topic == EVENT_TOPIC]
    assert event["reason"] == "CAPTURE_TIMEOUT"
    assert service.coordinator.aggregator.last_audit["frameSummary"]["received"] == 1


@pytest.mark.parametrize("cpp_pass", [
    False, pytest.param(True, marks=pytest.mark.skipif(
        os.name != "nt" or not _DLL.is_file(), reason="build the optional CAM1 C++ DLL first")),
])
def test_snap_test_uses_new_frame_and_keeps_test_disc_out_of_production(tmp_path, monkeypatch, cpp_pass):
    service, client = _service(tmp_path, cpp_pass=cpp_pass)
    source = CameraSource(service.coordinator.cfg, pass_buffer=True)
    full, _ = render_frame(4, dict(load_samples())[4], Conditions())
    empty = np.zeros_like(full)
    now = time.monotonic()
    clock = SimpleNamespace(monotonic=lambda: now)
    monkeypatch.setattr("inspection.r3.mqtt_service.time", clock)
    monkeypatch.setattr("inspection.r3.service.time", clock)
    request = {"cmdId": "snap-1", "cmd": "SNAP_TEST"}
    ack = (REPLY_TOPIC, {"cmdId": "snap-1", "status": "ACK"})
    done = (REPLY_TOPIC, {"cmdId": "snap-1", "status": "DONE", "result": {
        "discNo": 4, "verdict": "NG", "dies": {"D1": "NG", "D2": "OK", "D3": "OK", "D4": "OK"},
    }})

    _send_recipe(service, client, request, retain=True)
    assert client.sent == []
    _send_recipe(service, client, request)
    source._store(Frame(full, now - 0.01, 0))
    service.step(source)
    assert client.sent == [ack]
    _send_recipe(service, client, request)
    assert client.sent[-1] == ack
    _send_recipe(service, client, _recipe("during-snap"))
    assert client.sent[-1][1]["reason"] == "ZONE_BUSY"

    for index, image in enumerate([full] * 8, start=1):
        now += 0.03
        source._store(Frame(image, now, index))
        service.step(source)
    assert client.sent[-1] == done
    held = _state(service, client, "test-disc-in-view")
    assert held["zoneEmpty"] is False and held["lastPassSeq"] == 0
    assert not list(tmp_path.iterdir())
    assert all(topic != EVENT_TOPIC for topic, _ in client.sent)
    _send_recipe(service, client, request)
    assert client.sent[-1] == done
    _send_recipe(service, client, _recipe("snap-1"))
    assert client.sent[-1][1]["reason"] == "CMD_ID_CONFLICT"

    for index, image in enumerate([empty] * 3 + [full] * 7, start=9):
        now += 0.03
        source._store(Frame(image, now, index))
        service.step(source)
        if index in (10, 11):
            assert _state(service, client, f"exit-{index}")["zoneEmpty"] is (index == 11)
        if index == 12:
            _send_recipe(service, client, {**request, "cmdId": "snap-during-pass"})
            assert client.sent[-1][1]["reason"] == "ZONE_BUSY"
    event, = [event for topic, event in client.sent if topic == EVENT_TOPIC]
    assert event["discNo"] == 4 and event["passSeq"] == 1


@pytest.mark.parametrize("still_receiving,reason", [(False, "CAM1_STALE"), (True, "NO_FIDUCIAL")])
def test_snap_test_reports_camera_loss_or_missing_marker(tmp_path, monkeypatch, still_receiving, reason):
    service, client = _service(tmp_path)
    source = CameraSource(service.coordinator.cfg, pass_buffer=True)
    now = time.monotonic()
    monkeypatch.setattr("inspection.r3.mqtt_service.time", SimpleNamespace(monotonic=lambda: now))
    request = {"cmdId": "snap-empty", "cmd": "SNAP_TEST"}
    _send_recipe(service, client, request)
    empty = np.zeros((96, 96), dtype=np.uint8)
    if still_receiving:
        source._store(Frame(empty, now, 0))
        service.step(source)

    now += service.camera.capture_timeout_s + 0.01
    if still_receiving:
        source._store(Frame(empty, now, 1))
    service.step(source)
    assert client.sent[-1] == (REPLY_TOPIC, {"cmdId": "snap-empty", "status": "ERR", "reason": reason})
    assert _state(service, client, "after-test")["lastPassSeq"] == 0
    assert all(topic != EVENT_TOPIC for topic, _ in client.sent)



def test_newer_raw_occupancy_prevents_false_empty_status(tmp_path):
    service, _ = _service(tmp_path)
    source = CameraSource(service.coordinator.cfg, pass_buffer=True, track_frames=True)
    disc, _ = render_frame(4, dict(load_samples())[4], Conditions())
    now = time.monotonic()
    source._store(Frame(np.zeros_like(disc), now - 0.04, 1))
    source._store(Frame(disc, now - 0.01, 2))
    service.step(source)
    state = service.coordinator.handle_command({"cmd": "STATE?", "cmdId": "queued"})
    assert state["ready"] and not state["zoneEmpty"]
    assert service.coordinator.aggregator.last_pass_seq == 0
