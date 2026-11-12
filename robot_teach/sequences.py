"""동작 순서(시퀀스) 저장소와 실행기.

sequences.yaml 형식
  받침에서_집기:
    memo: ...
    steps:
      - {move: 받침_위, speed: 40}      # 자세로 이동 (speed 생략 = 기본 속도)
      - {gripper: open}                 # open / close / 0~100
      - {wait: 0.5}                     # 초
      - {sequence: 다른_시퀀스}          # 다른 시퀀스를 그 자리에 끼워 넣음

실행: 단계마다 보내고 → 도착(또는 그리퍼 멈춤)을 확인한 뒤 다음 단계. 실패하면 그 자리에서 멈추고 이유를 돌려줌.
속도 비율(speed_ratio)을 곱해 천천히 돌릴 수 있음 (처음 시험은 0.25 권장). 상한은 SafeRobot 이 다시 자름.
"""
from __future__ import annotations

import threading
import time
from dataclasses import dataclass, field
from pathlib import Path

from .poses import PoseStore, StoreError, check_name, read_yaml, write_yaml
from .safety import SafeRobot

SEQ_HEADER = ("# 로봇 동작 순서. 단계: {move: 자세, speed: %} / {gripper: open|close|0~100} / {wait: 초} / {sequence: 이름}\n")
STEP_KINDS = ("move", "gripper", "wait", "sequence")


@dataclass
class Sequence:
    steps: list[dict] = field(default_factory=list)
    memo: str = ""


def step_kind(step: dict) -> str:
    for k in STEP_KINDS:
        if k in step:
            return k
    raise StoreError(f"알 수 없는 단계: {step}")


def describe(step: dict) -> str:
    k = step_kind(step)
    if k == "move":
        sp = f" (속도 {step['speed']} %)" if step.get("speed") else ""
        return f"이동 → {step['move']}{sp}"
    if k == "gripper":
        v = step["gripper"]
        return {"open": "그리퍼 열기", "close": "그리퍼 닫기"}.get(v, f"그리퍼 {v}")
    if k == "wait":
        return f"대기 {float(step['wait']):g}초"
    return f"시퀀스 ▶ {step['sequence']}"


