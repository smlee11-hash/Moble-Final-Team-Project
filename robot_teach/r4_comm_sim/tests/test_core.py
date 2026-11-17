import json
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from core import R4Simulator
from mqtt_transport import checked_prefix, parse_json


class CoreTests(unittest.TestCase):
    def setUp(self):
        self.now = 100.0
        self.messages = []
        self.sim = R4Simulator(lambda c, b: self.messages.append((c, b)), clock=lambda: self.now)
        self.arrival = self.sim.announce()
        self.command = {"cmdId": "job-1", "cmd": "PICK_OK",
                        "arrivalId": self.arrival["arrivalId"], "slot": "A1", "targetAngleDeg": 0}

    def finish(self):
        for _ in range(30):
            if not self.sim.active:
                return
            self.sim.frame()
            self.sim.advance()
        self.fail("Simulation did not terminate")

    def bodies(self, key, value):
        return [b for c, b in self.messages if b.get(key) == value]

    def test_ok_requires_return_then_independent_observation(self):
        self.sim.receive(self.command)
        while self.sim.stage != "CLEAR":
            self.sim.advance()
        self.assertFalse(self.bodies("status", "DONE"))
        self.assertEqual("EMPTY", self.sim.slots["A1"]["state"])
        self.sim.advance()
        self.assertTrue(self.sim.at_standby)
        self.assertEqual(1, len(self.bodies("status", "DONE")))
        self.assertFalse(self.bodies("type", "SLOT_VERIFIED"))
        self.finish()
        self.assertEqual("OCCUPIED", self.sim.slots["A1"]["state"])
        self.assertTrue(all(b["simulation"] for c, b in self.messages))

    def test_ng_handoff_has_three_separate_signals(self):
        self.command["cmd"] = "PICK_NG"
        self.sim.receive(self.command)
        self.finish()
        signals = [b.get("type", b.get("status")) for c, b in self.messages]
        self.assertLess(signals.index("RELEASED"), signals.index("CLEAR_AUX"))
        self.assertLess(signals.index("CLEAR_AUX"), signals.index("DONE"))
        self.assertFalse(self.bodies("type", "SLOT_VERIFIED"))
        self.assertFalse(any("AUX_RUN" in json.dumps(b) for c, b in self.messages))

    def test_duplicate_completed_command_never_reexecutes(self):
        self.sim.receive(self.command)
        self.finish()
        self.sim.receive(self.command)
        self.assertEqual(1, self.sim.executions)
        self.assertEqual(2, len(self.bodies("status", "DONE")))
        self.assertEqual(1, len(self.bodies("type", "SLOT_VERIFIED")))

    def test_duplicate_in_progress_replays_ack_only(self):
        self.sim.receive(self.command)
        self.sim.advance()
        index = self.sim.active["index"]
        self.sim.receive(self.command)
        self.assertEqual(index, self.sim.active["index"])
        self.assertEqual(2, len(self.bodies("status", "ACK")))
        self.finish()
        self.assertEqual(1, self.sim.executions)

    def test_same_id_different_body_preserves_original_job(self):
        self.sim.receive(self.command)
        self.finish()
        self.sim.receive(dict(self.command, slot="A2"))
        self.assertEqual("ERR", self.messages[-1][1]["status"])
        self.assertEqual("DONE", self.sim.previous_result("job-1")["reply"]["status"])
        self.assertEqual(1, self.sim.executions)

    def test_retained_command_never_starts(self):
        self.sim.receive(self.command, retained=True)
        self.assertIsNone(self.sim.active)
        self.assertNotIn("job-1", self.sim.cache)

    def test_stale_camera_prevents_acceptance(self):
        self.now += 1.01
        self.sim.receive(self.command)
        self.assertIsNone(self.sim.active)
        self.assertEqual("ERR", self.messages[-1][1]["status"])

    def test_camera_timeout_during_motion_has_no_done(self):
        self.sim.receive(self.command)
        self.sim.advance()
        self.sim.advance()
        self.now += 2
        self.sim.advance()
        self.assertIsNone(self.sim.active)
        self.assertTrue(self.sim.blocked)
        self.assertFalse(self.bodies("status", "DONE"))

    def test_source_changed_after_ack_is_rejected(self):
        self.sim.receive(self.command)
        self.sim.arrival["centerMm"]["x"] += 2
        self.sim.advance()
        self.assertEqual(0, self.sim.executions)
        self.assertTrue(self.sim.blocked)
        self.assertTrue(self.sim.at_standby)

    def test_slot_changed_after_ack_is_rejected(self):
        self.sim.receive(self.command)
        self.sim.slots["A1"]["state"] = "OCCUPIED"
        self.sim.advance()
        self.assertEqual(0, self.sim.executions)
        self.assertFalse(self.bodies("status", "DONE"))

    def test_missing_pallet_rejects_pick(self):
        self.sim.receive(self.command)
        self.sim.slots["A1"]["palletPresent"] = False
        self.finish()
        self.assertEqual(0, self.sim.executions)

    def test_unknown_observation_can_be_updated_with_same_job_id(self):
        self.sim.verification = "UNKNOWN"
        self.sim.receive(self.command)
        self.finish()
        self.assertEqual("UNKNOWN", self.sim.slots["A1"]["state"])
        self.assertTrue(self.sim.blocked)
        self.sim.reobserve("job-1", "OK")
        observations = self.bodies("type", "SLOT_VERIFIED")
        self.assertEqual(["UNKNOWN", "OCCUPIED"], [b["state"] for b in observations])
        self.assertEqual(["job-1", "job-1"], [b["cmdId"] for b in observations])
        self.assertFalse(self.sim.blocked)
        self.assertEqual(1, self.sim.executions)

    def test_angle_ng_keeps_occupancy_separate(self):
        self.sim.verification = "NG"
        self.sim.receive(self.command)
        self.finish()
        event = self.bodies("type", "SLOT_VERIFIED")[-1]
        self.assertEqual(("OCCUPIED", "NG"), (event["state"], event["angleResult"]))

    def test_verify_can_precede_done_after_arm_clears(self):
        self.sim.verify_first = True
        self.sim.receive(self.command)
        self.finish()
        signals = [b.get("type", b.get("status")) for c, b in self.messages]
        self.assertLess(signals.index("SLOT_VERIFIED"), signals.index("DONE"))

    def test_disconnect_never_automatically_resumes(self):
        self.sim.receive(self.command)
        self.sim.advance()
        self.sim.advance()
        self.sim.disconnect()
        self.sim.reconnect()
        self.finish()
        self.sim.receive(self.command)
        self.assertIsNone(self.sim.active)
        self.assertTrue(self.sim.blocked)
        self.assertEqual("ERR", self.sim.previous_result("job-1")["reply"]["status"])
        self.assertFalse(self.bodies("status", "DONE"))

    def test_failure_after_release_does_not_imply_clearance(self):
        self.command["cmd"] = "PICK_NG"
        self.sim.fail_at = "CLEAR"
        self.sim.receive(self.command)
        self.finish()
        self.assertTrue(self.bodies("type", "RELEASED"))
        self.assertFalse(self.bodies("type", "CLEAR_AUX"))
        self.assertFalse(self.bodies("status", "DONE"))

    def test_close_is_not_grasp_confirmation(self):
        self.sim.receive(self.command)
        while self.sim.stage != "CLOSE":
            self.sim.advance()
        state = self.sim.snapshot()
        self.assertEqual("CLOSED", state["gripperState"])
        self.assertEqual("UNCONFIRMED", state["grasp"])
        self.assertEqual("UNKNOWN", state["objectLocation"])

    def test_other_job_does_not_replace_active(self):
        self.sim.receive(self.command)
        self.sim.receive(dict(self.command, cmdId="job-2"))
        self.assertEqual("ERR", self.messages[-1][1]["status"])
        self.assertEqual("job-1", self.sim.active["command"]["cmdId"])

    def test_arrival_event_once_during_same_stay(self):
        self.sim.announce_existing()
        self.sim.announce_existing()
        self.assertEqual(1, len(self.bodies("type", "STATION_ARRIVED")))

    def test_unknown_number_angle_not_invented(self):
        self.sim.arrival = None
        arrival = self.sim.announce(None, None)
        self.assertIsNone(arrival["discNo"])
        self.assertIsNone(arrival["angleDeg"])
        self.sim.receive(dict(self.command, arrivalId=arrival["arrivalId"]))
        self.finish()
        self.assertEqual(0, self.sim.executions)

    def test_state_reply_correlates_and_reports_unknown_fields(self):
        self.sim.receive({"cmdId": "state-2", "cmd": "STATE?"})
        body = self.messages[-1][1]
        self.assertEqual(("state-2", "STATE"), (body["cmdId"], body["type"]))
        self.assertNotIn("status", body)
        self.assertTrue(body["healthy"])
        self.assertTrue(body["ready"])
        self.assertFalse(body["busy"])
        self.assertTrue(body["atStandby"])
        self.assertIsNone(body["activeCmdId"])
        self.assertIsNone(body["reportedRobotCoords"])

    def poll(self, cmd_id="state-105"):
        self.sim.receive({"cmdId": cmd_id, "cmd": "STATE?"})
        return self.messages[-1][1]

    def test_state_during_motion_keeps_poll_and_job_ids_separate(self):
        self.command["cmdId"] = "pick-12"
        self.sim.receive(self.command)
        self.sim.advance()
        self.sim.advance()
        state = self.poll()
        self.assertEqual("state-105", state["cmdId"])
        self.assertEqual("STATE", state["type"])
        self.assertTrue(state["healthy"])
        self.assertFalse(state["ready"])
        self.assertTrue(state["busy"])
        self.assertFalse(state["atStandby"])
        self.assertEqual("pick-12", state["activeCmdId"])
        self.assertEqual("ACK", self.sim.previous_result("pick-12")["reply"]["status"])

    def test_many_polls_during_long_job_never_change_or_restart_it(self):
        self.sim.receive(self.command)
        self.sim.advance()
        self.sim.advance()
        index = self.sim.active["index"]
        for i in range(4):
            self.now += 2.0
            self.sim.frame()
            state = self.poll("poll-%d" % i)
            self.assertTrue(state["healthy"])
            self.assertFalse(state["ready"])
            self.assertEqual("job-1", state["activeCmdId"])
        self.assertEqual(index, self.sim.active["index"])
        self.assertEqual(1, self.sim.executions)

    def test_returned_but_verification_pending_is_not_ready(self):
        self.sim.receive(self.command)
        while self.sim.stage != "RETURN":
            self.sim.advance()
        state = self.poll()
        self.assertTrue(state["healthy"])
        self.assertTrue(state["atStandby"])
        self.assertFalse(state["ready"])
        self.assertTrue(state["busy"])
        self.assertEqual("job-1", state["activeCmdId"])
        self.finish()
        state = self.poll("poll-final")
        self.assertTrue(state["ready"])
        self.assertFalse(state["busy"])
        self.assertIsNone(state["activeCmdId"])

    def test_unresolved_observation_is_not_new_job_ready_at_standby(self):
        self.sim.verification = "UNKNOWN"
        self.sim.receive(self.command)
        self.finish()
        state = self.poll()
        self.assertTrue(state["healthy"])
        self.assertTrue(state["atStandby"])
        self.assertFalse(state["ready"])
        self.assertFalse(state["busy"])
        self.assertIsNone(state["activeCmdId"])
        self.sim.reobserve("job-1", "OK")
        self.assertTrue(self.poll("poll-final")["ready"])

    def test_health_failure_never_reports_ready(self):
        for failure in ("robot_online", "robot_fault", "camera", "connection"):
            sim = R4Simulator(lambda c, b: None, clock=lambda: self.now)
            if failure == "robot_online":
                sim.robot_online = False
            elif failure == "robot_fault":
                sim.robot_fault = True
            elif failure == "camera":
                sim.last_frame -= 2
            else:
                sim.disconnect()
            self.assertFalse(sim.snapshot()["healthy"], failure)
            self.assertFalse(sim.snapshot()["ready"], failure)

    def test_robot_error_during_motion_is_unhealthy_and_held(self):
        self.sim.receive(self.command)
        self.sim.advance()
        self.sim.advance()
        self.sim.robot_fault = True
        self.sim.advance()
        state = self.poll()
        self.assertFalse(state["healthy"])
        self.assertFalse(state["ready"])
        self.assertFalse(state["busy"])
        self.assertIsNone(state["activeCmdId"])
        self.assertTrue(state["heldForReview"])
        self.assertFalse(self.bodies("status", "DONE"))

    def test_query_id_collision_cannot_overwrite_job_result(self):
        self.sim.receive(self.command)
        self.finish()
        self.poll("job-1")
        self.assertEqual("DONE", self.sim.previous_result("job-1")["reply"]["status"])
        self.sim.receive(self.command)
        self.assertEqual("DONE", self.messages[-1][1]["status"])
        self.assertEqual(1, self.sim.executions)

    def test_rejected_new_job_does_not_change_active_cmd_id(self):
        self.sim.receive(self.command)
        self.sim.advance()
        self.sim.advance()
        self.sim.receive(dict(self.command, cmdId="job-2"))
        state = self.poll()
        self.assertTrue(state["healthy"])
        self.assertFalse(state["ready"])
        self.assertEqual("job-1", state["activeCmdId"])

    def test_reconnect_after_failed_job_does_not_claim_active_or_ready(self):
        self.sim.receive(self.command)
        self.sim.advance()
        self.sim.advance()
        self.sim.disconnect()
        self.sim.reconnect()
        state = self.poll()
        self.assertFalse(state["ready"])
        self.assertFalse(state["busy"])
        self.assertIsNone(state["activeCmdId"])
        self.assertTrue(state["heldForReview"])
        self.assertEqual("ERR", self.sim.previous_result("job-1")["reply"]["status"])

    def test_unknown_gripper_never_allows_new_job(self):
        self.sim.gripper = "UNKNOWN"
        self.assertFalse(self.poll()["ready"])

    def test_invalid_payloads_do_not_start_operations(self):
        for body in (None, [], {}, {"cmdId": "bad", "cmd": "RUN"},
                     dict(self.command, targetAngleDeg=True),
                     dict(self.command, targetAngleDeg=float("nan"))):
            self.sim.receive(body)
        self.assertIsNone(self.sim.active)
        self.assertEqual(0, self.sim.executions)

    def test_production_topics_are_rejected(self):
        for prefix in ("line/r4", "sim", "sim/", "sim/r4/#", "sim//r4"):
            with self.assertRaises(ValueError):
                checked_prefix(prefix)
        self.assertEqual("sim/r4", checked_prefix("sim/r4"))

    def test_wire_json_is_bounded_and_finite(self):
        for payload in (b'{"n": NaN}', b"[", b"x" * 16385, b"\xff"):
            with self.assertRaises((ValueError, UnicodeError)):
                parse_json(payload)


if __name__ == "__main__":
    unittest.main()
