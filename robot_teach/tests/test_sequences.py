"""자세 저장소·시퀀스 저장소·실행기·robot_lib 시험. 가짜 시계로 기다리지 않음."""
import shutil

import pytest

from robot_teach import robot_lib
from robot_teach.drivers.dry_run import DryRunDriver
from robot_teach.poses import PoseStore, StoreError
from robot_teach.safety import SafeRobot
from robot_teach.sequences import SequenceRunner, SequenceStore
from robot_teach.settings import CONFIG_DIR, ROOT_DIR, joint_limits, load_config

DATA = ROOT_DIR / "robot_teach" / "data"


class Clock:
    def __init__(self):
        self.t = 0.0

    def __call__(self):
        return self.t

    def sleep(self, dt):
        self.t += dt


@pytest.fixture
def cfg():
    return load_config(CONFIG_DIR / "robot.example.yaml")


@pytest.fixture
def files(tmp_path):
    """예시 자세·시퀀스를 임시 폴더로 복사 (저장소 파일은 건드리지 않음)"""
    for f in ("poses.yaml", "sequences.yaml"):
        shutil.copy(DATA / f, tmp_path / f)
    return tmp_path / "poses.yaml", tmp_path / "sequences.yaml"


@pytest.fixture
def rig(cfg, files):
    clock = Clock()
    drv = DryRunDriver(cfg, clock=clock)
    robot = SafeRobot(cfg, drv)
    assert robot.connect().ok
    robot._stop_poll.set()
    poses = PoseStore(files[0], robot.limits)
    seqs = SequenceStore(files[1], poses)
    events = []
    runner = SequenceRunner(cfg, robot, poses, seqs, on_event=lambda k, i: events.append((k, i)),
                            sleep=clock.sleep, clock=clock)
    return robot, drv, poses, seqs, runner, clock, events


# ---------------- 자세 ----------------

def test_pose_store_roundtrip_korean(cfg, tmp_path):
    p = tmp_path / "poses.yaml"
    s = PoseStore(p, joint_limits(cfg))
    s.put("받침_위", [1, 2, 3, 4, 5, 6], coords=[10, 20, 30, 0, 0, 0], gripper=40, memo="메모", source="real")
    s.put("팔레트A_칸1_위", [0] * 6)
    s2 = PoseStore(p)
    assert s2.names() == ["받침_위", "팔레트A_칸1_위"]
    assert s2.get("받침_위").angles == [1, 2, 3, 4, 5, 6] and s2.get("받침_위").source == "real"
    assert "받침_위" in p.read_text(encoding="utf-8")   # 사람이 읽을 수 있게 한글 그대로


def test_pose_store_edit_ops(cfg, tmp_path):
    p = tmp_path / "poses.yaml"
    s = PoseStore(p, joint_limits(cfg))
    s.put("A", [0] * 6)
    with pytest.raises(StoreError, match="이미 있습니다"):
        s.put("A", [1] * 6)
    s.put("A", [1] * 6, overwrite=True)
    assert (tmp_path / "poses.yaml.bak").exists()       # 직전 판이 남음
    s.copy("A", "B")
    s.rename("B", "C")
    s.set_memo("C", "복사본")
    s.delete("A")
    assert PoseStore(p).names() == ["C"] and PoseStore(p).get("C").memo == "복사본"
    with pytest.raises(StoreError, match="한계"):
        s.put("D", [0, 200, 0, 0, 0, 0])
    with pytest.raises(StoreError, match="비어"):
        s.put("  ", [0] * 6)


# ---------------- 시퀀스 저장소 ----------------

def test_example_data_valid(files, cfg):
    poses = PoseStore(files[0], joint_limits(cfg))
    seqs = SequenceStore(files[1], poses)
    for n in ("받침에서_집기", "팔레트A_칸1_놓기", "OK_적재_A1"):
        assert seqs.problems(n) == []
    assert len(seqs.flatten("OK_적재_A1")) == 13


def test_sequence_problems_and_cycles(rig):
    robot, drv, poses, seqs, *_ = rig
    seqs.put("깨진", [{"move": "없는_자세"}, {"gripper": 150}, {"wait": 99}])
    probs = seqs.problems("깨진")
    assert any("없는_자세" in p for p in probs) and any("그리퍼" in p for p in probs) and any("대기" in p for p in probs)
    seqs.put("고리1", [{"sequence": "고리2"}])
    seqs.put("고리2", [{"sequence": "고리1"}])
    assert "자기 자신" in seqs.problems("고리1")[0]
    with pytest.raises(StoreError, match="쓰고 있어"):
        seqs.delete("받침에서_집기")      # OK_적재_A1 이 부름
    seqs.rename("받침에서_집기", "받침_집기_v2")
    assert seqs.get("OK_적재_A1").steps[1] == {"sequence": "받침_집기_v2"}


