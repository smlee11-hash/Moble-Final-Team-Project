"""임시 티칭 경로의 가정 시간으로 기존 R4 상태기계를 재생한다. 실물 제어 없음."""
import argparse
from dataclasses import asdict, dataclass, replace
import json
import math
from pathlib import Path

from .core import R4Simulator


@dataclass(frozen=True)
class Assumptions:
    # SDK speed=70과 deg/s의 관계는 미측정이다. 아래는 독립적인 분석용 가정이다.
    joint_rate_deg_s: float = 40.0
    joint_accel_deg_s2: float = 80.0
    arrival_overhead_s: float = 0.4
    initial_open_s: float = 2.0
    close_s: float = 2.1
    release_s: float = 2.0
    revalidate_s: float = 0.4
    verify_s: float = 1.0
    rotation_deg: float = 90.0

    def __post_init__(self):
        for key, value in asdict(self).items():
            if type(value) not in (int, float) or not math.isfinite(value) or value < 0:
                raise ValueError("유한한 0 이상 가정값이 필요합니다: " + key)
        if self.joint_rate_deg_s <= 0 or self.joint_accel_deg_s2 <= 0:
            raise ValueError("속도와 가속도 가정은 0보다 커야 합니다")
        if self.rotation_deg > 180:
            raise ValueError("이 모형은 최소 회전량 0~180도만 다룹니다")


def motion_seconds(delta_deg, assumptions):
    """각 구간 정지 출발/정지 도착을 가정한 대칭 가감속 모형. 제조사 사양이 아니다."""
    if not math.isfinite(delta_deg) or delta_deg < 0:
        raise ValueError("관절 이동량은 유한한 0 이상 값이어야 합니다")
    if delta_deg == 0:
        return 0.0
    v = assumptions.joint_rate_deg_s
    a = assumptions.joint_accel_deg_s2
    if delta_deg <= v * v / a:
        return 2 * math.sqrt(delta_deg / a)
    return delta_deg / v + v / a


def load_reference_poses():
    folder = Path(__file__).resolve().parents[1] / "bench_tests"
    floor = json.loads((folder / "mock_wafer_floor_teaching.json").read_text(encoding="utf-8"))
    previous = json.loads((folder / "teaching_v2.json").read_text(encoding="utf-8"))
    poses = dict(floor["poses"], CENTER=previous["TRANSFER"])
    for key in ("CENTER", "APPROACH", "PICK", "PLACE_APPROACH", "PLACE"):
        values = poses[key]
        if (not isinstance(values, list) or len(values) != 6 or
                any(type(v) not in (int, float) or not math.isfinite(v) for v in values)):
            raise ValueError("임시 티칭 각도 형식 확인 필요: " + key)
    return poses


def build_stages(command, poses, assumptions):
    if command not in ("PICK_OK", "PICK_NG"):
        raise ValueError("PICK_OK 또는 PICK_NG가 필요합니다")
    segments = []

    def move(start, end):
        delta = max(abs(a - b) for a, b in zip(poses[start], poses[end]))
        seconds = motion_seconds(delta, assumptions) + assumptions.arrival_overhead_s
        segments.append({"from": start, "to": end, "maxJointDeltaDeg": delta,
                         "assumedSeconds": seconds})
        return seconds

    stages = {"REVALIDATE": assumptions.revalidate_s}
    stages["PICK_APPROACH"] = assumptions.initial_open_s + move("CENTER", "APPROACH")
    stages["PICK"] = move("APPROACH", "PICK")
    stages["CLOSE"] = assumptions.close_s
    stages["LIFT"] = move("PICK", "APPROACH")
    stages["TRANSFER"] = move("APPROACH", "CENTER") + move("CENTER", "PLACE_APPROACH")
    rotation_seconds = 0.0
    if command == "PICK_OK" and assumptions.rotation_deg:
        # 가상 회전 비용만 추가한다. J6 목표나 회전 후 복귀 자세를 생성하지 않는다.
        rotation_seconds = (motion_seconds(assumptions.rotation_deg, assumptions)
                            + assumptions.arrival_overhead_s)
        stages["TRANSFER"] += rotation_seconds
    stages["PLACE"] = move("PLACE_APPROACH", "PLACE")
    stages["OPEN"] = assumptions.release_s
    stages["CLEAR"] = move("PLACE", "PLACE_APPROACH")
    # 다음 동일한 기준 자세로 돌아오기 위한 가상 방향 복원 비용도 포함한다.
    stages["RETURN"] = move("PLACE_APPROACH", "CENTER") + rotation_seconds
    stages["VERIFY"] = assumptions.verify_s
    return stages, segments


