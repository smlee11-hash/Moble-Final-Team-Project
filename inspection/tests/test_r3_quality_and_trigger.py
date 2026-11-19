from types import SimpleNamespace

import pytest

from inspection.core.disc_id import DiscIdResult
from inspection.core.judge import Defect, DieResult
from inspection.r3.pass_aggregator import PassAggregator
from inspection.r3.triggers import TriggerIgnored, TriggeredPassController


def _result(no, states=("OK", "OK", "OK", "OK"), *, correlation=0.9, fiducial_error=0.1,
            id_ok=True, bits=None, ok=True):
    dies = []
    for die_id, state in enumerate(states, 1):
        defects = [] if state == "OK" else [Defect(state, 0.5, (float(die_id), float(die_id)))]
        dies.append(DieResult(die_id, state, state, correlation, 0.0, (float(die_id), float(die_id)), defects))
    return SimpleNamespace(
        ok=ok,
        result="NG" if any(s != "OK" for s in states) else "OK",
        disc_no=no,
        disc_id=DiscIdResult(no if id_ok else None, bits or [0.0, 1.0] * 3, id_ok),
        fiducial=SimpleNamespace(error=fiducial_error),
        dies=dies,
    )


def test_quality_selection_ignores_low_quality_conflicting_frames():
    agg = PassAggregator(frames_per_pass=7, min_consensus_frames=3, max_selected_frames=5,
                         min_frame_quality=0.50, session_id="cam1-test")
    agg.begin()
    # 선명하게 읽힌 5번/D2 끊김 3장이 정답이고, 반사·정렬 불량 프레임은 7번으로 잘못 읽혔다.
    rows = [
        _result(5, ("OK", "OPEN", "OK", "OK")),
        _result(5, ("OK", "OPEN", "OK", "OK")),
        _result(5, ("OK", "OPEN", "OK", "OK")),
        _result(7, correlation=0.10, fiducial_error=4.0, id_ok=False, bits=[0.58] * 6),
        _result(7, correlation=0.10, fiducial_error=4.0, id_ok=False, bits=[0.58] * 6),
        _result(7, correlation=0.10, fiducial_error=4.0, id_ok=False, bits=[0.58] * 6),
        _result(None, correlation=0.20, fiducial_error=3.0, id_ok=False, bits=[0.60] * 6),
    ]
    event = None
    for row in rows:
        event = agg.add(row)

    assert event["type"] == "INSPECTED"
    assert event["discNo"] == 5
    assert event["dies"] == {"D1": "OK", "D2": "NG", "D3": "OK", "D4": "OK"}
    assert event["defects"] == [{"die": "D2", "type": "OPEN", "markMm": {"x": 2.0, "y": 2.0}}]
    assert agg.last_audit["frameSummary"] == {
        "received": 7, "fiducialOk": 7, "qualityAccepted": 3, "selected": 3, "minQuality": 0.5,
    }


def test_trigger_waits_until_disc_reaches_camera_and_debounces_duplicates():
    agg = PassAggregator(frames_per_pass=3, min_consensus_frames=3, session_id="cam1-test")
    ctl = TriggeredPassController(agg, debounce_ms=100, sensor_to_camera_mm=100, belt_speed_mm_s=50)
    receipt = ctl.trigger(source="plc", trigger_id="plc-1", now=10.0)
    assert receipt.capture_delay_s == pytest.approx(2.0)
    assert ctl.add_frame(_result(2), now=11.9) is None
    assert agg.progress == (0, 3)
    assert ctl.add_frame(_result(2), now=12.0) is None
    assert ctl.add_frame(_result(2), now=12.1) is None
    event = ctl.add_frame(_result(2), now=12.2)
    assert event["discNo"] == 2

    with pytest.raises(TriggerIgnored, match="이미 처리"):
        ctl.trigger(source="plc", trigger_id="plc-1", now=20.0)
