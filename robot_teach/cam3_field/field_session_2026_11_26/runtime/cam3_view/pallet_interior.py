"""Fresh four-corner registration without the changeable outside background."""
import math

import cv2
import numpy as np

from .pallet_tracking import PalletMotion


def interior_corners(pallet, frame, angle=0, margin=160):
    anchors = pallet.anchors
    if anchors is None or len(anchors.patches) != 4:
        return None
    corners = np.float64([[x+(t.shape[1]-1)/2, y+(t.shape[0]-1)/2]
                         for x, y, t, _ in anchors.patches])
    center = corners.mean(axis=0)
    gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
    unwind = cv2.getRotationMatrix2D(tuple(center), angle, 1)
    aligned = gray if angle == 0 else cv2.warpAffine(gray, unwind, (gray.shape[1], gray.shape[0]))
    restore = cv2.invertAffineTransform(unwind)
    before, after = [], []
    for x, y, template, _ in anchors.patches:
        h, w = template.shape
        # Retain the inward quarter of each ORIGINAL saved corner patch.
        # No reference or robot coordinate is recaptured or changed.
        ix = w//2 if x+(w-1)/2 < center[0] else 0
        iy = h//2 if y+(h-1)/2 < center[1] else 0
        template = template[iy:iy+h//2+1, ix:ix+w//2+1]
        if template.size < 100 or template.std() < 8:
            return None
        x, y = x+ix, y+iy
        h, w = template.shape
        x0, y0 = max(0, x-margin), max(0, y-margin)
        x1, y1 = min(gray.shape[1], x+w+margin), min(gray.shape[0], y+h+margin)
        search = aligned[y0:y1, x0:x1]
        if search.shape[0] < h+2 or search.shape[1] < w+2:
            return None
        scores = cv2.matchTemplate(search, template, cv2.TM_CCOEFF_NORMED)
        scores[~np.isfinite(scores) | (scores > 1.001)] = -1
        _, score, _, (dx, dy) = cv2.minMaxLoc(scores)
        if score < .65 or not (0 < dx < scores.shape[1]-1 and 0 < dy < scores.shape[0]-1):
            return None
        before.append([x+(w-1)/2, y+(h-1)/2])
        after.append(restore @ [x0+dx+(w-1)/2, y0+dy+(h-1)/2, 1])
    before, after = np.float64(before), np.float64(after)
    # Joint four-point least squares: never accept two repeated holes as a pose.
    design, target = [], []
    for (x, y), (u, v) in zip(before, after):
        design.extend(((x, -y, 1, 0), (y, x, 0, 1)))
        target.extend((u, v))
    a, b, tx, ty = np.linalg.lstsq(design, target, rcond=None)[0]
    motion = PalletMotion(np.float64([[a, -b, tx], [b, a, ty]]), 4)
    if abs(motion.angle) > 30 or abs(math.hypot(a, b)-1) > .025:
        return None
    if np.max(np.linalg.norm(motion.points(before)-after, axis=1)) > 1.6:
        return None
    return motion


class InteriorSearch:
    """Bound failed recovery work per frame; cached angles are only search hints."""
    def __init__(self):
        self.angle = 0
        self.cursor = 0

    def observe(self, pallet, frame):
        angles = [0] + [a for n in range(2, 31, 2) for a in (n, -n)]
        candidates = [self.angle, angles[self.cursor]]
        self.cursor = (self.cursor+1) % len(angles)
        for angle in dict.fromkeys(candidates):
            motion = interior_corners(pallet, frame, angle)
            if motion is not None:
                self.angle = angle
                return motion
        return None