def replay(command, poses, assumptions, verify_first=False, verification="OK"):
    """명령 수신=0.0초. sleep 없이 가상 시각을 전진시키고 실제 상태기계를 검사한다."""
    stages, segments = build_stages(command, poses, assumptions)
    now = 0.0
    events = []
    timeline = []

    def emit(channel, body):
        kind = body.get("status") or body.get("type")
        if kind in ("ACK", "DONE", "ERR", "RELEASED", "CLEAR_AUX", "SLOT_VERIFIED"):
            events.append({"kind": kind, "elapsedSeconds": now, "simulation": True,
                           "state": body.get("state"), "angleResult": body.get("angleResult")})

    sim = R4Simulator(emit, clock=lambda: now, verify_first=verify_first, verification=verification)
    arrival = sim.announce(angle=assumptions.rotation_deg)
    request = {"cmdId": "timing-only-1", "cmd": command, "arrivalId": arrival["arrivalId"]}
    if command == "PICK_OK":
        request.update(slot="A1", targetAngleDeg=0)
    sim.receive(request)
    if not sim.active:
        raise RuntimeError("모의 명령 접수 실패")
    ready_at = None
    for _ in range(20):
        if not sim.active:
            break
        step = sim.active["steps"][sim.active["index"]]
        start = now
        now += stages[step]
        # 가상 카메라가 이동 중에도 프레임을 보낸다는 성공 경로 가정이다.
        sim.frame()
        sim.advance()
        state = sim.snapshot()
        timeline.append({"stage": step, "startSeconds": start, "endSeconds": now,
                         "durationSeconds": now - start, "ready": state["ready"]})
        if state["ready"] and ready_at is None:
            ready_at = now
    if sim.active:
        raise RuntimeError("모의 단계 종료 실패")
    return {"command": command, "classification": "가정 기반 모의값 · 실측 아님",
            "readyAtSeconds": ready_at, "finishedAtSeconds": now,
            "ready": sim.snapshot()["ready"], "verificationFirst": verify_first,
            "assumptions": asdict(assumptions), "segments": segments,
            "timeline": timeline, "events": events}


def run_scenarios(poses, rotation_deg=90.0):
    base = Assumptions(rotation_deg=rotation_deg)
    profiles = {"빠른가정": replace(base, joint_rate_deg_s=60, joint_accel_deg_s2=120),
                "기준가정": base,
                "느린가정": replace(base, joint_rate_deg_s=25, joint_accel_deg_s2=50)}
    return {name: {cmd: replay(cmd, poses, values) for cmd in ("PICK_OK", "PICK_NG")}
            for name, values in profiles.items()}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rotation-deg", type=float, default=90, help="정상 이송의 가상 회전량, 기본 90도")
    parser.add_argument("--output", type=Path, help="모의 단계·가정값·결과 JSON 저장 위치")
    args = parser.parse_args()
    results = run_scenarios(load_reference_poses(), args.rotation_deg)
    print("실측 아님: 임시 티칭 경로 + 미보정 속도/가속도 가정. 실제 시간 상하한이 아닙니다.")
    print("A/B 칸별·NG 실제 위치 미정: 동일한 오른쪽 시험 목적지를 경로 대용으로 사용합니다.")
    for name, cases in results.items():
        print("%s: 정상 %.2f초 / 불량 %.2f초 (명령 수신 → ready=true)" %
              (name, cases["PICK_OK"]["readyAtSeconds"], cases["PICK_NG"]["readyAtSeconds"]))
    if args.output:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(json.dumps({"simulation": True, "results": results},
                                         ensure_ascii=False, indent=2, allow_nan=False) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
