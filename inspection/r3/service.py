"""UI와 MQTT 연결부가 함께 쓰는 R3 운전 로직.

이 모듈은 검사 건의 상태와 결과를 관리한다. 화면에서 원판을 확인하면
``start_pass()``를 호출하고, 최종 이벤트는 ``on_final_event``에 전달한다.
"""
from __future__ import annotations

from datetime import datetime, timedelta
import time
from typing import Callable

from ..core.pipeline import InspectionResult
from ..settings import resolve
from .audit import append_final_event, append_pass_audit
from .pass_aggregator import PassAggregator


class R3Coordinator:
    """CAM1 검사와 R1 상태 조회를 R3 규격으로 연결한다."""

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
        self.zone_occupied = False
        self.pass_engine = "python"
        self.active_recipe: dict | None = None
        self.stale_timeout_s = float(cfg["health"].get("stale_timeout_s", 0.5))
        self.last_frame_at: str | None = None
        self._last_frame_monotonic: float | None = None
        self._last_zone_frame_monotonic: float | None = None
        self.latest_capture_zone: tuple[float, bool] | None = None
        self.on_final_event = on_final_event
        self.results_dir = resolve(cfg["output"]["results_dir"])

    def handle_command(self, payload: dict, *, now: float | None = None) -> dict | None:
        """R1의 ``STATE?`` 요청을 R3 상태 응답으로 바꾼다."""
        if payload.get("cmd") != "STATE?":
            return None
        now = time.monotonic() if now is None else now
        recipe = self.active_recipe or {}
        return {
            "cmdId": payload.get("cmdId"),
            "type": "STATE",
            "ready": self.camera_fresh(now=now),
            "zoneEmpty": self.zone_empty(now=now),
            "lastFrameAt": self.last_frame_at,
            "sessionId": self.aggregator.session_id,
            "lastPassSeq": self.aggregator.last_pass_seq,
            "lotNo": recipe.get("lotNo"),
            "recipeId": recipe.get("recipeId"),
            "recipeVersion": recipe.get("recipeVersion"),
        }

    def start_pass(self, *, source: str) -> dict:
        return self.aggregator.begin(trigger_source=source)

    def on_inspection_frame(self, result: InspectionResult, *, now: float | None = None,
                            complete: bool | None = None, retry: bool = False,
                            capture_index: int | None = None, camera_track: int | None = None,
                            input_gap: bool = False) -> dict | None:
        """CAM1 한 프레임의 검사 결과를 반영하고, 끝났다면 최종 이벤트를 반환한다."""
        mono = time.monotonic() if now is None else float(now)
        self.observe_frame(now=mono)
        event = self.aggregator.add(result, complete=complete, retry=retry, capture_index=capture_index, capture_time=mono,
                                    camera_track=camera_track, input_gap=input_gap)
        return self._publish_final(event) if event is not None else None

    def observe_frame(self, *, now: float) -> None:
        """판정 구간 밖의 프레임도 CAM1 영상 최신성에 반영한다."""
        if self._last_frame_monotonic is None or now > self._last_frame_monotonic:
            captured_at = datetime.now().astimezone() - timedelta(seconds=max(0.0, time.monotonic() - now))
            self._last_frame_monotonic = now
            self.last_frame_at = captured_at.isoformat(timespec="milliseconds")

    def observe_zone(self, *, captured_at: float) -> None:
        """영상으로 원판 점유를 판정한 프레임의 수신 시각을 남긴다."""
        self._last_zone_frame_monotonic = captured_at

    def reset_zone(self) -> None:
        self.zone_occupied = False
        self._last_zone_frame_monotonic = None
        self.latest_capture_zone = None

    def zone_empty(self, *, now: float | None = None) -> bool:
        observed_at = self._last_zone_frame_monotonic
        if observed_at is None or self.zone_occupied or self.aggregator.active:
            return False
        if self.latest_capture_zone is not None:
            captured_at, occupied = self.latest_capture_zone
            if occupied and captured_at >= observed_at:
                return False
        now = time.monotonic() if now is None else now
        return now - observed_at <= self.stale_timeout_s

    def finalize_pass(self, reason: str | None = None) -> dict:
        return self._publish_final(self.aggregator.finalize(failure_reason=reason))

    def _publish_final(self, event: dict) -> dict:
        append_final_event(self.results_dir, event)
        audit = self.aggregator.last_audit or {}
        audit["passEngine"] = self.pass_engine
        if self.active_recipe is not None:
            audit["recipe"] = self.active_recipe
        append_pass_audit(self.results_dir, audit)
        if self.on_final_event:
            self.on_final_event(event)
        return event

    def camera_fresh(self, *, now: float | None = None) -> bool:
        if self._last_frame_monotonic is None:
            return False
        mono = time.monotonic() if now is None else float(now)
        return mono - self._last_frame_monotonic <= self.stale_timeout_s
