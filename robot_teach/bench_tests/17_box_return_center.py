"""Operator-supervised recovery to the saved CENTER for the desk trial."""
from pathlib import Path
import runpy
import signal
import time


FOLDER = Path(__file__).resolve().parent


def confirmed(robot, method, *args):
    answer = getattr(robot, method)(*args)
    print(method + ":", answer, flush=True)
    if type(answer) is not int or answer != 1:
        raise RuntimeError(method + " response unconfirmed")


def recover(bench, helper, require_idle, center, ask=input, sleep=time.sleep):
    robot = bench.robot
    require_idle(bench, allow_paused=True)
    if robot.is_all_servo_enable() != 1:
        raise RuntimeError("Servo holding is not confirmed.")
    start = bench.angles()
    helper.validate_pose(start)
    print("CURRENT:", start)
    print("CENTER: ", center)
    print("Keep the base fixed. Empty gripper. Clear the table near the arm and check the entire cable path.")
    if ask("Hands clear, other controllers closed. Type READY: ").strip() != "READY":
        return False
    require_idle(bench, allow_paused=True)
    if helper.delta(start, bench.angles()) > 3:
        raise RuntimeError("Start pose changed while waiting.")

    # Drop old teaching/test commands before explicitly leaving the paused state.
    bench.commanded = True
    confirmed(robot, "stop")
    confirmed(robot, "clear_queue")
    sleep(0.2)
    require_idle(bench, allow_paused=True)
    paused = robot.is_paused()
    if paused == 1:
        confirmed(robot, "resume")
    elif paused != 0:
        raise RuntimeError("Pause feedback is unavailable.")
    for _ in range(3):
        sleep(0.2)
        require_idle(bench)
        if helper.delta(start, bench.angles()) > 3:
            raise RuntimeError("Unexpected pose change while clearing pause.")

    raised = center[:5] + [start[5]]
    path = [("CENTER_ARM", raised)]
    if abs(center[5] - start[5]) > 180:
        middle_j6 = (center[5] + start[5]) / 2
        path.append(("CENTER_WRIST_MID", center[:5] + [middle_j6]))
    path.append(("CENTER", center))
    previous = start
    for name, pose in path:
        if helper.delta(previous, pose) <= 2.5:
            continue
        print("NEXT:", name, pose, flush=True)
        if ask("Confirm this step is clear. Type MOVE: ").strip() != "MOVE":
            return False
        require_idle(bench)
        if helper.delta(previous, bench.angles()) > 3:
            raise RuntimeError("Start pose changed before " + name)
        bench.move(pose, name)
        previous = pose
    require_idle(bench)
    if helper.delta(center, bench.angles()) > 3:
        raise RuntimeError("CENTER not confirmed.")
    print("CENTER READY. You can now run: python3 16_box_to_pallet.py dry")
    return True


def main():
    trial = runpy.run_path(str(FOLDER / "16_box_to_pallet.py"))
    helper = trial["load_helper"]()
    center = trial["read_poses"](helper)["CENTER"]
    from pymycobot import MyCobot280

    for name in ("SIGINT", "SIGTERM", "SIGHUP"):
        if hasattr(signal, name):
            signal.signal(getattr(signal, name), helper.interrupt)
    bench = helper.Bench(MyCobot280("/dev/ttyAMA0", 1000000))
    complete = False
    try:
        complete = recover(bench, helper, trial["require_idle"], center)
        return 0 if complete else 1
    except (RuntimeError, KeyboardInterrupt, EOFError) as exc:
        print("ABORT:", exc or "interrupted", flush=True)
        return 1
    finally:
        if not complete:
            bench.stop()


if __name__ == "__main__":
    raise SystemExit(main())
