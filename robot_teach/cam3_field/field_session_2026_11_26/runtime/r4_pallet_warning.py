"""Local warning from fresh, intentionally visible pallet observations only."""
import math


class PalletWarnings:
    def __init__(self, seconds=5.0):
        self.seconds = seconds
        self.missing_since = {}
        self.good_frames = {}
        self.last_capture = -math.inf
        self.active = set()

    def observe(self, records, now, captured, enabled=True):
        if not enabled or captured is None or not 0 <= now-captured <= 1:
            # Camera failures and deliberate robot occlusion are separate cases.
            self.missing_since.clear()
            self.good_frames.clear()
            return
        if captured <= self.last_capture:
            return
        if captured-self.last_capture > 1:
            self.missing_since.clear()
            self.good_frames.clear()
        self.last_capture = captured
        for name, record in records.items():
            visible = record.scene is not None and record.scene.pallet_visible
            if visible:
                self.missing_since.pop(name, None)
                self.good_frames[name] = self.good_frames.get(name, 0)+1
                if self.good_frames[name] >= 3:
                    self.active.discard(name)
                    self.missing_since.pop(name, None)
            else:
                self.good_frames[name] = 0
                first = self.missing_since.setdefault(name, captured)
                if captured-first >= self.seconds:
                    self.active.add(name)

    def text(self):
        if not self.active:
            return ''
        return 'WARNING: pallet '+', '.join(sorted(self.active))+' not tracked for 5s; check CAM3/pallet. Slots remain UNKNOWN.'
