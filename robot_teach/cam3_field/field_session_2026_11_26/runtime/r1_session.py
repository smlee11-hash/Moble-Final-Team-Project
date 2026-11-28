"""R1 owns the destination; the final CAM3 runtime owns hardware motion."""
from dataclasses import dataclass
import math
import queue

import r4_auto_cycle_pallet as core
from r4_ng_conveyor import validate_route
from robot_teach.cam3_field.r1_link import EVENT, REPLY, MAX_STATUS_AGE, REPORT_INTERVAL, Station


@dataclass
class Transfer:
    cmd_id: str
    slot: str | None
    deadline: float
    cycle: core.Cycle | None = None
    stage: str = "PICKING"


class DockLink:
    def __init__(self, link, dock):
        self.link, self.dock = link, dock

    def send(self, command):
        if command["action"] == "pick":
            command = dict(command, lineDock=self.dock)
        self.link.send(command)

    def stop(self):
        self.link.stop()


class R1Session:
    def __init__(self, args, records, ng_data, broker, disc_reader, link_factory=core.Link):
        self.args, self.records, self.ng_data = args, records, ng_data
        self.broker, self.disc_reader, self.link_factory = broker, disc_reader, link_factory
        self.station = Station(broker.publish)
        self.generation = broker.generation
        self.link = self.job = None
        self.faulted = self.standby = False
        self.last_status = self.last_query = self.last_report = -math.inf
        self.status_pending = False
        self.report = None
        self.replies = {}
        self.message = "R1: press G at CENTER to confirm standby."

    def arm(self):
        if self.link is not None or self.faulted:
            return
        if not self.broker.connected:
            self.message = "R1: waiting for MQTT broker."
            return
        for record in self.records.values():
            if record.readiness() != "READY":
                raise ValueError(f"{record.name}: {record.readiness()}")
        a, b = self.records["A"], self.records["B"]
        validate_route(a.field.data, self.ng_data)
        self.link = self.link_factory(
            self.args, a.field.data, a.checks,
            line_routes={"B": {"profile": b.field.data, "checks": b.checks},
                         "NG": self.ng_data["poses"]},
        )
        self.message = "R1: checking Pi, CENTER and open gripper."

    def close(self):
        try:
            if self.link is not None:
                if self.job is not None:
                    self.fail("R4 camera session closed before completion.")
                self.link.close()
        finally:
            self.broker.close()

    def snapshot(self, now):
        healthy = (self.link is not None and self.broker.connected and not self.faulted
                   and self.broker.generation == self.generation
                   and now - self.last_status <= MAX_STATUS_AGE)
        busy = self.job is not None and self.job.stage != "VERIFY_SLOT"
        at_standby = healthy and self.standby and self.job is None
        return {"healthy": healthy, "ready": at_standby, "atStandby": at_standby,
                "busy": busy, "gripperEmpty": at_standby,
                "activeCmdId": self.job.cmd_id if busy else None}

    def reply(self, cmd_id, status, **fields):
        body = {"cmdId": cmd_id, "status": status, **fields}
        self.replies[cmd_id] = body
        self.broker.publish(REPLY, body)

    def verified(self, job, state):
        self.broker.publish(EVENT, {"type": "SLOT_VERIFIED", "cmdId": job.cmd_id,
                                    "slot": job.slot, "state": state, "angleResult": "UNKNOWN"})

    def fail(self, reason):
        if self.faulted:
            return
        self.faulted, self.standby = True, False
        self.message = "R1 HOLD: " + reason
        print(self.message, flush=True)
        if self.link is not None:
            self.link.stop()
        if self.job:
            if self.job.stage == "VERIFY_SLOT":
                self.verified(self.job, core.UNKNOWN)
            else:
                self.reply(self.job.cmd_id, "ERR", reason=reason)
            self.job = None

    def command(self, body, now):
        cmd_id = body.get("cmdId")
        if not isinstance(cmd_id, str) or not 0 < len(cmd_id) <= 256:
            return
        command = body.get("cmd")
        if command == "STATE?":
            self.broker.publish(REPLY, {"type": "STATE", "cmdId": cmd_id, **self.snapshot(now)})
            return
        if cmd_id in self.replies:
            self.broker.publish(REPLY, self.replies[cmd_id])
            return
        try:
            if command not in ("PICK_OK", "PICK_NG"):
                raise ValueError("Unsupported R1 command.")
            if not self.snapshot(now)["ready"]:
                raise ValueError("Robot is not ready at CENTER.")
            source = self.records["A"].scene
            if source.pick_center is None or not self.station.matches(body.get("arrivalId")):
                raise ValueError("Fresh, matching numbered wafer required at pickup.")
            if command == "PICK_NG":
                job = Transfer(cmd_id, None, now + 120)
            else:
                goal = body.get("slot")
                if not isinstance(goal, str) or len(goal) != 2 or goal[0] not in self.records or goal[1] not in core.SLOTS:
                    raise ValueError("R1 must reserve a pocket A1-A4 or B1-B4.")
                angle = body.get("targetAngleDeg")
                if type(angle) not in (int, float) or angle != 0:
                    raise ValueError("Only the taught screen-up recipe (R1 targetAngleDeg=0) is supported.")
                record = self.records[goal[0]]
                scene = record.scene
                if not scene.pallet_visible or scene.slot_states[int(goal[1])-1] != core.EMPTY:
                    raise ValueError(f"{goal} is not confirmed EMPTY.")
                if (scene.pick_center is None or math.dist(scene.pick_center, source.pick_center) > 3
                        or scene.wafer_alignment is None):
                    raise ValueError("Stable wafer notch required for screen-up placement.")
                if scene.pallet_offsets is None:
                    raise ValueError("Stable pallet correction unavailable.")
                record.field.corrected_place(goal[1], scene.pallet_offsets[int(goal[1])-1])
                cycle = core.Cycle(record.field, DockLink(self.link, goal[0]), require_pick_clear=True)
                cycle.arm(True, target_slot=goal[1])
                job = Transfer(cmd_id, goal, now + 120, cycle)
        except ValueError as exc:
            self.reply(cmd_id, "ERR", reason=str(exc))
            return
        self.job, self.standby = job, False
        self.reply(cmd_id, "ACK")
        if job.slot is None:
            self.link.send({"action": "ng_pick", "pixel": list(source.pick_center)})

    def handle_event(self, event, now):
        kind = event["event"]
        if kind == "FAULT":
            self.fail(event["detail"])
        elif kind in ("STATUS", "HEALTH"):
            self.last_status = now
            if kind == "STATUS":
                self.status_pending = False
                if self.job is None:
                    self.standby = event.get("atStandby") is True
                    self.message = ("R1 ready: waiting for a wafer and R1 request."
                                    if self.standby else "R1: verify CENTER and open empty gripper.")
        elif self.job:
            job = self.job
            if kind in ("AT_PICK_ABOVE", "AT_HOLD", "AT_CENTER"):
                self.last_status = now
                for record in self.records.values():
                    record.vision.history.clear()
                    record.notch_history.clear()
            if job.slot is not None:
                expected = {"AT_PICK_ABOVE": "PICKING", "AT_HOLD": "PICKING", "AT_CENTER": "PLACING"}
                if kind not in expected or job.cycle.state != expected[kind]:
                    self.fail("Unexpected Pi event during pallet transfer: " + kind)
                    return
                job.cycle.tick(self.records[job.slot[0]].scene, event=event, now=now)
                if kind == "AT_CENTER":
                    job.stage = "VERIFY_SLOT"
                    self.reply(job.cmd_id, "DONE")
            elif kind == "AT_PICK_ABOVE" and job.stage == "PICKING":
                job.stage, job.deadline = "VERIFY_PICK", now + 5
            elif kind == "NG_RELEASED" and job.stage == "PLACING":
                job.stage = "RELEASED"
                self.broker.publish(EVENT, {"type": "RELEASED", "cmdId": job.cmd_id})
            elif kind == "AT_CENTER" and job.stage == "RELEASED":
                self.broker.publish(EVENT, {"type": "CLEAR_AUX", "cmdId": job.cmd_id})
                self.reply(job.cmd_id, "DONE")
                self.job = None
                self.message = "R1 NG: returned to CENTER."
            else:
                self.fail("Unexpected Pi event during NG transfer: " + kind)

    def observe_station(self, frame, now):
        a = self.records["A"]
        scene = a.scene
        clear = self.snapshot(now)["atStandby"]
        number = None
        if clear and scene.pick_center is not None:
            vision = a.vision
            roi = vision.regions["PICK"]
            _, contour = core.find_wafer(vision.cv2, vision.adjust(frame), roi)
            if contour is not None:
                number = self.disc_reader(frame, roi, contour)
        self.station.observe(now, scene.pick_center if clear else None,
                             number, clear and scene.pick_cleared)
        report = tuple((name, clear and record.scene.pallet_visible,
                        tuple(record.scene.slot_states) if clear and record.scene.pallet_visible else (core.UNKNOWN,)*4)
                       for name, record in self.records.items())
        if report != self.report or now - self.last_report >= REPORT_INTERVAL:
            for name, visible, states in report:
                for index, state in enumerate(states, 1):
                    self.broker.publish(EVENT, {"type": "SLOT_STATE", "dock": name, "slot": f"{name}{index}",
                                                "state": state, "palletPresent": True if visible else None})
            self.report, self.last_report = report, now

    def advance(self, now):
        job = self.job
        if job is None:
            return
        if not self.broker.connected or self.broker.generation != self.generation:
            self.fail("MQTT connection changed. Inspect equipment before restarting R1.")
        elif now >= job.deadline:
            self.fail("Pi transfer or fresh pickup verification timed out.")
        elif job.cycle is not None:
            job.cycle.tick(self.records[job.slot[0]].scene, now=now)
            self.message = job.slot[0] + " | " + job.cycle.message
            if job.cycle.state == "FAULT":
                self.fail(job.cycle.message)
            elif job.cycle.state == "DONE" and job.stage == "VERIFY_SLOT":
                self.verified(job, core.OCCUPIED)
                self.job = None
        elif job.stage == "VERIFY_PICK":
            self.message = "R1 NG: checking the pickup station is empty."
            if self.records["A"].scene.pick_cleared:
                self.link.send({"action": "ng_place"})
                job.stage, job.deadline = "PLACING", now + 120

    def tick(self, frame, now):
        try:
            if not self.broker.connected or self.broker.generation != self.generation:
                if self.link is not None:
                    self.fail("MQTT connection changed. Inspect equipment before restarting R1.")
                else:
                    self.generation = self.broker.generation
                    self.station = Station(self.broker.publish)
            fresh = True
            if self.link is not None and not self.faulted:
                for _ in range(32):
                    try:
                        event = self.link.inbox.get_nowait()
                    except queue.Empty:
                        break
                    if event["event"] in ("AT_PICK_ABOVE", "AT_HOLD", "AT_CENTER"):
                        fresh = False
                    if event["event"] != "READY":
                        self.handle_event(event, now)
                    if self.faulted:
                        break
            # The frame was captured before receiving the waypoint; discard it.
            if fresh:
                self.observe_station(frame, now)
                self.advance(now)
            for _ in range(32):
                try:
                    generation, body = self.broker.commands.get_nowait()
                except queue.Empty:
                    break
                if self.broker.connected and generation == self.broker.generation:
                    self.command(body, now)
            if fresh and self.job and self.job.cycle and self.job.cycle.state == "WAIT":
                self.advance(now)
            at_rest = self.job is None or self.job.stage == "VERIFY_SLOT"
            if self.link is not None and at_rest and not self.faulted:
                if self.status_pending and now - self.last_query >= 12:
                    self.fail("Pi status reply timed out.")
                elif not self.status_pending and now - self.last_query >= 0.5:
                    self.link.send({"action": "status"})
                    self.last_query, self.status_pending = now, True
        except (OSError, ValueError, RuntimeError) as exc:
            self.fail(str(exc))
