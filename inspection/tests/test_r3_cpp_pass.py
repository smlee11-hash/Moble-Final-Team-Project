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
from inspection.sources.base import CameraObservation, Frame
from inspection.sources.camera import CameraSource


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


@pytest.mark.parametrize("cpp_pass", [False, True])
def test_short_passes_and_new_numbers_without_empty_frames(tmp_path, cpp_pass):
    if cpp_pass and (os.name != "nt" or not _DLL.is_file()):
        pytest.skip("build the optional CAM1 C++ DLL first")
    cfg = with_overrides(load_config(CONFIG_DIR / "inspection.example.yaml"),
                         output={"results_dir": str(tmp_path)})
    completed = []
    coordinator = R3Coordinator(cfg)
    coordinator.on_final_event = lambda event: completed.append((event, coordinator.aggregator.last_audit))
    camera = CameraInspection(cfg, coordinator, cpp_pass=cpp_pass)
    first, _ = render_frame(10, {}, Conditions())
    second, _ = render_frame(11, {2: "브리지"}, Conditions())
    clipped, _ = render_frame(12, {}, Conditions(center_px=(250, 600)))
    empty = np.zeros_like(first)
    first_res, second_res, clipped_res, empty_res = (camera.inspector.inspect(image)
                                                     for image in (first, second, clipped, empty))
    assert (first_res.disc_no, second_res.disc_no, clipped_res.disc_no) == (10, 11, 12)
    # Two different readings alone cannot split the first pass.
    sequence = ([(first, first_res)] * 4 + [(second, second_res)] * 2 + [(first, first_res)]
                + [(second, second_res)] * 5 + [(clipped, clipped_res)] * 4)
    for index, (image, result) in enumerate(sequence):
        camera.on_frame(Frame(image, 10 + index / 30, index), inspected=result)
        assert not coordinator.zone_empty(now=10 + index / 30)
    for index in range(len(sequence), len(sequence) + camera.exit_frames):
        camera.on_frame(Frame(empty, 10 + index / 30, index), inspected=empty_res)

    assert [(e["discNo"], e["verdict"], e.get("reason")) for e, _ in completed] == [
        (10, "OK", None), (11, "NG", None), (12, "UNKNOWN", "STICKER_CLIPPED"),
    ]
    assert [[frame["discNo"] for frame in audit["frames"]] for _, audit in completed] == [
        [10] * 5, [11] * 5, [12] * 3,
    ]
    assert [audit["frameSummary"]["qualityAccepted"] for _, audit in completed] == [5, 5, 0]
    assert coordinator.zone_empty(now=10 + index / 30)


@pytest.mark.parametrize("cpp_pass", [False, True])
def test_short_pass_without_enough_consensus_is_held(tmp_path, cpp_pass):
    if cpp_pass and (os.name != "nt" or not _DLL.is_file()):
        pytest.skip("build the optional CAM1 C++ DLL first")
    cfg = with_overrides(load_config(CONFIG_DIR / "inspection.example.yaml"),
                         output={"results_dir": str(tmp_path)})
    coordinator = R3Coordinator(cfg)
    camera = CameraInspection(cfg, coordinator, cpp_pass=cpp_pass)
    disc, _ = render_frame(10, {}, Conditions())
    good = camera.inspector.inspect(disc)
    bad = InspectionResult(False, "UNKNOWN")
    for index, result in enumerate((good, bad, good, bad)):
        assert camera.on_frame(Frame(disc, 10 + index / 30, index), inspected=result) is None
    empty = np.zeros_like(disc)
    for index in range(4, 4 + camera.exit_frames):
        event = camera.on_frame(Frame(empty, 10 + index / 30, index), inspected=bad)
    assert event["type"] == "INSPECT_FAIL" and event["reason"] == "LOW_FRAME_QUALITY"
    assert coordinator.aggregator.last_audit["frameSummary"]["qualityAccepted"] == 2


