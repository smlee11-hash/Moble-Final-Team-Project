"""판정 핵심 시험. 정답 = wafer_v02.py 의 SAMPLES 28장."""
import json
import random

import numpy as np
import pytest

from inspection.core.pipeline import debug_image
from inspection.output.events import to_event, to_json_line
from inspection.settings import with_overrides
from inspection.sim.samples import load_samples, truth_states
from inspection.sim.scene import Conditions, render_frame
from inspection.sim.sheet import sheet_crops

SAMPLES = load_samples()


def _base(i: int, **kw) -> Conditions:
    """기본 조건: 회전 ±15° 무작위, 노출 5 ms(50 mm/s), 약한 초점 흐림·잡음·주변부 어두움"""
    c = dict(angle_deg=random.Random(i).uniform(-15, 15), motion_px=5.3, defocus_sigma_px=0.7,
             noise_sigma=3, vignette=0.15, seed=i)
    c.update(kw)
    return Conditions(**c)


def _check(res, no, defects):
    assert res.ok, res.reason
    assert res.disc_no == no, f"번호 {no} 를 {res.disc_no} 로 읽음 (칸 {res.disc_id.bits})"
    assert {d.id: d.state for d in res.dies} == truth_states(defects)
    assert res.result == ("NG" if defects else "OK")


@pytest.mark.parametrize("no,defects", SAMPLES, ids=[f"{n:02d}" for n, _ in SAMPLES])
def test_synthetic_28(inspector, no, defects):
    img, truth = render_frame(no, defects, _base(no))
    res = inspector.inspect(img)
    _check(res, no, defects)
    assert abs(res.fiducial.angle_deg - truth["angle_deg"]) < 0.3


def test_debug_image_marks_only_detected_defects(inspector):
    defects = {1: "끊김", 2: "브리지", 3: "패드누락"}
    image, _ = render_frame(6, defects, _base(6))
    result = inspector.inspect(image, keep_debug=True)
    _check(result, 6, defects)
    # A large raw difference on a normal die must not appear as a bridge.
    result.debug["dies"][4]["diff"][20:40, 20:40] = 1.0
    comparison = debug_image(result)
    height, width = result.debug["rectified"].shape
    half_h, half_w = height // 2, width // 2
    tiles = (comparison[:half_h, width:width + half_w], comparison[:half_h, width + half_w:],
             comparison[half_h:, width + half_w:], comparison[half_h:, width:width + half_w])
    red, blue = (40, 40, 230), (230, 120, 30)
    for tile, color in zip(tiles[:3], (red, blue, red)):
        assert np.any(np.all(tile == color, axis=2))
    assert np.all(tiles[3][:, :, 0] == tiles[3][:, :, 2])

    final = debug_image(result, final_states={"D1": "OPEN", "D2": "OK", "D3": "PAD_MISSING", "D4": "OK"})
    assert np.any(np.all(final == red, axis=2))
    assert not np.any(np.all(final == blue, axis=2))


def test_printed_sheet_28(inspector):
    """실제 인쇄용 PNG(300 dpi, 0.085 mm/px)를 잘라서 판정 — 합성기와 독립된 정답 시험"""
    wrong = []
    for no, defects, img, mpp in sheet_crops():
        res = inspector.inspect(img, mm_per_px=mpp)
        got = {d.id: d.state for d in res.dies} if res.ok else None
        if not (res.ok and res.disc_no == no and got == truth_states(defects)):
            wrong.append((no, res.disc_no, got, res.reason))
    assert not wrong, wrong


@pytest.mark.parametrize("angle", [-180, -90, -15, 0, 15, 45, 90, 135])
def test_any_rotation(inspector, angle):
    """스티커를 90° 돌려 붙였거나 벨트에서 크게 돌아도 고리 마크 기준으로 D1~D4 가 맞아야 함"""
    no, defects = 18, dict(SAMPLES[17][1])
    img, _ = render_frame(no, defects, _base(1, angle_deg=angle))
    res = inspector.inspect(img)
    _check(res, no, defects)
    diff = (res.fiducial.angle_deg - angle + 180) % 360 - 180
    assert abs(diff) < 0.3


