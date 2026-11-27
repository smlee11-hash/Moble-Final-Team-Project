"""화소 크기 측정 도구 시험."""
import shutil

import pytest

from inspection import settings
from inspection.settings import CONFIG_DIR, load_config
from inspection.sim.samples import load_samples
from inspection.sim.scene import Conditions, render_frame
from inspection.tools.measure_scale import measure, save_mm_per_px


@pytest.mark.parametrize("true_mpp", [0.03, 0.047, 0.0605, 0.09, 0.15])
def test_measure_far_from_setting(cfg, true_mpp):
    """설정(0.047)과 많이 달라도(0.03 ~ 0.15) 2 % 안으로 잼"""
    no, d = load_samples()[3]
    img, _ = render_frame(no, d, Conditions(angle_deg=8, mm_per_px=true_mpp, noise_sigma=3, defocus_sigma_px=0.7))
    fm, mpp = measure(img, cfg)
    assert fm is not None and mpp == pytest.approx(true_mpp, rel=0.02)


def test_save_keeps_comments(tmp_path):
    p = tmp_path / "inspection.yaml"
    shutil.copy(CONFIG_DIR / "inspection.example.yaml", p)
    save_mm_per_px(0.0612, p)
    text = p.read_text(encoding="utf-8")
    assert "mm_per_px: 0.0612" in text and "# 다이 검사 설정" in text
    assert load_config(p)["camera"]["mm_per_px"] == pytest.approx(0.0612)
    assert load_config(p)["judge"]["min_defect_area_mm2"] == 0.12   # 다른 값은 그대로



def test_previous_camera_argument_reads_and_saves_the_default_profile(tmp_path, monkeypatch):
    default = tmp_path / "inspection.yaml"
    previous = tmp_path / "inspection.cam1-wide-test.yaml"
    custom = tmp_path / "other.yaml"
    for path in (default, previous, custom):
        shutil.copy(CONFIG_DIR / "inspection.example.yaml", path)
    monkeypatch.setattr(settings, "CONFIG_DIR", tmp_path)
    legacy_contents = previous.read_bytes()
    settings.update_values({("camera", "width"): 1600}, previous)
    assert settings.config_path(previous) == default
    assert load_config()["camera"]["width"] == load_config(previous)["camera"]["width"] == 1600
    assert previous.read_bytes() == legacy_contents
    assert settings.config_path(custom) == custom
    assert load_config(custom)["camera"]["width"] == 1920
