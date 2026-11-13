"""One cycle without intermediate TRANSFER during left-to-right transport.

Requires scripts 08, 09, 10 and teaching_v2.json in the same folder.
The final return to TRANSFER is retained. New transport path is unverified.
"""
import importlib.util
import signal
from pathlib import Path

folder = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location(
    "feedback_cycle_helpers", str(folder / "10_pick_place_feedback.py")
)
feedback = importlib.util.module_from_spec(spec)
spec.loader.exec_module(feedback)
helpers = feedback.helpers
helpers.GRIPPER_SPEED = 20

# First-test speed for the NEW joint-space path only.
# This is not a collision check or a straight Cartesian move.
DIRECT_TRANSFER_SPEED = 70


class DirectCycle(feedback.FeedbackCycle):
    def direct_transfer(self):
        previous_speed = helpers.SPEED
        try:
            helpers.SPEED = DIRECT_TRANSFER_SPEED
            print("DIRECT LEFT ABOVE -> RIGHT ABOVE; speed:", DIRECT_TRANSFER_SPEED,
                  flush=True)
            self.move("PLACE_APPROACH")
        finally:
            helpers.SPEED = previous_speed

    def run(self):
        self.gripper(False)
        self.move("PICK_APPROACH")
        self.move("PICK")
        self.gripper(True)
        self.move("PICK_APPROACH")
        self.direct_transfer()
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
        cycle = DirectCycle(robot, poses)
        cycle.check_start()
        print("No intermediate TRANSFER between left and right approach.")
        print("Final return to TRANSFER retained.")
        print("Regular speed:", helpers.SPEED)
        print("NEW transfer path speed:", DIRECT_TRANSFER_SPEED)
        print("Gripper speed: 20")
        print("Joint-space motion; tool height is NOT guaranteed throughout transfer.")
        print("Secure base; clear complete swept path; first run EMPTY.")
        if input("Type RUN for one cycle: ").strip() != "RUN":
            print("Cancelled.")
            return
        cycle.check_start()
        cycle.run()
        print("Cycle complete at TRANSFER. No automatic repeat.")
    except KeyboardInterrupt:
        print("\nInterrupted.")
    except Exception as exc:
        print("ABORT:", exc)
    finally:
        if cycle is not None:
            cycle.stop()


if __name__ == "__main__":
    main()
