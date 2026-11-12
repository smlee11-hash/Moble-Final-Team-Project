"""사진 폴더: 정지 사진을 한 장씩 판정 (실물 카메라로 찍은 사진 시험용).

사진마다 다른 장면으로 보고(independent_frames), 추적 없이 사진 한 장 = 판정 한 번.
"""
from __future__ import annotations

import time
from pathlib import Path

import cv2
import numpy as np

from .base import Frame, FrameSource, SourceError

EXTS = {".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff"}


class FolderSource(FrameSource):
    kind = "folder"
    independent_frames = True

    def __init__(self, cfg: dict, path: str | Path | None = None, fps: float | None = None, loop: bool | None = None,
                 realtime: bool = True):
        s = cfg["source"]
        self.path = Path(path or s.get("folder_path") or "")
        self.fps = float(fps or s.get("folder_fps", 1.0))
        self.loop = bool(s.get("folder_loop", False) if loop is None else loop)
        self.realtime = realtime
        self.files: list[Path] = []
        self.i = 0

    def open(self):
        if not self.path.is_dir():
            raise SourceError(f"사진 폴더가 없습니다: {self.path}  (--folder 경로 또는 config source.folder_path 확인)")
        self.files = sorted(p for p in self.path.iterdir() if p.suffix.lower() in EXTS)
        if not self.files:
            raise SourceError(f"폴더에 사진(png/jpg/bmp/tif)이 없습니다: {self.path}")
        self.i = 0
        self.t0 = time.monotonic()

    def finished(self) -> bool:
        return not self.loop and self.i >= len(self.files)

    def read(self) -> Frame | None:
        if self.finished():
            return None
        if self.realtime:
            wait = self.t0 + self.i / self.fps - time.monotonic()
            if wait > 0:
                time.sleep(wait)
        p = self.files[self.i % len(self.files)]
        img = cv2.imdecode(np.fromfile(str(p), np.uint8), cv2.IMREAD_COLOR)  # 한글 경로도 읽힘
        idx = self.i
        self.i += 1
        if img is None:
            return None
        return Frame(img, time.monotonic(), idx, name=p.name)

    def close(self):
        pass

    def info(self):
        return {"kind": self.kind, "path": str(self.path), "count": len(self.files), "fps": self.fps}