@pytest.mark.parametrize("cpp_pass", [False, True])
def test_capture_tracks_recover_pass_after_processing_queue_overrun(tmp_path, cpp_pass):
    if cpp_pass and (os.name != "nt" or not _DLL.is_file()):
        pytest.skip("build the optional CAM1 C++ DLL first")
    cfg = with_overrides(load_config(CONFIG_DIR / "inspection.example.yaml"),
                         output={"results_dir": str(tmp_path)})
    completed = []
    coordinator = R3Coordinator(cfg, on_final_event=completed.append)
    camera = CameraInspection(cfg, coordinator, cpp_pass=cpp_pass)
    source = CameraSource(cfg, pass_buffer=True, track_frames=True)
    first, _ = render_frame(10, {}, Conditions(center_px=(490, 600)))
    second, _ = render_frame(11, {2: "브리지"}, Conditions(center_px=(1390, 600)))
    empty = np.zeros_like(first)
    first_res, second_res = (camera.inspector.inspect(image) for image in (first, second))
    assert (first_res.disc_no, second_res.disc_no) == (10, 11)
    for index in range(7):
        source._store(Frame(first, 10 + index / 30, index))
        camera.on_frame(source.read(ordered=True), inspected=first_res)
    assert completed[-1]["discNo"] == 10

    # Producer sees all originals. Only alternate images survive a full consumer queue.
    source._capacity = 1
    tracks = []
    for index in range(7, 17, 2):
        source._store(Frame(second, 10 + index / 30, index))
        source._store(Frame(second, 10 + (index + 1) / 30, index + 1))
        frame = source.read(ordered=True)
        assert frame.index == index
        tracks.append(frame.camera_observation.track_id)
        camera.on_frame(frame, inspected=second_res)
    for index in range(17, 22):
        source._store(Frame(empty, 10 + index / 30, index))
        camera.on_frame(source.read(ordered=True))

    assert [(e["discNo"], e["verdict"]) for e in completed] == [(10, "OK"), (11, "NG")]
    assert tracks[0] is not None and len(set(tracks)) == 1
    audit = coordinator.aggregator.last_audit
    assert [frame["cameraFrame"] for frame in audit["frames"]] == list(range(7, 17, 2))
    assert sum(frame["inputGap"] for frame in audit["frames"]) == 4
    assert {r["type"] for r in source.drain_capture_log()} == {
        "CAM1_TRACK_STARTED", "CAM1_BUFFER_FULL", "CAM1_BUFFER_RESUMED",
    }



def test_repeated_background_does_not_fill_capture_queue_or_mark_a_gap():
    cfg = load_config(CONFIG_DIR / "inspection.example.yaml")
    source = CameraSource(cfg, pass_buffer=True, track_frames=True)
    full, _ = render_frame(11, {2: "브리지"}, Conditions())
    backgrounds = [np.full_like(full, level) for level in (30, 70, 120)]
    for index in range(120):
        source._store(Frame(backgrounds[index % 3], 10 + index / 30, index))
    for index in range(120, 127):
        source._store(Frame(full, 10 + index / 30, index))
    queue = [source.read(ordered=True) for _ in range(2 * source._background_keep + 7)]
    assert [frame.index for frame in queue[-12:]] == list(range(115, 127))
    assert all(not frame.sequence_gap for frame in queue)
    assert source.info()["dropped_frames"] == 0


@pytest.mark.parametrize("cpp_pass", [False, True])
def test_capture_restarts_same_disc_after_untrusted_gap(tmp_path, cpp_pass):
    if cpp_pass and (os.name != "nt" or not _DLL.is_file()):
        pytest.skip("build the optional CAM1 C++ DLL first")
    cfg = with_overrides(load_config(CONFIG_DIR / "inspection.example.yaml"),
                         output={"results_dir": str(tmp_path)})
    coordinator = R3Coordinator(cfg)
    camera = CameraInspection(cfg, coordinator, cpp_pass=cpp_pass)
    disc, _ = render_frame(15, {}, Conditions())
    result = camera.inspector.inspect(disc)
    assert result.disc_no == 15
    for index in range(2):
        assert camera.on_frame(Frame(disc, 10 + index / 30, index), inspected=result) is None
    track = CameraObservation(((960, 600),), False, cfg["camera"]["mm_per_px"], 1)
    for index in range(3, 7):
        assert camera.on_frame(Frame(disc, 10 + index / 30, index, sequence_gap=index == 3,
                                     camera_observation=track), inspected=result) is None
    empty = np.zeros_like(disc)
    for index in range(7, 7 + camera.exit_frames):
        event = camera.on_frame(Frame(empty, 10 + index / 30, index))
    assert (event["passSeq"], event["discNo"], event["verdict"]) == (1, 15, "OK")
    audit = coordinator.aggregator.last_audit
    assert audit["discardedCameraFrames"] == [0, 1]
    assert [f["cameraFrame"] for f in audit["frames"]] == [3, 4, 5, 6]
