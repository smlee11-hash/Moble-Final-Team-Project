"""Reduce software dwell at intermediate TRANSFER; not guaranteed velocity blending.

Requires 08_pick_place_once.py and teaching_v2.json in the same folder.
Uses the SPEED configured in 08_pick_place_once.py. Final TRANSFER still settles.
"""
import importlib.util
import signal
from pathlib import Path

folder = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location(
    "robot_cycle_helpers", str(folder / "08_pick_place_once.py")
)
helpers = importlib.util.module_from_spec(spec)
spec.loader.exec_module(helpers)


class PassCycle(helpers.Cycle):
    def pass_transfer(self):
        self.check_error()
        target = self.poses["TRANSFER"]
        print("PASS -> TRANSFER (no repeated settling checks)", flush=True)
        self.issued_command = True
        reply = self.robot.send_angles(target, helpers.SPEED)
        if reply == -1:
            raise RuntimeError("Move response failed; command will not be resent.")
        deadline = helpers.time.monotonic() + helpers.MOVE_TIMEOUT
        while helpers.time.monotonic() < deadline:
            helpers.time.sleep(0.1)
            self.check_error()
            actual = self.read_angles()
            if helpers.difference(actual, target) <= helpers.ARRIVAL_TOLERANCE:
                print("TRANSFER reached; sending next target.", flush=True)
                return
        raise RuntimeError("TRANSFER pass timeout")

    def run(self):
        self.gripper(False)
        self.move("PICK_APPROACH")
        self.move("PICK")
        self.gripper(True)
        self.move("PICK_APPROACH")
        self.pass_transfer()
        self.move("PLACE_APPROACH")
        self.move("PLACE")
        self.gripper(False)
        self.move("PLACE_APPROACH")
        self.move("TRANSFER")


def main():
    from pymycobot import MyCobot280
    for name in ("SIGINT", "SIGTERM", "SIGHUP"):
        if hasattr(signal, name):
            signal.signal(getattr(signal, name), helpers.interrupt)
    cycle = None
    try:
        poses = helpers.load_poses(folder / "teaching_v2.json")
        robot = MyCobot280("/dev/ttyAMA0", 1000000)
        cycle = PassCycle(robot, poses)
        cycle.check_start()
        print("ONE cycle, reduced software dwell at intermediate TRANSFER.")
        print("Firmware may still decelerate or stop at the waypoint.")
        print("Secure base; clear arm/gripper/cable path; first run EMPTY.")
        print("Speed:", helpers.SPEED)
        if input("Type RUN: ").strip() != "RUN":
            print("Cancelled.")
            return
        cycle.check_start()
        cycle.run()
        print("Cycle finished at TRANSFER. No automatic repeat.")
    except KeyboardInterrupt:
        print("\nInterrupted.")
    except Exception as exc:
        print("ABORT:", exc)
    finally:
        if cycle is not None:
            cycle.stop()


if __name__ == "__main__":
    main()
