"""No serial connection: exercise bench ordering, guards and failure handling."""
import importlib.util
import json
import sys
import tempfile
import types
import unittest
from pathlib import Path
from unittest.mock import patch

BENCH = Path(__file__).resolve().parents[1]


class Clock:
    def __init__(self):
        self.t = 0.0

    def sleep(self, seconds):
        self.t += seconds

    def monotonic(self):
        return self.t


class Robot:
    def __init__(self, start):
        self.position = start[:]
        self.trace = []
        self.closed = False
        self.states = [0]
        self.closed_value = 72
        self.opened_value = 100
        self.angle_loss = 0
        self.status_loss = 0
        self.error_after_move = False
        self.fail_target = None
        self.fail_opening = False

    def is_power_on(self):
        return 1

    def get_error_information(self):
        if self.status_loss:
            self.status_loss -= 1
            return -1
        if self.error_after_move and any(x[0] == "move" for x in self.trace):
            return 5
        return 0

    def get_angles(self):
        if self.angle_loss:
            self.angle_loss -= 1
            return -1
        return self.position[:]

    def send_angles(self, target, speed):
        self.trace.append(("move", target[:], speed))
        if target == self.fail_target:
            return -1
        self.position = target[:]
        return 1

    def set_gripper_state(self, state, speed):
        self.closed = bool(state)
        self.trace.append(("grip", state, speed))
        self.states = [1] if state or self.fail_opening else [1, 0, 0]
        return 1

    def is_gripper_moving(self):
        return self.states.pop(0) if len(self.states) > 1 else self.states[0]

    def get_gripper_value(self):
        return self.closed_value if self.closed else self.opened_value

    def stop(self):
        self.trace.append(("stop",))
        return 1