class SequenceStore:
    def __init__(self, path: str | Path, poses: PoseStore):
        self.path = Path(path)
        self.poses = poses
        self.seqs: dict[str, Sequence] = {}
        self.load()

    def load(self):
        raw = read_yaml(self.path)
        self.seqs = {}
        for name, d in raw.items():
            if not isinstance(d, dict):
                raise StoreError(f"시퀀스 '{name}' 형식이 잘못되었습니다")
            steps = [dict(s) for s in (d.get("steps") or [])]
            for s in steps:
                step_kind(s)
            self.seqs[str(name)] = Sequence(steps, d.get("memo", "") or "")

    def save(self):
        write_yaml(self.path, {n: {"memo": s.memo, "steps": s.steps} for n, s in self.seqs.items()}, SEQ_HEADER)

    def names(self) -> list[str]:
        return list(self.seqs)

    def get(self, name: str) -> Sequence:
        if name not in self.seqs:
            raise StoreError(f"시퀀스 '{name}' 가 없습니다")
        return self.seqs[name]

    def __contains__(self, name):
        return name in self.seqs

    # ---- 변경 (바로 저장) ----
    def put(self, name: str, steps: list[dict], memo: str = "", overwrite: bool = False):
        name = check_name(name)
        if name in self.seqs and not overwrite:
            raise StoreError(f"시퀀스 '{name}' 가 이미 있습니다")
        for s in steps:
            step_kind(s)
        self.seqs[name] = Sequence([dict(s) for s in steps], memo)
        self.save()

    def rename(self, old: str, new: str):
        new = check_name(new)
        self.get(old)
        if new in self.seqs:
            raise StoreError(f"시퀀스 '{new}' 가 이미 있습니다")
        self.seqs = {(new if k == old else k): v for k, v in self.seqs.items()}
        for s in self.seqs.values():   # 다른 시퀀스에서 부르는 이름도 같이 바꿈
            for st in s.steps:
                if st.get("sequence") == old:
                    st["sequence"] = new
        self.save()

    def copy(self, name: str, new: str):
        s = self.get(name)
        self.put(new, [dict(x) for x in s.steps], s.memo)

    def delete(self, name: str):
        self.get(name)
        used = [n for n, s in self.seqs.items() if any(st.get("sequence") == name for st in s.steps)]
        if used:
            raise StoreError(f"'{name}' 는 다른 시퀀스({', '.join(used)})에서 쓰고 있어 지울 수 없습니다")
        del self.seqs[name]
        self.save()

    # ---- 검사 ----
    def problems(self, name: str) -> list[str]:
        """실행 전에 알 수 있는 문제들 (없는 자세·시퀀스, 순환, 잘못된 값)"""
        out = []
        try:
            self.flatten(name)
        except StoreError as e:
            return [str(e)]
        for i, st in enumerate(self.get(name).steps, 1):
            k = step_kind(st)
            if k == "move" and st["move"] not in self.poses:
                out.append(f"{i}단계: 자세 '{st['move']}' 가 없습니다")
            if k == "move" and st.get("speed") is not None and not 1 <= int(st["speed"]) <= 100:
                out.append(f"{i}단계: 속도는 1~100 % 입니다")
            if k == "gripper" and st["gripper"] not in ("open", "close") and not (
                    isinstance(st["gripper"], (int, float)) and 0 <= st["gripper"] <= 100):
                out.append(f"{i}단계: 그리퍼 값은 open / close / 0~100 입니다")
            if k == "wait" and not 0 <= float(st["wait"]) <= 60:
                out.append(f"{i}단계: 대기는 0~60초 입니다")
        return out

    def flatten(self, name: str, _stack=()) -> list[tuple[str, int, dict]]:
        """하위 시퀀스를 펼친 단계 목록 [(시퀀스 이름, 그 안의 단계 번호, 단계)]"""
        if name in _stack:
            raise StoreError(f"시퀀스가 자기 자신을 부릅니다: {' → '.join(_stack + (name,))}")
        if name not in self.seqs:
            raise StoreError(f"시퀀스 '{name}' 가 없습니다")
        out = []
        for i, st in enumerate(self.seqs[name].steps, 1):
            if step_kind(st) == "sequence":
                out += self.flatten(st["sequence"], _stack + (name,))
            else:
                out.append((name, i, st))
        return out


# ---------------------------------------------------------------- 실행

@dataclass
class RunResult:
    ok: bool
    message: str
    steps_done: int
    steps_total: int


