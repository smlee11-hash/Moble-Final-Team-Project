import os

import numpy as np
import pytest

from inspection.core.fiducials import to_gray
from inspection.core.pipeline import InspectionResult
from inspection.r3.camera_run import CameraInspection
from inspection.r3.cpp_pass import _DLL
from inspection.r3.service import R3Coordinator
from inspection.settings import CONFIG_DIR, load_config, with_overrides
from inspection.sim.samples import load_samples
from inspection.sim.scene import Conditions, render_frame
from inspection.sources.base import Frame


@pytest.mark.skipif(os.name != "nt" or not _DLL.is_file(), reason="build the optional CAM1 C++ DLL first")
def test_cpp_camera_pass_uses_python_judge_and_waits_for_exit(tmp_path):
    cfg = with_overrides(load_config(CONFIG_DIR / "inspection.example.yaml"), output={"results_dir": str(tmp_path)})
    events = []
    coordinator = R3Coordinator(cfg, on_final_event=events.append)
    camera = CameraInspection(cfg, coordinator, cpp_pass=True)
    defects = dict(load_samples())[4]
    full, _ = render_frame(4, defects, Conditions())
    clipped, _ = render_frame(4, defects, Conditions(center_px=(220, 600)))
    full_result = camera.inspector.inspect(full)
    empty = np.zeros_like(full)

    assert camera.on_frame(Frame(clipped, 10.0, 1)) is None
    assert not coordinator.aggregator.active
    assert camera.on_frame(Frame(full, 10.03, 2), auto=False, inspected=full_result) is None
    assert not coordinator.aggregator.active and coordinator.zone_occupied
    assert camera.request_manual()
    assert camera.on_frame(Frame(full, 10.06, 3), auto=False, inspected=full_result) is None
    assert camera.on_frame(Frame(full, 10.06, 3), auto=False, inspected=full_result) is None
    assert coordinator.aggregator.progress == (1, 7)


    for index in range(4, 9):
        assert camera.on_frame(Frame(full, 10 + index * 0.03, index), auto=False, inspected=full_result) is None
    event = camera.on_frame(Frame(full, 10.27, 9), auto=False, inspected=full_result)
    assert event["discNo"] == 4 and event["defects"][0]["type"] == "OPEN"
    assert camera.handled and not camera.request_manual()
    assert coordinator.aggregator.last_audit["passEngine"] == "cpp"
    assert coordinator.aggregator.last_audit["trigger"]["source"] == "manual"
    assert camera.on_frame(Frame(full, 11.0, 10), inspected=full_result) is None
    assert events == [event]

    for index in range(11, 16):
        camera.on_frame(Frame(empty, 11 + (index - 10) * 0.03, index))
    assert not coordinator.zone_occupied and not camera.handled
    camera.on_frame(Frame(full, 11.2, 16), inspected=full_result)
    assert camera.expire(now=11.69) is None
    assert camera.expire(now=11.71)["reason"] == "CAM1_STALE"
    assert camera.expire(now=12.0) is None
    assert [result["passSeq"] for result in events] == [1, 2]

    camera.reset_source()
    assert camera.on_frame(Frame(full, 12.5, 1), inspected=full_result) is None
    assert coordinator.aggregator.progress == (1, 7)


@pytest.mark.parametrize("cpp_pass", [False, True])
def test_later_frames_recover_pass_and_wait_for_exit(tmp_path, cpp_pass):
    if cpp_pass and (os.name != "nt" or not _DLL.is_file()):
        pytest.skip("build the optional CAM1 C++ DLL first")
    cfg = with_overrides(load_config(), output={"results_dir": str(tmp_path)})
    coordinator = R3Coordinator(cfg)
    camera = CameraInspection(cfg, coordinator, cpp_pass=cpp_pass)
    full, _ = render_frame(14, {3: "끊김"}, Conditions())
    clipped, _ = render_frame(14, {3: "끊김"}, Conditions(center_px=(350, 600)))
    good = camera.inspector.inspect(full)
    good_at_edge = camera.inspector.inspect(clipped)
    unreadable = InspectionResult(False, "UNKNOWN")

    for i in range(7):
        assert camera.on_frame(Frame(full, 10 + i / 30, i), inspected=unreadable) is None
    assert coordinator.aggregator.progress == (7, 7)
    for i in range(7, 9):
        assert camera.on_frame(Frame(full, 10 + i / 30, i), inspected=good) is None
    event = camera.on_frame(Frame(clipped, 10.3, 9), inspected=good_at_edge)
    assert event["discNo"] == 14 and event["defects"][0]["die"] == "D3"
    assert coordinator.aggregator.last_audit["frameSummary"]["received"] == 10
    for i in range(10, 16):
        assert camera.on_frame(Frame(full, 10 + i / 30, i), inspected=good) is None
    assert coordinator.aggregator.last_pass_seq == 1

    empty = np.zeros_like(full)
    for i in range(16, 21):
        camera.on_frame(Frame(empty, 10 + i / 30, i), inspected=unreadable)
    for i in range(21, 28):
        camera.on_frame(Frame(full, 10 + i / 30, i), inspected=unreadable)
    for i in range(28, 33):
        event = camera.on_frame(Frame(empty, 10 + i / 30, i), inspected=unreadable)
    assert event["reason"] == "NO_FIDUCIAL"
    assert event["passSeq"] == 2


@pytest.mark.parametrize("cpp_pass", [False, True])
def test_camera_collects_entire_sticker_on_clipped_disc(tmp_path, cpp_pass):
    if cpp_pass and (os.name != "nt" or not _DLL.is_file()):
        pytest.skip("build the optional CAM1 C++ DLL first")
    cfg = with_overrides(load_config(CONFIG_DIR / "inspection.example.yaml"),
                         output={"results_dir": str(tmp_path)})
    events = []
    coordinator = R3Coordinator(cfg, on_final_event=events.append)
    camera = CameraInspection(cfg, coordinator, cpp_pass=cpp_pass)

    # The marks and number are readable before the outer edge of the sticker enters the image.
    clipped_sticker, _ = render_frame(10, {}, Conditions(center_px=(250, 600)))
    partial = camera.inspector.inspect(clipped_sticker)
    assert partial.ok and partial.disc_no == 10
    assert camera.on_frame(Frame(clipped_sticker, 10.0, 0), inspected=partial) is None
    assert coordinator.zone_occupied and not coordinator.aggregator.active

    for index in range(1, 8):
        image, _ = render_frame(10, {}, Conditions(center_px=(310 + 10 * index, 600)))
        event = camera.on_frame(Frame(image, 10 + index / 30, index),
                                inspected=camera.inspector.inspect(image))
        assert camera._tracker.observe(to_gray(image)) == ([], True)
        if index < 7:
            assert event is None and coordinator.aggregator.progress == (index, 7)

    assert event is not None and (event["type"], event["discNo"], event["verdict"]) == ("INSPECTED", 10, "OK")
    assert coordinator.aggregator.last_audit["frameSummary"]["received"] == 7
    assert camera.on_frame(Frame(image, 10.3, 8)) is None
    assert events == [event]
