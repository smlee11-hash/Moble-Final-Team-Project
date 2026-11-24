"""Inspect the team's three-trace sticker in CAM2's stationary view."""
from dataclasses import dataclass
from functools import lru_cache
from pathlib import Path
import sys

import cv2
import numpy as np

from .geometry import DIES, validate_target
from .pattern_judge import Reference, judge_die
from .vision import rectify


MARKABLE = {"OPEN", "BRIDGE", "MISSING_PAD"}


@dataclass
class Inspection:
    state: str
    rows: list
    targets: dict
    reason: str = ""


@lru_cache(maxsize=1)
def reference():
    assets = Path(getattr(sys, "_MEIPASS", Path(__file__).resolve().parents[1])) / "samples"
    config = {"judge": {
        "reference_die": assets / "sticker_v02_2_normal_die.png",
        "shift_search_px": 16,
        "motion_lengths_px": [0],
        "blur_sigmas_px": [0, .75, 1.5, 2.5, 3.5, 5, 6],
        "diff_threshold": .43,
        "open_px": 5,
        "min_defect_area_mm2": .17,
        "pad_overlap_ratio": .5,
        "min_correlation": .66,
    }}
    return Reference(config, 20), config


def inspect_wafer(frame, pose):
    if np.min(np.linalg.svd(pose[:2, :2], compute_uv=False)) < 4:
        return Inspection("REVIEW_REQUIRED", [], {}, "스티커 영상이 작아 배선의 끊김을 확인하기 어렵습니다.")
    gray = cv2.cvtColor(rectify(frame, pose), cv2.COLOR_BGR2GRAY)
    ref, config = reference()
    margin = config["judge"]["shift_search_px"]
    half = ref.n // 2 + margin
    rows = []
    targets = {}
    for die, (x, y) in DIES.items():
        u, v = round(300 + x * ref.ppm), round(300 - y * ref.ppm)
        crop = gray[v-half:v+half, u-half:u+half]
        result, _ = judge_die(die, crop, ref, config)
        rows.append(result.to_dict())
        if result.state in MARKABLE:
            point = result.defects[0].center_mm
            try:
                validate_target(die, point)
            except ValueError:
                return Inspection("REVIEW_REQUIRED", rows, {}, f"{die} 불량점이 다이 경계에 가깝습니다.")
            targets[die] = list(point)
    if any(row["state"] == "OTHER" for row in rows):
        return Inspection("REVIEW_REQUIRED", rows, {}, "판정하기 어려운 다이가 있습니다. 조명과 초점을 확인하세요.")
    return Inspection("NG" if targets else "NO_DEFECT", rows, targets)
