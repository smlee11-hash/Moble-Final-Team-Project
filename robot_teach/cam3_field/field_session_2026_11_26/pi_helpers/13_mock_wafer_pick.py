"""Manual bench test ONLY. No R1 events, production readiness or grasp claims.

Independent of yesterday's scripts and teaching_v2.json. Python 3.8+.
Keep conveyors stationary and other robot controllers closed.
"""
import argparse
import json
import math
import signal
import time
from datetime import datetime, timezone
from pathlib import Path

FILE = Path(__file__).with_name("mock_wafer_teaching.json")
SPEED = 10
GRIPPER_SPEED = 20
LIMITS = [(-168, 168), (-140, 140), (-150, 150),
          (-150, 150), (-155, 160), (-180, 180)]


def valid(values):
    return (isinstance(values, list) and len(values) == 6
            and all(isinstance(x, (int, float)) and not isinstance(x, bool)
                    and math.isfinite(x) for x in values))


def delta(a, b):
    return max(abs(x - y) for x, y in zip(a, b))


def validate_pose(values):
    if not valid(values):
        raise RuntimeError("Invalid angle response/pose.")
    for i, (value, bounds) in enumerate(zip(values, LIMITS), 1):
        if not bounds[0] <= value <= bounds[1]:
            raise RuntimeError("Joint %d outside documented limits." % i)


class Bench:
    def __init__(self, robot):
        self.robot = robot
        self.commanded = False
        self.released = False

    def error_check(self):
        for _ in range(3):
            error = self.robot.get_error_information()
            if error == 0:
                return
            if isinstance(error, int) and error > 0:
                raise RuntimeError("Robot error: %s" % error)
            time.sleep(0.3)
        raise RuntimeError("Robot status unavailable.")

    def angles(self):
        for _ in range(3):
            values = self.robot.get_angles()
            if valid(values):
                return values
            time.sleep(0.3)
        raise RuntimeError("Joint angles unavailable.")

    def ready(self):
        if self.robot.is_power_on() != 1:
            raise RuntimeError("Power not confirmed ON.")
        self.error_check()

    def teach(self, name):
        self.ready()
        print("Teaching " + name)
        print("EMPTY gripper; support the arm AND gripper before release.")
        print("Use a helper for the keyboard. Keep fingers out of joint gaps.")
        if input("Type SUPPORTED to release all joints: ").strip() != "SUPPORTED":
            return
        self.commanded = True
        self.released = True  # A failed reply does not prove release did not happen.
        reply = self.robot.release_all_servos()
        if reply != 1:
            raise RuntimeError("Release not confirmed. Keep supporting the arm.")
        print("Gently position the arm. Never force a stiff joint or cable.")
        while input("Keep supporting; type LOCK to re-enable joints: ").strip() != "LOCK":
            print("Still released. Keep supporting the arm.")
        reply = self.robot.focus_all_servos()
        if reply != 1:
            raise RuntimeError("Lock not confirmed. Keep supporting the arm.")
        self.released = False
        if input("Verify arm is held; remove hands; type SAVE: ").strip() != "SAVE":
            return
        self.error_check()
        values = self.angles()
        validate_pose(values)
        data = json.loads(FILE.read_text(encoding="utf-8")) if FILE.exists() else {
            "mode": "manual_bench_test", "poses": {}
        }
        if name in data["poses"]:
            if input("Replace existing %s? Type REPLACE: " % name).strip() != "REPLACE":
                return
        data["poses"][name] = values
        data["updatedUtc"] = datetime.now(timezone.utc).isoformat()
        temporary = FILE.with_suffix(".json.tmp")
        temporary.write_text(json.dumps(data, indent=2), encoding="utf-8")
        temporary.replace(FILE)
        print("SAVED", name, values)
        print("FILE:", FILE)

    def gripper(self, close):
        self.error_check()
        self.commanded = True
        reply = self.robot.set_gripper_state(1 if close else 0, GRIPPER_SPEED)
        if reply == -1:
            raise RuntimeError("Gripper response failed; will not resend.")
        started = time.monotonic()
        seen_moving = False
        stopped = 0
        previous_value = None
        stable_since = None
        while time.monotonic() - started < 8:
            time.sleep(0.2)
            self.error_check()
            state = None
            for _ in range(3):
                state = self.robot.is_gripper_moving()
                if state in (0, 1):
                    break
                time.sleep(0.3)
            if state not in (0, 1):
                raise RuntimeError("Gripper state unavailable.")
            if close:
                value = None
                for _ in range(3):
                    value = self.robot.get_gripper_value()
                    if isinstance(value, int) and not isinstance(value, bool) and 0 <= value <= 100:
                        break
                    time.sleep(0.3)
                if not isinstance(value, int) or isinstance(value, bool) or not 0 <= value <= 100:
                    raise RuntimeError("Gripper position unavailable.")
                if previous_value is None or abs(value - previous_value) > 1:
                    stable_since = time.monotonic()
                previous_value = value
                # Bench observation only: a blocked or contacted jaw can remain
                # 'moving'. Never turn this into an automatic grasp-success flag.
                if (state == 1 and time.monotonic() - started >= 2.0
                        and time.monotonic() - stable_since >= 1.2):
                    print("CLOSE UNCONFIRMED: moving=1, position stable at", value)
                    print("Object contact OR obstruction/no motion is possible.")
                    print("No grasp-success claim. Inspect before any manual lift.")
                    return False
            seen_moving = seen_moving or state == 1
            stopped = stopped + 1 if state == 0 else 0
            minimum = 0.4 if seen_moving else 2.0
            if stopped >= 2 and time.monotonic() - started >= minimum:
                print("Gripper stopped. Object holding is NOT verified by this signal.")
                return True
        raise RuntimeError("Gripper timeout.")

    def move(self, values, label):
        validate_pose(values)
        self.error_check()
        print("MOVE", label, "speed", SPEED)
        self.commanded = True
        if self.robot.send_angles(values, SPEED) == -1:
            raise RuntimeError("Move response failed; will not resend.")
        deadline = time.monotonic() + 30
        previous = None
        stable = 0
        while time.monotonic() < deadline:
            time.sleep(0.3)
            self.error_check()
            actual = self.angles()
            near = delta(actual, values) <= 2.5
            quiet = previous is not None and delta(actual, previous) <= 0.3
            stable = stable + 1 if near and quiet else 0
            previous = actual
            if stable >= 2:
                print("ARRIVED", actual)
                return
        raise RuntimeError("Move timeout: " + label)

    def test(self):
        self.ready()
        data = json.loads(FILE.read_text(encoding="utf-8"))
        above, pick = data["poses"]["APPROACH"], data["poses"]["PICK"]
        validate_pose(above)
        validate_pose(pick)
        actual = self.angles()
        print("Actual:", actual, "\nSaved approach:", above)
        if delta(actual, above) > 5:
            raise RuntimeError("Start must be the taught APPROACH. No automatic homing.")
        print("Manual bench only. Belts stationary, base fixed, path clear.")
        print("Mock disc at taught position; hands clear; all joints locked.")
        if input("Type RUN to open, descend and close once: ").strip() != "RUN":
            return
        self.ready()
        if delta(self.angles(), above) > 5:
            raise RuntimeError("Start changed.")
        self.gripper(False)
        self.move(pick, "PICK")
        self.gripper(True)
        print("Inspect WITHOUT touching moving joints. No automatic grasp-success claim.")
        if input("If grip/alignment looks suitable, clear hands and type LIFT: ").strip() != "LIFT":
            print("Lift cancelled; gripper will NOT be opened automatically.")
            return
        self.move(above, "APPROACH")
        print("Lift motion ended. Verify actual disc position yourself.")
        print("Holding state retained. No automatic opening, repeat or production events.")

    def lift_manual(self):
        """Operator-supervised bench lift; does not classify stable grip as success."""
        self.ready()
        data = json.loads(FILE.read_text(encoding="utf-8"))
        above, pick = data["poses"]["APPROACH"], data["poses"]["PICK"]
        validate_pose(above)
        validate_pose(pick)
        if delta(above, pick) > 15:
            raise RuntimeError("Taught poses differ too much for this short bench lift.")
        actual = self.angles()
        if delta(actual, pick) > 5:
            raise RuntimeError("Current pose is not the taught PICK.")
        print("Manual bench lift only. No closing/opening command will be sent.")
        print("Arm/gripper path must be clear; base fixed; belts stopped.")
        print("A stable gripper position is NOT proof of gripping or absence of a jam.")
        print("If fingers touch the floor, or there is vibration, strain noise or heat,")
        print("cancel and resolve the mechanical contact first.")
        values = []
        for _ in range(3):
            self.error_check()
            value = self.robot.get_gripper_value()
            if not isinstance(value, int) or not 0 <= value <= 100:
                raise RuntimeError("Gripper position unavailable.")
            values.append(value)
            time.sleep(0.3)
        print("Gripper position samples:", values)
        print("Gripper moving flag:", self.robot.is_gripper_moving())
        if max(values) - min(values) > 1:
            raise RuntimeError("Gripper position is changing; cancel manual lift.")
        print("Gripper completion is UNCONFIRMED by these samples.")
        print("Confirm actual object position (including an EMPTY gripper),")
        print("no floor contact/strain, and clear your hands before lifting.")
        if input("Only after those checks, type LIFT: ").strip() != "LIFT":
            print("Cancelled; no physical command sent.")
            return
        self.ready()
        if delta(self.angles(), pick) > 5:
            raise RuntimeError("Starting pose changed.")
        self.move(above, "APPROACH (manual trial)")
        print("Lift motion ended. Actual object position must be checked by operator.")
        print("No automatic opening, repeat, grasp-success flag or R1 event.")

    def stop(self):
        if self.released:
            print("JOINTS MAY STILL BE RELEASED. Keep supporting arm; no automatic lock.", flush=True)
        if self.commanded:
            try:
                print("STOP requested; reply:", self.robot.stop(), flush=True)
            except Exception as exc:
                print("STOP request failed:", exc, flush=True)


