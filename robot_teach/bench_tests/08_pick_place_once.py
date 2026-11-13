"""One supervised cycle using teaching_v2.json beside this file. Python 3.8+."""
import json
import math
import signal
import time
from pathlib import Path

SPEED = 40
GRIPPER_SPEED = 20
START_TOLERANCE = 5.0
ARRIVAL_TOLERANCE = 2.5
POLL_INTERVAL = 0.2
ARRIVAL_SAMPLES = 2
SETTLE_CHANGE = 0.3
MOVE_TIMEOUT = 30.0
LIMITS = [(-168, 168), (-140, 140), (-150, 150),
          (-150, 150), (-155, 160), (-180, 180)]
REQUIRED = ("TRANSFER", "PICK_APPROACH", "PICK", "PLACE_APPROACH", "PLACE")


def valid_angles(values):
    return (isinstance(values, list) and len(values) == 6
            and all(isinstance(v, (int, float)) and not isinstance(v, bool)
                    and math.isfinite(v) for v in values))


def load_poses(path):
    poses = json.loads(path.read_text(encoding="utf-8"))
    for name in REQUIRED:
        values = poses.get(name)
        if not valid_angles(values):
            raise RuntimeError("Invalid saved pose: " + name)
        for joint, (value, bounds) in enumerate(zip(values, LIMITS), 1):
            if not bounds[0] <= value <= bounds[1]:
                raise RuntimeError("Saved pose outside documented limits: %s J%d" % (name, joint))
    return poses


def difference(a, b):
    return max(abs(x - y) for x, y in zip(a, b))


class Cycle:
    def __init__(self, robot, poses):
        self.robot = robot
        self.poses = poses
        self.issued_command = False

    def read_angles(self):
        for attempt in range(3):
            values = self.robot.get_angles()
            if valid_angles(values):
                return values
            print("Angle read failed (%d/3)." % (attempt + 1), flush=True)
            time.sleep(0.3)
        raise RuntimeError("Cannot read joint angles after 3 attempts.")

    def check_error(self):
        for attempt in range(3):
            error = self.robot.get_error_information()
            if error == 0:
                return
            if isinstance(error, int) and error > 0:
                raise RuntimeError("Robot error: %s" % error)
            print("Status read failed: %r (%d/3)." % (error, attempt + 1), flush=True)
            time.sleep(0.3)
        raise RuntimeError("Cannot verify robot error state after 3 attempts.")

    def check_start(self):
        if self.robot.is_power_on() != 1:
            raise RuntimeError("Robot power is not confirmed ON.")
        self.check_error()
        actual = self.read_angles()
        print("Actual start:", actual, flush=True)
        print("Saved TRANSFER:", self.poses["TRANSFER"], flush=True)
        if difference(actual, self.poses["TRANSFER"]) > START_TOLERANCE:
            raise RuntimeError("Start is not TRANSFER. No automatic move to start.")

    def move(self, name):
        self.check_error()
        target = self.poses[name]
        print("MOVE -> " + name, flush=True)
        self.issued_command = True
        reply = self.robot.send_angles(target, SPEED)
        if reply == -1:
            raise RuntimeError("Move command response failed; command will not be resent.")
        deadline = time.monotonic() + MOVE_TIMEOUT
        stable = 0
        previous = None
        while time.monotonic() < deadline:
            time.sleep(POLL_INTERVAL)
            self.check_error()
            actual = self.read_angles()
            near = difference(actual, target) <= ARRIVAL_TOLERANCE
            quiet = previous is not None and difference(actual, previous) <= SETTLE_CHANGE
            if near:
                stable = stable + 1 if quiet else 1
            else:
                stable = 0
            previous = actual
            if stable >= ARRIVAL_SAMPLES:
                print("ARRIVED " + name + ": " + str(actual), flush=True)
                return
        raise RuntimeError("Move timeout: " + name)

    def gripper(self, close):
        self.check_error()
        print("GRIPPER " + ("CLOSE" if close else "OPEN"), flush=True)
        self.issued_command = True
        reply = self.robot.set_gripper_state(1 if close else 0, GRIPPER_SPEED)
        if reply == -1:
            raise RuntimeError("Gripper command response failed; command will not be resent.")
        # This delay does NOT verify successful gripping or object presence.
        for _ in range(4):
            time.sleep(0.5)
            self.check_error()

    def run(self):
        self.gripper(False)
        self.move("PICK_APPROACH")
        self.move("PICK")
        self.gripper(True)
        self.move("PICK_APPROACH")
        self.move("TRANSFER")
        self.move("PLACE_APPROACH")
        self.move("PLACE")
        self.gripper(False)
        self.move("PLACE_APPROACH")
        self.move("TRANSFER")

    def stop(self):
        if self.issued_command:
            try:
                reply = self.robot.stop()
                print("STOP requested; reply:", repr(reply), flush=True)
            except Exception as exc:
                print("STOP request failed:", exc, flush=True)
            # Do not open the gripper or release joints on failure.


def interrupt(signum, frame):
    raise KeyboardInterrupt


def main():
    from pymycobot import MyCobot280
    for name in ("SIGINT", "SIGTERM", "SIGHUP"):
        if hasattr(signal, name):
            signal.signal(getattr(signal, name), interrupt)
    cycle = None
    try:
        poses = load_poses(Path(__file__).with_name("teaching_v2.json"))
        robot = MyCobot280("/dev/ttyAMA0", 1000000)
        cycle = Cycle(robot, poses)
        cycle.check_start()
        print("ONE CYCLE: TRANSFER -> left pick -> right place -> TRANSFER")
        print("Secure the base; clear the complete arm/gripper/cable path.")
        print("First run EMPTY. Taught endpoints do not verify collision-free paths.")
        print("No grasp sensor: gripper closing does not prove a successful pick.")
        if input("Type RUN to execute once: ").strip() != "RUN":
            print("Cancelled.")
            return
        cycle.check_start()
        cycle.run()
        print("Cycle finished at TRANSFER. No automatic repeat.")
    except KeyboardInterrupt:
        print("\nInterrupted.", flush=True)
    except Exception as exc:
        print("ABORT:", exc, flush=True)
    finally:
        if cycle is not None:
            cycle.stop()


if __name__ == "__main__":
    main()
