from types import SimpleNamespace

from inspection.core.judge import Defect, DieResult
from inspection.r3.pass_aggregator import PassAggregator


def _result(no: int | None, states=("OK", "OK", "OK", "OK"), ok=True):
    dies = []
    for die_id, state in enumerate(states, 1):
        defects = [] if state == "OK" else [Defect(state, 0.5, (float(die_id), float(die_id)))]
        dies.append(DieResult(die_id, state, state, 1.0, 0.0, (float(die_id), float(die_id)), defects))
    return SimpleNamespace(ok=ok, disc_no=no, dies=dies)


def test_one_entry_signal_produces_one_consensus_event():
    agg = PassAggregator(frames_per_pass=5, min_consensus_frames=3, session_id="cam1-test")
    assert agg.begin() == {"inspectionId": "cam1-test-1", "sessionId": "cam1-test", "passSeq": 1}
    rows = [_result(5), _result(5), _result(None), _result(5), _result(5, ("OK", "OPEN", "OK", "OK"))]
    event = None
    for row in rows:
        event = agg.add(row)
    assert event == {
        "type": "INSPECTED", "inspectionId": "cam1-test-1", "sessionId": "cam1-test", "passSeq": 1,
        "discNo": 5, "verdict": "OK", "dies": {"D1": "OK", "D2": "OK", "D3": "OK", "D4": "OK"},
        "markFrame": "sticker-v0.2", "defects": [],
    }
    assert not agg.active


def test_missing_id_becomes_inspect_fail_and_reentry_gets_new_id():
    agg = PassAggregator(frames_per_pass=3, min_consensus_frames=3, session_id="cam1-test")
    agg.begin()
    for _ in range(2):
        assert agg.add(_result(None)) is None
    fail = agg.add(_result(None))
    assert fail["type"] == "INSPECT_FAIL" and fail["reason"] == "NO_DISC_ID"

    assert agg.begin()["inspectionId"] == "cam1-test-2"


def test_consensus_other_requires_review_without_marking_coordinates():
    agg = PassAggregator(frames_per_pass=3, min_consensus_frames=3, session_id="cam1-test")
    info = agg.begin()
    result = _result(4, ("OPEN", "OK", "OK", "OTHER"))
    for _ in range(2):
        assert agg.add(result) is None

    assert agg.add(result) == {
        "type": "INSPECT_FAIL", **info, "discNo": 4, "verdict": "UNKNOWN", "reason": "OTHER_REVIEW_REQUIRED",
    }
    assert agg.last_audit["frames"][0]["dies"] == {"D1": "OPEN", "D2": "OK", "D3": "OK", "D4": "OTHER"}
