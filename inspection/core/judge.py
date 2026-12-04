"""다이 판정: 정상 기준 다이와 차이 비교.

1. 기준 다이(정상 PNG)를 펴진 영상 해상도로 줄이고 '잉크 정도'(0 종이 ~ 1 잉크)로 바꾼다.
2. 실제 다이와 가장 닮게 기준 다이에 흐림·이동 번짐을 입혀 보고, ±몇 px 안에서 위치를 맞춘다
   (정규화 상관 → 밝기·대비가 달라도 상관없음).
3. 밝기 차이를 직선(gain·offset)으로 맞춘 뒤 '실제 잉크 − 기준 잉크' 차이 영상을 만든다.
4. 충분한 면적의 차이에서 불량 근거를 찾는다.
   잉크 빠짐은 패드 하나의 대부분이 사라진 경우만 패드누락으로,
   배선을 가르는 빈 구간이 최소 길이를 넘고 배선이 갈라질 때만 끊김으로 판정한다. 따라서 패드·선의
   표면 스크래치처럼 연결과 윤곽이 남아 있는 작은 빠짐은 무시한다.
   실제 잉크가 서로 다른 기준 배선 사이를 연결하면 브리지, 그 밖은 기타다.
"""
from __future__ import annotations

from dataclasses import asdict, dataclass, field

import cv2
import numpy as np

from . import geometry as G
from ..settings import resolve


@dataclass
class Defect:
    kind: str            # OPEN / BRIDGE / PAD_MISSING / OTHER
    area_mm2: float
    center_mm: tuple     # 스티커 좌표


@dataclass
class DieResult:
    id: int
    state: str
    label: str
    correlation: float
    defect_area_mm2: float
    pos_mm: tuple
    defects: list = field(default_factory=list)
    blur_sigma_px: float = 0.0
    motion_px: float = 0.0
    shift_px: tuple = (0.0, 0.0)

    def to_dict(self) -> dict:
        d = asdict(self)
        d["correlation"] = round(self.correlation, 4)
        d["defect_area_mm2"] = round(self.defect_area_mm2, 3)
        d["pos_mm"] = [round(v, 3) for v in self.pos_mm]
        d["shift_px"] = [round(v, 2) for v in self.shift_px]
        d["defects"] = [{"kind": x.kind, "label": G.STATE_LABELS[x.kind], "area_mm2": round(x.area_mm2, 3),
                         "center_mm": [round(v, 2) for v in x.center_mm]} for x in self.defects]
        return d