class SequenceRunner:
    """시퀀스 실행. 한 단계씩(run_next) 또는 끝까지(run_all). 다른 스레드에서 stop() 가능."""

    def __init__(self, cfg: dict, robot: SafeRobot, poses: PoseStore, seqs: SequenceStore,
                 on_event=None, sleep=time.sleep, clock=time.monotonic):
        c = cfg["sequence"]
        self.cfg = cfg
        self.robot = robot
        self.poses = poses
        self.seqs = seqs
        self.default_speed = int(c["default_speed_pct"])
        self.tol = float(c["arrive_tol_deg"])
        self.move_timeout = float(c["move_timeout_s"])
        self.grip_timeout = float(c["gripper_timeout_s"])
        self.grip_settle = float(c["gripper_settle_s"])
        self.on_event = on_event or (lambda kind, info: None)
        self.sleep, self.clock = sleep, clock
        self.name = None
        self.steps: list[tuple[str, int, dict]] = []
        self.index = 0
        self.ratio = 1.0
        self._abort = threading.Event()

    # ---- 준비 ----
    def load(self, name: str, speed_ratio: float = 1.0) -> RunResult:
        probs = self.seqs.problems(name)
        if probs:
            return RunResult(False, "시퀀스에 문제가 있습니다: " + " / ".join(probs), 0, 0)
        steps = self.seqs.flatten(name)
        # 가상에서 만든 자세는 실물에서 움직이지 않음
        if self.robot.driver.kind != "dry_run":
            fake = sorted({st["move"] for _, _, st in steps if "move" in st and self.poses.get(st["move"]).source != "real"})
            if fake:
                return RunResult(False, f"가상 로봇에서 만든 자세라 실물에서 움직이지 않습니다: {', '.join(fake)} "
                                        f"— 실물 로봇에서 다시 티칭해 저장하세요", 0, len(steps))
        if not 0.05 <= speed_ratio <= 1.0:
            return RunResult(False, "속도 비율은 0.05~1.0 입니다", 0, len(steps))
        self.name, self.steps, self.index, self.ratio = name, steps, 0, float(speed_ratio)
        self._abort.clear()
        self.on_event("loaded", {"name": name, "total": len(steps)})
        return RunResult(True, f"'{name}' 준비 ({len(steps)}단계, 속도 ×{speed_ratio:g})", 0, len(steps))

    @property
    def finished(self) -> bool:
        return self.index >= len(self.steps)

    def stop(self):
        """실행 중단 + 로봇 정지(잠금)"""
        self._abort.set()
        self.robot.estop()

    # ---- 실행 ----
    def run_all(self) -> RunResult:
        while not self.finished:
            r = self.run_next()
            if not r.ok:
                return r
        res = RunResult(True, f"'{self.name}' 완료 ({len(self.steps)}단계)", self.index, len(self.steps))
        self.on_event("done", {"message": res.message})
        return res

    def run_next(self) -> RunResult:
        if not self.steps:
            return RunResult(False, "실행할 시퀀스를 먼저 고르세요", 0, 0)
        if self.finished:
            return RunResult(True, "이미 끝까지 실행했습니다", self.index, len(self.steps))
        seq, no, st = self.steps[self.index]
        self.on_event("step", {"index": self.index, "seq": seq, "no": no, "text": describe(st)})
        err = self._do(st)
        if err:
            res = RunResult(False, f"{self.index + 1}/{len(self.steps)}단계 [{seq} {no}. {describe(st)}] 실패: {err}",
                            self.index, len(self.steps))
            self.robot.log(f"■ 시퀀스 멈춤: {res.message}")
            self.on_event("failed", {"index": self.index, "message": res.message})
            return res
        self.index += 1
        self.on_event("step_done", {"index": self.index - 1})
        return RunResult(True, "", self.index, len(self.steps))

    def _aborted(self) -> str | None:
        if self._abort.is_set():
            return "중지됨"
        s = self.robot.snapshot()
        if s.estop:
            return "정지 잠금"
        if s.lost:
            return "연결 끊김"
        return None

    def _do(self, st: dict) -> str | None:
        k = step_kind(st)
        if k == "move":
            target = self.poses.get(st["move"]).angles
            speed = max(1, round(int(st.get("speed") or self.default_speed) * self.ratio))
            r = self.robot.move_angles(target, speed, confirmed=True, why=f"시퀀스 {st['move']}")
            if not r.ok:
                return r.message
            return self._wait_arrive(target)
        if k == "gripper":
            v = st["gripper"]
            value = {"open": self.robot.grip_open, "close": self.robot.grip_close}.get(v, v)
            r = self.robot.set_gripper(int(value))
            if not r.ok:
                return r.message
            return self._wait_gripper(int(value))
        if k == "wait":
            end = self.clock() + float(st["wait"])
            while self.clock() < end:
                a = self._aborted()
                if a:
                    return a
                self.sleep(0.05)
            return None
        return f"알 수 없는 단계 {st}"

    def _wait_arrive(self, target) -> str | None:
        end = self.clock() + self.move_timeout
        while True:
            a = self._aborted()
            if a:
                return a
            cur = self.robot.current_angles()
            moving = self.robot.is_moving()
            if cur and not moving and max(abs(x - y) for x, y in zip(cur, target)) <= self.tol:
                return None
            if self.clock() > end:
                return f"{self.move_timeout:g}초 안에 도착하지 못함 (현재 {[round(x, 1) for x in cur] if cur else '?'})"
            self.sleep(0.05)

    def _wait_gripper(self, value: int) -> str | None:
        end = self.clock() + self.grip_timeout
        last, since = None, self.clock()
        while True:
            a = self._aborted()
            if a:
                return a
            g = self.robot.gripper_value()
            if g is not None and abs(g - value) <= 3:
                return None
            if g != last:
                last, since = g, self.clock()
            elif g is not None and self.clock() - since >= self.grip_settle:
                return None   # 물건을 잡아 더 못 닫힘 → 멈춘 것으로 봄
            if self.clock() > end:
                return f"그리퍼가 {self.grip_timeout:g}초 안에 멈추지 않음"
            self.sleep(0.05)