def test_off_center_and_scale_error(cfg):
    """원판이 화면 가장자리 쪽 + 설정의 mm/px 가 실제와 20 % 달라도 찾음"""
    from inspection.core.pipeline import Inspector
    ins = Inspector(with_overrides(cfg, camera={"mm_per_px": 0.047 * 1.2}))
    no, defects = SAMPLES[15]
    img, _ = render_frame(no, defects, _base(3, center_px=(500, 400)))
    res = ins.inspect(img)
    _check(res, no, defects)
    assert res.mm_per_px_measured == pytest.approx(0.047, rel=0.02)


def test_empty_belt_is_inspect_fail(inspector):
    img = np.zeros((1200, 1920, 3), np.uint8)
    img[:] = (58, 128, 52)
    res = inspector.inspect(img)
    assert not res.ok and res.result == "UNKNOWN"
    ev = to_event(res, seq=1)
    assert ev["event"] == "INSPECT_FAIL" and ev["result"] == "UNKNOWN"


def test_disc_id_retries_at_printed_row_when_die_offset_misses(inspector, cfg):
    from inspection.core.align import Rectified, mm_to_image_affine
    from inspection.core.disc_id import _read_at, ink_levels, read_disc_id
    from inspection.core.fiducials import to_gray

    img, _ = render_frame(14, {}, _base(14, angle_deg=-12))
    result = inspector.inspect(img)
    rect = Rectified(to_gray(img), mm_to_image_affine(result.fiducial), inspector.ppm)
    paper, ink = ink_levels(rect)
    settings = cfg["disc_id"]
    half = round(settings["sample_mm"] * rect.ppm / 2)
    offset = (0.0, 8.0)

    assert not _read_at(rect, paper, paper - ink, half, settings["threshold"], settings["margin"], offset).ok
    assert read_disc_id(rect, cfg, (paper, ink), offset).number == 14


def test_all_empty_id_cells_are_unread(inspector):
    image, _ = render_frame(0, {}, _base(14, angle_deg=-12))
    result = inspector.inspect(image)

    assert result.ok
    assert result.disc_no is None
    assert not result.disc_id.ok


def test_disc_id_reads_sloped_code_row_shifted_from_die_positions(inspector, cfg):
    import cv2
    from inspection.core.align import Rectified, mm_to_image_affine
    from inspection.core.disc_id import _read_at, ink_levels, read_disc_id
    from inspection.core.fiducials import to_gray

    image, _ = render_frame(22, {}, Conditions())
    result = inspector.inspect(image)
    rect = Rectified(to_gray(image), mm_to_image_affine(result.fiducial), inspector.ppm)
    x0, y0 = (round(v) for v in rect.mm_to_px(-2.25, -8.65))
    x1, y1 = (round(v) for v in rect.mm_to_px(7.0, -12.5))
    row = rect.image[y0:y1, x0:x1]
    transform = np.float32([[0.96, 0, 2], [0.04, 1, -15]])
    row[:] = cv2.warpAffine(row, transform, row.shape[::-1], borderMode=cv2.BORDER_REPLICATE)
    paper, ink = ink_levels(rect)
    assert _read_at(rect, paper, paper - ink, 4, 0.6, 0.10, (0, 0)).number != 22
    assert read_disc_id(rect, cfg).number == 22


def test_dim_code_reads_broken_borders_under_uneven_light(inspector, cfg):
    import cv2
    from inspection.core import geometry as G
    from inspection.core.align import Rectified, mm_to_image_affine
    from inspection.core.disc_id import _located_code, read_disc_id
    from inspection.core.fiducials import to_gray

    image, _ = render_frame(25, {}, Conditions())
    result = inspector.inspect(image)
    rect = Rectified(to_gray(image), mm_to_image_affine(result.fiducial), inspector.ppm)
    x0, y0 = (round(v) for v in rect.mm_to_px(-2.25, -8.45))
    x1, y1 = (round(v) for v in rect.mm_to_px(6.60, -12.05))
    rect.image[y0:y1, x0:x1] = np.linspace(153, 184, x1 - x0, dtype=np.uint8)
    for i, ((mm_x, mm_y), bit) in enumerate(zip(G.id_bit_centers(), f"{25:06b}")):
        x, y = np.rint(rect.mm_to_px(mm_x, mm_y)).astype(int)
        x += 1 + (i - 2) // 2
        y -= 13 + i
        paper = int(rect.image[y, x])
        if bit == "1":
            cv2.rectangle(rect.image, (x - 8, y - 8), (x + 8, y + 8), paper - 102, -1)
        else:
            # 희미한 칸의 네 모서리가 윤곽 분리 과정에서 떨어진 상황을 재현한다.
            for dy in (-8, 8):
                cv2.line(rect.image, (x - 5, y + dy), (x + 5, y + dy), paper - 65)
            for dx in (-8, 8):
                cv2.line(rect.image, (x + dx, y - 5), (x + dx, y + 5), paper - 65)
    rect.image = cv2.GaussianBlur(rect.image, (0, 0), 1.15)
    assert _located_code(rect, 4, 0.6, 0.10) is None
    assert read_disc_id(rect, cfg).number == 25


