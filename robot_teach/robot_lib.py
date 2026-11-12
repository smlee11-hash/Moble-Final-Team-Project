"""라인 코드에서 쓰는 로봇 라이브러리. 티칭 화면에서 저장한 자세·시퀀스를 그대로 실행한다.

    from robot_teach import robot_lib
    robot = robot_lib.connect(dry_run=True)          # 실물은 dry_run=False (설정 driver.type·IP 대로)
    r = robot.run_sequence("받침에서_집기", speed_ratio=0.5)
    if not r.ok:
        print(r.message)                              # 신호표의 ERR 에 해당
    robot.move_to("대기자세")
    robot.close()

안전 규칙은 화면과 같다 (SafeRobot: 관절 한계, 속도 상한, 정지 잠금, 연결 감시).
가상 로봇에서 만든 자세(source: dry_run)는 실물 로봇에서 움직이지 않는다.
"""
from __future__ import annotations

from .poses import PoseStore, StoreError
from .safety import CmdResult, SafeRobot
from .sequences import RunResult, SequenceRunner, SequenceStore
from .settings import load_config, resolve


class RobotLib:
    def __init__(self, cfg: dict, robot: SafeRobot, poses: PoseStore, seqs: SequenceStore, on_event=None):
        self.cfg = cfg
        self.robot = robot
        self.poses = poses
        self.seqs = seqs
        self.runner = SequenceRunner(cfg, robot, poses, seqs, on_event=on_event)

    # ---- 시퀀스 ----
    def run_sequence(self, name: str, speed_ratio: float = 1.0) -> RunResult:
        """끝까지 실행하고 결과를 돌려줌 (실패해도 예외 대신 ok=False + 이유)"""
        r = self.runner.load(name, speed_ratio)
        if not r.ok:
            self.robot.log(f"거부: {r.message}")
            return r
        return self.runner.run_all()

    def stop(self):
        """실행 중단 + 정지 잠금 (다른 스레드에서 불러도 됨)"""
        self.runner.stop()

    def reset_stop(self):
        self.robot.reset_estop()

    # ---- 자세 하나 ----
    def move_to(self, pose: str, speed: int | None = None) -> RunResult:
        """자세로 이동하고 도착까지 기다림"""
        try:
            p = self.poses.get(pose)
        except StoreError as e:
            return RunResult(False, str(e), 0, 1)
        if self.robot.driver.kind != "dry_run" and p.source != "real":
            return RunResult(False, f"'{pose}' 는 가상 로봇에서 만든 자세라 실물에서 움직이지 않습니다", 0, 1)
        self.runner.name, self.runner.steps, self.runner.index, self.runner.ratio = (
            pose, [("move_to", 1, {"move": pose, "speed": speed})], 0, 1.0)
        self.runner._abort.clear()
        return self.runner.run_all()

    def gripper(self, value) -> CmdResult:
        """'open' / 'close' / 0~100"""
        v = {"open": self.robot.grip_open, "close": self.robot.grip_close}.get(value, value)
        return self.robot.set_gripper(int(v))

    def angles(self) -> list[float] | None:
        return self.robot.current_angles()

    def pose_names(self) -> list[str]:
        return self.poses.names()

    def sequence_names(self) -> list[str]:
        return self.seqs.names()

    def close(self):
        self.robot.disconnect()


def connect(dry_run: bool = True, config: str | None = None, poses_path=None, sequences_path=None,
            driver=None, on_event=None, log=None) -> RobotLib:
    """설정·자세·시퀀스를 읽고 로봇에 연결. 연결 실패는 RuntimeError (한국어 메시지)."""
    cfg = load_config(config)
    if driver is None:
        from .drivers import make_driver
        driver = make_driver(cfg, "dry_run" if dry_run else None)   # 실물 = 설정 driver.type (socket / serial)
    robot = SafeRobot(cfg, driver, log_cb=log)
    poses = PoseStore(poses_path or resolve(cfg["files"]["poses"]), robot.limits)
    seqs = SequenceStore(sequences_path or resolve(cfg["files"]["sequences"]), poses)
    r = robot.connect()
    if not r.ok:
        raise RuntimeError(r.message)
    return RobotLib(cfg, robot, poses, seqs, on_event)
