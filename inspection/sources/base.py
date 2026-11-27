"""영상 입력 공통 틀. 가상(sim)과 실물(camera), 사진 폴더(folder)를 이 틀 하나로 갈아 끼운다.

판정·화면·저장 코드는 FrameSource 만 보고, 어떤 입력인지 모른다.
"""
from __future__ import annotations

from abc import ABC, abstractmethod
from dataclasses import dataclass

import numpy as np


@dataclass(frozen=True)
class CameraObservation:
    """원본 수신 스레드에서 본 원판 외곽과 연속 추적 번호."""

    centers: tuple[tuple[float, float], ...]
    edge: bool
    mm_per_px: float
    track_id: int | None = None


@dataclass
class Frame:
    image: np.ndarray        # BGR
    t: float                 # 받은 시각 (time.monotonic) — 최신성·카메라 끊김 판단
    index: int               # 입력이 매긴 프레임 번호
    truth: dict | None = None  # sim 만: 화면에 있는 원판의 정답. 판정 코드는 쓰지 않음(시험 전용)
    name: str = ""           # folder: 파일 이름
    sequence_gap: bool = False  # 순서대로 읽던 중 버퍼가 가득 차 중간 영상을 건너뜀
    camera_observation: CameraObservation | None = None
    capture_drops: int = 0


class FrameSource(ABC):
    kind = "base"
    #: True 면 프레임마다 서로 다른 장면(사진 폴더) → 추적 없이 한 장씩 판정
    independent_frames = False

    @abstractmethod
    def open(self) -> None: ...

    @abstractmethod
    def read(self) -> Frame | None:
        """다음 프레임. 아직 새 영상이 없으면 None (기다리는 시간은 짧게)."""

    @abstractmethod
    def close(self) -> None: ...

    def info(self) -> dict:
        return {"kind": self.kind}

    def __enter__(self):
        self.open()
        return self

    def __exit__(self, *exc):
        self.close()


class SourceError(RuntimeError):
    """입력을 열 수 없을 때 (메시지는 한국어로 원인·해결 방법)"""


def make_source(cfg: dict, kind: str | None = None, **kw) -> FrameSource:
    kind = kind or cfg["source"]["type"]
    if kind == "sim":
        from .sim import SimSource
        return SimSource(cfg, **kw)
    if kind == "camera":
        from .camera import CameraSource
        return CameraSource(cfg, **kw)
    if kind == "folder":
        from .folder import FolderSource
        return FolderSource(cfg, **kw)
    raise SourceError(f"알 수 없는 입력 종류: {kind} (sim / camera / folder 중 하나)")
