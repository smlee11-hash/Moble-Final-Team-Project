"""Preview a fixed desk slot binding. This module does not contact the robot."""
from dataclasses import dataclass
import json
import math

from .bench_vision import EMPTY
from .model import DEFAULT_SETTINGS


DEFAULT_SLOT_LINK = DEFAULT_SETTINGS.with_name("desk_slot_link.json")


@dataclass(frozen=True)
class DeskSlotLink:
    pallet: str
    screen_slot: int
    layout_signature: dict
    approach_pose: str
    place_pose: str
    pickup_preview_radius_px: float

    @classmethod
    def load(cls, path=DEFAULT_SLOT_LINK):
        if not path.is_file():
            return None
        data = json.loads(path.read_text(encoding="utf-8"))
        link = cls(**data)
        if (link.pallet not in ("A", "B") or type(link.screen_slot) is not int
                or not 1 <= link.screen_slot <= 4
                or (link.approach_pose, link.place_pose) != ("PLACE_ABOVE", "PLACE")
                or not isinstance(link.layout_signature, dict)
                or type(link.pickup_preview_radius_px) not in (int, float)
                or not math.isfinite(link.pickup_preview_radius_px)
                or link.pickup_preview_radius_px <= 0):
            raise ValueError("책상 슬롯 연결 설정을 확인하세요.")
        return link

    def preview(self, pallet, layout, observation):
        if pallet != self.pallet:
            return "선택한 팔레트에 연결된 티칭 자세 없음"
        if layout_signature(layout) != self.layout_signature:
            return "연결 확인 때와 구역 또는 영상 설정이 다릅니다"
        if observation.pick_offset is None:
            return "픽업 기준과 현재 원판 중심을 확인해야 합니다"
        if math.hypot(*observation.pick_offset) > self.pickup_preview_radius_px:
            return "픽업이 기준점 밖입니다 · 로봇 좌표 보정 필요"
        if not observation.pallet_visible or observation.slot_states[self.screen_slot - 1] != EMPTY:
            return f"{self.pallet} 화면 {self.screen_slot}번의 빈 상태를 확인할 수 없습니다"
        return f"{self.pallet} 화면 {self.screen_slot}번 → {self.approach_pose} → {self.place_pose}"


def layout_signature(layout):
    return {"source": layout.source, "frameSize": list(layout.size),
            "regionsPx": {name: list(rect) for name, rect in layout.regions.items()},
            "detectorSettings": layout.detector_settings, "brightnessPercent": layout.brightness_percent}