class Reference:
    """펴진 영상 해상도(ppm)에 맞춘 기준 다이."""

    def __init__(self, cfg: dict, ppm: float):
        path = resolve(cfg["judge"]["reference_die"])
        raw = cv2.imdecode(np.fromfile(str(path), np.uint8), cv2.IMREAD_GRAYSCALE)
        if raw is None:
            raise FileNotFoundError(f"기준 다이 이미지를 읽을 수 없습니다: {path}")
        lo, hi = float(raw.min()), float(raw.max())
        ink_full = (hi - raw.astype(np.float32)) / max(hi - lo, 1.0)
        self.ppm = ppm
        self.n = int(round(G.DIE_MM * ppm))
        self.ink = cv2.resize(ink_full, (self.n, self.n), interpolation=cv2.INTER_AREA)
        binary = (self.ink > 0.5).astype(np.uint8)
        # 배선 묶음(패드-배선-패드 하나 = 한 net)
        _, self.nets = cv2.connectedComponents(binary, connectivity=8)
        # 패드: 배선(약 0.57 mm)보다 굵은 부분만 남김
        k = max(3, int(round(0.9 * ppm)))
        pads = cv2.morphologyEx(binary, cv2.MORPH_OPEN, cv2.getStructuringElement(cv2.MORPH_RECT, (k, k)))
        self.pad_mask = cv2.dilate(pads, np.ones((5, 5), np.uint8))
        # 패드 하나씩의 실제 손실 비율을 재기 위해 서로 분리해 둔다.
        # 기존처럼 '차이 덩어리가 패드 위에 있는가'만 보면, 패드 표면의
        # 작은 스크래치도 패드누락으로 오판한다.
        count, pad_labels = cv2.connectedComponents(pads, connectivity=8)
        self.pad_components = tuple(pad_labels == i for i in range(1, count))
        rim_px = max(1, round(0.1 * ppm))
        rim_kernel = np.ones((2 * rim_px + 1, 2 * rim_px + 1), np.uint8)
        self.pad_rims = tuple(pad & ~cv2.erode(pad.astype(np.uint8), rim_kernel).astype(bool)
                              for pad in self.pad_components)
        self._cache: dict = {}

    def blurred(self, sigma: float, motion: float, direction: tuple[float, float]) -> np.ndarray:
        key = (sigma, motion, round(direction[0], 2), round(direction[1], 2))
        if key not in self._cache:
            r = self.ink
            if motion >= 1:
                L = int(np.ceil(motion)) | 1
                ker = np.zeros((L, L), np.float32)
                c = L // 2
                dx, dy = direction[0] * motion / 2, direction[1] * motion / 2
                cv2.line(ker, (int(round((c - dx) * 16)), int(round((c - dy) * 16))),
                         (int(round((c + dx) * 16)), int(round((c + dy) * 16))), 1.0, 1, cv2.LINE_AA, 4)
                r = cv2.filter2D(r, -1, ker / max(ker.sum(), 1e-6), borderType=cv2.BORDER_REPLICATE)
            if sigma > 0:
                r = cv2.GaussianBlur(r, (0, 0), sigma)
            return self._cache.setdefault(key, r)
        return self._cache[key]


def _subpixel(res: np.ndarray, loc: tuple[int, int]) -> tuple[float, float]:
    x, y = loc
    fx = fy = 0.0
    if 0 < x < res.shape[1] - 1:
        a, b, c = res[y, x - 1], res[y, x], res[y, x + 1]
        d = a - 2 * b + c
        fx = 0.5 * (a - c) / d if d != 0 else 0.0
    if 0 < y < res.shape[0] - 1:
        a, b, c = res[y - 1, x], res[y, x], res[y + 1, x]
        d = a - 2 * b + c
        fy = 0.5 * (a - c) / d if d != 0 else 0.0
    return x + float(np.clip(fx, -0.5, 0.5)), y + float(np.clip(fy, -0.5, 0.5))


def _align_pattern(dark, reference, sx, sy, corr, ppm, min_correlation):
    """다이 전체의 작은 기울기·배율 오차를 맞춘 뒤 원본을 한 번만 보간한다."""
    n = reference.shape[0]
    center = (sx + (n - 1) / 2, sy + (n - 1) / 2)
    aligned = cv2.getRectSubPix(dark, (n, n), center)
    if corr < min_correlation or corr > 0.97:
        return aligned, corr
    try:
        _, warp = cv2.findTransformECC(reference, aligned, np.eye(2, 3, dtype=np.float32),
                                       cv2.MOTION_AFFINE, (cv2.TERM_CRITERIA_COUNT | cv2.TERM_CRITERIA_EPS,
                                                           20, 1e-4))
    except cv2.error:  # 패턴이 없어 수렴하지 않은 경우
        return aligned, corr
    corners = np.float32([(0, 0), (0, n - 1), (n - 1, 0), (n - 1, n - 1)])
    delta = corners @ (warp[:, :2] - np.eye(2)).T + warp[:, 2]
    # 모서리 변위가 배선 폭(약 0.57 mm)보다 크면 보정을 기각한다.
    if not np.all(np.linalg.norm(delta, axis=1) <= 0.55 * ppm):
        return aligned, corr
    warp[:, 2] += (sx, sy)
    refined = cv2.warpAffine(dark, warp, (n, n), flags=cv2.INTER_LINEAR | cv2.WARP_INVERSE_MAP,
                             borderMode=cv2.BORDER_REPLICATE)
    refined_corr = float(cv2.matchTemplate(refined, reference, cv2.TM_CCOEFF_NORMED)[0, 0])
    if refined_corr > corr + 0.015:
        return refined, refined_corr
    return aligned, corr


