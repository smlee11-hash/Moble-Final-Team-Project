"""한 프레임 검사: 기준 마크 → 정렬 → 원판 번호 → 다이 4개 판정.

sim / camera / folder 어떤 입력이든 이 함수 하나로 판정한다.
여러 프레임 재시도(최대 5장)와 같은 원판 중복 방지는 A-3 단계의 tracker 가 맡는다.
"""
from __future__ import annotations

import time
from concurrent.futures import ThreadPoolExecutor
from functools import partial
from dataclasses import dataclass, field

import cv2
import numpy as np

from . import geometry as G
from .align import Rectified, mm_to_image_affine
from .disc_id import DiscIdResult, ink_levels, read_disc_id
from .fiducials import FiducialMatch, find_fiducials, to_gray
from .judge import DieResult, Reference, judge_die


_DIE_WORKERS = ThreadPoolExecutor(max_workers=len(G.DIE_CENTERS), thread_name_prefix="cam1-die")


@dataclass
class InspectionResult:
    ok: bool                              # 기준 마크를 찾아 판정까지 했는가
    result: str                           # OK / NG / UNKNOWN
    reason: str = ""                      # 실패 이유 (한국어)
    disc_no: int | None = None
    disc_id: DiscIdResult | None = None
    fiducial: FiducialMatch | None = None
    dies: list[DieResult] = field(default_factory=list)
    center_mm: tuple | None = None        # 화면 가운데 기준 (x 오른쪽 +, y 아래 +)
    proc_ms: float = 0.0
    mm_per_px_measured: float | None = None
    debug: dict = field(default_factory=dict)


class Inspector:
    def __init__(self, cfg: dict, *, parallel_dies: bool = False):
        self.cfg = cfg
        self.parallel_dies = parallel_dies
        self.ppm = float(cfg["rectify"]["px_per_mm"])
        self.ref = Reference(cfg, self.ppm)

    def inspect(self, img: np.ndarray, mm_per_px: float | None = None, keep_debug: bool = False,
                roi: tuple[int, int, int, int] | None = None) -> InspectionResult:
        """roi=(x0, y0, x1, y1): 이 부분만 처리 (결과 좌표는 전체 영상 기준으로 돌려줌)"""
        t0 = time.perf_counter()
        full = to_gray(img)
        h, w = full.shape
        ox = oy = 0
        gray = full
        if roi is not None:
            x0, y0, x1, y1 = max(0, roi[0]), max(0, roi[1]), min(w, roi[2]), min(h, roi[3])
            gray, ox, oy = full[y0:y1, x0:x1], x0, y0
        matches = find_fiducials(gray, self.cfg, mm_per_px, retry_contrast=True)
        if not matches:
            return InspectionResult(False, "UNKNOWN", "기준 마크 3점을 찾지 못함",
                                    proc_ms=(time.perf_counter() - t0) * 1000)
        # 여러 장이 보이면 (처리 영역의) 가운데에 가장 가까운 것
        gh, gw = gray.shape
        fm = min(matches[:5], key=lambda m: (m.center[0] - gw / 2) ** 2 + (m.center[1] - gh / 2) ** 2)
        if ox or oy:
            sh = lambda p: (p[0] + ox, p[1] + oy)
            fm = FiducialMatch(sh(fm.ring), sh(fm.dot_a), sh(fm.dot_b), fm.px_per_mm, fm.angle_deg, fm.error)
            gray = full

        rect = Rectified(gray, mm_to_image_affine(fm), self.ppm)
        levels = ink_levels(rect)

        belt_dir = rect.image_dir_in_rect(self.cfg["camera"].get("belt_direction_deg", 0))
        margin = self.cfg["judge"]["shift_search_px"]
        crops = [rect.crop_mm(x, y, G.DIE_MM, margin) for x, y in G.DIE_CENTERS.values()]
        judge = partial(judge_die, ref=self.ref, cfg=self.cfg, belt_dir_rect=belt_dir, keep_defect_regions=keep_debug)
        run = _DIE_WORKERS.map if self.parallel_dies else map
        results = list(run(judge, G.DIE_CENTERS, crops))
        dies = [result for result, _ in results]
        dbg = {result.id: detail for result, detail in results} if keep_debug else {}
        # 점 코드 띠(x 약 -1 ~ 5.6 mm)는 D4(x -5.25)와 D3(x +5.25) 아래 → 두 다이의 어긋남을 x 위치로 섞어서 씀
        d3, d4 = dies[2], dies[3]
        w = (G.ID_BIT_X0 + 2.5 * G.ID_BIT_PITCH + G.DIE_HALF_PITCH) / (2 * G.DIE_HALF_PITCH)
        off = tuple(w * a + (1 - w) * b for a, b in zip(d3.shift_px, d4.shift_px))
        disc = read_disc_id(rect, self.cfg, levels, off)
        result = "NG" if any(d.state != "OK" for d in dies) else "OK"

        mpp = mm_per_px or self.cfg["camera"]["mm_per_px"]
        cx, cy = fm.center
        out = InspectionResult(True, result, "", disc.number, disc, fm, dies,
                               ((cx - w / 2) * mpp, (cy - h / 2) * mpp),
                               (time.perf_counter() - t0) * 1000, 1.0 / fm.px_per_mm)
        if keep_debug:
            out.debug = {"rectified": rect.image, "dies": dbg}
        return out


def debug_image(res: InspectionResult, *, final_states: dict[str, str] | None = None) -> np.ndarray | None:
    """펴진 스티커와 검출된 결함 위치를 표시한다. 확정 사진은 최종 판정을 따른다."""
    if not res.debug:
        return None
    rect = cv2.cvtColor(res.debug["rectified"], cv2.COLOR_GRAY2BGR)
    tiles = []
    for d in (1, 2, 3, 4):
        dd = res.debug["dies"][d]
        base = np.clip(255 - dd["aligned_ink"] * 200, 0, 255).astype(np.uint8)
        t = cv2.cvtColor(base, cv2.COLOR_GRAY2BGR)
        dr = res.dies[d - 1]
        state = dr.state if final_states is None else final_states[f"D{d}"]
        for kind, region in dd["defect_regions"].items():
            if final_states is None or kind == state:
                t[region] = (230, 120, 30) if kind == "BRIDGE" else (40, 40, 230)
        cv2.putText(t, f"D{d} {state} c={dr.correlation:.2f}", (3, 14), cv2.FONT_HERSHEY_SIMPLEX, 0.4, (0, 0, 0), 1)
        tiles.append(t)
    grid = np.vstack([np.hstack(tiles[:2]), np.hstack([tiles[3], tiles[2]])])  # D1 D2 / D4 D3
    h = rect.shape[0]
    grid = cv2.resize(grid, (int(grid.shape[1] * h / grid.shape[0]), h), interpolation=cv2.INTER_NEAREST)
    return np.hstack([rect, grid])
