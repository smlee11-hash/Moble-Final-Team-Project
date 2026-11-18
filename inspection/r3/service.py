"""UI와 MQTT 연결부가 함께 쓰는 R3 운전 로직.

이 모듈은 통신 라이브러리에 묶이지 않는다. MQTT 연결부는 받은 ``STATE?``
명령을 ``handle_command()``에, PLC의 IR 센서 메시지를
``handle_entry_signal()``에, 카메라 검사 결과를 ``on_inspection_frame()``에
전달하면 된다. 최종 이벤트는 ``on_final_event`` 콜백에서 MQTT로 발행한다.
"""
from __future__ import annotations

from datetime import datetime, timedelta
import time
from typing import Callable

from ..core.pipeline import InspectionResult
from ..settings import resolve
from .audit import append_final_event, append_pass_audit
from .pass_aggregator import PassAggregator
from .triggers import TriggerReceipt, TriggeredPassController


class R3Coordinator:
    """센서 신호, CAM1 프레임, R1 상태 조회를 R3 규격으로 연결한다."""

    def __init__(self, cfg: dict, *, session_id: str | None = None,
                 on_final_event: Callable[[dict], None] | None = None):
        self.cfg = cfg
        r3 = cfg.get("r3", {})
        self.aggregator = PassAggregator(
            frames_per_pass=r3.get("frames_per_pass", 7),
            min_consensus_frames=r3.get("min_consensus_frames", 3),
            max_selected_frames=r3.get("max_selected_frames", 5),
            min_frame_quality=r3.get("min_frame_quality", 0.35),
            id_threshold=cfg["disc_id"].get("threshold", 0.6),
            session_id=session_id,
        )
        self.controller = TriggeredPassController(
            self.aggregator,
            debounce_ms=r3.get("trigger_debounce_ms", 150),
            sensor_to_camera_mm=r3.get("sensor_to_camera_mm", 0.0),
            belt_speed_mm_s=r3.get("belt_speed_mm_s", cfg.get("sim", {}).get("belt_speed_mm_s", 50.0)),
        )
        self.stale_timeout_s = float(cfg["health"].get("stale_timeout_s", 0.5))
        self.last_frame_at: str | None = None
        self._last_frame_monotonic: float | None = None
        self.on_final_event = on_final_event
        self.results_dir = resolve(cfg["output"]["results_dir"])

    def handle_command(self, payload: dict, *, now: float | None = None) -> dict | None:
        """R1의 ``STATE?`` 요청을 R3 상태 응답으로 바꾼다."""
        if payload.get("cmd") != "STATE?":
            return None
        return {
            "cmdId": payload.get("cmdId"),
            "type": "STATE",
            "ready": self.camera_fresh(now=now),
            "zoneEmpty": not self.controller.active,
            "lastFrameAt": self.last_frame_at,
            "sessionId": self.aggregator.session_id,
            "lastPassSeq": self.aggregator.last_pass_seq,
        }

    def handle_entry_signal(self, payload: dict, *, now: float | None = None) -> TriggerReceipt:
        """PLC/IR 어댑터가 전달한 원판 진입 메시지를 검사 시작으로 바꾼다.

        기대 입력 예: ``{"type":"DISC_ENTERED", "triggerId":"plc-57",
        "timestamp":"2026-11-18T14:00:01+09:00", "source":"plc"}``.
        """
        if payload.get("type") != "DISC_ENTERED":
            raise ValueError("R3에는 type='DISC_ENTERED' 센서 신호만 넣을 수 있습니다")
        return self.controller.trigger(
            source=str(payload.get("source", "plc")),
            trigger_id=payload.get("triggerId"),
            triggered_at=payload.get("timestamp"),
            now=now,
        )

    def on_inspection_frame(self, result: InspectionResult, *, now: float | None = None) -> dict | None:
        """CAM1 한 프레임의 검사 결과를 반영하고, 끝났다면 최종 이벤트를 반환한다."""
        mono = time.monotonic() if now is None else float(now)
        self.observe_frame(now=mono)
        event = self.controller.add_frame(result, now=mono)
        return self._publish_final(event) if event is not None else None

    def observe_frame(self, *, now: float) -> None:
        """판정 구간 밖의 프레임도 CAM1 영상 최신성에 반영한다."""
        if self._last_frame_monotonic is None or now > self._last_frame_monotonic:
            captured_at = datetime.now().astimezone() - timedelta(seconds=max(0.0, time.monotonic() - now))
            self._last_frame_monotonic = now
            self.last_frame_at = captured_at.isoformat(timespec="milliseconds")

    def fail_active_pass(self, reason: str) -> dict:
        return self._publish_final(self.controller.fail(reason))

    def _publish_final(self, event: dict) -> dict:
        append_final_event(self.results_dir, event)
        append_pass_audit(self.results_dir, self.aggregator.last_audit or {})
        if self.on_final_event:
            self.on_final_event(event)
        return event

    def camera_fresh(self, *, now: float | None = None) -> bool:
        if self._last_frame_monotonic is None:
            return False
        mono = time.monotonic() if now is None else float(now)
        return mono - self._last_frame_monotonic <= self.stale_timeout_s
