"""라인 동작 시험: 연속 영상에서 한 번만 판정, 실패 처리, 카메라 끊김, 경보, 저장, 사진 폴더."""
import json
import time

import cv2
import numpy as np
import pytest

from inspection.line import LineRunner
from inspection.output.stats import Stats
from inspection.settings import with_overrides
from inspection.sim.samples import load_samples, truth_states
from inspection.sim.scene import Conditions, render_frame
from inspection.sources.base import Frame, FrameSource
from inspection.sources.folder import FolderSource
from inspection.sources.sim import SimSource

SAMPLES = dict(load_samples())


def _tmp_cfg(cfg, tmp_path, **kw):
    out = {"results_dir": str(tmp_path / "results"), "captures_dir": str(tmp_path / "captures"),
           "screenshots_dir": str(tmp_path / "shots")}
    return with_overrides(cfg, output=out, **kw)


def _run(runner, max_steps=100000):
    evs = []
    for _ in range(max_steps):
        r = runner.step()
        evs += r.events
        if r.finished:
            break
    return evs


class ListSource(FrameSource):
    """미리 만든 영상 목록을 차례로 내보내는 가짜 입력 (None = 영상 없음)"""
    kind = "test"

    def __init__(self, images):
        self.images = list(images)
        self.i = 0

    def open(self):
        pass

    def close(self):
        pass

    def finished(self):
        return self.i >= len(self.images)

    def read(self):
        if self.i >= len(self.images):
            return None
        img = self.images[self.i]
        self.i += 1
        return None if img is None else Frame(img, time.monotonic(), self.i)


def test_sim_line_28_each_once_in_order(cfg, tmp_path):
    """정답표 28장이 벨트를 지나가면: INSPECTED 정확히 28건, 번호 1~28 순서, 다이 판정 모두 정답, 저장 확인"""
    c = _tmp_cfg(cfg, tmp_path, sim={"fps": 10})
    src = SimSource(c, realtime=False, max_discs=28)
    src.open()
    runner = LineRunner(c, src, save=True)
    evs = _run(runner)
    runner.close()
    ins = [e for e in evs if e["event"] == "INSPECTED"]
    assert [e["event"] for e in evs if e["event"] != "INSPECTED"] == []
    assert [e["disc_no"] for e in ins] == list(range(1, 29))
    for e in ins:
        assert [d["state"] for d in e["dies"]] == list(truth_states(SAMPLES[e["disc_no"]]).values()), e["disc_no"]
    # 저장: jsonl 28줄, 이미지 28장 + NG 디버그 이미지
    lines = runner.writer.jsonl_path.read_text(encoding="utf-8").splitlines()
    assert len(lines) == 28 and json.loads(lines[3])["disc_no"] == 4
    pngs = list((tmp_path / "captures").rglob("*.png"))
    n_ng = sum(1 for e in ins if e["result"] == "NG")
    assert len(pngs) == 28 + n_ng
    assert all("image" in e for e in ins)
    s = runner.stats.summary()
    assert (s["total"], s["ok"], s["ng"]) == (28, 28 - n_ng, n_ng)


def test_stationary_disc_judged_once_then_reset(cfg):
    """멈춰 있는 원판(정지 촬영 시험): 30프레임 동안 한 번만 판정, '다시 판정'하면 한 번 더"""
    imgs = [render_frame(7, SAMPLES[7], Conditions(angle_deg=5, noise_sigma=3, seed=i))[0] for i in range(4)]
    src = ListSource(imgs * 8)
    runner = LineRunner(cfg, src, save=False)
    evs = []
    for i in range(30):
        if i == 20:
            runner.reset_tracking()
        evs += runner.step().events
    ins = [e for e in evs if e["event"] == "INSPECTED"]
    assert len(ins) == 2 and all(e["disc_no"] == 7 for e in ins)


def _moving_frames(n, step_px, draw):
    frames = []
    for i in range(n):
        img, _ = render_frame(1, {}, Conditions(center_px=(200 + i * step_px, 600), seed=i, noise_sigma=2))
        frames.append(draw(img, 200 + i * step_px) if draw else img)
    return frames


def test_disc_without_marks_is_inspect_fail_once(cfg):
    """스티커가 안 보이는 원판 → 재시도 후 INSPECT_FAIL(UNKNOWN) 정확히 한 번"""
    def blank(img, x):
        cv2.rectangle(img, (int(x - 300), 300), (int(x + 300), 900), (230, 230, 230), -1)  # 스티커 가림
        cv2.circle(img, (int(x), 600), int(20 / 0.047), (225, 225, 225), -1)
        return img
    frames = _moving_frames(40, 50, blank)
    runner = LineRunner(cfg, ListSource(frames), save=False)
    evs = _run(runner)
    fails = [e for e in evs if e["event"] == "INSPECT_FAIL"]
    assert len(fails) == 1 and fails[0]["result"] == "UNKNOWN"
    assert not [e for e in evs if e["event"] == "INSPECTED"]


def test_camera_stale_and_recover(cfg):
    c = with_overrides(cfg, health={"stale_timeout_s": 0.05, "spc_consecutive": 3})
    img = np.full((1200, 1920, 3), 80, np.uint8)
    img2 = img.copy()
    img2[0, 0] = 1
    src = ListSource([img, img2, None, None, None, img, img2])
    runner = LineRunner(c, src, save=False)
    names = []
    for _ in range(7):
        names += [e["event"] for e in runner.step().events]
        time.sleep(0.03)
    assert names == ["CAM1_STALE", "CAM1_RECOVERED"]


def test_spc_alarm_same_die_three_in_row():
    s = Stats(spc_n=3)

    def ev(bad_die):
        return {"event": "INSPECTED", "result": "NG", "disc_no": 1,
                "dies": [{"id": d, "state": "OPEN" if d == bad_die else "OK", "label": "끊김"} for d in (1, 2, 3, 4)]}
    assert s.add(ev(2)) == [] and s.add(ev(2)) == []
    alarms = s.add(ev(2))
    assert len(alarms) == 1 and alarms[0]["event"] == "SPC_ALARM" and alarms[0]["die"] == 2
    assert s.add(ev(2)) == []          # 같은 연속 구간에서는 한 번만
    s.add(ev(1))                        # D2 연속 끊김
    assert s.summary()["dies"]["D2"] == 4


def test_folder_source_each_photo_once(cfg, tmp_path):
    folder = tmp_path / "사진"
    folder.mkdir()
    for no in (4, 9, 15):
        img, _ = render_frame(no, SAMPLES[no], Conditions(angle_deg=-8, center_px=(900, 650)))
        cv2.imencode(".png", img)[1].tofile(str(folder / f"{no:02d}.png"))
    src = FolderSource(cfg, folder, realtime=False)
    src.open()
    runner = LineRunner(cfg, src, save=False)
    evs = _run(runner)
    ins = [e for e in evs if e["event"] == "INSPECTED"]
    assert [e["disc_no"] for e in ins] == [4, 9, 15]
    assert [e["file"] for e in ins] == ["04.png", "09.png", "15.png"]


def test_bad_folder_message(cfg, tmp_path):
    from inspection.sources.base import SourceError
    with pytest.raises(SourceError, match="사진 폴더가 없습니다"):
        FolderSource(cfg, tmp_path / "없음").open()