def test_disc_id_requires_code_row_before_accepting_dark_patch(inspector, cfg):
    import cv2
    from inspection.core.align import Rectified, mm_to_image_affine
    from inspection.core.disc_id import _read_at, ink_levels, read_disc_id
    from inspection.core.fiducials import to_gray
    from inspection.core.geometry import id_bit_centers

    image, _ = render_frame(16, {}, Conditions())
    result = inspector.inspect(image)
    rect = Rectified(to_gray(image), mm_to_image_affine(result.fiducial), inspector.ppm)
    paper, ink = ink_levels(rect)
    rect.image[455:506, 233:398] = round(paper)
    x, y = np.rint(rect.mm_to_px(*id_bit_centers()[1])).astype(int)
    cv2.rectangle(rect.image, (x - 8, y - 8), (x + 8, y + 8), round(ink), -1)
    assert _read_at(rect, paper, paper - ink, 4, 0.6, 0.10, (0, 0)).number == 16
    assert read_disc_id(rect, cfg).number is None


def test_fiducial_retry_recovers_low_contrast_ring(inspector, cfg):
    import cv2
    from inspection.core.fiducials import find_fiducials

    image, _ = render_frame(14, {3: "끊김"}, Conditions(angle_deg=15, motion_px=8, noise_sigma=2))
    gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    x, y = np.rint(find_fiducials(gray, cfg)[0].ring).astype(int)
    patch = gray[y - 22:y + 23, x - 22:x + 23]
    patch[:] = 200 + 0.20 * (patch.astype(float) - 200)
    assert not find_fiducials(gray, cfg)
    result = inspector.inspect(gray)
    _check(result, 14, {3: "끊김"})


def test_event_format(inspector):
    no, defects = SAMPLES[15]  # 16번: D1 끊김, D3 브리지
    img, _ = render_frame(no, defects, _base(16))
    ev = json.loads(to_json_line(to_event(inspector.inspect(img), seq=7)))
    assert ev["event"] == "INSPECTED" and ev["seq"] == 7
    assert ev["disc_no"] == 16 and ev["result"] == "NG"
    assert [d["state"] for d in ev["dies"]] == ["OPEN", "OK", "BRIDGE", "OK"]
    assert [d["label"] for d in ev["dies"]] == ["끊김", "정상", "브리지", "정상"]
    assert len(ev["fiducials_px"]) == 3 and "angle_deg" in ev
    d1 = ev["dies"][0]["defects"][0]
    assert d1["kind"] == "OPEN" and d1["area_mm2"] > 0.12
    # 불량 위치가 D1 칸 안
    x, y = d1["center_mm"]
    assert -9.5 < x < -1 and 1 < y < 9.5