def _missing_pads(absent_ink: np.ndarray, ref: Reference, min_area_coverage: float, min_rim_coverage: float):
    """정렬된 영상에서 패드 면적과 테두리의 잉크 손실을 각각 측정한다."""
    for pad, rim in zip(ref.pad_components, ref.pad_rims):
        if absent_ink[pad].mean() >= min_area_coverage and absent_ink[rim].mean() >= min_rim_coverage:
            yield pad


def _breaks_net(blob: np.ndarray, ref: Reference, min_gap_mm: float) -> bool:
    """충분히 넓은 빈 구간이 기준 배선을 의미 있는 두 조각으로 나누는지 확인한다."""
    # 펴는 과정의 보간 때문에 실제 끊김 가장자리에 잉크 1~2 px가 남을 수 있다.
    # 그 여유만큼만 넓혀 연결을 확인한다. 작은 표면 흠집은 여전히 선 폭을
    # 가로지르지 못하므로 여기서 끊김으로 바뀌지 않는다.
    min_gap_px = max(1, min_gap_mm * ref.ppm)
    cut = cv2.dilate(blob.astype(np.uint8), np.ones((3, 3), np.uint8)).astype(bool)
    touched = set(np.unique(ref.nets[cut])) - {0}
    for net_id in touched:
        net = ref.nets == net_id
        gap = cv2.distanceTransform((net & blob).astype(np.uint8), cv2.DIST_L2, 5)
        if 2 * gap.max() - 1 < min_gap_px:
            continue
        remaining = (net & ~cut).astype(np.uint8)
        _, _, stats, _ = cv2.connectedComponentsWithStats(remaining, connectivity=8)
        if np.count_nonzero(stats[1:, cv2.CC_STAT_AREA] >= min_gap_px ** 2) >= 2:
            return True
    return False


def _bridges_nets(blob: np.ndarray, ref: Reference, observed_ink: np.ndarray) -> bool:
    """차이 주변에서 연속된 실물 잉크가 두 기준 배선에 연결되는지 확인한다."""
    neighborhood = cv2.dilate(blob.astype(np.uint8), np.ones((7, 7), np.uint8)).astype(bool)
    if len(set(np.unique(ref.nets[neighborhood])) - {0}) < 2:
        return False
    _, labels = cv2.connectedComponents((neighborhood & observed_ink).astype(np.uint8), connectivity=8)
    for label in set(np.unique(labels[blob])) - {0}:
        if len(set(np.unique(ref.nets[labels == label])) - {0}) >= 2:
            return True
    return False


