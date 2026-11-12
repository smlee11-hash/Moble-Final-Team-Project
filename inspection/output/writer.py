"""결과 저장: results/YYYY-MM-DD.jsonl (이벤트 한 줄씩) + captures/YYYY-MM-DD/ 판정 순간 이미지."""
from __future__ import annotations

from datetime import datetime
from pathlib import Path

import cv2
import numpy as np

from ..settings import resolve
from .events import to_json_line


def imwrite(path: Path, img: np.ndarray) -> bool:
    """한글 경로도 되는 저장"""
    path.parent.mkdir(parents=True, exist_ok=True)
    ok, buf = cv2.imencode(path.suffix or ".png", img)
    if ok:
        buf.tofile(str(path))
    return ok


class ResultWriter:
    def __init__(self, cfg: dict, enabled: bool = True):
        o = cfg["output"]
        self.enabled = enabled
        self.results_dir = resolve(o["results_dir"])
        self.captures_dir = resolve(o["captures_dir"])
        self.save_images = o.get("save_images", "all")
        self.save_debug_ng = bool(o.get("save_debug_ng", True))
        self._fh = None
        self._day = None

    def _file(self):
        day = datetime.now().strftime("%Y-%m-%d")
        if day != self._day:
            if self._fh:
                self._fh.close()
            self.results_dir.mkdir(parents=True, exist_ok=True)
            self._fh = open(self.results_dir / f"{day}.jsonl", "a", encoding="utf-8")
            self._day = day
        return self._fh

    @property
    def jsonl_path(self) -> Path:
        return self.results_dir / f"{datetime.now():%Y-%m-%d}.jsonl"

    def save_capture(self, ev: dict, roi_img: np.ndarray | None, debug_img: np.ndarray | None) -> str | None:
        """판정 순간 이미지 저장. 반환: 저장한 상대 경로 (이벤트의 image 값)"""
        if not self.enabled or roi_img is None:
            return None
        result = ev.get("result", "UNKNOWN")
        if self.save_images == "none" or (self.save_images == "ng" and result == "OK"):
            return None
        no = ev.get("disc_no")
        name = f"{ev['seq']:06d}_{no:02d}_{result}" if isinstance(no, int) else f"{ev['seq']:06d}_xx_{result}"
        day_dir = self.captures_dir / f"{datetime.now():%Y-%m-%d}"
        p = day_dir / f"{datetime.now():%H%M%S}_{name}.png"
        imwrite(p, roi_img)
        if self.save_debug_ng and debug_img is not None and result != "OK":
            imwrite(p.with_name(p.stem + "_debug.png"), debug_img)
        try:
            return str(p.relative_to(resolve(".")))
        except ValueError:
            return str(p)

    def write(self, ev: dict):
        if not self.enabled:
            return
        f = self._file()
        f.write(to_json_line(ev) + "\n")
        f.flush()

    def close(self):
        if self._fh:
            self._fh.close()
            self._fh = None
