"""Fresh, full-ROI empty observations independent of pallet tracking/motion."""
from collections import deque
import json
import math

import cv2
import numpy as np


class StationClearance:
    def __init__(self, reference, roi, frame_size, max_age=1.0):
        self.roi = tuple(roi)
        self.frame_size = tuple(frame_size)
        x, y, w, h = self.roi
        if (len(self.frame_size) != 2 or min(x, y) < 0 or min(w, h) < 40
                or x+w > self.frame_size[0] or y+h > self.frame_size[1]):
            raise ValueError('Invalid station clearance ROI')
        if reference.dtype != np.uint8 or reference.shape != (h, w) or reference.std() < 10:
            raise ValueError('Invalid unobscured empty-tray reference')
        self.reference = cv2.GaussianBlur(reference, (5, 5), 0).astype(np.float32)
        self.max_age = max_age
        self.frames = deque(maxlen=3)
        self.last_capture = -math.inf
        self.reason = 'Waiting for fresh pickup-tray images'
        self.camera_valid = True

    @classmethod
    def load(cls, path, vision, frame_size, camera, backend):
        with np.load(path, allow_pickle=False) as archive:
            metadata = json.loads(str(archive['metadata'].item()))
            reference = archive['emptyGray'].copy()
        if (metadata.get('schema') != 1 or metadata.get('frame') != list(frame_size)
                or metadata.get('camera') != camera or metadata.get('backend') != backend
                or metadata.get('roi') != list(vision.regions.get('PICK', ()))):
            raise ValueError('Station clearance camera/ROI differs from this setup')
        result = cls(reference, metadata['roi'], frame_size)
        result.metadata = metadata
        return result

    def validate_camera(self, camera):
        # Exposure/focus changes invalidate this observation reference, not the
        # existing robot route. Fall back to the original standby-only report.
        self.camera_valid = all(abs(camera.get(prop)-self.metadata[key]) <= .5
                                for prop, key in ((cv2.CAP_PROP_FOCUS, 'focus'),
                                                  (cv2.CAP_PROP_BRIGHTNESS, 'hardwareBrightness')))
        if not self.camera_valid:
            self.reset('Camera settings differ; early empty reporting disabled')
        return self.camera_valid

    def reset(self, reason='Waiting for three fresh post-lift images'):
        self.frames.clear()
        self.reason = reason

    def observe(self, frame, captured, now):
        if (not self.camera_valid or not math.isfinite(captured) or not math.isfinite(now)
                or captured <= self.last_capture or captured > now or now-captured > self.max_age):
            self.reset('No new, fresh tray image')
            return False
        self.last_capture = captured
        if (frame is None or frame.dtype != np.uint8
                or frame.shape != (self.frame_size[1], self.frame_size[0], 3)):
            self.reset('Tray image unavailable')
            return False
        x, y, w, h = self.roi
        crop = cv2.cvtColor(frame[y:y+h, x:x+w], cv2.COLOR_BGR2GRAY)
        sample = cv2.GaussianBlur(crop, (5, 5), 0).astype(np.float32)
        difference = sample-self.reference
        lighting = float(np.median(difference))
        error = np.abs(difference-lighting)
        # Local checks reject a gripper, hand or partial wafer at the ROI rim
        # even if a whole-image mean would call most of the tray empty.
        clear = (crop.std() >= 10 and abs(lighting) <= 32 and error.mean() <= 5
                 and np.mean(error > 20) <= .05)
        if clear:
            clear = all(error[a:a+20, b:b+20].mean() <= 20
                        for a in range(0, h, 20) for b in range(0, w, 20))
        if not clear:
            self.reset('Tray occupied or obscured; transfer continues')
            return False
        if self.frames and captured-self.frames[-1] > .25:
            self.frames.clear()
        self.frames.append(captured)
        confirmed = len(self.frames) == 3 and captured-self.frames[0] <= 1
        self.reason = 'Fresh tray EMPTY' if confirmed else 'Waiting for three fresh tray images'
        return confirmed