def interrupt(signum, frame):
    raise KeyboardInterrupt


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("status", "teach", "open", "close", "test", "lift"))
    parser.add_argument("pose", nargs="?", choices=("APPROACH", "PICK"))
    args = parser.parse_args()
    if args.action == "teach" and args.pose is None:
        parser.error("teach requires APPROACH or PICK")
    from pymycobot import MyCobot280
    for name in ("SIGINT", "SIGTERM", "SIGHUP"):
        if hasattr(signal, name):
            signal.signal(getattr(signal, name), interrupt)
    bench = Bench(MyCobot280("/dev/ttyAMA0", 1000000))
    try:
        if args.action == "status":
            print("ANGLES:", bench.angles())
            print("ERROR:", bench.robot.get_error_information())
        elif args.action == "teach":
            bench.teach(args.pose)
        elif args.action in ("open", "close"):
            bench.ready()
            print("Confirm finger clearance. For OPEN, support/remove any held object.")
            if input("Hands clear; type %s: " % args.action.upper()).strip() == args.action.upper():
                bench.gripper(args.action == "close")
        elif args.action == "lift":
            bench.lift_manual()
        else:
            bench.test()
    except KeyboardInterrupt:
        print("\nInterrupted; no automatic gripper opening or joint enabling.")
    except Exception as exc:
        print("ABORT:", exc)
    finally:
        bench.stop()


if __name__ == "__main__":
    main()
