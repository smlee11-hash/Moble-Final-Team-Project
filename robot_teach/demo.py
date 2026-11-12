"""가상 로봇 데모: 라인 코드가 robot_lib 으로 시퀀스를 처음부터 끝까지 실행하는 모습.

  python -m robot_teach.demo                 받침에서_집기 → 팔레트A_칸1_놓기
  python -m robot_teach.demo OK_적재_A1      다른 시퀀스
  옵션: --speed-ratio 0.5
"""
from __future__ import annotations

import argparse
import sys
import time

from . import robot_lib


def main(argv=None) -> int:
    for s in (sys.stdout, sys.stderr):
        try:
            s.reconfigure(encoding="utf-8")
        except Exception:
            pass
    ap = argparse.ArgumentParser(prog="python -m robot_teach.demo", description="가상 로봇 시퀀스 데모")
    ap.add_argument("sequences", nargs="*", default=["받침에서_집기", "팔레트A_칸1_놓기"])
    ap.add_argument("--speed-ratio", type=float, default=1.0)
    a = ap.parse_args(argv)

    t0 = time.monotonic()

    def on_event(kind, info):
        if kind == "step":
            print(f"  {time.monotonic() - t0:5.1f}s  {info['index'] + 1:2d}. [{info['seq']}] {info['text']}")

    lib = robot_lib.connect(dry_run=True, on_event=on_event)
    print(f"가상 로봇 연결 · 자세 {len(lib.pose_names())}개 · 시퀀스 {', '.join(lib.sequence_names())}")
    ok = True
    try:
        for name in a.sequences:
            print(f"\n▶ {name}")
            r = lib.run_sequence(name, a.speed_ratio)
            print(("  ✔ " if r.ok else "  ■ ") + r.message)
            if not r.ok:
                ok = False
                break
        print(f"\n현재 각도 {lib.angles()} · 그리퍼 {lib.robot.gripper_value()}")
    finally:
        lib.close()
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
