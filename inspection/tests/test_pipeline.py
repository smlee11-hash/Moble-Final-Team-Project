"""판정 핵심 시험. 정답 = wafer_v02.py 의 SAMPLES 28장."""
import json
import random

import numpy as np
import pytest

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

    coverage = cfg["judge"]["pad_overlap_ratio"]
    assert not list(_missing_pads(scratch, ref, coverage))
    assert not list(_missing_pads(pad & ~rim, ref, coverage))
    assert len(list(_missing_pads(pad, ref, coverage))) == 1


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
