"""화면 시험 (창을 띄우지 않고 offscreen 으로): 실행 → 판정 결과가 표·통계에 들어가는지, 단축키 동작."""
import os

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

import pytest
from PySide6.QtCore import QEventLoop, QTimer
from PySide6.QtWidgets import QApplication

from inspection.line import LineRunner
from inspection.sources.sim import SimSource


@pytest.fixture(scope="module")
def app():
    return QApplication.instance() or QApplication([])


def _wait(ms):
    loop = QEventLoop()
    QTimer.singleShot(ms, loop.quit)
    loop.exec()


def test_main_window_runs_and_shows_results(app, cfg, tmp_path):
    from inspection.settings import with_overrides
    from inspection.ui.app import MainWindow
    c = with_overrides(cfg, output={"results_dir": str(tmp_path / "r"), "captures_dir": str(tmp_path / "c"),
                                    "screenshots_dir": str(tmp_path / "s")})
    src = SimSource(c, realtime=False, max_discs=3)
    src.open()
    w = MainWindow(c, LineRunner(c, src, save=True), "시험")
    w.show()
    for _ in range(100):
        _wait(100)
        if w.side.table.rowCount() >= 3:
            break
    assert w.side.table.rowCount() == 3
    assert w.side.stat["total"].text() == "3"
    assert w.side.lbl_disc.text().startswith("03번")
    w.screenshot()
    assert list((tmp_path / "s").glob("*_화면.png"))
    w.toggle_pause()
    assert w.worker.paused and w.view.paused
    w.close()
    assert w.worker.wait(3000)
