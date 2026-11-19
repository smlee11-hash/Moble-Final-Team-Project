"""사진 파일 입력으로 카메라 시험 프로그램의 판정·기록·설정 저장을 확인한다."""
import os

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

import csv
import shutil

import pytest
from PySide6.QtCore import QEventLoop, QTimer
from PySide6.QtWidgets import QApplication, QFileDialog

from inspection.output.writer import imwrite
from inspection.settings import CONFIG_DIR, load_config, with_overrides
from inspection.sim.scene import Conditions, render_frame


@pytest.fixture(scope="module")
def app():
    return QApplication.instance() or QApplication([])


def _wait_until(cond, ms=20000):
    for _ in range(ms // 100):
        loop = QEventLoop()
        QTimer.singleShot(100, loop.quit)
        loop.exec()
        if cond():
            return True
    return False


def test_test_app_image(app, tmp_path, monkeypatch):
    from inspection.ui.test_app import TestWindow
    cfg_file = tmp_path / "inspection.yaml"
    shutil.copy(CONFIG_DIR / "inspection.example.yaml", cfg_file)
    cfg = with_overrides(load_config(cfg_file), output={"results_dir": str(tmp_path / "r"),
                                                        "captures_dir": str(tmp_path / "c"),
                                                        "screenshots_dir": str(tmp_path / "s")})
    # 예전 6번 시편과 다른 불량을 인쇄한 사진을 검사한다.
    defects = {1: "끊김", 2: "브리지", 3: "패드누락", 4: "끊김"}
    image, _ = render_frame(6, defects, Conditions(angle_deg=5, mm_per_px=cfg["camera"]["mm_per_px"],
                                                   defocus_sigma_px=0.7, seed=1))
    path = tmp_path / "원판.png"
    assert imwrite(path, image)
    monkeypatch.setattr(QFileDialog, "getOpenFileName", lambda *args: (str(path), ""))

    w = TestWindow(cfg, cfg_file)
    try:
        w.show()
        assert {w.cmb_src.itemData(i)[0] for i in range(w.cmb_src.count())} == {"camera", "image"}
        w.cmb_src.setCurrentIndex(w.cmb_src.findText("사진 파일…"))
        assert w.chk_entry_auto.isChecked()
        w.chk_entry_auto.setChecked(False)
        w.start()
        assert _wait_until(lambda: 6 in w.records)
        assert w.lbl_big.text() == "06번 불량"
        assert [w.cells[k].text() for k in defects] == [f"D{k} {label}" for k, label in defects.items()]

        # 수동 시작(T)으로 최종 이벤트를 한 건 만들고 중복 검사하지 않는다.
        w.simulate_entry()
        assert _wait_until(lambda: "최종 이벤트 확정" in w.lbl_r3.text())
        assert list((tmp_path / "r").glob("r3_pass_events_*.jsonl"))
        assert list((tmp_path / "r").glob("r3_pass_audit_*.jsonl"))
        w.chk_entry_auto.setChecked(True)
        w.simulate_entry()
        assert w.r3.aggregator.last_pass_seq == 1

        assert w.csv_path.name.startswith("카메라검출_")
        with w.csv_path.open(encoding="utf-8-sig", newline="") as csv_file:
            reader = csv.DictReader(csv_file)
            rows = list(reader)
            assert not any("정답" in column for column in reader.fieldnames)
        assert rows[-1]["원판"] == "6" and rows[-1]["판정"] == "NG"
        assert [rows[-1][f"D{k}"] for k in defects] == list(defects.values())
        assert w.lbl_record_count.text() == "기록 1장 · OK 0 · NG 1"
        assert list((tmp_path / "c").rglob("*_debug.png"))

        w.measure_scale()
        assert w._measured == pytest.approx(cfg["camera"]["mm_per_px"], rel=0.02)
        w.save_scale()
        assert load_config(cfg_file)["camera"]["mm_per_px"] == pytest.approx(w._measured, abs=1e-4)

        w.sliders["open_px"].setValue(9)
        assert w.worker.cfg["judge"]["open_px"] == 9
        w.save_params()
        assert load_config(cfg_file)["judge"]["open_px"] == 9
        w.sliders["min_defect_area_mm2"].setValue(0.6)
        assert _wait_until(lambda: w.cells[1].text() == "D1 정상")
    finally:
        w.close()
