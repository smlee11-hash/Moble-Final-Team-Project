"""카메라 시험 프로그램 (offscreen, 합성 원판 입력): 판정·정답 비교·자동 기록·화소 크기·기준 저장."""
import os

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

import csv
import shutil

import pytest
from PySide6.QtCore import QEventLoop, QTimer
from PySide6.QtWidgets import QApplication

from inspection.settings import CONFIG_DIR, load_config, with_overrides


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


def test_test_app_synth(app, tmp_path):
    from inspection.ui.test_app import TestWindow
    cfg_file = tmp_path / "inspection.yaml"
    shutil.copy(CONFIG_DIR / "inspection.example.yaml", cfg_file)
    cfg = with_overrides(load_config(cfg_file), output={"results_dir": str(tmp_path / "r"),
                                                        "captures_dir": str(tmp_path / "c"),
                                                        "screenshots_dir": str(tmp_path / "s")})
    w = TestWindow(cfg, cfg_file)
    w.show()
    # 합성 원판 18번 (네 다이 모두 불량) → 자동 기록, 정답과 같음
    w.cmb_src.setCurrentIndex(w.cmb_src.findText("합성 원판 18번 (연습)"))
    w.start()
    assert _wait_until(lambda: 18 in w.records)
    assert w.records[18]["ok"] is True
    assert "정답과 같음" in w.lbl_big.text()
    # 가상 IR 신호(T) → 여러 프레임 품질 선별 → 최종 R3 이벤트와 감사 이력 한 건
    w.simulate_entry()
    assert _wait_until(lambda: "최종 이벤트 확정" in w.lbl_r3.text())
    assert list((tmp_path / "r").glob("r3_pass_events_*.jsonl"))
    assert list((tmp_path / "r").glob("r3_pass_audit_*.jsonl"))
    rows = list(csv.DictReader(open(w.csv_path, encoding="utf-8-sig")))
    assert rows[-1]["원판"] == "18" and rows[-1]["정답과_같음"] == "O"
    assert [rows[-1][f"D{k}"] for k in (1, 2, 3, 4)] == ["끊김", "브리지", "패드누락", "끊김"]
    assert list((tmp_path / "c").rglob("*_debug.png"))

    # 화소 크기 재기 → 저장
    w.measure_scale()
    assert w._measured == pytest.approx(cfg["camera"]["mm_per_px"], rel=0.02)
    w.save_scale()
    assert load_config(cfg_file)["camera"]["mm_per_px"] == pytest.approx(w._measured, abs=1e-4)

    # 판정 기준 바꾸기 → 바로 적용 → 저장
    w.sliders["open_px"].setValue(9)
    assert w.worker.cfg["judge"]["open_px"] == 9
    w.save_params()
    assert load_config(cfg_file)["judge"]["open_px"] == 9
    # 너무 큰 최소 넓이 → 불량을 놓침 → 정답과 다름이 보여야 함
    w.sliders["min_defect_area_mm2"].setValue(0.6)
    assert _wait_until(lambda: "정답과 다름" in w.lbl_big.text())
    w.close()
