"""Supervised desk trial: fixed box pickup -> fixed pallet slot -> standby.

CAM3 is operated on the PC. The operator checks its live pickup view before
arming one cycle. This standalone Pi script consumes no camera or line events.
"""
import argparse
import importlib.util
import json
from pathlib import Path
import signal


FOLDER = Path(__file__).resolve().parent
POSE_NAMES = ("PICK", "PICK_ABOVE", "CENTER", "PLACE", "PLACE_ABOVE")
START = "CENTER"
ARM_SPEED = 10
AT_POSE_DEG = 3.0


def load_helper():
    spec = importlib.util.spec_from_file_location("r4_box_bench_helper", FOLDER / "13_mock_wafer_pick.py")
    helper = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(helper)
    helper.FILE = FOLDER / "box_to_pallet_teaching.json"
    helper.SPEED = ARM_SPEED
    return helper


def read_poses(helper):
    if not helper.FILE.exists():
        raise RuntimeError("Teach the five desk poses first. No pose file found.")
    poses = json.loads(helper.FILE.read_text(encoding="utf-8"))["poses"]
    missing = [name for name in POSE_NAMES if name not in poses]
    if missing:
        raise RuntimeError("Still to teach: " + ", ".join(missing))
    for name in POSE_NAMES:
        helper.validate_pose(poses[name])
    for contact, above in (("PICK", "PICK_ABOVE"), ("PLACE", "PLACE_ABOVE")):
        if helper.delta(poses[contact], poses[above]) < 1:
            raise RuntimeError("Separate contact and clearance poses: " + contact + " / " + above)
    return poses


def require_idle(bench, allow_paused=False):
    bench.ready()
    if not allow_paused and bench.robot.is_paused() != 0:
        raise RuntimeError("Pause status is active or unconfirmed. No automatic resume.")
    if bench.robot.is_moving() != 0:
        raise RuntimeError("Motion state is active or unconfirmed.")


def check_pose(bench, helper, poses, name):
    actual = bench.angles()
    difference = helper.delta(actual, poses[name])
    if difference > AT_POSE_DEG:
        print("Actual:  ", actual)
        print("Expected:", poses[name])
        raise RuntimeError("Not at %s (max difference %.2f deg)." % (name, difference))


def confirm(prompt, token):
    if input(prompt + " Type " + token + ": ").strip() != token:
        raise RuntimeError("Trial cancelled by operator.")


def run_cycle(bench, helper, poses, dry):
    require_idle(bench)
    check_pose(bench, helper, poses, START)
    if dry:
        confirm("Remove wafer, leave the gripper open, and clear the path.", "EMPTY")
    else:
        confirm("Check LIVE CAM3: wafer centered on the taught box mark; target slot empty; gripper open.", "CAM3")
    current = START

    def move(target):
        nonlocal current
        confirm("Check full arm, gripper and cable clearance for %s -> %s." % (current, target), "MOVE")
        require_idle(bench)
        check_pose(bench, helper, poses, current)
        bench.move(poses[target], target)
        current = target

    move("PICK_ABOVE")
    move("PICK")
    if not dry:
        confirm("Wafer between fingers; fingers clear of the box. Check live position after descent.", "CLOSE")
        require_idle(bench)
        check_pose(bench, helper, poses, "PICK")
        bench.gripper(True)
        confirm("Inspect actual wafer grasp and confirm there is no contact or strain.", "HELD")
    move("PICK_ABOVE")
    if not dry:
        confirm("Wafer lifted and still in the gripper.", "CARRY")
    move("CENTER")
    move("PLACE_ABOVE")
    move("PLACE")
    if not dry:
        confirm("Check alignment and support in the target slot before opening.", "OPEN")
        require_idle(bench)
        check_pose(bench, helper, poses, "PLACE")
        bench.gripper(False)
        confirm("Inspect wafer resting in the slot and clear of both fingers.", "PLACED")
    move("PLACE_ABOVE")
    move("CENTER")
    if dry:
        print("Dry route reached CENTER. Check each gap before using a wafer.")
    else:
        print("One supervised cycle ended at CENTER. Inspect the target slot in live CAM3.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("status", "teach", "dry", "pick-place"))
    parser.add_argument("pose", nargs="?", choices=POSE_NAMES)
    args = parser.parse_args()
    if (args.action == "teach") != (args.pose is not None):
        parser.error("only teach takes one pose name")
    helper = load_helper()
    bench = None
    try:
        poses = read_poses(helper) if args.action in ("dry", "pick-place") else None
        from pymycobot import MyCobot280

        for name in ("SIGINT", "SIGTERM", "SIGHUP"):
            if hasattr(signal, name):
                signal.signal(getattr(signal, name), helper.interrupt)
        bench = helper.Bench(MyCobot280("/dev/ttyAMA0", 1000000))
        if args.action == "status":
            print("POWER:", bench.robot.is_power_on())
            print("ERROR:", bench.robot.get_error_information())
            print("PAUSED:", bench.robot.is_paused())
            print("MOVING:", bench.robot.is_moving())
            print("ANGLES:", bench.angles())
            print("TEACHING FILE:", helper.FILE)
        elif args.action == "teach":
            require_idle(bench, allow_paused=True)
            bench.teach(args.pose)
        else:
            run_cycle(bench, helper, poses, dry=args.action == "dry")
        return 0
    except (KeyboardInterrupt, EOFError):
        print("Interrupted. Inspect actual robot, gripper and wafer position.")
        return 2
    except Exception as exc:
        print("ABORT:", exc)
        return 1
    finally:
        if bench is not None:
            bench.stop()


if __name__ == "__main__":
    raise SystemExit(main())
