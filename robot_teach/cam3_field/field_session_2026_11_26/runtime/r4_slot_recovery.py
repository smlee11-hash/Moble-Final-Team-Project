"""Persist an interrupted pallet request and check the full pocket in new CAM3 frames."""
from dataclasses import dataclass
import hashlib
import json
import math
import os
from pathlib import Path
import tempfile


@dataclass(frozen=True)
class PendingSlot:
    cmd_id: str
    slot: str
    empty_seen: bool = False

    def __post_init__(self):
        if (not isinstance(self.cmd_id, str) or not 0 < len(self.cmd_id) <= 256
                or not isinstance(self.slot, str) or len(self.slot) != 2
                or self.slot[0] not in "AB" or self.slot[1] not in "1234"
                or type(self.empty_seen) is not bool):
            raise ValueError("Invalid saved pallet request.")


class RecoveryStore:
    def __init__(self, path):
        self.path = path

    @classmethod
    def for_line(cls, config, broker, port):
        setup = str(Path(config).resolve())
        if Path(config).is_file():
            data=json.loads(Path(config).read_text(encoding='utf-8-sig'))
            if data.get('stateIdentityConfig'):
                # A PC-local camera-index copy must keep the same pending
                # transfer/result/stop journals as its original configuration.
                setup=str(Path(data['stateIdentityConfig']).resolve())
        key = hashlib.sha256(json.dumps([setup, broker.casefold(), port]).encode()).hexdigest()
        root = Path(__file__).resolve().parents[4] / "local_data" / "r4_slot_recovery"
        return cls(root / (key + ".json"))

    def load(self):
        try:
            raw = self.path.read_text(encoding="utf-8")
        except FileNotFoundError:
            return None
        data = json.loads(raw)
        if not isinstance(data, dict) or data.get("schema") != 1:
            raise ValueError("Invalid R4 recovery file. Check the saved request before starting.")
        return PendingSlot(data.get("cmdId"), data.get("slot"), data.get("emptySeen", False))

    def save(self, pending):
        self.path.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=self.path.parent,
                                         prefix=self.path.name + ".", suffix=".tmp",
                                         delete=False) as output:
            temporary = Path(output.name)
            try:
                json.dump({"schema": 1, "cmdId": pending.cmd_id, "slot": pending.slot,
                           "emptySeen": pending.empty_seen}, output)
                output.flush()
                os.fsync(output.fileno())
            except BaseException:
                output.close()
                temporary.unlink(missing_ok=True)
                raise
        try:
            temporary.replace(self.path)
        finally:
            temporary.unlink(missing_ok=True)

    def clear(self):
        self.path.unlink(missing_ok=True)


PATCH_SIZE = 96
REFERENCE_NAME = "r4_recovery_empty_pockets.npz"


def pocket_quad(centers, index):
    """Cover the pocket and its rim, not just the normal occupancy marker box."""
    import numpy as np

    x, y = centers[index]
    pitch = min(math.dist(centers[index], center) for i, center in enumerate(centers) if i != index)
    half = pitch * .49
    return np.float32(((x-half, y-half), (x+half, y-half),
                       (x+half, y+half), (x-half, y+half)))


def pocket_patch(frame, motion, centers, index):
    import cv2
    import numpy as np

    if motion is None or motion.corners < 3:
        return None
    quad = np.float32(motion.points(pocket_quad(centers, index)))
    h, w = frame.shape[:2]
    if (not np.isfinite(quad).all() or not cv2.isContourConvex(quad)
            or cv2.contourArea(quad) < PATCH_SIZE**2
            or np.any(quad < 1) or np.any(quad >= (w-1, h-1))):
        return None
    last = PATCH_SIZE - 1
    to_square = cv2.getPerspectiveTransform(quad, np.float32(((0, 0), (last, 0), (last, last), (0, last))))
    return cv2.warpPerspective(frame, to_square, (PATCH_SIZE, PATCH_SIZE))


class PocketEmptyCheck:
    """Conservative template check. Missing or different camera references report UNKNOWN."""

    def __init__(self, folder, frame_size, records):
        import numpy as np

        self.references = {}
        path = folder / REFERENCE_NAME
        if not path.is_file():
            path = Path(__file__).with_name(REFERENCE_NAME)
        if not path.is_file():
            return
        with np.load(path, allow_pickle=False) as archive:
            if tuple(archive["frame"]) != tuple(frame_size):
                return
            for dock, record in records.items():
                pallet = record.vision.bench.pallets.get("A")
                if pallet is None:
                    continue
                centers = record.vision.pallet_tracking.reference_centers(pallet)
                baseline = archive[f"{dock}_centers"]
                patches = archive[f"{dock}_empty"]
                if (baseline.shape == (4, 2) and np.allclose(centers, baseline, rtol=0, atol=.5)
                        and patches.shape == (4, PATCH_SIZE, PATCH_SIZE, 3) and patches.dtype == np.uint8):
                    self.references[dock] = (centers, patches)

    def __call__(self, frame, record, index):
        import numpy as np

        if record.name not in self.references or not record.scene.pallet_visible:
            return False
        offsets = record.scene.pallet_offsets
        try:
            if offsets is None:
                return False
            record.field.corrected_place(str(index + 1), offsets[index])
        except ValueError:
            return False
        centers, references = self.references[record.name]
        patch = pocket_patch(frame, record.scene.pallet_motion, centers, index)
        if patch is None:
            return False
        y, x = np.ogrid[:PATCH_SIZE, :PATCH_SIZE]
        middle = (PATCH_SIZE - 1) / 2
        mask = (x-middle)**2 + (y-middle)**2 <= middle**2
        difference = patch.astype(np.int16) - references[index]
        lighting = np.median(difference[mask])
        error = np.max(np.abs(difference - lighting), axis=2)
        if abs(lighting) > 32 or np.mean(error[mask]) > 5 or np.mean(error[mask] > 20) > .05:
            return False
        # Local differences catch a wafer or obstruction at the rim even
        # when most of the pocket still looks like the empty reference.
        for y in range(0, PATCH_SIZE, 12):
            for x in range(0, PATCH_SIZE, 12):
                region = mask[y:y+12, x:x+12]
                if np.count_nonzero(region) >= 24 and np.mean(error[y:y+12, x:x+12][region] > 20) > .20:
                    return False
        return True
