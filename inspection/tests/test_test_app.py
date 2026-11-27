"""사진 파일 입력으로 카메라 시험 프로그램의 판정·기록·설정 저장을 확인한다."""
import os

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

import csv
import cv2
import json
import shutil
import time

import numpy as np
import pytest
from PySide6.QtCore import QEventLoop, QTimer
from PySide6.QtWidgets import QApplication, QFileDialog

from inspection.output.writer import imwrite
from inspection.settings import CONFIG_DIR, load_config, with_overrides
from inspection.sim.scene import Conditions, render_frame
from inspection.sources.base import Frame
from inspection.sources.camera import CameraSource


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
        assert _wait_until(lambda: "최종 판정 · 6번 · 불량" in w.lbl_r3.text())
        assert w.lbl_r3.isVisible()
        assert "검사 완료 · 1회차" in w.lbl_r3.text() and "7/7장 수집" in w.lbl_r3.text()
        assert "D3 패드누락" in w.lbl_r3.text()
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
        assert w.lbl_record_count.text() == "번호별 기록 1장 · OK 0 · NG 1"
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


def test_camera_keeps_short_pass_and_saves_unread_code(app, tmp_path, monkeypatch):
    from inspection.r3.cpp_pass import _DLL
    from inspection.ui.test_app import TestWindow

    cfg = with_overrides(load_config(), output={"results_dir": str(tmp_path / "r"),
                                                "captures_dir": str(tmp_path / "c")})
    # 번호 칸이 모두 빈 원판. 판정 스레드가 첫 장을 처리하는 사이 30 fps로 지나간다.
    images = [render_frame(0, {4: "패드누락"}, Conditions(center_px=(700 + 30 * i, 600), motion_px=8))[0]
              for i in range(7)]
    start = time.monotonic() - 1
    monkeypatch.setattr(CameraSource, "open", lambda src: src._store(Frame(images[0], start, 100)))
    read = CameraSource.read

    def read_pass(src, **kwargs):
        frame = read(src, **kwargs)
        if frame is not None and frame.index == 100:
            for i, img in enumerate(images[1:], 1):
                src._store(Frame(img, start + i / 30, 100 + i))
            empty = np.zeros_like(images[0])
            for i in range(7, 12):
                src._store(Frame(empty, start + i / 30, 100 + i))
        return frame

    monkeypatch.setattr(CameraSource, "read", read_pass)
    window = TestWindow(cfg, cpp_pass=os.name == "nt" and _DLL.is_file())
    try:
        window.show()
        window.start()
        assert _wait_until(lambda: "수집 중" in window.lbl_pass.text())
        assert _wait_until(lambda: bool(window.r3.aggregator.last_audit))
        audit = window.r3.aggregator.last_audit
        assert audit["finalEvent"]["reason"] == "NO_DISC_ID"
        assert [f["cameraFrame"] for f in audit["frames"]] == list(range(100, 107))
        assert audit["frames"][-1]["captureOffsetMs"] == 200
        assert window.lbl_r3.isVisible()
        message = window.lbl_r3.text()
        assert "7/7장 수집" in message and "판정 보류 · 원판 번호 미인식" in message
        assert "프레임 관찰 · D4 패드누락 7/7장" in message
        assert window.pass_table.rowCount() == 1
        assert window.pass_table.item(0, 2).text() == "보류"
        assert _wait_until(lambda: window.last_p["frame"].index == 111)
        assert window.lbl_r3.text() == message
        assert len(list((tmp_path / "c").rglob("*_debug.png"))) == 1
        event_file, = (tmp_path / "r").glob("r3_pass_events_*.jsonl")
        assert json.loads(event_file.read_text(encoding="utf-8")) == audit["finalEvent"]
    finally:
        window.close()



def test_camera_saves_centered_frame_used_in_final_result(app, tmp_path, monkeypatch):
    from inspection.ui.test_app import TestWindow

    cfg = with_overrides(load_config(CONFIG_DIR / "inspection.example.yaml"),
                         output={"results_dir": str(tmp_path / "r"), "captures_dir": str(tmp_path / "c")})
    centers = (550, 700, 860, 960, 1040, 1160, 1340)
    images = [render_frame(15, {}, Conditions(center_px=(x, 600)))[0] for x in centers]
    start = time.monotonic() - 0.5
    def open_camera(source):
        for index, image in enumerate(images):
            source._store(Frame(image, start + index / 30, index))

    monkeypatch.setattr(CameraSource, "open", open_camera)
    window = TestWindow(cfg)
    try:
        window.show()
        window.start()
        assert _wait_until(lambda: 15 in window.records)
        audit = window.r3.aggregator.last_audit
        assert audit["finalEvent"]["verdict"] == "OK"
        selected = [f["cameraFrame"] for f in audit["frames"] if f["selected"]]
        expected = min(selected, key=lambda index: abs(960 - centers[index]))
        assert expected != len(images) - 1
        saved = window.records[15]["row"]["사진"]
        picture = cv2.imdecode(np.fromfile(saved, np.uint8), cv2.IMREAD_COLOR)
        assert np.array_equal(picture, images[expected])
        with window.csv_path.open(encoding="utf-8-sig", newline="") as stream:
            assert [row["판정"] for row in csv.DictReader(stream)] == ["OK"]
    finally:
        window.close()