def test_pad_missing_requires_most_of_one_pad(cfg):
    """패드 안의 작은 흠집은 무시하고, 패드 대부분이 없을 때만 패드누락이다."""
    from inspection.core.judge import Reference, _missing_pads

    ref = Reference(cfg, cfg["rectify"]["px_per_mm"])
    pad = ref.pad_components[0]
    rim = ref.pad_rims[0]
    ys, xs = np.where(pad)
    scratch = np.zeros_like(pad)
    # 패드 중심의 3x3 픽셀 긁힘: 패드 전체를 잃은 것이 아니다.
    cy, cx = int(np.median(ys)), int(np.median(xs))
    scratch[cy - 1:cy + 2, cx - 1:cx + 2] = True

    area_coverage = cfg["judge"]["pad_area_overlap_ratio"]
    rim_coverage = cfg["judge"]["pad_overlap_ratio"]
    assert not list(_missing_pads(scratch, ref, area_coverage, rim_coverage))
    assert not list(_missing_pads(pad & ~rim, ref, area_coverage, rim_coverage))
    assert len(list(_missing_pads(pad, ref, area_coverage, rim_coverage))) == 1

    # 이동 시험 27번 D4에서 잰 테두리 83.7%, 전체 61.4%의 손실.
    missing = np.zeros_like(pad)
    rim_pixels = np.flatnonzero(rim)
    inner_pixels = np.flatnonzero(pad & ~rim)
    missing_rim = round(len(rim_pixels) * 0.837)
    missing_total = round(len(ys) * 0.614)
    missing.flat[rim_pixels[:missing_rim]] = True
    missing.flat[inner_pixels[:missing_total - missing_rim]] = True
    assert not list(_missing_pads(missing, ref, rim_coverage, rim_coverage))
    assert len(list(_missing_pads(missing, ref, area_coverage, rim_coverage))) == 1


def test_open_requires_gap_width_even_when_scratch_crosses_trace():
    from types import SimpleNamespace

    from inspection.core.judge import _breaks_net

    nets = np.zeros((40, 48), dtype=np.int32)
    nets[12:22, 4:42] = 1
    ref = SimpleNamespace(nets=nets, ppm=20)
    scratch = np.zeros_like(nets, dtype=bool)
    scratch[12:22, 20:22] = True
    open_gap = np.zeros_like(scratch)
    open_gap[12:22, 20:26] = True

    assert not _breaks_net(scratch, ref, 0.25)
    assert _breaks_net(open_gap, ref, 0.25)


def test_bridge_requires_continuous_ink_between_two_traces():
    from types import SimpleNamespace

    from inspection.core.judge import _bridges_nets

    nets = np.zeros((30, 36), dtype=np.int32)
    nets[8:12, 4:32] = 1
    nets[17:21, 4:32] = 2
    ref = SimpleNamespace(nets=nets)
    excess = np.zeros_like(nets, dtype=bool)
    excess[12:17, 16:20] = True
    connected = (nets > 0) | excess
    disconnected = connected.copy()
    disconnected[14, :] = False

    assert not _bridges_nets(excess, ref, disconnected)
    assert _bridges_nets(excess, ref, connected)


@pytest.mark.parametrize("missing,expected", [(False, "OK"), (True, "PAD_MISSING")])
def test_die_alignment_with_local_scale_and_shear(cfg, missing, expected):
    import cv2
    from inspection.core.judge import Reference, judge_die

    cfg = with_overrides(cfg, judge={"min_defect_area_mm2": 0.30})
    ref = Reference(cfg, cfg["rectify"]["px_per_mm"])
    ink = ref.ink.copy()
    if missing:
        ink[ref.pad_components[0]] = 0
    gray = np.uint8(225 - 192 * ink)
    margin = cfg["judge"]["shift_search_px"]
    # 2번 실물에서 관찰한 정도의 배율 차이와 기울기를 재현한다.
    warp = np.float32([[1.047, 0.013, margin - 5.6], [0.042, 1.049, margin - 7.95]])
    size = ref.n + 2 * margin
    crop = cv2.warpAffine(gray, warp, (size, size), borderValue=225)
    result, _ = judge_die(1, crop, ref, cfg)
    assert result.state == expected


@pytest.mark.parametrize("name", ["real_01_center.jpg", "real_01_edge_rot26.jpg"])
def test_real_camera_photos(cfg, name):
    """실물 카메라 사진 (11-10, USB 카메라 0번, 0.0605 mm/px). edge_rot26 = 화면 왼쪽 아래·26° 회전:
    렌즈 휘어짐으로 아래쪽 다이·점 코드가 약 0.5 mm 밀려 D3·D4 '기타', 번호 못 읽음이 났던 사진"""
    from pathlib import Path

    import cv2

    from inspection.core.pipeline import Inspector
    img = cv2.imread(str(Path(__file__).parent / "data" / name))
    # 실물에서 정한 값: 잡음 제거 7 (인쇄 번짐). 나머지는 예시 설정 그대로
    res = Inspector(with_overrides(cfg, judge={"open_px": 7})).inspect(img, mm_per_px=0.0605)
    _check(res, 1, {})
