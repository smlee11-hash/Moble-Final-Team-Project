"""Store station coordinates independently of a live controller session."""
from dataclasses import asdict, dataclass
import json
import math
from pathlib import Path
from tempfile import NamedTemporaryFile

from r5.plotter import MAX_XY_FEED_MM_MIN, MIN_XY_FEED_MM_MIN


def vector(values, size):
    if (not isinstance(values, list) or len(values) != size or
            any(type(value) not in (float, int) or not math.isfinite(value) for value in values)):
        raise ValueError('저장한 설정의 좌표 형식이 올바르지 않습니다.')
    return values


@dataclass
class AlignmentProfile:
    camera: dict
    camera_settings: dict
    port: str
    pose: list
    work: dict
    wco: list
    up: float
    down: float
    park: list
    feed: int
    belt_rows: tuple[int, int] | None = None
    belt_x_padding: tuple[int, int] = (0, 0)

    @classmethod
    def load(cls, path: Path, point_names):
        try:
            data = json.loads(path.read_text(encoding='utf-8'))
            if not isinstance(data, dict) or data.pop('schema', None) != 'cam2-alignment-v1':
                raise ValueError('지원하지 않는 설정 파일 형식입니다.')
            profile = cls(**data)
            if (not isinstance(profile.camera, dict) or not isinstance(profile.camera_settings, dict) or
                    not isinstance(profile.port, str) or not isinstance(profile.work, dict) or
                    profile.work.keys() - set(point_names)):
                raise ValueError('저장한 장치 정보 또는 보정점이 올바르지 않습니다.')
            if not isinstance(profile.pose, list) or len(profile.pose) != 3:
                raise ValueError('저장한 카메라 기준점 형식이 올바르지 않습니다.')
            for row in profile.pose:
                vector(row, 3)
            if profile.pose[2] != [0, 0, 1]:
                raise ValueError('저장한 카메라 기준점 형식이 올바르지 않습니다.')
            for point in profile.work.values():
                vector(point, 2)
            vector(profile.park, 2)
            vector(profile.wco, 3)
            vector([profile.up, profile.down], 2)
            if profile.belt_rows is not None:
                rows = profile.belt_rows
                if (not isinstance(rows, list) or len(rows) != 2 or
                        any(type(row) is not int for row in rows) or not 0 <= rows[0] < rows[1]):
                    raise ValueError('저장한 벨트 경계의 픽셀 값이 올바르지 않습니다.')
                profile.belt_rows = tuple(rows)
            padding = profile.belt_x_padding
            if (not isinstance(padding, (tuple, list)) or len(padding) != 2 or
                    any(type(value) is not int or value < 0 for value in padding) or
                    (any(padding) and profile.belt_rows is None)):
                raise ValueError('저장한 벨트 좌우 여유의 픽셀 값이 올바르지 않습니다.')
            profile.belt_x_padding = tuple(padding)
            if (abs(profile.up - profile.down) < .05 or type(profile.feed) is not int
                    or not MIN_XY_FEED_MM_MIN <= profile.feed <= MAX_XY_FEED_MM_MIN):
                raise ValueError('저장한 Z 높이 또는 이동 속도가 올바르지 않습니다.')
            return profile
        except FileNotFoundError:
            raise ValueError('이 모드에서 저장한 마킹 설정이 없습니다.') from None
        except (OSError, TypeError, ValueError, OverflowError) as error:
            raise ValueError(f'마킹 설정을 읽을 수 없습니다. {error}') from error

    def save(self, path: Path):
        path.parent.mkdir(parents=True, exist_ok=True)
        data = asdict(self)
        if self.belt_rows is None:
            del data['belt_rows']
        if not any(self.belt_x_padding):
            del data['belt_x_padding']
        content = json.dumps({'schema': 'cam2-alignment-v1', **data}, ensure_ascii=False,
                             indent=2, allow_nan=False)
        temporary = None
        try:
            with NamedTemporaryFile(mode='w', encoding='utf-8', dir=path.parent, suffix='.tmp',
                                    delete=False) as handle:
                temporary = Path(handle.name)
                handle.write(content + '\n')
            temporary.replace(path)
        finally:
            if temporary is not None:
                temporary.unlink(missing_ok=True)
