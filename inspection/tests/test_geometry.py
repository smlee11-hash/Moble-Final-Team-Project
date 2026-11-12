"""코드의 치수가 inspection/assets/sample_sheet/wafer_v02.py(인쇄 원본)와 같은지."""
from inspection.core import geometry as G
from inspection.sim.samples import load_die_images, load_params, load_samples, truth_states


def test_dimensions_match_wafer_v02():
    P = load_params()
    assert G.STICKER_MM == P["st"]
    assert G.DIE_MM == P["die"]
    assert G.GAP_MM == P["gap"]
    assert G.FID_OFFSET_MM == P["fid_off"]
    assert G.FID_DOT_D == P["fid_dot"]
    assert G.FID_RING_OUTER_D == P["fid_ring"][0]
    assert G.FID_RING_INNER_D == P["fid_ring"][1]
    assert G.DISC_D == P["disc_d"]
    assert G.RECESS_MM == P["recess"]
    assert G.NOTCH_DEPTH == P["notch"]


def test_die_order():
    # D1 왼쪽 위 → D2 오른쪽 위 → D3 오른쪽 아래 → D4 왼쪽 아래
    assert G.DIE_CENTERS[1][0] < 0 < G.DIE_CENTERS[1][1]
    assert G.DIE_CENTERS[2][0] > 0 and G.DIE_CENTERS[2][1] > 0
    assert G.DIE_CENTERS[3][0] > 0 > G.DIE_CENTERS[3][1]
    assert G.DIE_CENTERS[4][0] < 0 and G.DIE_CENTERS[4][1] < 0


def test_samples_table():
    s = load_samples()
    assert len(s) == 28
    assert [n for n, _ in s] == list(range(1, 29))
    assert truth_states({1: "끊김", 3: "브리지"}) == {1: "OPEN", 2: "OK", 3: "BRIDGE", 4: "OK"}


def test_die_patterns_in_zip():
    dies = load_die_images()
    assert set(dies) == {"정상", "끊김", "브리지", "패드누락"}
    assert all(d.shape == (1200, 1200) for d in dies.values())
