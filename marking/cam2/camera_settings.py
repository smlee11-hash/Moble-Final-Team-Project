from dataclasses import asdict, dataclass
import json
from pathlib import Path


@dataclass(frozen=True)
class CameraSettings:
    """The camera settings saved by R5 Station v0.4.12."""

    index: int = 0
    width: int = 1920
    height: int = 1080
    backend: str = 'DSHOW'
    pixel_format: str = 'MJPG'
    fps: int = 30
    focus_mode: str = 'auto'
    focus: int = 0
    exposure: int | None = None

    @classmethod
    def load(cls, path: Path):
        try:
            values = json.loads(path.read_text(encoding='utf-8'))
            settings = cls(**values)
            numeric = [(settings.index, 0, 15), (settings.width, 320, 4096),
                       (settings.height, 240, 4096), (settings.fps, 0, 60),
                       (settings.focus, 0, 10000)]
            if (settings.backend in ('DSHOW', 'MSMF', 'AUTO') and
                    settings.pixel_format in ('MJPG', 'YUY2', 'AUTO') and
                    settings.focus_mode in ('auto', 'manual', 'driver') and
                    (settings.exposure is None or (type(settings.exposure) is int and -20 <= settings.exposure <= 0)) and
                    all(type(value) is int and low <= value <= high for value, low, high in numeric)):
                return settings
        except (OSError, ValueError, TypeError):
            pass
        return cls()

    def save(self, path: Path):
        path.parent.mkdir(parents=True, exist_ok=True)
        temporary = path.with_suffix('.tmp')
        temporary.write_text(json.dumps(asdict(self), indent=2), encoding='utf-8')
        temporary.replace(path)

    def start(self, camera):
        camera.start(simulated=False, index=self.index, width=self.width, height=self.height,
                     backend=self.backend, pixel_format=self.pixel_format, fps=self.fps,
                     autofocus=self.focus_mode == 'auto',
                     focus=self.focus if self.focus_mode == 'manual' else None,
                     exposure=self.exposure)
