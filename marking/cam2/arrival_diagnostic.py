"""Record one CAM2 pass without writing images on the capture thread."""

import json
import queue
import threading
import time

import cv2


class ArrivalDiagnostic:
    duration = 45

    def __init__(self, folder, bounds, metadata, messages):
        self.folder = folder
        self.bounds = bounds
        self.deadline = time.monotonic() + self.duration
        self.messages = messages
        self.lock = threading.Lock()
        self.active = True
        self.jobs = queue.SimpleQueue()
        self.frame_slots = threading.BoundedSemaphore(8)
        self.note('start', search_roi_xyxy=list(bounds), **metadata)
        threading.Thread(target=self.write, name='CAM2-arrival-diagnostic').start()

    @staticmethod
    def row(event, stamp, fields):
        return {'event': event, 'recorded_monotonic_s': time.monotonic(),
                'frame_id': round(stamp * 1e9) if stamp is not None else None, **fields}

    def note(self, event, stamp=None, **fields):
        with self.lock:
            if self.active:
                self.jobs.put((self.row(event, stamp, fields), None))

    def captured(self, frame, stamp):
        with self.lock:
            if not self.active or stamp >= self.deadline:
                return
            row = self.row('captured', stamp, {})
            if self.frame_slots.acquire(blocking=False):
                self.jobs.put((row, frame))
            else:
                row['image_dropped'] = True
                self.jobs.put((row, None))

    def detected(self, result):
        stamp, detection, elapsed_ms, error, _ = result
        fiducials = getattr(detection, 'fiducials', None)
        self.note('detected', stamp, elapsed_ms=round(elapsed_ms, 2),
                  fiducials_px=fiducials.tolist() if fiducials is not None else None,
                  center_px=detection.pose[:2, 2].tolist() if detection is not None else None,
                  detection_kind=('fiducials' if fiducials is not None else 'outline') if detection is not None else None,
                  error=error or None)

    def stop(self, reason):
        with self.lock:
            if not self.active:
                return
            self.active = False
            self.jobs.put((self.row('stop', None, {'reason': reason}), None))
            self.jobs.put(None)

    def write(self):
        try:
            images = self.folder / 'frames'
            images.mkdir(parents=True)
            x0, y0, x1, y1 = self.bounds
            with (self.folder / 'events.jsonl').open('w', encoding='utf-8') as log:
                while (job := self.jobs.get()) is not None:
                    row, frame = job
                    if frame is not None:
                        try:
                            ok, data = cv2.imencode('.png', frame[y0:y1, x0:x1],
                                                    [cv2.IMWRITE_PNG_COMPRESSION, 1])
                            if not ok:
                                raise OSError('PNG 인코딩 실패')
                            name = f'{row["frame_id"]}.png'
                            (images / name).write_bytes(data.tobytes())
                            row['image'] = f'frames/{name}'
                        finally:
                            del frame, job
                            self.frame_slots.release()
                    log.write(json.dumps(row, ensure_ascii=False) + '\n')
            self.messages.put(f'도착 진단 저장 완료 · {self.folder}')
        except (OSError, cv2.error) as error:
            with self.lock:
                self.active = False
            self.messages.put(f'도착 진단 저장 실패 · {self.folder} · {error}')
