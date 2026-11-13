"""Manual floor-mock pickup trial based on working script 12.

Requires existing scripts 08, 09, 10, 12 and 13 in the same folder.
Original scripts and teaching files are not modified. No R1/CAM3 events.
"""
import argparse
import importlib.util
import json
import signal
from pathlib import Path

FOLDER = Path(__file__).resolve().parent
POSE_FILE = FOLDER / "mock_wafer_floor_teaching.json"


def load_module(name, filename):
    spec = importlib.util.spec_from_file_location(name, str(FOLDER / filename))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


base = load_module("working_script12", "12_pick_place_direct.py")
teacher = load_module("floor_teacher", "13_mock_wafer_pick.py")
teacher.FILE = POSE_FILE
helpers = base.helpers
# Runtime settings of this test process only. Yesterday's settings stay on disk.
helpers.SPEED = 70
helpers.GRIPPER_SPEED = 20


class FloorPick(base.DirectCycle):
    def __init__(self, robot, poses, auto_lift=False, empty_closed=None):
        super().__init__(robot, poses)
        self.auto_lift = auto_lift
        self.empty_closed = empty_closed

    def check_start(self):
        if self.robot.is_power_on() != 1:
            raise RuntimeError("Power not confirmed ON.")
        self.check_error()
        actual = self.read_angles()
        print("Actual:", actual)
        print("Saved floor approach:", self.poses["PICK_APPROACH"])
        if helpers.difference(actual, self.poses["PICK_APPROACH"]) > 5:
            raise RuntimeError("Start must be the NEW floor APPROACH. No auto homing.")

    def read_grip_position(self):
        for _ in range(3):
            value = self.robot.get_gripper_value()
            if isinstance(value, int) and not isinstance(value, bool) and 0 <= value <= 100:
                return value
            helpers.time.sleep(0.3)
        raise RuntimeError("Gripper position unavailable.")

    def check_cycle_start(self):
        if self.robot.is_power_on() != 1:
            raise RuntimeError("Power not confirmed ON.")
        self.check_error()
        actual = self.read_angles()
        print("Cycle actual start:", actual)
        for name in ("TRANSFER_CENTER", "PICK_APPROACH"):
            if helpers.difference(actual, self.poses[name]) <= 5:
                print("Accepted cycle start:", name)
                return name
        raise RuntimeError("Cycle must start at CENTER or LEFT ABOVE; no automatic homing.")

    def gripper(self, close):
        if not close:
            return super().gripper(False)
        self.check_error()
        self.issued_command = True
        print("GRIPPER CLOSE once; full closure is NOT required.")
        if self.robot.set_gripper_state(1, helpers.GRIPPER_SPEED) == -1:
            raise RuntimeError("Close response failed; will not resend.")
        started = helpers.time.monotonic()
        stable_since = None
        previous = None
        stopped = 0
        while helpers.time.monotonic() - started < 8:
            helpers.time.sleep(0.3)
            self.check_error()
            moving = self.read_gripper_moving()
            value = self.read_grip_position()
            now = helpers.time.monotonic()
            if previous is None or abs(value - previous) > 1:
                stable_since = now
                previous = value
            stopped = stopped + 1 if moving == 0 else 0
            if now - started >= 2 and (stopped >= 2 or now - stable_since >= 1.2):
                print("Close observation: moving=%s, value=%s" % (moving, value))
                print("GRASP UNCONFIRMED. Contact, empty closure or obstruction is possible.")
                return {"value": value, "moving": moving,
                        "stable": now - stable_since >= 1.2}
        raise RuntimeError("Gripper position did not settle; manual inspection required.")

    def run(self):
        # Keep the successful script-12 pickup order; stop after the first lift.
        self.gripper(False)
        opened = self.read_grip_position() if self.auto_lift else None
        if self.auto_lift and abs(opened - self.empty_closed) < 10:
            raise RuntimeError("Open and empty-closed readings are too close; calibration invalid.")
        self.move("PICK")
        observation = self.gripper(True)
        if self.auto_lift:
            low, high = sorted((opened, self.empty_closed))
            candidate = (observation["stable"]
                         and low + 5 < observation["value"] < high - 5)
            if not candidate:
                raise RuntimeError("No intermediate stable jaw position; auto lift cancelled.")
            print("BENCH AUTO LIFT: contact candidate only; GRASP STILL UNCONFIRMED.")
        else:
            print("Visually verify the mock is between the fingers, not pushed away.")
            print("No floor contact, strain noise or vibration. Clear hands from workspace.")
            if input("Only after actual visual checks, type LIFT: ").strip() != "LIFT":
                print("Cancelled. No automatic opening, lift or retry.")
                return False
        self.check_error()
        if helpers.difference(self.read_angles(), self.poses["PICK"]) > 5:
            raise RuntimeError("Pickup pose changed during confirmation.")
        self.move("PICK_APPROACH")
        print("Lift motion ended. Inspect actual mock position; no automatic grasp claim.")
        print("No automatic opening, repeat or R1 event.")
        return True

    def carry_right(self):
        self.check_start()
        print("CARRY -> yesterday's TRANSFER -> saved PLACE_APPROACH. Gripper unchanged.")
        self.move("TRANSFER_CENTER")
        self.move("PLACE_APPROACH")
        print("Right-above motion ended. Verify actual mock position yourself.")
        print("Holding state retained; no opening, placement or R1 success event.")

    def check_right_pose(self, name):
        if self.robot.is_power_on() != 1:
            raise RuntimeError("Power not confirmed ON.")
        self.check_error()
        actual = self.read_angles()
        print("Actual:", actual)
        print("Expected", name, ":", self.poses[name])
        if helpers.difference(actual, self.poses[name]) > 5:
            raise RuntimeError("Start is not " + name + "; no automatic repositioning.")

    def raise_right(self):
        self.check_right_pose("PLACE")
        self.move("PLACE_APPROACH")
        print("Right-above reached. Gripper state unchanged; inspect actual object position.")

    def place_right(self):
        self.check_right_pose("PLACE_APPROACH")
        self.move("PLACE")
        self.gripper(False)
        self.move("PLACE_APPROACH")
        print("Place/open/retract sequence ended. Actual placement is NOT camera verified.")
        print("No pallet occupancy, RELEASED, CLEAR_AUX, DONE or other R1 event sent.")

    def return_left(self):
        self.check_right_pose("PLACE_APPROACH")
        self.move("TRANSFER_CENTER")
        self.move("PICK_APPROACH")
        print("Returned to left approach. Gripper state unchanged; no automatic pickup.")

    def return_center(self):
        self.check_right_pose("PLACE_APPROACH")
        self.move("TRANSFER_CENTER")
        print("CENTER reached. Motion sequence ended; no automatic repeat or R1 DONE event.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("status", "open", "teach", "lift", "test", "carry", "raise-right", "place", "return-left", "return-center"))
    parser.add_argument("pose", nargs="?", choices=("PICK", "APPROACH", "PLACE", "PLACE_APPROACH"))
    parser.add_argument("--auto-lift", action="store_true",
                        help="Supervised bench sequence only; does NOT verify actual grasp")
    parser.add_argument("--empty-closed", type=int,
                        help="Measured gripper value when EMPTY and fully closed")
    parser.add_argument("--carry-right", action="store_true",
                        help="After a completed test lift, move to the saved right-above pose")
    parser.add_argument("--place-right", action="store_true",
                        help="Pickup/lift, carry right via center, place/open, retract, return center")
    args = parser.parse_args()
    if args.action == "teach" and args.pose is None:
        parser.error("teach requires PICK, APPROACH, PLACE or PLACE_APPROACH")
    if args.place_right:
        if args.action != "test":
            parser.error("--place-right is only valid with test")
        args.carry_right = True
    if args.carry_right and args.action != "test":
        parser.error("--carry-right is only valid with test")
    if args.auto_lift and (args.action != "test" or args.empty_closed is None
                          or not 0 <= args.empty_closed <= 100):
        parser.error("--auto-lift requires test and --empty-closed VALUE (0..100)")
    from pymycobot import MyCobot280
    for name in ("SIGINT", "SIGTERM", "SIGHUP"):
        if hasattr(signal, name):
            signal.signal(getattr(signal, name), helpers.interrupt)
    active = None
    try:
        robot = MyCobot280("/dev/ttyAMA0", 1000000)
        if args.action not in ("test", "carry", "raise-right", "place", "return-left", "return-center"):
            active = teacher.Bench(robot)
            if args.action == "teach":
                active.teach(args.pose)
            elif args.action == "lift":
                active.lift_manual()
            elif args.action == "open":
                active.ready()
                print("Support/remove any held mock; check finger clearance; hands clear.")
                if input("Type OPEN: ").strip() == "OPEN":
                    active.gripper(False)
            else:
                print("ANGLES:", active.angles())
                print("ERROR:", robot.get_error_information())
                print("POSE FILE:", POSE_FILE)
            return
        data = json.loads(POSE_FILE.read_text(encoding="utf-8"))
        pick, above = data["poses"]["PICK"], data["poses"]["APPROACH"]
        teacher.validate_pose(pick)
        teacher.validate_pose(above)
        if helpers.difference(pick, above) > 15:
            raise RuntimeError("Poses differ too much for the short pickup trial; review teaching.")
        poses = {"PICK": pick, "PICK_APPROACH": above}
        if args.action in ("carry", "return-left", "return-center") or args.carry_right:
            old = json.loads((FOLDER / "teaching_v2.json").read_text(encoding="utf-8"))
            teacher.validate_pose(old["TRANSFER"])
            poses["TRANSFER_CENTER"] = old["TRANSFER"]
        if args.action in ("carry", "raise-right", "place", "return-left", "return-center") or args.carry_right:
            if "PLACE_APPROACH" in data["poses"]:
                right_above = data["poses"]["PLACE_APPROACH"]
            elif "PLACE" in data["poses"]:
                raise RuntimeError("New PLACE was taught: teach a matching PLACE_APPROACH before motion.")
            else:
                old = json.loads((FOLDER / "teaching_v2.json").read_text(encoding="utf-8"))
                right_above = old["PLACE_APPROACH"]
            teacher.validate_pose(right_above)
            poses["PLACE_APPROACH"] = right_above
        if args.action in ("raise-right", "place") or args.place_right:
            if "PLACE" not in data["poses"]:
                raise RuntimeError("Teach the new floor-trial PLACE first.")
            teacher.validate_pose(data["poses"]["PLACE"])
            poses["PLACE"] = data["poses"]["PLACE"]
            if helpers.difference(poses["PLACE"], poses["PLACE_APPROACH"]) > 15:
                raise RuntimeError("Right poses differ too much for a short place/retract trial.")
        active = FloorPick(robot, poses,
                           auto_lift=args.auto_lift, empty_closed=args.empty_closed)
        if args.action == "return-center":
            active.check_right_pose("PLACE_APPROACH")
            print("EMPTY gripper only; belts stopped, base fixed, path clear.")
            print("Return target:", poses["TRANSFER_CENTER"])
            if input("Hands clear; type CENTER: ").strip() != "CENTER":
                return
            active.return_center()
            return
        if args.action == "return-left":
            active.check_right_pose("PLACE_APPROACH")
            print("EMPTY gripper only. Belts stopped, base fixed, path clear.")
            print("Return route: RIGHT ABOVE -> yesterday TRANSFER -> LEFT ABOVE.")
            print("Center target:", poses["TRANSFER_CENTER"])
            print("New connecting paths: observe table, arm and cable clearance.")
            if input("Hands clear; type LEFT: ").strip() != "LEFT":
                return
            active.return_left()
            return
        if args.action in ("raise-right", "place"):
            start_name = "PLACE" if args.action == "raise-right" else "PLACE_APPROACH"
            active.check_right_pose(start_name)
            print("Manual bench only. Belts stopped, base fixed, complete path clear.")
            print("New taught descent/retraction path is not yet physically verified.")
            print("PLACE:", poses["PLACE"])
            print("PLACE_APPROACH:", poses["PLACE_APPROACH"])
            token = "UP" if args.action == "raise-right" else "PLACE"
            if args.action == "raise-right":
                print("No gripper command. Confirm object position and clearance.")
            else:
                print("Gripper WILL OPEN at PLACE. Ensure a supporting surface is present.")
            if input("Hands clear; type " + token + ": ").strip() != token:
                return
            if args.action == "raise-right":
                active.raise_right()
            else:
                active.place_right()
            return
        if args.place_right:
            cycle_start = active.check_cycle_start()
        else:
            active.check_start()
        print("Manual bench trial only. Arm speed %s; gripper speed %s." %
              (helpers.SPEED, helpers.GRIPPER_SPEED))
        print("Fixed base, belts stopped, other controllers closed; clear complete arm path.")
        print("No floor contact allowed. Taught endpoints do not prove a clear path.")
        if "PLACE_APPROACH" in poses:
            print("Right-above target:", poses["PLACE_APPROACH"])
            print("NEW left-to-right joint-space path is not physically verified.")
            print("Check table, arm self-clearance and cables; tool height is not maintained.")
        if "TRANSFER_CENTER" in poses:
            print("Center waypoint from teaching_v2.json TRANSFER:", poses["TRANSFER_CENTER"])
            print("Route: LEFT ABOVE -> CENTER -> RIGHT ABOVE. Speed:", helpers.SPEED)
        if args.action == "carry":
            print("No gripper command. Visually confirm actual object held before starting.")
            if input("Hands clear, path clear; type CARRY: ").strip() != "CARRY":
                return
            active.carry_right()
            return
        if args.auto_lift:
            print("AUTO LIFT ENABLED: no LIFT prompt; inspect setup BEFORE RUN.")
            print("Position-based contact candidate is NOT proof of grasp; no CAM3/R1 success.")
            print("Empty-closed reference:", args.empty_closed)
        if args.place_right:
            print("FULL BENCH CYCLE: CENTER -> left pickup/lift -> CENTER -> right place/open -> right above -> CENTER stop.")
            print("Start with EMPTY gripper. Accepted starts: CENTER or LEFT ABOVE.")
            print("Check the right supporting surface BEFORE RUN. No R1/CAM3 verification.")
        if input("Type RUN to descend and close: ").strip() != "RUN":
            return
        if args.place_right:
            if active.check_cycle_start() != cycle_start:
                raise RuntimeError("Cycle starting pose changed.")
            if cycle_start == "TRANSFER_CENTER":
                active.move("PICK_APPROACH")
        else:
            active.check_start()
        lifted = active.run()
        if lifted and args.carry_right:
            active.carry_right()
            if args.place_right:
                active.place_right()
                active.return_center()
    except KeyboardInterrupt:
        print("\nInterrupted. No automatic opening or joint enabling.")
    except Exception as exc:
        print("ABORT:", exc)
    finally:
        if active is not None:
            active.stop()


if __name__ == "__main__":
    main()
