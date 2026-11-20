"""Supervised one-cycle desk pickup and placement using the existing teaching file."""
import argparse
from pathlib import Path
import runpy
import signal
import time


FOLDER = Path(__file__).resolve().parent
ARM_SPEED = 70
GRIPPER_SPEED = 20
JAW_MARGIN = 5
JAW_SAMPLE_S = 0.15
MOTION_POLL_S = 0.15
MOTION_TOLERANCE_DEG = 2.5
QUIET_CHANGE_DEG = 0.3
MOVE_TIMEOUT_S = 30.0


def feedback_bench(helper, sleep=time.sleep, clock=time.monotonic):
    """A faster polling loop for this desk program. Other bench tools keep their cadence."""
    class FeedbackBench(helper.Bench):
        def move(self, values, label):
            helper.validate_pose(values)
            self.error_check()
            print("MOVE", label, "speed", ARM_SPEED, flush=True)
            self.commanded = True
            if self.robot.send_angles(values, ARM_SPEED) == -1:
                raise RuntimeError("Move response failed; will not resend.")
            deadline = clock() + MOVE_TIMEOUT_S
            previous_near = None
            while clock() < deadline:
                sleep(MOTION_POLL_S)
                self.error_check()
                actual = self.angles()
                if helper.delta(actual, values) > MOTION_TOLERANCE_DEG:
                    previous_near = None
                    continue
                at_transit = label == "CENTER_TRANSIT"
                quiet = (previous_near is not None and
                         helper.delta(actual, previous_near) <= QUIET_CHANGE_DEG)
                if (at_transit or quiet) and self.robot.is_moving() == 0:
                    print("ARRIVED", actual, flush=True)
                    return
                previous_near = actual
            raise RuntimeError("Move timeout: " + label)

    return FeedbackBench


def log_duration(label, started):
    print("STEP %s: %.2fs" % (label, time.monotonic() - started), flush=True)


def jaw_value(bench, sleep=time.sleep):
    samples = []
    for index in range(3):
        bench.error_check()
        value = bench.robot.get_gripper_value()
        if type(value) is not int or not 0 <= value <= 100:
            raise RuntimeError("Gripper position is unavailable.")
        samples.append(value)
        if index < 2:
            sleep(JAW_SAMPLE_S)
    if max(samples) - min(samples) > 2:
        raise RuntimeError("Gripper position did not settle: %s" % samples)
    return sorted(samples)[1]


def prepare_at_pose(bench, helper, trial, poses, start, confirmed, sleep):
    idle = trial["require_idle"]
    at_pose = trial["check_pose"]
    idle(bench, allow_paused=True)
    at_pose(bench, helper, poses, start)
    if bench.robot.is_all_servo_enable() != 1:
        raise RuntimeError("Servo holding is not confirmed.")
    # The operator has requested this one fresh cycle from a verified pose. A prior
    # aborted test may have left a pause and a pending command.
    bench.commanded = True
    confirmed(bench.robot, "stop")
    confirmed(bench.robot, "clear_queue")
    sleep(0.2)
    idle(bench, allow_paused=True)
    at_pose(bench, helper, poses, start)
    paused = bench.robot.is_paused()
    if paused == 1:
        confirmed(bench.robot, "resume")
    elif paused != 0:
        raise RuntimeError("Pause state is unavailable.")
    for _ in range(3):
        sleep(0.2)
        idle(bench)
        at_pose(bench, helper, poses, start)


def check_references(closed, opened):
    if not 0 <= closed < opened <= 100 or opened - closed <= 2 * JAW_MARGIN:
        raise RuntimeError("Invalid open/close references.")


def contact_candidate(bench, stage, closed, opened, sleep):
    started = time.monotonic()
    value = jaw_value(bench, sleep)
    print("GRIPPER %s: %d" % (stage, value), flush=True)
    log_duration("JAW_CHECK_" + stage, started)
    if not closed + JAW_MARGIN < value < opened - JAW_MARGIN:
        raise RuntimeError("No stable intermediate gripper position at " + stage)
    return value


def arm_move(bench, helper, trial, poses, current, target):
    started = time.monotonic()
    trial["require_idle"](bench)
    trial["check_pose"](bench, helper, poses, current)
    label = "CENTER_TRANSIT" if current == "PICK_ABOVE" and target == "CENTER" else target
    bench.move(poses[target], label)
    log_duration(current + " -> " + label, started)


def place_and_return(bench, helper, trial, poses, closed, opened, held, sleep):
    current = "PICK_ABOVE"
    for target in ("CENTER", "PLACE_ABOVE", "PLACE"):
        arm_move(bench, helper, trial, poses, current, target)
        current = target
        if target == "PLACE_ABOVE":
            value = contact_candidate(bench, "AT_PALLET_ABOVE", closed, opened, sleep)
            if abs(value - held) > JAW_MARGIN:
                raise RuntimeError("Gripper position changed before pallet descent.")
    opening_started = time.monotonic()
    if not bench.gripper(False):
        raise RuntimeError("Opening at PLACE was not confirmed.")
    if abs(jaw_value(bench, sleep) - opened) > JAW_MARGIN:
        raise RuntimeError("Gripper did not return to the open reference at PLACE.")
    log_duration("GRIPPER_RELEASE", opening_started)
    arm_move(bench, helper, trial, poses, "PLACE", "PLACE_ABOVE")
    arm_move(bench, helper, trial, poses, "PLACE_ABOVE", "CENTER")
    trial["check_pose"](bench, helper, poses, "CENTER")