def judge_die(die_id: int, crop: np.ndarray, ref: Reference, cfg: dict,
              belt_dir_rect: tuple[float, float] = (1.0, 0.0), *, keep_defect_regions: bool = False) -> tuple[DieResult, dict]:
    """crop: 다이 + 사방 shift_search_px 여유 (회색조). 반환: (판정, 디버그용 영상들)"""
    j = cfg["judge"]
    n, m = ref.n, j["shift_search_px"]
    dark = (255.0 - crop.astype(np.float32))

    best = None
    for motion in j["motion_lengths_px"]:
        for sigma in j["blur_sigmas_px"]:
            r = ref.blurred(float(sigma), float(motion), belt_dir_rect)
            res = cv2.matchTemplate(dark, r, cv2.TM_CCOEFF_NORMED)
            _, mx, _, loc = cv2.minMaxLoc(res)
            if best is None or mx > best[0]:
                best = (mx, float(sigma), float(motion), loc, res, r)
    corr, sigma, motion, loc, res, r = best
    sx, sy = _subpixel(res, loc)
    aligned, corr = _align_pattern(dark, r, sx, sy, corr, ref.ppm, j["min_correlation"])

    # 밝기 맞춤: aligned ≈ gain * r + offset  (불량 부분은 두 번째 계산에서 제외)
    x, y = r.ravel(), aligned.ravel()
    keep = np.ones_like(x, bool)
    gain, off = 1.0, 0.0
    for _ in range(2):
        A = np.stack([x[keep], np.ones(keep.sum(), np.float32)], 1)
        gain, off = np.linalg.lstsq(A, y[keep], rcond=None)[0]
        resid = y - (gain * x + off)
        keep = np.abs(resid) < 3 * (np.median(np.abs(resid)) + 1e-3) + 0.15 * max(abs(gain), 1)
    ink = (aligned - off) / gain if gain > 1e-3 else np.zeros_like(aligned)
    diff = ink - r
    diff[:2, :] = diff[-2:, :] = 0
    diff[:, :2] = diff[:, -2:] = 0

    th = j["diff_threshold"]
    kernel = np.ones((j["open_px"], j["open_px"]), np.uint8)
    min_px = j["min_defect_area_mm2"] * ref.ppm ** 2
    min_gap_mm = j.get("min_open_gap_mm", 0.25)
    observed_ink = ink >= 0.5
    cx_mm, cy_mm = G.DIE_CENTERS[die_id]
    defects: list[Defect] = []
    missing_pad_area = np.zeros_like(observed_ink)
    absent_ink = ~observed_ink
    rim_coverage = j["pad_overlap_ratio"]
    area_coverage = j.get("pad_area_overlap_ratio", rim_coverage)
    for pad in _missing_pads(absent_ink, ref, area_coverage, rim_coverage):
        ys, xs = np.nonzero(pad & absent_ink)
        if len(xs) < min_px:
            continue
        missing_pad_area |= pad
        defects.append(Defect("PAD_MISSING", len(xs) / ref.ppm ** 2,
                              (cx_mm + (xs.mean() - n / 2) / ref.ppm, cy_mm + (n / 2 - ys.mean()) / ref.ppm)))
    defect_regions: dict[str, np.ndarray] = {}
    if keep_defect_regions and defects:
        defect_regions["PAD_MISSING"] = missing_pad_area & absent_ink
    for polarity, mask in (("missing", diff < -th), ("extra", diff > th)):
        mask = cv2.morphologyEx(mask.astype(np.uint8), cv2.MORPH_OPEN, kernel)
        cnt, lab, stats, cents = cv2.connectedComponentsWithStats(mask, connectivity=8)
        for k in range(1, cnt):
            area = stats[k, cv2.CC_STAT_AREA]
            if area < min_px:
                continue
            blob = lab == k
            if polarity == "missing":
                if _breaks_net(blob & ~missing_pad_area, ref, min_gap_mm):
                    kind = "OPEN"
                else:
                    # 패드/선의 표면 스크래치: 패드 전체도, 배선 연결도 잃지 않음.
                    continue
            else:
                kind = "BRIDGE" if _bridges_nets(blob, ref, observed_ink) else "OTHER"
            if keep_defect_regions and kind in ("OPEN", "BRIDGE"):
                region = blob & ~missing_pad_area if kind == "OPEN" else blob
                if kind in defect_regions:
                    defect_regions[kind] |= region
                else:
                    defect_regions[kind] = region
            u, v = cents[k]
            defects.append(Defect(kind, area / ref.ppm ** 2,
                                  (cx_mm + (u - n / 2) / ref.ppm, cy_mm + (n / 2 - v) / ref.ppm)))

    defects.sort(key=lambda d: -d.area_mm2)
    if corr < j["min_correlation"]:
        state = "OTHER"
    else:
        state = next((d.kind for d in defects if d.kind != "OTHER"), "OTHER" if defects else "OK")
    result = DieResult(die_id, state, G.STATE_LABELS[state], float(corr), float(sum(d.area_mm2 for d in defects)),
                       (cx_mm, cy_mm), defects, sigma, motion, (sx - m, sy - m))
    if state == "OTHER":
        defect_regions.clear()
    return result, {"aligned_ink": ink, "reference": r, "diff": diff, "defect_regions": defect_regions}