class BenchTests(unittest.TestCase):
    def setUp(self):
        spec = importlib.util.spec_from_file_location("trial_under_test", str(BENCH / "12_mock_wafer_floor.py"))
        self.module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.module)
        self.module.helpers.time = Clock()
        self.floor = json.loads((BENCH / "mock_wafer_floor_teaching.json").read_text(encoding="utf-8"))
        self.old = json.loads((BENCH / "teaching_v2.json").read_text(encoding="utf-8"))
        self.pick = self.floor["poses"]["PICK"]
        self.left = self.floor["poses"]["APPROACH"]
        self.place = self.floor["poses"]["PLACE"]
        self.right = self.floor["poses"]["PLACE_APPROACH"]
        self.center = self.old["TRANSFER"]
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.module.FOLDER = Path(self.tmp.name)
        self.module.POSE_FILE = self.module.FOLDER / "mock_wafer_floor_teaching.json"
        self.module.POSE_FILE.write_text(json.dumps(self.floor), encoding="utf-8")
        self.old_file = self.module.FOLDER / "teaching_v2.json"
        self.old_file.write_text(json.dumps(self.old), encoding="utf-8")
        self.before = (self.module.POSE_FILE.read_bytes(), self.old_file.read_bytes())

    def invoke(self, robot, argv, answer="RUN"):
        fake = types.ModuleType("pymycobot")
        fake.MyCobot280 = lambda *args: robot
        with patch.dict(sys.modules, {"pymycobot": fake}), \
                patch.object(sys, "argv", ["trial"] + argv), \
                patch("builtins.input", return_value=answer), patch("builtins.print"):
            self.module.main()
        self.assertEqual(self.before, (self.module.POSE_FILE.read_bytes(), self.old_file.read_bytes()))

    def full(self, robot):
        self.invoke(robot, ["test", "--auto-lift", "--empty-closed", "5", "--place-right"])

    def moves(self, robot):
        return [x[1] for x in robot.trace if x[0] == "move"]

    def grips(self, robot):
        return [x[1] for x in robot.trace if x[0] == "grip"]

    def test_full_cycle_from_center_returns_to_center(self):
        robot = Robot(self.center)
        self.full(robot)
        self.assertEqual(self.moves(robot), [self.left, self.pick, self.left, self.center, self.right, self.place, self.right, self.center])
        self.assertEqual(self.grips(robot), [0, 1, 0])
        self.assertEqual(robot.position, self.center)
        self.assertEqual(robot.trace[-1], ("stop",))
        self.assertTrue(all(x[2] == 70 for x in robot.trace if x[0] == "move"))

    def test_full_cycle_from_left_omits_initial_reposition(self):
        robot = Robot(self.left)
        self.full(robot)
        self.assertEqual(self.moves(robot), [self.pick, self.left, self.center, self.right, self.place, self.right, self.center])

    def test_empty_return_center_does_not_operate_gripper(self):
        robot = Robot(self.right)
        self.invoke(robot, ["return-center"], "CENTER")
        self.assertEqual(self.moves(robot), [self.center])
        self.assertEqual(self.grips(robot), [])

    def test_empty_return_left_uses_center(self):
        robot = Robot(self.right)
        self.invoke(robot, ["return-left"], "LEFT")
        self.assertEqual(self.moves(robot), [self.center, self.left])
        self.assertEqual(self.grips(robot), [])

    def test_wrong_start_sends_no_physical_commands(self):
        robot = Robot(self.pick)
        self.full(robot)
        self.assertEqual(robot.trace, [])

    def test_cancel_run_sends_no_physical_commands(self):
        robot = Robot(self.center)
        self.invoke(robot, ["test", "--place-right"], "CANCEL")
        self.assertEqual(robot.trace, [])

    def test_empty_closure_cannot_trigger_auto_lift(self):
        robot = Robot(self.left)
        robot.closed_value = 5
        self.full(robot)
        self.assertEqual(self.moves(robot), [self.pick])
        self.assertEqual(self.grips(robot), [0, 1])

    def test_unchanged_open_position_cannot_trigger_auto_lift(self):
        robot = Robot(self.left)
        robot.closed_value = 100
        self.full(robot)
        self.assertEqual(self.moves(robot), [self.pick])

    def test_invalid_open_closed_reference_blocks_descent(self):
        robot = Robot(self.left)
        robot.opened_value = 5
        self.full(robot)
        self.assertEqual(self.moves(robot), [])
        self.assertEqual(self.grips(robot), [0])

    def test_transient_reads_do_not_duplicate_motion_commands(self):
        robot = Robot(self.left)
        robot.angle_loss = 1
        robot.status_loss = 1
        self.full(robot)
        self.assertEqual(self.moves(robot), [self.pick, self.left, self.center, self.right, self.place, self.right, self.center])

    def test_persistent_status_failure_blocks_start(self):
        robot = Robot(self.left)
        robot.status_loss = 20
        self.full(robot)
        self.assertEqual(robot.trace, [])

    def test_motion_fault_stops_before_closing(self):
        robot = Robot(self.left)
        robot.error_after_move = True
        self.full(robot)
        self.assertEqual(self.moves(robot), [self.pick])
        self.assertEqual(self.grips(robot), [0])
        self.assertEqual(robot.trace[-1], ("stop",))

    def test_center_response_failure_cannot_continue_or_open(self):
        robot = Robot(self.left)
        robot.fail_target = self.center
        self.full(robot)
        self.assertEqual(self.moves(robot), [self.pick, self.left, self.center])
        self.assertEqual(self.grips(robot), [0, 1])
        self.assertEqual(robot.trace[-1], ("stop",))

    def test_missing_matching_right_above_blocks_motion(self):
        data = json.loads(self.module.POSE_FILE.read_text(encoding="utf-8"))
        del data["poses"]["PLACE_APPROACH"]
        self.module.POSE_FILE.write_text(json.dumps(data), encoding="utf-8")
        self.before = (self.module.POSE_FILE.read_bytes(), self.old_file.read_bytes())
        robot = Robot(self.center)
        self.full(robot)
        self.assertEqual(robot.trace, [])

    def test_blocked_opening_never_descends(self):
        robot = Robot(self.left)
        robot.fail_opening = True
        self.full(robot)
        self.assertEqual(self.moves(robot), [])
        self.assertEqual(self.grips(robot), [0])


if __name__ == "__main__":
    unittest.main()
