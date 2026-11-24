from types import SimpleNamespace

from inspection.core.disc_id import DiscIdResult
from inspection.core.judge import DieResult
from inspection.r3.service import R3Coordinator
from inspection.settings import CONFIG_DIR, load_config, with_overrides


def _result(no):
    dies = [DieResult(i, "OK", "OK", 0.9, 0.0, (0.0, 0.0), []) for i in range(1, 5)]
    return SimpleNamespace(
        ok=True, result="OK", disc_no=no,
        disc_id=DiscIdResult(no, [0.0, 0.0, 0.0, 0.0, 1.0, 0.0], True),
        fiducial=SimpleNamespace(error=0.1), dies=dies,
    )


def test_state_reply_and_ir_entry_to_one_final_event(tmp_path):
    cfg = with_overrides(
        load_config(CONFIG_DIR / "inspection.example.yaml"),
        output={"results_dir": str(tmp_path / "results")},
        r3={"frames_per_pass": 3, "min_consensus_frames": 3, "max_selected_frames": 3,
            "min_frame_quality": 0.35, "trigger_debounce_ms": 100,
            "sensor_to_camera_mm": 0, "belt_speed_mm_s": 50},
    )
    sent = []
    r3 = R3Coordinator(cfg, session_id="cam1-test", on_final_event=sent.append)

    before = r3.handle_command({"cmd": "STATE?", "cmdId": "r1-1"}, now=0.0)
    assert before == {"cmdId": "r1-1", "type": "STATE", "ready": False, "zoneEmpty": False,
                      "lastFrameAt": None, "sessionId": "cam1-test", "lastPassSeq": 0,
                      "lotNo": None, "recipeId": None, "recipeVersion": None}

    opened = r3.start_pass(source="camera")
    assert opened["inspectionId"] == "cam1-test-1"
    assert r3.handle_command({"cmd": "STATE?", "cmdId": "r1-2"}, now=1.0)["zoneEmpty"] is False

    assert r3.on_inspection_frame(_result(2), now=1.0) is None
    assert r3.on_inspection_frame(_result(2), now=1.1) is None
    event = r3.on_inspection_frame(_result(2), now=1.2)
    assert event["type"] == "INSPECTED" and event["discNo"] == 2
    assert sent == [event]
    assert list((tmp_path / "results").glob("r3_pass_events_*.jsonl"))
    assert list((tmp_path / "results").glob("r3_pass_audit_*.jsonl"))