def finish_held(bench, helper, trial, poses, confirmed, closed, opened, ask=input, sleep=time.sleep):
    check_references(closed, opened)
    trial["require_idle"](bench, allow_paused=True)
    trial["check_pose"](bench, helper, poses, "PICK_ABOVE")
    before = contact_candidate(bench, "HELD_CHECK", closed, opened, sleep)
    print("Verify the wafer is visibly held above the box and the pallet slot is empty.")
    print("Clear hands and the entire path. This will carry the held wafer to the pallet at speed 70.")
    if ask("Type HELD to continue from PICK_ABOVE: ").strip() != "HELD":
        return False
    prepare_at_pose(bench, helper, trial, poses, "PICK_ABOVE", confirmed, sleep)
    after = contact_candidate(bench, "HELD_BEFORE_CARRY", closed, opened, sleep)
    if abs(after - before) > JAW_MARGIN:
        raise RuntimeError("Gripper position changed before carrying.")
    place_and_return(bench, helper, trial, poses, closed, opened, after, sleep)
    print("FINISH ENDED AT CENTER. Inspect actual wafer in the pallet slot.")
    return True


def run_once(bench, helper, trial, poses, confirmed, ask=input, sleep=time.sleep, held_reference=None):
    idle = trial["require_idle"]
    at_pose = trial["check_pose"]
    idle(bench, allow_paused=True)
    at_pose(bench, helper, poses, "CENTER")
    print("One cycle only. Arm speed %d / gripper speed %d." % (ARM_SPEED, GRIPPER_SPEED))
    print("Check live CAM3: wafer on the taught mark and target slot empty.")
    print("At CENTER, the empty gripper will close once for its reference, then open.")
    print("Fix the base, confirm the dry route, and clear hands, arm path and cable.")
    if ask("Type RUN for this one supervised cycle: ").strip() != "RUN":
        return False
    prepare_at_pose(bench, helper, trial, poses, "CENTER", confirmed, sleep)

    if not bench.gripper(True):
        raise RuntimeError("Empty close at CENTER was not confirmed.")
    closed = jaw_value(bench, sleep)
    if not bench.gripper(False):
        raise RuntimeError("Opening at CENTER was not confirmed.")
    opened = jaw_value(bench, sleep)
    print("GRIPPER REFERENCE closed=%d open=%d" % (closed, opened), flush=True)
    check_references(closed, opened)
    if held_reference is not None and not closed + JAW_MARGIN < held_reference < opened - JAW_MARGIN:
        raise RuntimeError("Held reference is outside the calibrated range.")

    started = time.monotonic()
    arm_move(bench, helper, trial, poses, "CENTER", "PICK_ABOVE")
    arm_move(bench, helper, trial, poses, "PICK_ABOVE", "PICK")
    # Stable intermediate jaw feedback indicates contact, not proven holding.
    closing_started = time.monotonic()
    bench.gripper(True)
    log_duration("GRIPPER_CLOSE", closing_started)
    before_lift = contact_candidate(bench, "CONTACT", closed, opened, sleep)
    arm_move(bench, helper, trial, poses, "PICK", "PICK_ABOVE")
    after_lift = contact_candidate(bench, "AFTER_LIFT", closed, opened, sleep)
    expected = before_lift if held_reference is None else held_reference
    if abs(after_lift - expected) > JAW_MARGIN:
        raise RuntimeError("Gripper position after lift differs from the expected value.")
    place_and_return(bench, helper, trial, poses, closed, opened, after_lift, sleep)
    print("CYCLE MOTION: %.2fs (excludes initial gripper reference)" % (time.monotonic() - started))
    print("CYCLE ENDED AT CENTER. Inspect actual wafer in the pallet slot.")
    return True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--finish-held", nargs=2, metavar=("CLOSED", "OPEN"), type=int,
                      help="finish from PICK_ABOVE after visual confirmation with measured jaw limits")
    mode.add_argument("--held-reference", type=int,
                      help="expected jaw value after lifting, measured with this wafer and setup")
    args = parser.parse_args()
    if args.held_reference is not None and not 0 <= args.held_reference <= 100:
        parser.error("held reference must be 0..100")
    trial = runpy.run_path(str(FOLDER / "16_box_to_pallet.py"))
    recovery = runpy.run_path(str(FOLDER / "17_box_return_center.py"))
    helper = trial["load_helper"]()
    helper.SPEED = ARM_SPEED
    helper.GRIPPER_SPEED = GRIPPER_SPEED
    bench = None
    try:
        poses = trial["read_poses"](helper)
        from pymycobot import MyCobot280

        for name in ("SIGINT", "SIGTERM", "SIGHUP"):
            if hasattr(signal, name):
                signal.signal(getattr(signal, name), helper.interrupt)
        bench_class = feedback_bench(helper)
        bench = bench_class(MyCobot280("/dev/ttyAMA0", 1000000))
        if args.finish_held is not None:
            completed = finish_held(bench, helper, trial, poses, recovery["confirmed"], *args.finish_held)
        else:
            completed = run_once(bench, helper, trial, poses, recovery["confirmed"],
                                 held_reference=args.held_reference)
        return 0 if completed else 1
    except (Exception, KeyboardInterrupt) as exc:
        print("ABORT:", str(exc) or "interrupted", flush=True)
        return 1
    finally:
        if bench is not None:
            bench.stop()


if __name__ == "__main__":
    raise SystemExit(main())
