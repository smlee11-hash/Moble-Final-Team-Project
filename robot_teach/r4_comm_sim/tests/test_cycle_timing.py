import math
import unittest
import sys
from pathlib import Path
from dataclasses import replace

sys.path.insert(0, str(Path(__file__).resolve().parents[3]))

from robot_teach.r4_comm_sim.cycle_timing import (
    Assumptions, build_stages, load_reference_poses, motion_seconds, replay, run_scenarios,
)


class TimingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.poses = load_reference_poses()

    def event_time(self, result, kind):
        return next(e["elapsedSeconds"] for e in result["events"] if e["kind"] == kind)

    def test_triangle_and_trapezoid_have_known_durations(self):
        a = Assumptions(joint_rate_deg_s=40, joint_accel_deg_s2=80)
        self.assertEqual(motion_seconds(0, a), 0)
        self.assertAlmostEqual(motion_seconds(5, a), 0.5)
        self.assertAlmostEqual(motion_seconds(20, a), 1)
        self.assertAlmostEqual(motion_seconds(100, a), 3)
        with self.assertRaises(ValueError):
            motion_seconds(-1, a)

    def test_invalid_assumptions_are_rejected(self):
        for field, value in (("joint_rate_deg_s", 0), ("joint_accel_deg_s2", -1),
                             ("close_s", math.nan), ("verify_s", True),
                             ("rotation_deg", 181)):
            with self.subTest(field=field):
                with self.assertRaises(ValueError):
                    replace(Assumptions(), **{field: value})

    def test_segments_use_max_joint_travel_not_sum_of_six_joints(self):
        stages, segments = build_stages("PICK_NG", self.poses, Assumptions())
        self.assertEqual(len(segments), 8)
        self.assertAlmostEqual(sum(s["maxJointDeltaDeg"] for s in segments), 531.34)
        self.assertAlmostEqual(segments[0]["maxJointDeltaDeg"], 126.73)
        self.assertEqual(stages["CLOSE"], 2.1)

    def test_ok_done_before_verify_is_not_yet_ready(self):
        result = replay("PICK_OK", self.poses, Assumptions())
        done = self.event_time(result, "DONE")
        verified = self.event_time(result, "SLOT_VERIFIED")
        self.assertLess(done, verified)
        self.assertAlmostEqual(result["readyAtSeconds"], verified)
        self.assertFalse(next(t for t in result["timeline"] if t["stage"] == "RETURN")["ready"])
        self.assertTrue(result["ready"])

    def test_verification_first_still_waits_for_return(self):
        result = replay("PICK_OK", self.poses, Assumptions(), verify_first=True)
        verified = self.event_time(result, "SLOT_VERIFIED")
        done = self.event_time(result, "DONE")
        self.assertLess(verified, done)
        self.assertAlmostEqual(result["readyAtSeconds"], done)
        normal = replay("PICK_OK", self.poses, Assumptions())
        self.assertAlmostEqual(result["readyAtSeconds"], normal["readyAtSeconds"])

    def test_unknown_verification_never_produces_next_job_ready(self):
        result = replay("PICK_OK", self.poses, Assumptions(), verification="UNKNOWN")
        self.assertIsNone(result["readyAtSeconds"])
        self.assertFalse(result["ready"])
        self.assertTrue(any(e["kind"] == "DONE" for e in result["events"]))

    def test_ng_release_clear_and_ready_are_separate(self):
        result = replay("PICK_NG", self.poses, Assumptions())
        released = self.event_time(result, "RELEASED")
        clear = self.event_time(result, "CLEAR_AUX")
        done = self.event_time(result, "DONE")
        self.assertLess(released, clear)
        self.assertLess(clear, done)
        self.assertAlmostEqual(result["readyAtSeconds"], done)
        self.assertFalse(any(e["kind"] == "SLOT_VERIFIED" for e in result["events"]))

    def test_rotation_cost_includes_restore_and_does_not_change_ng(self):
        base = Assumptions(rotation_deg=0)
        rotated = replace(base, rotation_deg=90)
        plain = replay("PICK_OK", self.poses, base)
        result = replay("PICK_OK", self.poses, rotated)
        expected = 2 * (motion_seconds(90, rotated) + rotated.arrival_overhead_s)
        self.assertAlmostEqual(result["readyAtSeconds"] - plain["readyAtSeconds"], expected)
        ng1 = replay("PICK_NG", self.poses, base)
        ng2 = replay("PICK_NG", self.poses, rotated)
        self.assertAlmostEqual(ng1["readyAtSeconds"], ng2["readyAtSeconds"])

    def test_timeline_is_contiguous_and_speed_scenarios_are_ordered(self):
        results = run_scenarios(self.poses)
        for command in ("PICK_OK", "PICK_NG"):
            times = [results[k][command]["readyAtSeconds"] for k in ("빠른가정", "기준가정", "느린가정")]
            self.assertEqual(times, sorted(times))
            result = results["기준가정"][command]
            elapsed = 0
            for row in result["timeline"]:
                self.assertAlmostEqual(row["startSeconds"], elapsed)
                elapsed += row["durationSeconds"]
            self.assertAlmostEqual(elapsed, result["readyAtSeconds"])
            self.assertTrue(all(e["simulation"] for e in result["events"]))


if __name__ == "__main__":
    unittest.main()