# ---------------- 실행 ----------------

def test_run_all_reaches_each_pose(rig):
    robot, drv, poses, seqs, runner, clock, events = rig
    assert runner.load("받침에서_집기").ok
    r = runner.run_all()
    assert r.ok and r.steps_done == 6
    assert drv.get_angles() == poses.get("받침_위").angles
    assert drv.get_gripper() == robot.grip_close
    moves = [c[1] for c in drv.commands if c[0] == "move"]
    assert moves == [poses.get(n).angles for n in ("받침_위", "받침_집기", "받침_위")]
    assert [k for k, _ in events].count("step") == 6 and events[-1][0] == "done"


def test_step_mode_and_speed_ratio(rig):
    robot, drv, poses, seqs, runner, clock, events = rig
    assert runner.load("받침에서_집기", speed_ratio=0.25).ok
    assert runner.run_next().ok and runner.index == 1
    assert drv.commands[-1] == ("move", poses.get("받침_위").angles, 10)   # 40 % × 0.25
    assert drv.get_angles() == poses.get("받침_위").angles               # 도착까지 기다린 뒤 끝
    assert runner.run_next().ok and abs(drv.get_gripper() - robot.grip_open) <= 3   # 허용 오차 안이면 다음 단계
    while not runner.finished:
        assert runner.run_next().ok


def test_gripper_blocked_by_object_counts_as_done(rig, monkeypatch):
    """원판을 잡으면 그리퍼가 닫힘 값까지 못 감 → 멈추면 끝난 것으로"""
    robot, drv, poses, seqs, runner, clock, events = rig
    monkeypatch.setattr(drv, "get_gripper", lambda: 35)
    seqs.put("집기만", [{"gripper": "close"}])
    runner.load("집기만")
    assert runner.run_all().ok


def test_estop_during_sequence_stops_and_reports(rig):
    robot, drv, poses, seqs, runner, clock, events = rig
    runner.load("OK_적재_A1")
    hit = {"n": 0}
    orig = clock.sleep

    def sleep(dt):
        hit["n"] += 1
        if hit["n"] == 10:
            robot.estop()       # 이동 중 정지
        orig(dt)
    runner.sleep = sleep
    r = runner.run_all()
    assert not r.ok and "정지" in r.message and r.steps_done == 0
    pos = drv.get_angles()
    clock.sleep(10)
    assert drv.get_angles() == pos         # 그 자리에 멈춤
    # 정지 해제 후 같은 단계부터 이어서
    robot.reset_estop()
    assert runner.run_all().ok


def test_move_timeout(rig, cfg, monkeypatch):
    robot, drv, poses, seqs, runner, clock, events = rig
    monkeypatch.setattr(drv, "is_moving", lambda: True)   # 영원히 움직이는 중
    runner.load("받침에서_집기")
    r = runner.run_next()
    assert not r.ok and "도착하지 못함" in r.message


def test_dry_run_poses_refused_on_real_robot(rig, cfg):
    robot, drv, poses, seqs, runner, clock, events = rig
    drv.kind = "real"          # 실물 로봇인 척
    r = runner.load("받침에서_집기")
    assert not r.ok and "가상 로봇에서 만든 자세" in r.message
    # 실물에서 다시 저장하면 통과
    for n in ("받침_위", "받침_집기"):
        poses.put(n, poses.get(n).angles, source="real", overwrite=True)
    assert runner.load("받침에서_집기").ok


def test_robot_lib(files):
    clock = Clock()
    cfg = load_config()
    lib = robot_lib.connect(dry_run=True, driver=DryRunDriver(cfg, clock=clock), poses_path=files[0],
                            sequences_path=files[1])
    lib.robot._stop_poll.set()
    lib.runner.sleep, lib.runner.clock = clock.sleep, clock
    assert lib.run_sequence("OK_적재_A1").ok
    assert lib.angles() == lib.poses.get("대기자세").angles
    assert lib.move_to("받침_위").ok and lib.angles() == lib.poses.get("받침_위").angles
    r = lib.move_to("없는_자세")
    assert not r.ok and "없습니다" in r.message
    assert not lib.run_sequence("없는_시퀀스").ok
    lib.close()
