"""D7 진입 이후 CAM1 판정용 프레임을 수집한다."""
from __future__ import annotations

import math
import time

from ..core.fiducials import to_gray
from ..core.geometry import DISC_D
from ..core.pipeline import Inspector
from ..core.tracker import DiscTracker, Track
from ..sources.base import Frame
from .service import R3Coordinator
from .triggers import TriggerReceipt


class TriggeredCamera:
    def __init__(self, cfg: dict, coordinator: R3Coordinator):
        self.cfg = cfg
        self.coordinator = coordinator
        self.inspector = Inspector(cfg)
        self.capture_timeout_s = float(cfg.get("r3", {}).get("capture_timeout_s", 2.0))
        if not math.isfinite(self.capture_timeout_s) or self.capture_timeout_s <= 0:
            raise ValueError("r3.capture_timeout_s는 0보다 큰 값이어야 합니다")
        self._tracker: DiscTracker | None = None
        self._receipt: TriggerReceipt | None = None
        self._entry_at = 0.0

    def start(self, payload: dict, *, received_at: float) -> TriggerReceipt:
        receipt = self.coordinator.handle_entry_signal(payload, now=received_at)
        self._receipt = receipt
        self._entry_at = received_at
        return receipt

    def on_frame(self, frame: Frame) -> dict | None:
        self.coordinator.observe_frame(now=frame.t)
        receipt = self._receipt
        if receipt is None or frame.t < receipt.capture_starts_at:
            return None
        if frame.t > receipt.capture_starts_at + self.capture_timeout_s:
            return self.expire(now=frame.t)

        gray = to_gray(frame.image)
        if self._tracker is None or (self._tracker.h, self._tracker.w) != gray.shape:
            self._tracker = DiscTracker(self.cfg, gray.shape)
        centers = self._tracker.detect(gray)  # 화면 경계에 잘린 원판은 detect()에서 제외
        if len(centers) > 1:
            return None
        if centers:
            x, y = centers[0]
            result = self.inspector.inspect(gray, roi=self._tracker.roi(Track(0, x, y)))
        else:
            # 반사광 때문에 원판 외곽이 배경과 합쳐지면 기준 마크로 원판 범위를 추정한다.
            result = self.inspector.inspect(gray)
            fiducial = result.fiducial
            if fiducial is None:
                return None
            x, y = fiducial.center
            radius = (DISC_D / 2 + 1.0) * fiducial.px_per_mm
            h, w = gray.shape
            if min(x, y, w - x, h - y) < radius:
                return None
        event = self.coordinator.on_inspection_frame(result, now=frame.t)
        if event is not None:
            self._receipt = None
        return event

    def expire(self, *, now: float | None = None) -> dict | None:
        receipt = self._receipt
        if receipt is None:
            return None
        now = time.monotonic() if now is None else now
        if now - self._entry_at > self.coordinator.stale_timeout_s and not self.coordinator.camera_fresh(now=now):
            reason = "CAM1_STALE"
        elif now > receipt.capture_starts_at + self.capture_timeout_s:
            reason = "CAPTURE_TIMEOUT"
        else:
            return None
        self._receipt = None
        return self.coordinator.fail_active_pass(reason)
