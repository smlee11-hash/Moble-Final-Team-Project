"""화면 좌표와 원본 픽셀 좌표 변환. 로봇/mm 좌표를 계산하지 않는다."""
from dataclasses import dataclass, field
import json
import math
from pathlib import Path


REGIONS = ("PICK", "A", "B")
BRIGHTNESS_MIN, BRIGHTNESS_MAX, BRIGHTNESS_DEFAULT = 25, 400, 100
DEFAULT_SETTINGS = Path(__file__).resolve().parents[2] / "local_data" / "r4_cam3_view" / "regions.json"


def fit_image(view_size, image_size):
    vw, vh = view_size
    iw, ih = image_size
    if min(vw, vh, iw, ih) <= 0:
        raise ValueError("화면과 영상 크기는 양수여야 합니다")
    scale = min(vw / iw, vh / ih)
    return scale, (vw - iw * scale) / 2, (vh - ih * scale) / 2


def image_point(point, view_size, image_size):
    scale, ox, oy = fit_image(view_size, image_size)
    x, y = (point[0] - ox) / scale, (point[1] - oy) / scale
    iw, ih = image_size
    if not (0 <= x < iw and 0 <= y < ih):
        return None
    return int(x), int(y)


def rectangle(start, end, image_size):
    iw, ih = image_size
    x0, x1 = sorted((start[0], end[0]))
    y0, y1 = sorted((start[1], end[1]))
    x0, y0 = max(0, x0), max(0, y0)
    x1, y1 = min(iw - 1, x1), min(ih - 1, y1)
    rect = (x0, y0, x1 - x0 + 1, y1 - y0 + 1)
    validate_rect(rect, image_size)
    return rect


def validate_rect(rect, image_size):
    if not isinstance(rect, (list, tuple)) or len(rect) != 4 or any(type(n) is not int for n in rect):
        raise ValueError("영역은 정수 x, y, 폭, 높이 네 값이어야 합니다")
    x, y, w, h = rect
    iw, ih = image_size
    if x < 0 or y < 0 or w < 20 or h < 20 or x + w > iw or y + h > ih:
        raise ValueError("영역은 원본 영상 안에서 가로·세로 20픽셀 이상이어야 합니다")


def is_fresh(received_at, now, healthy):
    return bool(healthy and received_at is not None and 0 <= now - received_at <= 1.0)


def pixel_distance(points):
    if len(points) != 2:
        return None
    return math.dist(points[0], points[1])


def validate_detector_settings(options):
    defaults = {"edgeThreshold": 65, "minDiameterPx": 16}
    if not isinstance(options, dict) or any(key not in defaults for key in options):
        raise ValueError("검출 설정 형식을 확인하세요")
    result = {**defaults, **options}
    for key, lo, hi in (("edgeThreshold", 15, 160), ("minDiameterPx", 4, 500)):
        if type(result[key]) is not int or not lo <= result[key] <= hi:
            raise ValueError("검출 설정 범위를 확인하세요")
    return result


def validate_brightness(value):
    if type(value) is not int or not BRIGHTNESS_MIN <= value <= BRIGHTNESS_MAX:
        raise ValueError("영상 밝기는 25~400%의 정수여야 합니다")
    return value


@dataclass
class Layout:
    source: str
    size: tuple
    regions: dict = field(default_factory=dict)
    detector_settings: dict = field(default_factory=lambda: {"edgeThreshold": 65, "minDiameterPx": 16})

    brightness_percent: int = BRIGHTNESS_DEFAULT

    def set_region(self, name, rect):
        if name not in REGIONS:
            raise ValueError("알 수 없는 구역 이름입니다")
        validate_rect(rect, self.size)
        self.regions[name] = tuple(rect)

    def save(self, path):
        for name, rect in self.regions.items():
            if name not in REGIONS:
                raise ValueError("알 수 없는 구역 이름입니다")
            validate_rect(rect, self.size)
        data = {"schemaVersion": 1, "source": self.source, "frameSize": list(self.size),
                "regionsPx": self.regions, "detectorSettings": validate_detector_settings(self.detector_settings),
                "brightnessPercent": validate_brightness(self.brightness_percent)}
        path = Path(path)
        path.parent.mkdir(parents=True, exist_ok=True)
        temporary = path.with_suffix(path.suffix + ".tmp")
        temporary.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
        temporary.replace(path)

    @classmethod
    def load(cls, path, source, size):
        data = json.loads(Path(path).read_text(encoding="utf-8"))
        if not isinstance(data, dict) or type(data.get("schemaVersion")) is not int or data["schemaVersion"] != 1:
            raise ValueError("지원하지 않는 설정 파일입니다")
        if data.get("source") != source or data.get("frameSize") != list(size):
            raise ValueError("카메라/영상 크기가 다릅니다. 현재 영상에서 구역을 다시 지정하세요")
        regions = data.get("regionsPx")
        if not isinstance(regions, dict):
            raise ValueError("영역 설정이 올바르지 않습니다")
        result = cls(source, tuple(size))
        result.detector_settings = validate_detector_settings(data.get("detectorSettings", {}))
        result.brightness_percent = validate_brightness(data.get("brightnessPercent", BRIGHTNESS_DEFAULT))
        for name, rect in regions.items():
            result.set_region(name, rect)
        return result
