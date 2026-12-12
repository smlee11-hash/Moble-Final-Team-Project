"""자동 검사 한 건당 WPF에서 조회할 대표 사진을 로컬에 저장한다."""
from __future__ import annotations

from collections import deque
from concurrent.futures import ThreadPoolExecutor
import logging
from pathlib import Path
from tempfile import NamedTemporaryFile
from threading import BoundedSemaphore
import time

import cv2

from ..core.align import mm_to_image_affine, project_mm, sticker_fits
from ..core.pipeline import InspectionResult
from ..sources.base import Frame
from .pass_aggregator import MIN_PATTERN_SCORE

log = logging.getLogger(__name__)
PhotoSample = tuple[Frame, InspectionResult]


def representative_frame(event: dict, audit: dict, images: dict[int, PhotoSample]) -> int | None:
    """판정에 투표한 같은 번호 중 결과가 일치하고 화면 중앙에 가까운 사진을 우선한다."""
    if event["type"] != "INSPECTED" or event["inspectionId"] != audit["inspectionId"]:
        return None
    states = {defect["die"]: defect["type"] for defect in event["defects"]}
    min_quality = audit["frameSummary"]["minQuality"]
    candidates = []
    for entry in audit["frames"]:
        index = entry["cameraFrame"]
        if not entry["selected"] or entry["discNo"] != event["discNo"] or index not in images:
            continue
        quality = entry["quality"]
        if quality["score"] < min_quality or quality["pattern"] < MIN_PATTERN_SCORE:
            continue
        frame, result = images[index]
        match = result.fiducial
        if not result.ok or match is None or not sticker_fits(match, frame.image.shape):
            continue
        cx, cy = match.center
        height, width = frame.image.shape[:2]
        distance = (cx - width / 2) ** 2 + (cy - height / 2) ** 2
        agrees = all(die.state == states.get(f"D{die.id}", "OK") for die in result.dies)
        candidates.append((not agrees, distance, index))
    return min(candidates)[2] if candidates else None


class PassPhotos:
    def __init__(self, directory: Path, max_frames: int):
        self.directory = directory
        self._frames: deque[PhotoSample] = deque(maxlen=max_frames)
        self._writer = ThreadPoolExecutor(max_workers=1, thread_name_prefix="cam1-photo")
        self._slots = BoundedSemaphore(4)

    def remember(self, frame: Frame, result: InspectionResult) -> None:
        if result.ok:
            self._frames.append((frame, result))

    def finish(self, event: dict, audit: dict) -> None:
        images = {frame.index: (frame, result) for frame, result in self._frames}
        self._frames.clear()
        if event["type"] != "INSPECTED":
            return
        inspection_id = event["inspectionId"]
        index = representative_frame(event, audit, images)
        if index is None:
            log.warning("CAM1 대표 사진 후보 없음 · %s", inspection_id)
            return
        if not self._slots.acquire(blocking=False):
            log.warning("CAM1 사진 저장 대기열 가득 참 · %s", inspection_id)
            return
        frame, result = images[index]
        try:
            self._writer.submit(self._save, frame, result, event, time.monotonic())
        except (OSError, RuntimeError):
            self._slots.release()
            log.exception("CAM1 사진 저장 요청 실패 · %s", inspection_id)

    def close(self) -> None:
        self._writer.shutdown()

    def _save(self, frame: Frame, result: InspectionResult, event: dict, queued_at: float) -> None:
        inspection_id = event["inspectionId"]
        try:
            self._write_jpeg(frame, result, event)
        except (OSError, ValueError, cv2.error):
            log.exception("CAM1 대표 사진 저장 실패 · %s", inspection_id)
        else:
            log.info("CAM1 대표 사진 저장 · %s · 대기 포함 %.0f ms",
                     inspection_id, (time.monotonic() - queued_at) * 1000)
        finally:
            self._slots.release()

    def _write_jpeg(self, frame: Frame, result: InspectionResult, event: dict) -> None:
        image = frame.image
        if event["defects"]:
            image = image.copy()
            transform = mm_to_image_affine(result.fiducial)
            marker_size = max(16, min(image.shape[:2]) // 45)
            for defect in event["defects"]:
                mark = defect["markMm"]
                pixel, = project_mm(transform, [(mark["x"], mark["y"])])
                center = tuple(round(value) for value in pixel)
                color = (255, 70, 25) if defect["type"] == "BRIDGE" else (30, 30, 240)
                cv2.drawMarker(image, center, (255, 255, 255), cv2.MARKER_CROSS, marker_size, 5, cv2.LINE_AA)
                cv2.drawMarker(image, center, color, cv2.MARKER_CROSS, marker_size, 3, cv2.LINE_AA)

        ok, jpeg = cv2.imencode(".jpg", image)
        if not ok:
            raise ValueError("JPEG 인코딩 실패")
        self.directory.mkdir(parents=True, exist_ok=True)
        target = self.directory / f"{event['inspectionId']}.jpg"
        with NamedTemporaryFile(dir=self.directory, suffix=".tmp", delete=False) as staging:
            temporary = Path(staging.name)
        try:
            temporary.write_bytes(jpeg.tobytes())
            temporary.replace(target)
        finally:
            temporary.unlink(missing_ok=True)
