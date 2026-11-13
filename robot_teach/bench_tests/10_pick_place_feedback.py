"""Use gripper motion feedback instead of a fixed two-second wait.

Requires 08_pick_place_once.py, 09_pick_place_pass.py, teaching_v2.json.
Does not add velocity blending; firmware may stop at joint targets.
"""
import importlib.util
import signal
from pathlib import Path

folder = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location(
    "pass_cycle_helpers", str(folder / "09_pick_place_pass.py")
)
passes = importlib.util.module_from_spec(spec)
spec.loader.exec_module(passes)
helpers = passes.helpers

GRIPPER_MIN_WAIT = 0.3
GRIPPER_NO_MOTION_WAIT = 2.0
GRIPPER_TIMEOUT = 8.0


class FeedbackCycle(passes.PassCycle):
    def read_gripper_moving(self):
        for attempt in range(3):
            value = self.robot.is_gripper_moving()
            if value in (0, 1):
                return value
            print("Gripper feedback unavailable: %r (%d/3)" %
                  (value, attempt + 1), flush=True)
            helpers.time.sleep(0.3)
        raise RuntimeError("Cannot verify gripper motion state.")

    def gripper(self, close):
        self.check_error()
        print("GRIPPER " + ("CLOSE" if close else "OPEN"), flush=True)
        self.issued_command = True
        reply = self.robot.set_gripper_state(
            1 if close else 0, helpers.GRIPPER_SPEED
        )
        if reply == -1:
            raise RuntimeError("Gripper response failed; command will not be resent.")

        started = helpers.time.monotonic()
        seen_moving = False
        stopped_samples = 0
        while helpers.time.monotonic() - started < GRIPPER_TIMEOUT:
            helpers.time.sleep(0.2)
            self.check_error()
            moving = self.read_gripper_moving()
            elapsed = helpers.time.monotonic() - started
            if moving == 1:
                seen_moving = True
                stopped_samples = 0
                continue
            stopped_samples += 1
            # Do not treat a zero immediately after the command as completion.
            # If no movement was observed (already open/closed, or short move),
            # retain the previous two-second minimum plus stopped feedback.
            minimum = GRIPPER_MIN_WAIT if seen_moving else GRIPPER_NO_MOTION_WAIT
            if elapsed >= minimum and stopped_samples >= 2:
                print("Gripper stopped after %.2fs; object grasp NOT verified." % elapsed,
                      flush=True)
                return
        raise RuntimeError("Gripper did not stop within the timeout.")


def main():
    from pymycobot import MyCobot280
    for name in ("SIGINT", "SIGTERM", "SIGHUP"):
        if hasattr(signal, name):
            signal.signal(getattr(signal, name), helpers.interrupt)
    cycle = None
    try:
        poses = helpers.load_poses(folder / "teaching_v2.json")
        robot = MyCobot280("/dev/ttyAMA0", 1000000)
        cycle = FeedbackCycle(robot, poses)
        cycle.check_start()
        print("Firmware:", robot.get_system_version())
        print("Motion mode:", robot.get_fresh_mode())
        print("Speed:", helpers.SPEED)
        print("Gripper motion feedback enabled. No continuous velocity blending.")
        print("Secure base; clear path; first run EMPTY.")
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
