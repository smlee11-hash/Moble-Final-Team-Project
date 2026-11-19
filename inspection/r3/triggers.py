"""IR 센서/PLC의 원판 진입 신호를 안전하게 검사 통과(pass)로 바꾼다.

IR 센서의 5/12/24 V 선을 PC에 직접 연결하지 않는다. PLC, 절연 USB I/O,
또는 아두이노가 전기 신호를 받아 MQTT/시리얼/네트워크 메시지로 전달하고,
그 메시지를 받는 쪽에서 ``trigger()``를 호출한다.
"""
from __future__ import annotations

from collections import deque
from dataclasses import dataclass
import time

from ..core.pipeline import InspectionResult
from .pass_aggregator import PassAggregator


class TriggerIgnored(RuntimeError):
    """센서 채터링이나 같은 PLC 메시지 재전송을 안전하게 무시했다."""


@dataclass(frozen=True)
class TriggerReceipt:
    inspection_id: str
    session_id: str
    pass_seq: int
    capture_delay_s: float
    capture_starts_at: float


class TriggeredPassController:
    """IR 진입 신호의 중복을 막고, 센서→카메라 거리만큼 기다린 뒤 검사한다."""

    def __init__(self, aggregator: PassAggregator, *, debounce_ms: int = 150,
                 sensor_to_camera_mm: float = 0.0, belt_speed_mm_s: float = 50.0):
        if debounce_ms < 0:
            raise ValueError("debounce_ms는 0 이상이어야 합니다")
        if sensor_to_camera_mm < 0 or belt_speed_mm_s <= 0:
            raise ValueError("센서 거리와 벨트 속도를 확인하세요")
        self.aggregator = aggregator
        self.debounce_s = debounce_ms / 1000.0
        self.sensor_to_camera_mm = float(sensor_to_camera_mm)
        self.belt_speed_mm_s = float(belt_speed_mm_s)
        self._last_trigger_at = float("-inf")
        self._capture_starts_at: float | None = None
        self._seen_ids: deque[str] = deque(maxlen=100)

    @property
    def active(self) -> bool:
        return self.aggregator.active

    @property
    def waiting_for_camera(self) -> bool:
        return self.active and self._capture_starts_at is not None and time.monotonic() < self._capture_starts_at

    @property
    def wait_remaining_s(self) -> float:
        if self._capture_starts_at is None:
            return 0.0
        return max(0.0, self._capture_starts_at - time.monotonic())

    def trigger(self, *, source: str, trigger_id: str | int | None = None,
                now: float | None = None, triggered_at: str | None = None) -> TriggerReceipt:
        """PLC/IR 진입 신호 하나를 받는다. 같은 신호의 중복은 열지 않는다."""
        now = time.monotonic() if now is None else float(now)
        key = None if trigger_id is None else str(trigger_id)
        if key is not None and key in self._seen_ids:
            raise TriggerIgnored("같은 센서 신호를 이미 처리했습니다")
        if now - self._last_trigger_at < self.debounce_s:
            raise TriggerIgnored("센서 신호가 너무 빨리 반복되어 무시했습니다")
        if self.active:
            raise TriggerIgnored("앞 원판을 아직 검사 중이라 새 신호를 보류했습니다")

        opened = self.aggregator.begin(trigger_source=source, trigger_id=key, triggered_at=triggered_at)
        self._last_trigger_at = now
        if key is not None:
            self._seen_ids.append(key)
        delay = self.sensor_to_camera_mm / self.belt_speed_mm_s
        self._capture_starts_at = now + delay
        return TriggerReceipt(opened["inspectionId"], opened["sessionId"], opened["passSeq"], delay, self._capture_starts_at)

    def add_frame(self, result: InspectionResult, *, now: float | None = None) -> dict | None:
        """카메라 프레임을 넘긴다. 센서와 카메라 사이 대기 중인 프레임은 버린다."""
        if not self.active:
            return None
        now = time.monotonic() if now is None else float(now)
        if self._capture_starts_at is not None and now < self._capture_starts_at:
            return None
        event = self.aggregator.add(result)
        if event is not None:
            self._capture_starts_at = None
        return event

    def fail(self, reason: str) -> dict:
        """카메라 중단이나 촬영 시간 초과로 진행 중인 검사를 끝낸다."""
        event = self.aggregator.finalize(failure_reason=reason)
        self._capture_starts_at = None
        return event
