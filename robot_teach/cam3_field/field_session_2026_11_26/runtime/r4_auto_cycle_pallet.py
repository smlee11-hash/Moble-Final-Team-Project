"""R4 CAM3 single-wafer automatic bench cycle."""
import argparse
import base64
from datetime import datetime, timezone
from collections import deque
import hashlib
from itertools import combinations
import json
import math
from pathlib import Path
import queue
import runpy
import shlex
import signal
import statistics
import subprocess
import sys
import threading
import time
from types import SimpleNamespace

EMPTY, OCCUPIED, UNKNOWN = "EMPTY", "OCCUPIED", "UNKNOWN"
PI_FOLDER = "./test/field_p1_retry_RXDa2t"
SLOTS = ("1", "2", "3", "4")
GRIPPER_FEEDBACK_MAX = 110  # Measured feedback only; SDK command limits stay unchanged.


def vector(values, size):
    if (not isinstance(values, (list, tuple)) or len(values) != size
            or not all(type(v) in (int, float) and math.isfinite(v) for v in values)):
        raise ValueError(f"Expected {size} finite numeric values.")
    return list(values)


def positive(value):
    if type(value) not in (int, float) or not math.isfinite(value) or value <= 0:
        raise ValueError("Expected a positive finite tolerance.")
    return value


class Pickup:
    """A local horizontal fit with an independent physical check."""
    def __init__(self, source):
        samples = [vector(sample, 4) for sample in source["samples"]]
        if len(samples) != 3 or not samples[1][0] < samples[0][0] < samples[2][0]:
            raise ValueError("Calibration samples must be ordered P0, left, right.")
        self.origin = samples[0]
        self.min_u, self.max_u = samples[1][0], samples[2][0]
        self.y_tolerance = positive(source["yTolerancePx"])
        self.max_error = positive(source["maxErrorMm"])
        self.max_offset = positive(source["maxOffsetMm"])
        if any(abs(s[1] - self.origin[1]) > self.y_tolerance for s in samples):
            raise ValueError("Calibration samples differ too much vertically.")
        du = [sample[0] - self.origin[0] for sample in samples[1:]]
        self.slope = [sum(d * (s[axis] - self.origin[axis]) for d, s in zip(du, samples[1:]))
                      / sum(d*d for d in du) for axis in (2, 3)]
        if math.hypot(*self.slope) == 0:
            raise ValueError("No measurable robot displacement in the horizontal calibration.")
        check = vector(source["check"], 4)
        if check[0] in [s[0] for s in samples]:
            raise ValueError("The verification sample must use a different position.")
        for u, v, x, y in [*samples, check]:
            dx, dy = self.offset(u, v)
            if math.hypot(self.origin[2] + dx - x, self.origin[3] + dy - y) > self.max_error:
                raise ValueError("Horizontal calibration check exceeded the allowed error.")

    def offset(self, u, v):
        vector([u, v], 2)
        if not self.min_u <= u <= self.max_u or abs(v - self.origin[1]) > self.y_tolerance:
            raise ValueError("Wafer outside measured pickup range.")
        dx, dy = (m * (u - self.origin[0]) for m in self.slope)
        if math.hypot(dx, dy) > self.max_offset:
            raise ValueError("Pickup offset exceeded the verified motion range.")
        return dx, dy

    def targets(self, center, nominal, raised_z):
        dx, dy = self.offset(*center)
        x, y, z, rx, ry, rz = nominal
        return ([round(x+dx, 2), round(y+dy, 2), raised_z, rx, ry, rz],
                [round(x+dx, 2), round(y+dy, 2), z, rx, ry, rz])


def profile_digest(profile):
    return hashlib.sha256(json.dumps(profile, sort_keys=True).encode("utf-8")).hexdigest()


def vector_near(actual, target, mm, degrees):
    if math.dist(actual[:3], target[:3]) > mm:
        return False
    return all(abs((a-b+180) % 360 - 180) <= degrees for a, b in zip(actual[3:], target[3:]))


class FixedPickup:
    """A presence signal triggers the taught joint route, independent of image position."""
    def __init__(self, data):
        self.origin = vector(data.get("origin", [0, 0]), 2)
        self.min_u = self.max_u = self.origin[0]

    def offset(self, u, v):
        vector([u, v], 2)
        return 0.0, 0.0


def motion_speed(value):
    if type(value) is not int or not 1 <= value <= 100:
        raise ValueError("Robot SDK speed must be an integer from 1 to 100.")
    return value


class Field:
    def __init__(self, data):
        self.data = data
        self.frame = tuple(vector(data["frame"], 2))
        if any(type(v) is not int or v <= 0 for v in self.frame):
            raise ValueError("Invalid camera frame size.")
        self.fixed_pick = data.get("pickupMode") == "fixed"
        if self.fixed_pick:
            self.pick = FixedPickup(data["pickup"])
            self.pick_joints = vector(data["pickJoints"], 6)
        else:
            self.pick = Pickup(data["pickup"])
            self.nominal = vector(data["pickCoords"], 6)
            if math.dist(self.nominal[:2], self.pick.origin[2:]) > self.pick.max_error:
                raise ValueError("P0 teaching does not match the camera origin calibration.")
            self.raised_z = self.nominal[2] + positive(data["liftMm"])
        self.center = vector(data["centerJoints"], 6)
        self.above = vector(data["aboveJoints"], 6)
        if self.center == self.above or (self.fixed_pick and self.above == self.pick_joints):
            raise ValueError("Teach CENTER, pickup approach and pickup separately.")
        self.travel_speed = motion_speed(data.get("travelSpeed", 10))
        self.near_speed = motion_speed(data.get("nearSpeed", 10))
        self.pickup_speed = motion_speed(data.get("pickupSpeed", self.near_speed))
        self.gripper_speed = motion_speed(data.get("gripperSpeed", 20))
        self.direct_transfer = data.get("directTransfer", False)
        self.fast_transitions = data.get("fastTransitions", False)
        if type(self.direct_transfer) is not bool or type(self.fast_transitions) is not bool:
            raise ValueError("Transfer and timing options must be boolean.")
        if self.direct_transfer and not self.fixed_pick:
            raise ValueError("Direct transfer requires the taught fixed pickup route.")
        self.slots = {key: (vector(data["slots"][key]["above"], 6),
                            vector(data["slots"][key]["place"], 6)) for key in SLOTS}
        if any(a == b for a, b in self.slots.values()) or len({tuple(p) for _, p in self.slots.values()}) != 4:
            raise ValueError("Teach separate approach and distinct drop poses for all four pockets.")
        self.pose_mm = positive(data["poseToleranceMm"])
        self.pose_deg = positive(data["poseToleranceDeg"])
        raw_jaws = data.get("jawReferences")
        self.jaw_references = None if self.fixed_pick and raw_jaws is None else vector(raw_jaws, 2)
        if self.jaw_references is not None:
            validate_jaw_references(*self.jaw_references)
        self.pallet_correction = data.get("palletCorrection")
        if self.pallet_correction is not None:
            correction = self.pallet_correction
            self.pallet_limit = positive(correction["maxAxisOffsetMm"])
            if self.pallet_limit > 30:
                raise ValueError("Pallet correction must be at most 30 mm per axis.")
            self.pallet_poses = {}
            for slot in SLOTS:
                measured = correction["poses"][slot]
                high = vector(measured["above"], 6)
                drop = vector(measured["place"], 6)
                if high[2] <= drop[2]:
                    raise ValueError(f"A{slot} approach must be above the drop height.")
                self.pallet_poses[slot] = high, drop
        self.digest = profile_digest(data)

    def corrected_place(self, slot, offset):
        if self.pallet_correction is None or offset is None:
            raise ValueError("Measured pallet correction is required.")
        dx, dy = vector(offset, 2)
        if max(abs(dx), abs(dy)) > self.pallet_limit:
            raise ValueError(f"A{slot} is outside the verified pallet correction range.")
        high, drop = self.pallet_poses[slot]
        return tuple([pose[0] + dx, pose[1] + dy, *pose[2:]] for pose in (high, drop))

    def certified(self, checks):
        nominal = dict(self.data)
        nominal.pop("palletCorrection", None)
        relative = self.pallet_correction and self.pallet_correction.get("mode") == "relative-taught"
        expected = profile_digest(nominal) if relative else self.digest
        return (checks.get("profile") == expected
                and set(checks.get("slots", ())) == set(SLOTS)
                and (self.pallet_correction is None or relative
                     or checks.get("pallet_axis_limit_mm") == self.pallet_limit))


def validate_jaw_references(closed, opened):
    if not 0 <= closed < opened <= GRIPPER_FEEDBACK_MAX or opened - closed <= 10:
        raise ValueError("Invalid measured empty-closed and open gripper references.")


def announce_full():
    print("PALLET A FULL: A1, A2, A3, A4 confirmed; arm at CENTER.", flush=True)
    if sys.platform == "win32":
        import winsound
        try:
            winsound.MessageBeep(winsound.MB_ICONEXCLAMATION)
        except RuntimeError:
            pass


class Cycle:
    """Require separate observations for transfer completion and actual placement."""
    def __init__(self, field, link, ordered=False, notify=announce_full):
        self.field, self.link = field, link
        self.ordered, self.notify = ordered, notify
        self.state, self.message = "IDLE", "Press G to arm one cycle"
        self.slot, self.deadline = None, None
        self.next_index = 0
        self.correct_pallet = getattr(field, "pallet_correction", None) is not None
        self.reserved_offset = None
        self.target_slot = None

    def arm(self, ready, target_slot=None):
        if self.state not in ("IDLE", "DONE") or not ready:
            return
        if target_slot is not None and (self.ordered or target_slot not in SLOTS):
            raise ValueError("Invalid line pocket.")
        self.target_slot = target_slot
        self.state, self.message = "WAIT", "Waiting for a stable wafer and an empty A pocket"

    def next(self, ready):
        if self.ordered and self.state == "DONE" and ready:
            self.arm(True)
            print(f"NEXT accepted: waiting for wafer to place in A{SLOTS[self.next_index]}.", flush=True)
        else:
            print("NEXT ignored. Wait for verified placement and CENTER.", flush=True)

    def fault(self, message):
        self.state, self.message = "FAULT", message
        print("CYCLE HOLD:", message, flush=True)
        self.link.stop()

    def tick(self, scene, event=None, now=None):
        now = time.monotonic() if now is None else now
        if self.state in ("FAULT", "FULL"):
            return
        if event and event["event"] == "FAULT":
            self.fault(event["detail"])
            return
        if self.state == "WAIT" and scene.pick_center is not None and scene.pallet_visible:
            if self.ordered:
                slot = SLOTS[self.next_index]
                if self.next_index == 0 and scene.slot_states != (EMPTY,) * 4:
                    self.message = "Confirm all four A pockets are empty before A1"
                    return
                if scene.slot_states[self.next_index] != EMPTY:
                    self.message = f"A{slot} is not verified EMPTY; waiting"
                    return
            elif self.target_slot is not None:
                slot = self.target_slot if scene.slot_states[int(self.target_slot)-1] == EMPTY else None
            else:
                slot = next((str(i) for i, s in enumerate(scene.slot_states, 1) if s == EMPTY), None)
            if slot is not None:
                try:
                    self.field.pick.offset(*scene.pick_center)
                    if self.correct_pallet:
                        if scene.pallet_offsets is None:
                            raise ValueError("Waiting for stable, calibrated pallet position.")
                        self.reserved_offset = scene.pallet_offsets[int(slot) - 1]
                        self.field.corrected_place(slot, self.reserved_offset)
                except ValueError as exc:
                    self.message = str(exc)
                    return
                alignment = getattr(scene, "wafer_alignment", None)
                if getattr(scene, "wafer_alignment_enabled", False) and alignment is None:
                    self.message = "Waiting for 3 stable notch frames (target: screen UP)"
                    return
                command = {"action": "pick", "pixel": list(scene.pick_center)}
                if alignment is not None:
                    command["waferAlignment"] = alignment
                if self.correct_pallet:
                    command["plannedSlot"] = slot
                    command["plannedOffset"] = self.reserved_offset
                self.link.send(command)
                self.slot, self.state = slot, "PICKING"
                self.message = f"Picking; reserved A screen slot {slot}"
        elif self.state == "PICKING" and event and event["event"] in ("AT_HOLD", "AT_PICK_ABOVE"):
            self.state, self.deadline = "VERIFY_PICK", now + 5
            self.message = ("At pickup ABOVE; checking pallet target"
                            if getattr(self.field, "direct_transfer", False)
                            else "At CENTER; checking pickup tray clear and target empty")
        elif self.state == "VERIFY_PICK":
            if now > self.deadline:
                self.fault("Stable pallet or empty target not verified. Holding state retained."
                           if getattr(self.field, "direct_transfer", False)
                           else "Clear pickup tray or empty target not verified. Holding state retained.")
            elif ((getattr(self.field, "direct_transfer", False) or scene.pick_cleared)
                  and scene.pallet_visible
                  and scene.slot_states[int(self.slot)-1] == EMPTY):
                command = {"action": "place", "slot": self.slot}
                if self.correct_pallet:
                    if scene.pallet_offsets is None:
                        return
                    offset = scene.pallet_offsets[int(self.slot) - 1]
                    try:
                        self.field.corrected_place(self.slot, offset)
                    except ValueError as exc:
                        self.fault(str(exc))
                        return
                    # A fresh stable observation supersedes the pre-pick pose.
                    # Keep the calibrated range and robot IK checks, but allow
                    # the tracked pallet to settle or shift while picking.
                    if math.dist(offset, self.reserved_offset) > 0.5:
                        print(f"PALLET REPLAN A{self.slot}: {self.reserved_offset} -> {offset} mm", flush=True)
                    self.reserved_offset = list(offset)
                    command["offset"] = offset
                self.link.send(command)
                self.state, self.message = "PLACING", f"Placing into A screen slot {self.slot}"
        elif self.state == "PLACING" and event and event["event"] == "AT_CENTER":
            self.state, self.deadline = "VERIFY_SLOT", now + 5
            self.message = f"At CENTER; checking A screen slot {self.slot}"
        elif self.state == "VERIFY_SLOT":
            if now > self.deadline:
                self.fault("Arm returned to CENTER; placement remains unverified.")
            elif (scene.pallet_visible
                  and scene.slot_states[int(self.slot)-1] == OCCUPIED):
                if self.ordered:
                    self.next_index += 1
                    if self.next_index < len(SLOTS):
                        self.state, self.message = "DONE", f"A{self.slot} verified at CENTER. Place next wafer and type NEXT or press N in CAM3"
                        print(self.message, flush=True)
                    else:
                        self.state, self.deadline = "VERIFY_FULL", now + 5
                        self.message = "A4 verified at CENTER; checking all four pockets"
                else:
                    self.state, self.message = "DONE", f"A screen slot {self.slot} OCCUPIED; arm at CENTER"
        elif self.state == "VERIFY_FULL":
            if scene.pallet_visible and scene.slot_states == (OCCUPIED,) * 4:
                self.state, self.message = "FULL", "PALLET A FULL - four pockets verified"
                self.notify()
                self.link.stop()
            elif now > self.deadline:
                self.fault("A4 placed, but full pallet status is unverified.")


class PiRobot:
    def __init__(self, field, cancelled, heartbeat=None, serial_device="/dev/ttyAMA0", progress=None):
        from pymycobot import MyCobot280
        trial = runpy.run_path("16_box_to_pallet.py")
        helper = trial["load_helper"]()
        self.field, self.cancelled, self.helper = field, cancelled, helper
        self.heartbeat = heartbeat
        outer = self
        class CheckedBench(helper.Bench):
            def error_check(self):
                outer.check_cancel()
                super().error_check()
                if progress is not None:
                    progress()
        self.bench = CheckedBench(MyCobot280(serial_device, 1000000))
        self.robot = self.bench.robot
        helper.GRIPPER_SPEED = field.gripper_speed
        self.engaged = False
        self.jaw_references = field.jaw_references
        for angles in (field.center, field.above, *(p for route in field.slots.values() for p in route)):
            helper.validate_pose(angles)
        if field.fixed_pick:
            helper.validate_pose(field.pick_joints)

    def check_cancel(self):
        if self.cancelled.is_set():
            raise RuntimeError("Stop requested or PC connection closed.")
        if self.heartbeat is not None and time.monotonic() - self.heartbeat[0] > 2.0:
            raise RuntimeError("CAM3 updates stopped. Motion cancelled.")

    def ready(self):
        self.check_cancel()
        self.bench.ready()
        if self.robot.is_moving() != 0:
            raise RuntimeError("Idle feedback unavailable.")

    def at_line_standby(self):
        self.ready()
        if (self.robot.is_all_servo_enable() != 1
                or self.helper.delta(self.bench.angles(), self.field.center) > self.field.pose_deg):
            return False
        return self.jaw_references is not None and abs(self.jaw_value() - self.jaw_references[1]) <= 5

    def prepare(self):
        self.ready()
        if self.helper.delta(self.bench.angles(), self.field.center) > self.field.pose_deg:
            raise RuntimeError("Start the cycle at the taught CENTER.")
        if self.robot.is_all_servo_enable() != 1:
            raise RuntimeError("Servo hold unconfirmed.")
        self.engaged = True
        if self.robot.stop() != 1 or self.robot.is_paused() != 1 or self.robot.clear_queue() != 1:
            raise RuntimeError("Queue clear unconfirmed.")
        self.ready()
        if (self.robot.is_paused() != 1
                or self.helper.delta(self.bench.angles(), self.field.center) > self.field.pose_deg):
            raise RuntimeError("Paused CENTER unconfirmed before resume.")
        if self.robot.resume() != 1:
            raise RuntimeError("Resume unconfirmed.")
        self.ready()
        if self.robot.is_paused() != 0 or self.helper.delta(self.bench.angles(), self.field.center) > self.field.pose_deg:
            raise RuntimeError("CENTER changed during resume.")

    def move(self, goal, cartesian=False, near=False, pickup=False):
        self.ready()
        speed = self.field.near_speed if near else self.field.travel_speed
        if pickup:
            speed = self.field.pickup_speed
        if self.robot.is_paused() != 0:
            raise RuntimeError("Robot motion is paused.")
        if cartesian:
            within = lambda values: vector_near(values, goal, self.field.pose_mm, self.field.pose_deg)
            read = self.robot.get_coords
            reply = self.robot.send_coords(goal, speed, 1)
        else:
            within = lambda values: self.helper.delta(values, goal) <= self.field.pose_deg
            read = self.robot.get_angles
            reply = self.robot.send_angles(goal, speed)
        if reply != 1:
            raise RuntimeError("Motion command not acknowledged.")
        until, settled = time.monotonic() + 30, 0
        while time.monotonic() < until:
            self.bench.error_check()
            values = read()
            good = self.helper.valid(values) and within(values) and self.robot.is_moving() == 0
            settled = settled + 1 if good else 0
            if settled >= 2:
                return
            self.cancelled.wait(0.05 if self.field.fast_transitions else 0.2)
        raise RuntimeError("Arrival unconfirmed.")

    def jaw_value(self):
        samples = []
        for index in range(3):
            self.bench.error_check()
            samples.append(self.robot.get_gripper_value())
            if index < 2:
                self.cancelled.wait(0.03 if self.field.fast_transitions else 0.15)
        if any(type(v) is not int or not 0 <= v <= GRIPPER_FEEDBACK_MAX for v in samples) or max(samples) - min(samples) > 2:
            raise RuntimeError("Gripper feedback unconfirmed.")
        return statistics.median(samples)

    def measure_jaws(self):
        if self.field.fast_transitions:
            closed = self.fast_gripper(True)
            opened = self.fast_gripper(False)
            validate_jaw_references(closed, opened)
            self.jaw_references = closed, opened
            return
        if not self.bench.gripper(True):
            raise RuntimeError("Empty gripper close at CENTER not confirmed.")
        closed = self.jaw_value()
        if not self.bench.gripper(False):
            raise RuntimeError("Gripper opening at CENTER not confirmed.")
        opened = self.jaw_value()
        validate_jaw_references(closed, opened)
        self.jaw_references = closed, opened

    def fast_gripper(self, close, contact=False):
        """Wait for stable feedback rather than a fixed two-second dwell."""
        initial = self.initial_gripper_value(close)
        self.bench.commanded = True
        if self.robot.set_gripper_state(1 if close else 0, self.field.gripper_speed) == -1:
            raise RuntimeError("Gripper response failed; will not resend.")
        started = time.monotonic()
        previous, stable, stopped, changed = None, 0, 0, False
        while time.monotonic() - started < 4:
            self.bench.error_check()
            value = self.robot.get_gripper_value()
            moving = self.robot.is_gripper_moving()
            if type(value) is not int or not 0 <= value <= GRIPPER_FEEDBACK_MAX or moving not in (0, 1):
                self.gripper_diagnostic(phase='AFTER_CLOSE' if close else 'AFTER_OPEN',
                    returned=repr(value)[:128],moving=repr(moving)[:64],commandSent=True)
                previous,stable,stopped=None,0,0
                self.cancelled.wait(0.05)
                continue
            elapsed = time.monotonic() - started
            changed = changed or moving == 1 or abs(value-initial) > 1
            stable = stable + 1 if previous is not None and abs(value-previous) <= 1 else 0
            stopped = stopped + 1 if moving == 0 else 0
            previous = value
            if stable >= 2 and elapsed >= 0.25:
                if contact:
                    closed, opened = self.jaw_references
                    if closed + 5 < value < opened - 5:
                        return value
                    if (stopped >= 2 and changed) or elapsed >= 0.6:
                        raise RuntimeError("No intermediate jaw contact. Wafer pickup unconfirmed.")
                elif stopped >= 2 and (changed or elapsed >= 0.6):
                    return value
            self.cancelled.wait(0.05)
        raise RuntimeError("Stable gripper feedback timed out.")

    def gripper_diagnostic(self, **fields):
        callback=getattr(self,'diagnostic',None)
        if callback is not None:
            callback('GRIPPER_FEEDBACK',context=getattr(self,'gripper_context',None),**fields)

    def initial_gripper_value(self, close):
        """Retry only read-only feedback. Never resend an open/close command."""
        deadline=time.monotonic()+2.0
        recovered=[];last=None;phase='BEFORE_CLOSE' if close else 'BEFORE_OPEN'
        for attempt in range(1,4):
            self.check_cancel()
            if time.monotonic()>=deadline:break
            self.bench.error_check()
            packets=[];original=getattr(self.robot,'_read',None)
            def read(*args,**kwargs):
                self.check_cancel()
                remaining=deadline-time.monotonic()
                if remaining<=0:raise TimeoutError('Gripper read budget expired')
                kwargs['timeout']=min(kwargs.get('timeout') or .5,remaining)
                start=time.monotonic();data=original(*args,**kwargs)
                packets.append(dict(genre=args[0] if args else None,
                    readMs=round((time.monotonic()-start)*1000,2),
                    hex=data.hex()[:160] if isinstance(data,bytes) else repr(data)[:160]))
                self.check_cancel()
                return data
            started=time.monotonic();error=None
            try:
                if callable(original):self.robot._read=read
                last=self.robot.get_gripper_value()
            except OSError as exc:
                last=None;error=type(exc).__name__+': '+str(exc)
            finally:
                if callable(original):self.robot._read=original
            self.check_cancel()
            good=type(last) is int and 0<=last<=GRIPPER_FEEDBACK_MAX and time.monotonic()<=deadline
            self.gripper_diagnostic(phase=phase,attempt=attempt,returned=repr(last)[:128],
                returnedType=type(last).__name__,valid=good,error=error,
                queryMs=round((time.monotonic()-started)*1000,2),packets=packets,commandSent=False)
            if good:
                if attempt==1:return last
                recovered.append(last)
                if len(recovered)>=2 and abs(recovered[-1]-recovered[-2])<=2:return last
            else:recovered.clear()
            if attempt<3:self.cancelled.wait(min(.08,max(0,deadline-time.monotonic())))
        raise RuntimeError('Initial gripper feedback unavailable; phase=%s, last=%r; no gripper command sent.'%(phase,last))

    def gripper(self, close):
        if self.robot.is_paused() != 0:
            raise RuntimeError("Robot motion is paused.")
        if self.field.fast_transitions:
            value = self.fast_gripper(close, contact=close)
            result = True
        else:
            result = self.bench.gripper(close)
            value = self.jaw_value()
        closed, opened = self.jaw_references
        if close:
            if not closed + 5 < value < opened - 5:
                raise RuntimeError("No intermediate jaw contact. Wafer pickup unconfirmed.")
        elif not result or abs(value - opened) > 5:
            raise RuntimeError("Gripper did not reach the measured open position.")

    def pick(self, pixel, dry=False):
        self.field.pick.offset(*pixel)
        self.prepare()
        if not dry:
            if self.jaw_references is None:
                self.measure_jaws()
            else:
                self.gripper_context='PICK_OPEN_AT_CENTER'
                self.gripper(False)
        self.move(self.field.above, pickup=True)
        if self.field.fixed_pick:
            self.move(self.field.pick_joints, near=True, pickup=True)
            if not dry:
                self.gripper_context='PICK_CLOSE_AT_PICK'
                self.gripper(True)
            self.move(self.field.above, near=True, pickup=True)
        else:
            self.cartesian_pick(pixel, dry)
        if not self.field.direct_transfer:
            self.move(self.field.center)

    def cartesian_pick(self, pixel, dry):
        high, low = self.field.pick.targets(pixel, self.field.nominal, self.field.raised_z)
        nominal_high = self.field.nominal.copy()
        nominal_high[2] = self.field.raised_z
        actual = self.robot.get_coords()
        if not self.helper.valid(actual) or not vector_near(actual, nominal_high, self.field.pose_mm, self.field.pose_deg):
            raise RuntimeError("Taught approach does not match its measured Cartesian pose.")
        self.move(high, cartesian=True, near=True, pickup=True)
        self.move(low, cartesian=True, near=True, pickup=True)
        if not dry:
            self.gripper_context='PICK_CLOSE_AT_PICK'
            self.gripper(True)
        self.move(high, cartesian=True, near=True, pickup=True)
        self.move(nominal_high, cartesian=True, near=True, pickup=True)

    def shifted_joints(self, angles, offset):
        self.bench.error_check()
        nominal = self.robot.angles_to_coords(angles)
        self.bench.error_check()
        if not self.helper.valid(nominal):
            raise RuntimeError("Forward kinematics unavailable.")
        target = nominal[:]
        target[0] += offset[0]
        target[1] += offset[1]
        self.bench.error_check()
        solution = self.robot.solve_inv_kinematics(target, angles)
        self.bench.error_check()
        self.helper.validate_pose(solution)
        if self.helper.delta(solution, angles) > 15:
            raise RuntimeError("Correction requires a different arm configuration.")
        verified = self.robot.angles_to_coords(solution)
        self.bench.error_check()
        if not self.helper.valid(verified) or not vector_near(verified, target, .5, 1):
            raise RuntimeError("Inverse kinematics round-trip failed.")
        return solution

    def aligned_wrist(self, seed, alignment):
        """Preserve the first five taught joints; orient the notch with J6 only."""
        import numpy as np
        def rotation(coords):
            x,y,z=np.radians(coords[3:]);cx,sx=math.cos(x),math.sin(x);cy,sy=math.cos(y),math.sin(y);cz,sz=math.cos(z),math.sin(z)
            return np.array([[cz,-sz,0],[sz,cz,0],[0,0,1]]) @ np.array([[cy,0,sy],[0,1,0],[-sy,0,cy]]) @ np.array([[1,0,0],[0,cx,-sx],[0,sx,cx]])
        M=np.asarray(alignment['cameraAxes'],dtype=float)
        theta=float(alignment['notchAngleDeg'])
        if M.shape!=(2,2) or not np.isfinite(M).all() or not math.isfinite(theta):
            raise ValueError('Invalid notch alignment measurement')
        if not np.allclose(M.T@M,np.eye(2),atol=.02):raise ValueError('Invalid camera direction axes')
        angle=math.radians(theta)
        world=np.r_[M@np.array([math.cos(angle),math.sin(angle)]),0.]
        self.bench.error_check()
        local=rotation(self.robot.angles_to_coords(self.field.pick_joints)).T@world
        self.bench.error_check()
        desired=M@np.array([0.,-1.]);goal=list(seed)
        for _ in range(8):
            self.bench.error_check()
            v=rotation(self.robot.angles_to_coords(goal))@local
            error=(math.degrees(math.atan2(desired[1],desired[0])-math.atan2(v[1],v[0]))+180)%360-180
            if abs(error)<.2:break
            self.bench.error_check()
            probe=goal[:];probe[5]+=.5
            v2=rotation(self.robot.angles_to_coords(probe))@local
            self.bench.error_check()
            slope=((math.degrees(math.atan2(v2[1],v2[0])-math.atan2(v[1],v[0]))+180)%360-180)/.5
            if abs(slope)<.5:raise RuntimeError('Invalid J6 rotation response')
            goal[5]=(goal[5]+error/slope+180)%360-180
        else:raise RuntimeError('Notch angle solution failed')
        self.helper.validate_pose(goal)
        # validate_pose enforces the Pi helper's documented joint limits
        # (J6: -180..180). Do not impose a second, narrower +/-175 cutoff.
        if goal[:5]!=list(seed[:5]):raise RuntimeError('Alignment changed arm joints')
        return goal

    def place(self, slot, dry=False, offset=None):
        above, drop = self.field.slots[slot]
        if self.field.pallet_correction is None:
            if offset is not None:
                raise ValueError("Unexpected pallet correction in fixed mode.")
            high_joints, low_joints = above, drop
        else:
            self.field.corrected_place(slot, offset)
            # Validate both endpoints before beginning the corrected route.
            high_joints = self.shifted_joints(above, offset)
            low_joints = self.shifted_joints(drop, offset)
        alignment = getattr(self, 'wafer_alignment', None)
        if alignment is not None and not dry:
            high_joints = self.aligned_wrist(high_joints, alignment)
            low_joints = self.aligned_wrist(low_joints, alignment)
        if self.field.direct_transfer:
            self.move(high_joints)
        else:
            self.move(above)
        if not self.field.direct_transfer and high_joints != above:
            self.move(high_joints, near=True)
        self.move(low_joints, near=True)
        if not dry:
            self.gripper_context='PALLET_RELEASE_'+str(slot)
            self.gripper(False)
        self.move(high_joints, near=True)
        if not self.field.direct_transfer and high_joints != above:
            self.move(above, near=True)
        self.move(self.field.center)

    def place_ng(self, above, drop, dry=False, released=lambda: None, cleared=lambda: None):
        self.move(above)
        self.move(drop, near=True)
        if not dry:
            self.gripper_context='NG_RELEASE'
            self.gripper(False)
            released()
        self.move(above, near=True)
        if not dry:
            self.check_cancel()
            cleared()  # move() confirmed actual arrival, not just command ACK.
        self.move(self.field.center)

    def stop(self):
        if self.engaged:
            confirmed = self.robot.stop() == 1
            if confirmed:
                self.engaged = False
            return confirmed
        return True


def emit(event, *, output=None, **fields):
    print(json.dumps({"event": event, **fields}), file=output, flush=True)


def read_commands(inbox, cancel, heartbeat):
    if not hasattr(cancel,'control_lock'):cancel.control_lock=threading.RLock()
    try:
        for line in sys.stdin:
            cmd = json.loads(line)
            heartbeat[0] = time.monotonic()
            if cmd["action"] == "heartbeat":
                continue
            if cmd["action"] == "stop":
                return
            if cmd['action']=='software_stop':
                stop_id=cmd.get('stopId')
                if not isinstance(stop_id,str) or not 0<len(stop_id)<=256:
                    continue
                with cancel.control_lock:
                    cancel.software_stop=stop_id
                    cancel.set()
            if getattr(cancel,'software_stop',None) and cmd['action'] not in (
                    'software_stop','software_stop_reset','status'):
                continue
            inbox.put(cmd)
    finally:
        cancel.set()
        inbox.put(None)


def software_stop_loop(robot, inbox, cancel, output):
    """Only the SDK-owning Pi thread stops/clears/reads the robot. Never opens jaws."""
    stop_id=None
    stopped=False
    confirmed_stop=False
    last_status=-math.inf
    guard=getattr(cancel,'control_lock',threading.RLock())
    while True:
        requested=getattr(cancel,'software_stop',None)
        if requested is None:return False
        if requested!=stop_id:
            stop_id=requested
            confirmed_stop=False
            try:
                if robot.robot.stop()!=1 or robot.robot.clear_queue()!=1:
                    raise RuntimeError('SDK stop/clear queue not confirmed')
                # Stopped means real feedback, not ACK or elapsed dwell.
                for _ in range(2):
                    if robot.robot.is_moving()!=0 or robot.robot.is_all_servo_enable()!=1:
                        raise RuntimeError('Stopped servo-hold feedback not confirmed')
                    time.sleep(.05)
                robot.engaged=False
                stopped=confirmed_stop=True
                emit('STOPPED',output=output,stopId=stop_id,stopped=True,stopLocked=True)
            except Exception as error:
                stopped=False
                emit('STOP_REJECTED',output=output,stopId=stop_id,detail=str(error))
        if time.monotonic()-last_status>=.5:
            try:
                stopped=confirmed_stop and robot.robot.is_moving()==0 and robot.robot.is_all_servo_enable()==1
                emit('STATUS',output=output,atStandby=False,stopId=stop_id,
                     stopped=stopped,stopLocked=True)
            except Exception as error:
                stopped=False
                emit('STOP_REJECTED',output=output,stopId=stop_id,detail=str(error))
            last_status=time.monotonic()
        try:command=inbox.get(timeout=.1)
        except queue.Empty:continue
        if command is None:return False
        if command.get('action')=='software_stop':
            # Repeat requests explicitly re-confirm the current physical stop.
            if command.get('stopId')==getattr(cancel,'software_stop',None):stop_id=None
        elif command.get('action')=='status':
            # Explicit queries need a fresh reply even when RESET is queued
            # immediately after this query. Do not silently consume it.
            last_status=-math.inf
        elif command.get('action')=='software_stop_reset':
            if (command.get('stopId')==stop_id and stopped
                    and getattr(cancel,'software_stop',None)==stop_id):
                if robot.robot.is_moving()!=0 or robot.robot.clear_queue()!=1:
                    emit('STOP_REJECTED',output=output,stopId=stop_id,detail='Reset stop/queue feedback unconfirmed')
                    continue
                # Leave the SDK paused. The next separately authorized action
                # must prepare/resume. Never replay a pre-stop trajectory.
                with guard:
                    if getattr(cancel,'software_stop',None)!=stop_id:continue
                    cancel.software_stop=None
                    cancel.clear()
                emit('STOP_RESET_DONE',output=output,stopId=stop_id,stopped=True,stopLocked=False)
                return True


def pi_worker(serial_device="/dev/ttyAMA0"):
    import contextlib
    import fcntl
    cancel, inbox = threading.Event(), queue.Queue()
    cancel.control_lock=threading.RLock()
    heartbeat = [time.monotonic()]
    worker_output, last_progress = sys.stdout, -math.inf

    def progress():
        nonlocal last_progress
        now = time.monotonic()
        if now - last_progress >= 0.5:
            emit("HEALTH", output=worker_output)
            last_progress = now
    for name in ("SIGINT", "SIGTERM", "SIGHUP"):
        if hasattr(signal, name):
            signal.signal(getattr(signal, name), lambda *_: cancel.set())
    with Path(".cam3_pallet_a_cycle.lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        thread = threading.Thread(target=read_commands, args=(inbox, cancel, heartbeat), daemon=True)
        thread.start()
        robot = None
        try:
            start = inbox.get()
            if not start or start.get("action") != "init":
                return
            field = Field(start["profile"])
            dry = start["dry"]
            if not dry and not field.certified(start["checks"]):
                raise RuntimeError("Clear-path checks for current profile are required on all four pockets.")
            line_routes = start.get("lineRoutes")
            with contextlib.redirect_stdout(sys.stderr):
                robot = PiRobot(field, cancel, None if dry else heartbeat, serial_device,
                                progress if line_routes is not None else None)
            fields = {"A": field}
            diagnostic_id=[None]
            active_ng_id=None
            robot.diagnostic=lambda event,**fields:emit(event,output=worker_output,cmdId=diagnostic_id[0],**fields)
            center_recovery = {}
            if start.get('centerRecoverySource'):
                exec(start['centerRecoverySource'], center_recovery)
            ng_route = None
            if line_routes is not None:
                if dry or start.get("ordered") or set(line_routes) != {"B", "NG"}:
                    raise ValueError("Invalid R1 route configuration.")
                other = Field(line_routes["B"]["profile"])
                if not other.certified(line_routes["B"]["checks"]):
                    raise ValueError("Verified B routes are required.")
                if (other.center, other.above, other.pick_joints, other.jaw_references, other.gripper_speed) != (
                        field.center, field.above, field.pick_joints, field.jaw_references, field.gripper_speed):
                    raise ValueError("R1 routes must share CENTER, PICK and gripper settings.")
                ng_route = tuple(vector(line_routes["NG"][key], 6) for key in ("ABOVE", "PLACE"))
                for pose in (*ng_route, *(pose for route in other.slots.values() for pose in route)):
                    robot.helper.validate_pose(pose)
                fields["B"] = other
            heartbeat[0] = time.monotonic()  # Serial initialization precedes live camera heartbeats.
            emit("READY")
            state = "WAIT"
            planned_slot = None
            ordered, next_index = start.get("ordered", False) and not dry, start.get("nextIndex", 0)
            if type(next_index) is not int or not 0 <= next_index < len(SLOTS):
                raise ValueError("Invalid resumed sequence index.")
            while True:
                if getattr(cancel,'software_stop',None):
                    if not software_stop_loop(robot,inbox,cancel,worker_output):break
                    state,planned_slot='WAIT',None
                    active_ng_id=None
                    continue
                if cancel.is_set():break
                try:
                    cmd = inbox.get(timeout=0.2)
                except queue.Empty:
                    robot.check_cancel()
                    if line_routes is not None and state in ("HOLD", "NG_HOLD"):
                        with contextlib.redirect_stdout(sys.stderr):
                            robot.ready()
                    continue
                if cmd is None:
                    break
                try:
                    action = cmd["action"]
                    if action in ('pick','ng_pick','manual'):diagnostic_id[0]=cmd.get('cmdId')
                    elif action=='center':diagnostic_id[0]=None
                    robot.gripper_context=action.upper()
                    if action=='manual' and line_routes is not None and state=='WAIT':
                        if 'manual_command' not in center_recovery:raise RuntimeError('Manual route module unavailable')
                        original_check=robot.check_cancel
                        deadline=time.monotonic()+18
                        def manual_check():
                            original_check()
                            if time.monotonic()>deadline:raise RuntimeError('Manual command exceeded 18 seconds')
                        robot.check_cancel=manual_check
                        try:
                            with contextlib.redirect_stdout(sys.stderr):
                                result=center_recovery['manual_command'](robot,fields,ng_route,cmd['command'],cmd['args'])
                        finally:robot.check_cancel=original_check
                        emit('MANUAL_DONE',cmdId=cmd['cmdId'],result=result)
                    elif action == 'center' and line_routes is not None and state in ('WAIT','HOLD','NG_HOLD'):
                        if 'recover_center' not in center_recovery:
                            raise RuntimeError('CENTER recovery module unavailable')
                        extra = [('NG',ng_route[0],ng_route[1])] if ng_route is not None else []
                        with contextlib.redirect_stdout(sys.stderr):
                            center_recovery['recover_center'](robot,fields,extra_routes=extra,
                                allow_unrecognized=cmd.get('allow_unrecognized') is True)
                        state,planned_slot='WAIT',None
                        emit('CENTER_RECOVERED',gripper='OPEN')
                    elif action == "status" and state == "WAIT" and line_routes is not None:
                        with contextlib.redirect_stdout(sys.stderr):
                            standby = robot.at_line_standby()
                            detail={}
                            if not standby:
                                actual=robot.bench.angles()
                                detail={'jointErrorDeg':[round(a-b,2) for a,b in zip(actual,fields['A'].center)],
                                        'servoEnabled':robot.robot.is_all_servo_enable()}
                        emit("STATUS", atStandby=standby, **detail)
                    elif action == "ng_pick" and state == "WAIT" and ng_route is not None:
                        if not isinstance(cmd.get('cmdId'),str) or not 0<len(cmd['cmdId'])<=256:
                            raise ValueError('R1 pickup cmdId required before motion')
                        field = robot.field = fields["A"]
                        with contextlib.redirect_stdout(sys.stderr):
                            if not robot.at_line_standby():
                                raise RuntimeError("Recheck CENTER and empty open gripper.")
                            robot.pick(cmd["pixel"])
                        state = "NG_HOLD"
                        active_ng_id=cmd['cmdId']
                        emit("AT_PICK_ABOVE",cmdId=cmd['cmdId'])
                    elif action == "ng_place" and state == "NG_HOLD":
                        if cmd.get('cmdId')!=active_ng_id:
                            raise RuntimeError('NG placement cmdId does not match active pickup.')
                        event_output = sys.stdout
                        with contextlib.redirect_stdout(sys.stderr):
                            robot.place_ng(*ng_route,
                                released=lambda:emit('NG_RELEASED',output=event_output,cmdId=active_ng_id),
                                cleared=lambda:emit('NG_ABOVE_REACHED',output=event_output,cmdId=active_ng_id))
                        if not robot.stop():
                            raise RuntimeError("NG CENTER reached; robot stop not confirmed.")
                        state = "WAIT"
                        emit("AT_CENTER",cmdId=active_ng_id)
                        active_ng_id=None
                    elif action == "pick" and state == "WAIT":
                        if line_routes is not None and (not isinstance(cmd.get('cmdId'),str)
                                or not 0<len(cmd['cmdId'])<=256):
                            raise ValueError('R1 pickup cmdId required before motion')
                        if ordered and next_index >= len(SLOTS):
                            raise RuntimeError("Pallet sequence already complete.")
                        with contextlib.redirect_stdout(sys.stderr):
                            if line_routes is not None:
                                field = robot.field = fields[cmd["lineDock"]]
                                if not robot.at_line_standby():
                                    raise RuntimeError("Recheck CENTER and empty open gripper.")
                                if cmd.get("plannedSlot") not in SLOTS or cmd.get("waferAlignment") is None:
                                    raise ValueError("R1 pallet transfer needs a reserved slot and measured notch.")
                            planned_slot = cmd.get("plannedSlot")
                            if field.pallet_correction is not None and not dry:
                                if planned_slot not in SLOTS or (ordered and planned_slot != SLOTS[next_index]):
                                    raise ValueError("Invalid planned pallet slot.")
                                planned_offset = cmd["plannedOffset"]
                                field.corrected_place(planned_slot, planned_offset)
                                for seed in field.slots[planned_slot]:
                                    robot.shifted_joints(seed, planned_offset)
                            robot.wafer_alignment = cmd.get("waferAlignment") if not dry else None
                            if robot.wafer_alignment is not None:
                                for seed in field.slots[cmd['plannedSlot']]:
                                    corrected = robot.shifted_joints(seed, cmd['plannedOffset']) if field.pallet_correction is not None else seed
                                    robot.aligned_wrist(corrected, robot.wafer_alignment)
                            robot.pick(cmd["pixel"], dry)
                        state = "HOLD"
                        emit("AT_PICK_ABOVE" if field.direct_transfer else "AT_HOLD",
                             **({'cmdId':cmd['cmdId']} if line_routes is not None else {}))
                    elif action == "place" and state == "HOLD":
                        if ordered and cmd["slot"] != SLOTS[next_index]:
                            raise RuntimeError("The requested pocket is out of sequence.")
                        if line_routes is not None and cmd["slot"] != planned_slot:
                            raise RuntimeError("The requested pocket differs from the R1 reservation.")
                        with contextlib.redirect_stdout(sys.stderr):
                            robot.place(cmd["slot"], dry, cmd.get("offset"))
                        if not robot.stop():
                            raise RuntimeError("CENTER reached; robot stop not confirmed.")
                        state = "WAIT"
                        next_index += 1
                        emit("AT_CENTER")
                    else:
                        raise RuntimeError("Unexpected command for the current cycle stage.")
                except Exception:
                    if getattr(cancel,'software_stop',None):continue
                    raise
        except Exception as exc:
            if robot is not None:
                with contextlib.suppress(Exception):
                    robot.stop()
            emit("FAULT", detail=str(exc))
        finally:
            if robot is not None:
                robot.stop()


class Link:
    def __init__(self, args, data, checks, dry=False, line_routes=None):
        worker = "import base64,sys;exec(base64.b64decode(sys.stdin.buffer.readline()),{'__name__':'__main__'})"
        command = ["python3", "-B", "-u", "-c", worker, "--pi"]
        serial_device = getattr(args, "serial_device", None)
        if serial_device:
            command += ["--serial-device", serial_device]
        remote = "cd " + shlex.quote(args.pi_folder) + " && " + shlex.join(command)
        self.process = subprocess.Popen(
            ["ssh", "-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=5", args.host, remote],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, encoding="utf-8")
        self.inbox = queue.Queue()
        self.ready_received=threading.Event()
        self.motion_locked=threading.Event()
        self.control_event=None
        from r4_link_transport import CommandWriter
        def write_fault(reason):
            self.inbox.put({'event': 'FAULT', 'detail': reason})
            if self.process.poll() is None:
                try:self.process.terminate()
                except OSError:pass
        self.writer = CommandWriter(self.process.stdin, write_fault)
        try:
            self.writer.send_raw(base64.b64encode(Path(__file__).read_bytes()).decode("ascii") + "\n", timeout=5.0)
            recovery = (Path(__file__).resolve().parents[2]
                        / 'field_session_2026_12_01' / 'r4_center_recovery.py')
            self.send({"action": "init", "profile": data, "checks": checks, "dry": dry,
                       "ordered": args.sequence, "nextIndex": getattr(args, "resume_index", 0),
                       "lineRoutes": line_routes,
                       'centerRecoverySource': recovery.read_text(encoding='utf-8')
                       if line_routes is not None and recovery.is_file() else None})
        except (OSError, ValueError):
            self.close()
            raise
        threading.Thread(target=self.read, daemon=True).start()

    def read(self):
        try:
            for line in self.process.stdout:
                event=json.loads(line)
                if event.get('event') in ('AT_PICK_ABOVE','AT_HOLD'):
                    event['_receivedAtUTC']=datetime.now(timezone.utc).isoformat()
                if event.get('event')=='READY':self.ready_received.set()
                if self.control_event is not None:self.control_event(event)
                self.inbox.put(event)
        finally:
            event={"event":"FAULT","detail":"Pi connection closed."}
            if self.control_event is not None:self.control_event(event)
            self.inbox.put(event)

    def send(self, cmd):
        gate=getattr(self,'motion_locked',None)
        if gate is not None and gate.is_set() and cmd.get('action') not in (
                'stop','software_stop','software_stop_reset','status','heartbeat'):
            raise OSError('Software stop locked; motion rejected.')
        self.writer.send(cmd)

    def stop(self):
        try:
            self.send({"action": "stop"})
        except (OSError, ValueError):
            pass

    def close(self):
        self.stop()
        try:
            self.process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.process.terminate()
        finally:
            self.writer.close()

    def wait(self, expected, seconds):
        try:
            event = self.inbox.get(timeout=seconds)
        except queue.Empty:
            raise RuntimeError("Pi response timed out.") from None
        if event["event"] != expected:
            raise RuntimeError(event.get("detail", f"Pi did not report {expected}."))


def fixed_pick_empty_distance(empty, sample):
    """Compare pickup structure after removing the overall brightness offset."""
    import numpy as np
    reference = np.asarray(empty, dtype=np.float32)
    current = np.asarray(sample, dtype=np.float32)
    if (reference.shape != current.shape or reference.size == 0
            or not np.isfinite(reference).all() or not np.isfinite(current).all()
            or reference.std() < 10 or current.std() < 10):
        return float("inf")
    difference = current - reference
    lighting = float(np.median(difference))
    return float(np.abs(difference - lighting).mean())


def find_wafer(cv2, frame, box):
    x, y, w, h = box
    gray = cv2.cvtColor(frame[y:y+h, x:x+w], cv2.COLOR_BGR2GRAY)
    gray = cv2.GaussianBlur(gray, (5, 5), 0)
    otsu, _ = cv2.threshold(gray, 0, 255, cv2.THRESH_BINARY | cv2.THRESH_OTSU)
    _, mask = cv2.threshold(gray, max(105, otsu), 255, cv2.THRESH_BINARY)
    contours, _ = cv2.findContours(mask, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    candidates = []
    for c in contours:
        area, perimeter = cv2.contourArea(c), cv2.arcLength(c, True)
        a, b, cw, ch = cv2.boundingRect(c)
        if not (0.06 * w*h <= area <= 0.80 * w*h and perimeter > 0):
            continue
        if a <= 2 or b <= 2 or a+cw >= w-2 or b+ch >= h-2:
            continue
        if min(cw, ch) / max(cw, ch) < 0.78 or 4*math.pi*area / perimeter**2 < 0.72:
            continue
        m = cv2.moments(c)
        center = (x + m['m10']/m['m00'], y + m['m01']/m['m00'])
        candidates.append((center, c))
    return candidates[0] if len(candidates) == 1 else (None, None)


def fit_frame(cv2, frame):
    h, w = frame.shape[:2]
    scale = min(1.0, 960 / w, 540 / h)
    return cv2.resize(frame, (round(w * scale), round(h * scale)), interpolation=cv2.INTER_AREA)


def select_roi(cv2, frame, name):
    small = fit_frame(cv2, frame)
    x, y, w, h = cv2.selectROI(name, small, False, False)
    cv2.destroyWindow(name)
    if w <= 0 or h <= 0:
        return None
    sy, sx = frame.shape[0] / small.shape[0], frame.shape[1] / small.shape[1]
    left, top = int(x*sx), int(y*sy)
    return left, top, math.ceil((x+w)*sx)-left, math.ceil((y+h)*sy)-top


def manual_centers(cv2, frame, box):
    x, y, w, h = box
    small = fit_frame(cv2, frame[y:y+h, x:x+w])
    points = []
    name = "Click TL, TR, BL, BR; Enter to use, Q to cancel"
    cv2.namedWindow(name)
    def click(event, px, py, _flags, _context):
        if event == cv2.EVENT_LBUTTONDOWN and len(points) < 4:
            points.append((px, py))
    cv2.setMouseCallback(name, click)
    try:
        while True:
            image = small.copy()
            for i, point in enumerate(points, 1):
                cv2.drawMarker(image, point, (0, 255, 0))
                cv2.putText(image, str(i), point, cv2.FONT_HERSHEY_SIMPLEX, .6, (0, 255, 0), 2)
            cv2.imshow(name, image)
            key = cv2.waitKey(30) & 255
            if key in (ord("q"), 27):
                raise ValueError("Pallet centers cancelled.")
            if key in (10, 13) and len(points) == 4:
                return [(x+px*w/small.shape[1], y+py*h/small.shape[0]) for px, py in points]
    finally:
        cv2.destroyWindow(name)


def save_camera_references(path, vision, frame, camera, backend):
    import dataclasses
    import numpy as np
    import tempfile
    import os

    arrays = {}
    def pack(value):
        if isinstance(value, np.ndarray):
            key = f"image_{len(arrays)}"
            arrays[key] = value
            return {"array": key}
        if dataclasses.is_dataclass(value):
            return {"class": type(value).__name__,
                    "fields": {field.name: pack(getattr(value, field.name))
                               for field in dataclasses.fields(value)}}
        if isinstance(value, dict):
            return {key: pack(item) for key, item in value.items()}
        if isinstance(value, (tuple, list)):
            return [pack(item) for item in value]
        if isinstance(value, np.generic):
            return value.item()
        return value

    state = {"schema": 1, "frame": list(frame), "camera": camera, "backend": backend,
             "brightness": vision.brightness, "focus": getattr(vision, "focus", None), "regions": pack(vision.regions),
             "references": pack(vision.references), "bench": pack(vision.bench)}
    arrays["metadata"] = np.array(json.dumps(state))
    path = Path(path)
    with tempfile.NamedTemporaryFile(dir=path.parent, suffix=".npz", delete=False) as output:
        temporary = Path(output.name)
    try:
        with temporary.open("wb") as output:
            np.savez_compressed(output, **arrays)
            output.flush()
            os.fsync(output.fileno())
        temporary.replace(path)
    finally:
        temporary.unlink(missing_ok=True)


def load_camera_references(path, vision, frame, camera, backend):
    import numpy as np
    api = vision.bench_api
    types = {name: getattr(api, name) for name in
             ("BenchVision", "PalletReference", "SlotReference", "PalletAnchors")}
    with np.load(path, allow_pickle=False) as archive:
        state = json.loads(str(archive["metadata"].item()))
        if (state["schema"] != 1 or state["frame"] != list(frame)
                or state["camera"] != camera or state["backend"] != backend):
            raise ValueError("Saved camera setup differs from current camera/backend/resolution.")
        def unpack(value):
            if isinstance(value, list):
                return [unpack(item) for item in value]
            if isinstance(value, dict):
                if set(value) == {"array"}:
                    return archive[value["array"]].copy()
                if set(value) == {"class", "fields"}:
                    return types[value["class"]](**{key: unpack(item)
                                                   for key, item in value["fields"].items()})
                return {key: unpack(item) for key, item in value.items()}
            return value
        regions = unpack(state["regions"])
        references = unpack(state["references"])
        bench = unpack(state["bench"])
    if not isinstance(bench, api.BenchVision) or any(name not in ("A", "PICK") for name in regions):
        raise ValueError("Invalid saved camera reference structure.")
    for name, box in regions.items():
        x, y, w, h = box
        if min(x, y) < 0 or min(w, h) <= 0 or x+w > frame[0] or y+h > frame[1]:
            raise ValueError("Saved region is outside the camera frame.")
    vision.set_brightness(state["brightness"])
    vision.focus = state.get("focus")
    vision.regions, vision.references, vision.bench = regions, references, bench
    vision.history.clear()
    vision.comparison_refs.clear()


class RelativePalletMapping:
    """Approximate local displacement mapping anchored at each taught pocket.

    The four flange coordinates define local displacement scale and direction.
    This does not certify absolute gripper-center coordinates.
    """
    def __init__(self, data):
        import cv2
        import numpy as np
        self.frame = tuple(data["frame"])
        rows = np.asarray(data["referencePoints"], dtype=np.float64)
        if rows.shape != (4, 4) or not np.isfinite(rows).all():
            raise ValueError("Four finite measured reference pairs are required.")
        self.pixels = rows[:, :2].copy()
        self.matrix = cv2.getPerspectiveTransform(
            self.pixels.astype(np.float32), rows[:, 2:].astype(np.float32))
        if not np.isfinite(self.matrix).all() or abs(np.linalg.det(self.matrix)) < 1e-9:
            raise ValueError("Relative pallet mapping is degenerate.")

    def offsets(self, baseline, current, frame_size):
        import cv2
        import numpy as np
        baseline = np.asarray(baseline, dtype=np.float64)
        current = np.asarray(current, dtype=np.float64)
        if tuple(frame_size) != self.frame or baseline.shape != (4, 2) or current.shape != (4, 2):
            raise ValueError("Pallet mapping frame or point count differs.")
        if np.max(np.linalg.norm(baseline-self.pixels, axis=1)) > 1:
            raise ValueError("Saved pallet reference differs from the correction profile.")
        a = cv2.perspectiveTransform(baseline.astype(np.float64).reshape(-1, 1, 2), self.matrix)
        b = cv2.perspectiveTransform(current.astype(np.float64).reshape(-1, 1, 2), self.matrix)
        return (b-a).reshape(4, 2)


def track_relative_pallet(api, pallet, frame):
    import cv2
    import numpy as np
    if pallet.anchors is None or len(pallet.anchors.patches) != 4:
        return None
    margin = 48
    gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
    before, after, confidence = [], [], []
    for x, y, template, mask in pallet.anchors.patches:
        h, w = template.shape
        if min(x-margin, y-margin) < 0 or x+w+margin > gray.shape[1] or y+h+margin > gray.shape[0]:
            return None
        search = gray[y-margin:y+h+margin, x-margin:x+w+margin]
        scores = cv2.matchTemplate(search, template, cv2.TM_CCOEFF_NORMED, mask=mask)
        scores[~np.isfinite(scores) | (scores>1.001)] = -1
        _, score, _, (dx, dy) = cv2.minMaxLoc(scores)
        if score < .5 or not (0 < dx < 2*margin and 0 < dy < 2*margin):
            continue
        center = (x+(w-1)/2, y+(h-1)/2)
        before.append(center)
        after.append((center[0]+dx-margin, center[1]+dy-margin))
        confidence.append(score)
    if len(before)<3:return None
    before, after = np.float64(before), np.float64(after)
    matrix, _ = cv2.estimateAffinePartial2D(before, after, method=cv2.LMEDS)
    def valid(value,indices):
        if value is None or not np.isfinite(value).all():return None
        motion=api.PalletMotion(value,len(indices));scale=math.hypot(value[0,0],value[1,0])
        if abs(motion.angle)>30 or abs(scale-1)>.025:return None
        if np.max(np.linalg.norm(motion.points(before[indices])-after[indices],axis=1))>1.6:return None
        return motion
    # Keep the existing four-corner result when all four agree.
    if len(before)==4:
        motion=valid(matrix,list(range(4)))
        if motion is not None:return motion
    # Fit each three-corner consensus jointly rather than a two-point RANSAC
    # seed. A weak/inconsistent fourth corner must not force a wide rescan.
    candidates=[]
    for ids in combinations([i for i,s in enumerate(confidence) if s>=.65],3):
        design=[];target=[]
        for i in ids:
            x,y=before[i];u,v=after[i]
            design.extend(((x,-y,1,0),(y,x,0,1)));target.extend((u,v))
        a,b,tx,ty=np.linalg.lstsq(design,target,rcond=None)[0]
        motion=valid(np.float64([[a,-b,tx],[b,a,ty]]),list(ids))
        if motion is not None:candidates.append(motion)
    if not candidates:return None
    centers=api.reference_centers(pallet)
    if any(np.max(np.linalg.norm(m.points(centers)-candidates[0].points(centers),axis=1))>2 for m in candidates[1:]):
        return None  # Ambiguous geometry is not a valid correction.
    return candidates[0]


def marked_wafer_state(cv2, empty, occupied, sample):
    """Recognize dark wafer markings independently of their in-plane rotation."""
    import numpy as np
    def fraction(image):
        gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY) if image.ndim == 3 else image
        white = float(np.percentile(gray, 90))
        if white < 80:
            return None
        return float(np.mean(gray < white * .55))
    values = [fraction(image) for image in (empty, occupied, sample)]
    if any(value is None for value in values):
        return None
    blank, filled, current = values
    separation = filled - blank
    if separation < .04:
        return None
    if current <= blank + separation * .25:
        return EMPTY
    if blank + separation * .55 <= current <= min(.65, blank + separation * 1.8):
        return OCCUPIED
    return UNKNOWN


class CamVision:
    def __init__(self, cv2, track_shift=False, fixed_pick=False):
        from cam3_view import bench_vision, detection, model, pallet_tracking
        self.cv2, self.bench_api, self.detect = cv2, bench_vision, detection.detect_region
        self.pallet_tracking = pallet_tracking
        self.track_shift = track_shift
        self.relative_tracking = False
        self.relative_tracker = track_relative_pallet
        self.fixed_pick = fixed_pick
        self.bench = bench_vision.BenchVision()
        self.regions, self.references = {}, {}
        self.history = deque(maxlen=3)
        self.brightness = model.BRIGHTNESS_DEFAULT
        self.brightness_lut = None
        self.comparison_refs = {}

    def set_brightness(self, percent):
        from cam3_view.model import BRIGHTNESS_DEFAULT, validate_brightness
        import numpy as np

        percent = validate_brightness(percent)
        if percent == self.brightness:
            return
        self.brightness = percent
        self.brightness_lut = (None if percent == BRIGHTNESS_DEFAULT else
                               np.clip(np.rint(np.arange(256) * (percent / 100)), 0, 255).astype(np.uint8))
        self.comparison_refs.clear()
        self.history.clear()

    def adjust(self, image):
        return image if self.brightness_lut is None else self.cv2.LUT(image, self.brightness_lut)

    def compare(self, reference, patch):
        if reference is not self.references.get("PICK") and reference.occupied is not None:
            marked = marked_wafer_state(self.cv2, self.adjust(reference.empty),
                                        self.adjust(reference.occupied), self.adjust(patch))
            if marked is not None:
                return marked
        if self.brightness_lut is None:
            return reference.state(patch)
        key = id(reference)
        if key not in self.comparison_refs:
            occupied = self.adjust(reference.occupied) if reference.occupied is not None else None
            self.comparison_refs[key] = self.bench_api.SlotReference(
                reference.box, self.adjust(reference.empty), occupied, reference.feature)
        return self.comparison_refs[key].state(self.adjust(patch))

    def area(self, key, box):
        self.regions[key] = box
        self.references.pop(key, None)
        if key == "A":
            self.bench.pallets.clear()
        self.comparison_refs.clear()
        self.history.clear()

    def capture(self, key, frame):
        api = self.bench_api
        adjusted = self.adjust(frame)
        self.comparison_refs.clear()
        if key == "e":
            pallet_roi = self.regions["A"]
            result = self.detect(adjusted, pallet_roi, "A")
            if result.state == "CANDIDATE" and len(result.circles) == 4:
                self.bench.remember_empty("A", frame, result)
            else:
                centers = manual_centers(self.cv2, adjusted, pallet_roi)
                self.bench.remember_empty("A", frame, result, centers)
        elif key in SLOTS:
            result = self.detect(adjusted, self.regions["A"], "A")
            self.bench.remember_occupied("A", int(key)-1, frame, result, adjust=self.adjust)
        elif key == "b":
            if "PICK" not in self.regions:
                raise ValueError("Select the pickup region with P first.")
            box = self.regions["PICK"]
            center, _ = find_wafer(self.cv2, adjusted, box)
            if center is not None:
                raise ValueError("Remove the wafer from the pickup tray before B.")
            self.references["PICK"] = api.SlotReference(box, api.patch_at(frame, box))
        elif key == "w":
            ref = self.references.get("PICK")
            if ref is None:
                raise ValueError("Register the empty pickup tray with B first.")
            center, _ = find_wafer(self.cv2, adjusted, ref.box)
            if center is None:
                raise ValueError("One clear wafer must be visible in the pickup region.")
            sample = api.patch_at(frame, ref.box)
            if api.distance(self.adjust(ref.empty), self.adjust(sample)) < api.MIN_REFERENCE_DISTANCE:
                raise ValueError("Pickup region has insufficient contrast against the empty image.")
            ref.occupied = sample
        self.history.clear()

    def missing_references(self):
        pallet = self.bench.pallets.get("A")
        if "A" not in self.regions:
            pallet_missing = ["A"]
        elif pallet is None:
            pallet_missing = ["E"]
        else:
            pallet_missing = [str(i) for i, slot in enumerate(pallet.slots, 1) if slot.occupied is None]

        pickup_ref = self.references.get("PICK")
        if "PICK" not in self.regions:
            pickup_missing = ["P"]
        elif pickup_ref is None:
            pickup_missing = ["B"]
        elif pickup_ref.occupied is None and not self.fixed_pick:
            pickup_missing = ["W"]
        else:
            pickup_missing = []
        return pallet_missing, pickup_missing

    def ready(self):
        pallet_missing, pickup_missing = self.missing_references()
        return not (pallet_missing or pickup_missing)

    def setup_status(self):
        pallet_missing, pickup_missing = self.missing_references()
        pallet = "NEED " + ", ".join(pallet_missing) if pallet_missing else "READY"
        if pickup_missing:
            auto = "NEED " + ", ".join(pickup_missing)
        else:
            auto = "WAITING FOR PALLET" if pallet_missing else "READY"
        return f"PALLET REFS: {pallet}  |  AUTO REFS: {auto}"

    def observe(self, frame, now, adjusted=None):
        api = self.bench_api
        adjusted = self.adjust(frame) if adjusted is None else adjusted
        center = None
        if "PICK" in self.regions:
            center, _ = find_wafer(self.cv2, adjusted, self.regions["PICK"])
        # Once corners are anchored only small fixed patches are needed per frame.
        pallet = self.bench.pallets.get("A")
        detection = None
        if "A" in self.regions and pallet and pallet.anchors is None:
            detection = self.detect(adjusted, self.regions["A"], "A")
        motion = None
        if self.track_shift and pallet:
            motion = (self.relative_tracker(self.pallet_tracking, pallet, frame)
                      if self.relative_tracking else self.pallet_tracking.track_pallet(pallet, frame))
        if motion is not None:
            states = self.pallet_tracking.aligned_states(pallet, frame, motion, self.compare)
            state = api.Observation(slot_states=states, pallet_visible=True, view_note=f"Pallet tracked at {motion.corners} corners")
        else:
            state = self.bench.observe("A", frame, {"A": detection}, compare=self.compare)
        pick_ref = self.references.get("PICK")
        if self.fixed_pick:
            pick_cleared = bool(pick_ref and fixed_pick_empty_distance(
                self.adjust(pick_ref.empty),
                self.adjust(api.patch_at(frame, pick_ref.box))) <= api.MIN_REFERENCE_DISTANCE)
        else:
            pick_cleared = bool(pick_ref and self.compare(pick_ref, api.patch_at(frame, pick_ref.box)) == EMPTY)
        observation = api.Observation(pick_center=center, slot_states=state.slot_states,
                                      pallet_visible=state.pallet_visible, view_note=state.view_note)
        self.history.append((now, observation, pick_cleared and center is None, motion))
        if len(self.history) != 3 or now - self.history[0][0] > 1.0:
            reason = "Waiting for 3 fresh frames" if len(self.history) != 3 else "Frame gap: 3 samples exceeded 1 s"
            return SimpleNamespace(pick_center=None, slot_states=(UNKNOWN,) * 4, pallet_visible=False,
                                   pick_cleared=False,
                                   diagnostic=reason, pallet_motion=None)
        stable = api.stable_observation([h[1] for h in self.history])
        detected_center = stable.pick_center
        if self.fixed_pick and all(item[1].pick_center is not None for item in self.history):
            detected_center = center
        notes = [stable.view_note]
        if motion is not None:
            baseline = self.pallet_tracking.reference_centers(pallet)
            newest = motion.points(baseline)
            if any(item[3] is None or any(math.dist(a, b) > 2 for a, b in zip(newest, item[3].points(baseline)))
                   for item in self.history):
                motion = None
                notes.append("Pallet motion still settling")
        if state.pallet_visible and pallet is not None:
            unclear, unstable = [], []
            for i, (raw, confirmed, reference) in enumerate(zip(state.slot_states, stable.slot_states, pallet.slots), 1):
                if reference.occupied is None or confirmed != UNKNOWN:
                    continue
                if raw == UNKNOWN:
                    unclear.append(str(i))
                else:
                    unstable.append(str(i))
            if unclear:
                notes.append("Slot unclear " + ",".join(unclear))
            if unstable:
                notes.append("Slot still settling " + ",".join(unstable))
        if "PICK" in self.regions and detected_center is None:
            notes.append("Pickup unstable" if center is not None else "Pickup circle not found")
        return SimpleNamespace(pick_center=detected_center, slot_states=stable.slot_states,
                               pallet_visible=stable.pallet_visible, pick_cleared=all(h[2] for h in self.history),
                               diagnostic=" | ".join(notes), pallet_motion=motion)


def paint(cv2, frame, vision, scene, message, detail, setup, extra_lines=()):
    drawn = frame.copy()
    for name, (x, y, w, h) in vision.regions.items():
        cv2.rectangle(drawn, (x, y), (x+w-1, y+h-1), (255, 170, 0), 2)
        cv2.putText(drawn, name, (x, max(26, y-6)), cv2.FONT_HERSHEY_SIMPLEX, .7, (255, 170, 0), 2)
    pallet = vision.bench.pallets.get("A")
    if pallet:
        import numpy as np
        if pallet.quad is not None:
            outline = np.int32(np.rint(pallet.quad))
            cv2.polylines(drawn, [outline], True, (0, 220, 255), 2)
            x_ref, y_ref = map(int, outline[0])
            cv2.putText(drawn, "PALLET REF", (x_ref, max(24, y_ref-12)),
                        cv2.FONT_HERSHEY_SIMPLEX, .65, (0, 220, 255), 2)
        for i, (slot, state) in enumerate(zip(pallet.slots, scene.slot_states), 1):
            x, y, w, h = slot.box
            color = {EMPTY: (0, 255, 0), OCCUPIED: (0, 150, 255), UNKNOWN: (180, 180, 180)}[state]
            if scene.pallet_motion is None:
                cv2.rectangle(drawn, (x, y), (x+w-1, y+h-1), color, 2)
            else:
                import numpy as np
                points = scene.pallet_motion.points([(x, y), (x+w-1, y), (x+w-1, y+h-1), (x, y+h-1)])
                cv2.polylines(drawn, [np.int32(np.rint(points))], True, color, 2)
                x, y = map(round, points[0])
            cv2.putText(drawn, f"{i} {state}", (x, max(20, y-5)), cv2.FONT_HERSHEY_SIMPLEX, .6, color, 2)
    if scene.pick_center is not None:
        cv2.drawMarker(drawn, tuple(map(round, scene.pick_center)), (0, 255, 0), thickness=2)
    pickup_target = getattr(vision, "pickup_target", None)
    if pickup_target is not None:
        point = tuple(round(value) for value in pickup_target)
        cv2.drawMarker(drawn, point, (0, 220, 255), markerSize=22, thickness=2)
        cv2.putText(drawn, "P0", (point[0]+14, point[1]-12),
                    cv2.FONT_HERSHEY_SIMPLEX, .65, (0, 220, 255), 2)
    shown = fit_frame(cv2, drawn)
    font = cv2.FONT_HERSHEY_SIMPLEX
    lines = [message, *setup.split("  |  "), detail, scene.diagnostic, *extra_lines]
    rows = []
    for line in lines:
        row = ""
        for word in line.split():
            candidate = f"{row} {word}" if row else word
            if row and cv2.getTextSize(candidate, font, .56, 1)[0][0] > shown.shape[1] // 2 - 24:
                rows.append(row)
                row = word
            else:
                row = candidate
        rows.append(row)
    for i, line in enumerate(rows):
        if not line:
            continue
        (width, height), baseline = cv2.getTextSize(line, font, .56, 1)
        x = max(8, shown.shape[1] - width - 14)
        y = 24 + 24*i
        cv2.rectangle(shown, (x - 5, y - height - 4),
                      (x + width + 5, y + baseline + 2), (26, 26, 26), -1)
        cv2.putText(shown, line, (x, y), font, .56,
                    (255, 255, 255), 1, cv2.LINE_AA)
    return shown


def pallet_report(vision, scene, frame_size, plane):
    pallet = vision.bench.pallets.get("A")
    motion = scene.pallet_motion
    if pallet is None:
        return "A offset: teach the reference with E", []
    base = vision.pallet_tracking.reference_centers(pallet)
    if motion is None:
        return "A offset: stationary view or tracking unclear", [
            f"A{i} REF_PX ({x:.1f}, {y:.1f})" for i, (x, y) in enumerate(base, 1)]
    current = motion.points(base)
    mean_u = sum(b[0] - a[0] for a, b in zip(base, current)) / len(base)
    mean_v = sum(b[1] - a[1] for a, b in zip(base, current)) / len(base)
    notes = []
    offsets = None
    if plane is not None:
        try:
            offsets = plane.offsets(base, current, frame_size)
        except ValueError as exc:
            notes.append(str(exc))
    for i, (a, b) in enumerate(zip(base, current)):
        message = f"A{i+1} REF_PX ({a[0]:.1f}, {a[1]:.1f}) NOW_PX ({b[0]:.1f}, {b[1]:.1f})"
        if offsets is not None:
            dx, dy = offsets[i]
            message += f" | dX={dx:+.2f} dY={dy:+.2f} mm"
        notes.append(message)
    label = f"A offset {mean_u:+.1f}, {mean_v:+.1f}px | rotation {motion.angle:+.1f}deg"
    return label, notes


_terminal_inbox = None


def terminal_commands(pending):
    global _terminal_inbox
    if _terminal_inbox is None:
        _terminal_inbox = queue.Queue()
        inbox = _terminal_inbox
        def read_lines():
            try:
                for line in sys.stdin:
                    inbox.put(line.strip().upper())
            except (OSError, ValueError) as exc:
                inbox.put(("INPUT_ERROR", str(exc)))
        threading.Thread(target=read_lines, daemon=True).start()
    commands = []
    while True:
        try:
            command = _terminal_inbox.get_nowait()
        except queue.Empty:
            break
        if isinstance(command, tuple):
            print("Terminal input unavailable. Use N in the CAM3 window.", flush=True)
        else:
            commands.append(command)
    return "", commands


def camera_window(args, field, checks):
    import cv2
    from cam3_view.model import BRIGHTNESS_MAX, BRIGHTNESS_MIN
    from cam3_view.pallet_tracking import PalletPlane, fullness

    cv2.setNumThreads(2)
    correct_pallet = bool(field and field.pallet_correction is not None)
    vision = CamVision(cv2, track_shift=not args.live or correct_pallet,
                       fixed_pick=bool(field and field.fixed_pick))
    vision.pickup_target = tuple(field.pick.origin[:2]) if field and not field.fixed_pick else None
    vision.set_brightness(args.brightness)
    plane_path = Path(args.pallet_plane)
    plane = None
    if correct_pallet and args.live:
        mapping_data = field.pallet_correction["plane"]
        plane = (RelativePalletMapping(mapping_data)
                 if field.pallet_correction.get("mode") == "relative-taught"
                 else PalletPlane(mapping_data))
        vision.relative_tracking = field.pallet_correction.get("mode") == "relative-taught"
        if plane.frame != field.frame:
            raise ValueError("Pallet calibration and field profile use different frame sizes.")
    elif plane_path.is_file() and not args.live:
        try:
            plane = PalletPlane(json.loads(plane_path.read_text(encoding="utf-8")))
        except (ValueError, KeyError) as exc:
            print("A plane calibration unavailable:", exc, flush=True)
    cam = cv2.VideoCapture(args.camera, getattr(cv2, "CAP_" + args.backend))
    expected = field.frame if field else (1920, 1080)
    link, cycle = None, None
    last_heartbeat = 0.0
    last_pallet_problem = ""
    pallet_seen = False
    pending = ""
    bootstrap_empty = args.setup_empty
    camera_started = time.monotonic()
    title = "CAM3 AUTO | P/A ROI | E/1-4/B/W references | G arm | N next | Q stop"
    guide = "P: pickup ROI   A: pallet A"
    if Path(args.references).is_file():
        try:
            load_camera_references(args.references, vision, expected, args.camera, args.backend)
            guide = "Loaded saved camera references. Check live pallet and pickup alignment."
            print("CAMERA REFS LOADED:", str(Path(args.references).resolve()), flush=True)
        except (ValueError, KeyError, TypeError, OSError) as exc:
            guide = "Camera reference load failed. Register references again."
            print("CAMERA REFS LOAD FAILED:", str(exc), flush=True)
    slider = "Brightness (%)"
    try:
        cv2.namedWindow(title)
        cv2.createTrackbar(slider, title, vision.brightness, BRIGHTNESS_MAX, lambda _position: None)
        cv2.setTrackbarMin(slider, title, BRIGHTNESS_MIN)
        cam.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*"MJPG"))
        cam.set(cv2.CAP_PROP_FRAME_WIDTH, expected[0])
        cam.set(cv2.CAP_PROP_FRAME_HEIGHT, expected[1])
        if not cam.set(cv2.CAP_PROP_AUTOFOCUS, 0):
            print("Camera autofocus lock unsupported; inspect image sharpness.", flush=True)
        stored_focus = getattr(vision, "focus", None)
        if stored_focus is not None:
            if not cam.set(cv2.CAP_PROP_FOCUS, stored_focus):
                raise RuntimeError("Saved camera focus could not be restored.")
        vision.focus = cam.get(cv2.CAP_PROP_FOCUS)
        camera_started = time.monotonic()
        camera_frames = 0
        while True:
            ok, frame = cam.read()
            if not ok or frame is None:
                raise RuntimeError("No camera frame. Check the camera index and backend.")
            if (frame.shape[1], frame.shape[0]) != expected:
                raise RuntimeError("Current frame size differs from the field calibration.")
            camera_frames += 1
            if bootstrap_empty:
                elapsed = time.monotonic() - camera_started
                if camera_frames < 30 or elapsed < 2 or frame[55:620,120:670].std() < 10:
                    if elapsed > 10:
                        raise RuntimeError("Camera remained blank during initial reference setup.")
                    cv2.waitKey(1)
                    continue
                if expected != (1920, 1080):
                    raise ValueError("Initial bench ROI setup requires the measured 1920x1080 frame.")
                vision.area("A", (120, 55, 550, 565))
                vision.area("PICK", (140, 745, 400, 330))
                vision.capture("e", frame)
                vision.capture("b", frame)
                save_camera_references(args.references, vision, expected, args.camera, args.backend)
                print("EMPTY CAMERA REFS SAVED:", str(Path(args.references).resolve()), flush=True)
                bootstrap_empty = False
            now = time.monotonic()
            active = cycle is not None and (args.sequence or cycle.state not in ("IDLE", "DONE"))
            selected = cv2.getTrackbarPos(slider, title)
            if active:
                if selected != vision.brightness:
                    cv2.setTrackbarPos(slider, title, vision.brightness)
            else:
                vision.set_brightness(selected)
            adjusted = vision.adjust(frame)
            scene = vision.observe(frame, now, adjusted)
            if correct_pallet and args.live:
                scene.pallet_offsets = None
                pallet = vision.bench.pallets.get("A")
                if scene.pallet_motion is not None and pallet is not None:
                    base = vision.pallet_tracking.reference_centers(pallet)
                    try:
                        shifts = plane.offsets(base, scene.pallet_motion.points(base), expected)
                        scene.pallet_offsets = shifts.tolist()
                    except ValueError as exc:
                        scene.diagnostic += f" | {exc}"
                if scene.pallet_offsets is None:
                    scene.pallet_visible = False
                    scene.diagnostic += " | Stable pallet correction unavailable"
            if scene.pallet_visible:
                pallet_seen = True
            elif pallet_seen:
                problem = scene.diagnostic.split(" | ", 1)[0]
                if problem != last_pallet_problem:
                    last_pallet_problem = problem
                    if args.verbose:
                        print("CAM3 HOLD:", problem, flush=True)
            if link is not None:
                event = None
                try:
                    event = link.inbox.get_nowait()
                    # Drop frames from arm motion before making a new decision.
                    if event["event"] in ("AT_HOLD", "AT_PICK_ABOVE", "AT_CENTER"):
                        vision.history.clear()
                except queue.Empty:
                    pass
                cycle.tick(scene, event=event, now=now)
                if cycle.state not in ("FAULT", "FULL") and now - last_heartbeat >= 0.5:
                    try:
                        link.send({"action": "heartbeat"})
                        last_heartbeat = now
                    except (OSError, ValueError):
                        cycle.fault("Pi connection closed. Holding state retained.")
                if args.sequence:
                    pending, commands = terminal_commands(pending)
                    for command in commands:
                        if command == "NEXT":
                            cycle.next(vision.ready())
            detail = f"A {fullness(scene.slot_states)}   |   Pick: "
            detail += str(tuple(round(v, 1) for v in scene.pick_center)) if scene.pick_center else "--"
            detail += "   Slots: " + " ".join(f"{i}:{s}" for i, s in enumerate(scene.slot_states, 1))
            pallet_offset, pallet_notes = pallet_report(vision, scene, expected, plane)
            if field and scene.pick_center:
                try:
                    dx, dy = field.pick.offset(*scene.pick_center)
                    detail += "   FIXED PICK: wafer detected" if field.fixed_pick else f"   dX {dx:+.2f} dY {dy:+.2f} mm"
                except ValueError:
                    detail += "   outside measured range"
            active = cycle is not None and (args.sequence or cycle.state not in ("IDLE", "DONE"))
            setup = vision.setup_status()
            extra_lines = (pallet_offset,) if not args.live or correct_pallet else ()
            shown = paint(cv2, adjusted, vision, scene, cycle.message if cycle else guide,
                          detail, setup, extra_lines)
            cv2.imshow(title, shown)
            code = cv2.waitKey(1) & 255
            if code in (ord("q"), 27):
                return
            if code == ord("s"):
                print(setup, flush=True)
                print(detail, flush=True)
                print("VISION:", scene.diagnostic, flush=True)
                if not args.live:
                    print(pallet_offset, flush=True)
                    for line in pallet_notes:
                        print(line, flush=True)
                if last_pallet_problem:
                    print("LAST PALLET HOLD:", last_pallet_problem, flush=True)
            try:
                if not active and code in (ord("p"), ord("a")):
                    name = {ord("p"): "PICK", ord("a"): "A"}[code]
                    box = select_roi(cv2, adjusted, name)
                    if box is not None:
                        vision.area(name, box)
                        save_camera_references(args.references, vision, expected, args.camera, args.backend)
                if not active and chr(code) in ("e", "1", "2", "3", "4", "b", "w"):
                    vision.capture(chr(code), frame)
                    save_camera_references(args.references, vision, expected, args.camera, args.backend)
                    print("CAMERA REFS SAVED:", str(Path(args.references).resolve()), flush=True)
                    guide = f"Saved {chr(code).upper()} reference"
                if code == ord("n") and args.sequence and cycle is not None:
                    cycle.next(vision.ready())
                if code == ord("g") and not active:
                    if not args.live:
                        guide = "Camera preview. Use --live only after field route checks."
                    elif not vision.ready():
                        guide = "Use the missing reference keys shown under PALLET REFS and AUTO REFS."
                    else:
                        if link is None:
                            args.resume_index = 0
                            if args.resume_sequence and args.sequence:
                                states = scene.slot_states
                                while args.resume_index < 4 and states[args.resume_index] == OCCUPIED:
                                    args.resume_index += 1
                                if args.resume_index == 4 or states[args.resume_index:] != (EMPTY,) * (4-args.resume_index):
                                    raise ValueError("Resume requires occupied A1 prefix and remaining slots EMPTY.")
                            link = Link(args, field.data, checks)
                            link.wait("READY", 12)
                            cycle = Cycle(field, link, ordered=args.sequence)
                            if args.resume_sequence and args.sequence:
                                states = scene.slot_states
                                prefix = 0
                                for state in states:
                                    if state != OCCUPIED:
                                        break
                                    prefix += 1
                                if prefix == 4 or states[prefix:] != (EMPTY,) * (4-prefix):
                                    raise ValueError("Resume requires occupied A1 prefix and remaining slots EMPTY.")
                                cycle.next_index = prefix
                            if args.sequence:
                                print(f"A{cycle.next_index+1} armed. After each verified CENTER return, place the next wafer and type NEXT or press N in CAM3 here.", flush=True)
                        if args.resume_sequence and args.sequence and args.resume_index:
                            cycle.state = "DONE"
                            cycle.message = f"A{args.resume_index} recovered at CENTER. Place next wafer and type NEXT or press N in CAM3"
                            print(cycle.message, flush=True)
                        else:
                            cycle.arm(vision.ready())
            except (ValueError, KeyError, OSError) as exc:
                guide = str(exc)
                print("SETUP:", exc, flush=True)
    finally:
        cam.release()
        cv2.destroyAllWindows()
        if link is not None:
            link.close()


def verify_route(args, field):
    print("Belts stopped, fixed base, empty/open jaws, no other controllers, start at taught CENTER.")
    print(f"Dry run uses the actual pickup and all four A routes. Travel: {field.travel_speed}; near fixtures: {field.near_speed}.")
    marker = Path(args.checks)
    if marker.exists():
        previous = json.loads(marker.read_text(encoding="utf-8"))
        if previous.get("profile") == field.digest:
            marker.write_text("{}", encoding="utf-8")
    link = Link(args, field.data, {}, dry=True)
    try:
        link.wait("READY", 12)
        u0, v0 = field.pick.origin[:2]
        nominal_routes = zip(SLOTS, (field.pick.min_u, u0, field.pick.max_u, u0))
        routes = [(slot, u, None) for slot, u in nominal_routes]
        if field.pallet_correction is not None:
            limit = field.pallet_limit
            routes = [
                (slot, u, [dx, dy])
                for slot, u, _ in routes
                for dx, dy in ((0, 0), (-limit, -limit), (-limit, limit), (limit, -limit), (limit, limit))
            ]
        for slot, u, offset in routes:
            if input(f"Confirm clear sweep for empty-jaw pickup at u={u:g} [PICK]: ").strip() != "PICK":
                raise RuntimeError("Dry run cancelled.")
            link.send({"action": "pick", "pixel": [u, v0]})
            link.wait("AT_PICK_ABOVE" if field.direct_transfer else "AT_HOLD", 190)
            target = f"A{slot}" if offset is None else f"A{slot} at dX/dY={offset} mm"
            if input(f"Confirm no contact and clear sweep to {target} [PLACE]: ").strip() != "PLACE":
                raise RuntimeError("Dry run cancelled.")
            command = {"action": "place", "slot": slot}
            if offset is not None:
                command["offset"] = offset
            link.send(command)
            link.wait("AT_CENTER", 130)
            if input("Confirm the full sweep had clearance, including the sensor [CLEAR]: ").strip() != "CLEAR":
                raise RuntimeError("No clear-route record was saved.")
        temporary = marker.with_suffix(".tmp")
        record = {"profile": field.digest, "slots": list(SLOTS)}
        if field.pallet_correction is not None:
            record["pallet_axis_limit_mm"] = field.pallet_limit
        temporary.write_text(json.dumps(record, indent=2), encoding="utf-8")
        temporary.replace(marker)
        print(f"DRY CHECKS: {marker}")
    finally:
        link.close()


def demo(ordered=False):
    import cv2
    import numpy as np
    frame = np.full((620, 1050, 3), 35, np.uint8)
    cv2.rectangle(frame, (545, 135), (865, 455), (210, 210, 210), -1)
    centers = [(625, 215), (785, 215), (625, 375), (785, 375)]
    for center in centers:
        cv2.circle(frame, center, 50, (45, 45, 45), -1)
    vision = CamVision(cv2)
    for name, box in (("PICK", (60, 410, 330, 185)),
                      ("A", (490, 80, 430, 420))):
        vision.area(name, box)
    vision.capture("b", frame)
    vision.bench.remember_empty("A", frame, vision.detect(frame, vision.regions["A"], "A"), centers)
    arrived = frame.copy()
    cv2.circle(arrived, (245, 502), 48, (240, 240, 240), -1)
    vision.capture("w", arrived)
    for key, center in zip(SLOTS, centers):
        occupied = frame.copy()
        cv2.circle(occupied, center, 48, (242, 242, 242), -1)
        vision.capture(key, occupied)
    on_slot_one = frame.copy()
    cv2.circle(on_slot_one, centers[0], 48, (242, 242, 242), -1)
    arrived[80:500, 490:920] = on_slot_one[80:500, 490:920]
    placed = on_slot_one.copy()
    cv2.circle(placed, centers[1], 48, (242, 242, 242), -1)
    pickup = Pickup({"samples": [[244, 502, 10, 20], [237, 502, 9.65, 19.3], [262, 502, 10.9, 21.8]],
                     "check": [251, 502, 10.35, 20.7], "yTolerancePx": 3, "maxErrorMm": .5, "maxOffsetMm": 3})
    class FakeLink:
        def send(self, command):
            print("SIM ROBOT:", command)
        def stop(self):
            raise AssertionError("Unexpected simulated stop")
    cycle = Cycle(SimpleNamespace(pick=pickup), FakeLink())
    cycle.arm(vision.ready())
    now = time.monotonic()
    def play(img):
        nonlocal now
        vision.history.clear()
        for _ in range(3):
            now += .1
            sample = vision.observe(img, now)
        return sample
    if ordered:
        sequence_demo(vision, pickup, frame, centers, play)
        return
    view = play(arrived)
    print("CAM3:", view.pick_center, view.slot_states)
    if view.pick_center:
        print("ROBOT XY OFFSET:", tuple(round(x, 3) for x in pickup.offset(*view.pick_center)))
    cycle.tick(view, now=now)
    cycle.tick(view, {"event": "AT_HOLD"}, now=now)
    view = play(on_slot_one)
    cycle.tick(view, now=now)
    cycle.tick(view, {"event": "AT_CENTER"}, now=now)
    cycle.tick(play(placed), now=now)
    print(cycle.message)
    if cycle.state != "DONE" or cycle.slot != "2":
        raise RuntimeError("Synthetic integrated cycle failed.")


def sequence_demo(vision, pickup, blank, centers, play):
    import cv2
    calls, full_alerts = [], []
    def command(cmd):
        calls.append(cmd)
        print("SIM ROBOT:", cmd)

    link = SimpleNamespace(send=command, stop=lambda: calls.append({"action": "stop"}))
    def alert():
        full_alerts.append(True)
        print("PALLET A FULL: A1-A4 occupied; arm at CENTER")

    cycle = Cycle(SimpleNamespace(pick=pickup), link, ordered=True, notify=alert)
    pallet = blank.copy()
    cycle.arm(vision.ready())
    for i, center in enumerate(centers):
        arrived = pallet.copy()
        cv2.circle(arrived, (245, 502), 48, (240, 240, 240), -1)
        view = play(arrived)
        if i != 0:
            cycle.tick(view, now=i*10)
            assert cycle.state == "DONE" and len(calls) == i*2
            cycle.next(vision.ready())
        cycle.tick(view, now=i*10+.1)
        assert cycle.slot == SLOTS[i] and cycle.state == "PICKING"
        cycle.tick(view, {"event": "AT_HOLD"}, now=i*10+.2)
        cycle.tick(play(arrived), now=i*10+.25)
        assert cycle.state == "VERIFY_PICK" and len(calls) == i*2 + 1
        view = play(pallet)
        cycle.tick(view, now=i*10+.3)
        cycle.tick(view, {"event": "AT_CENTER"}, now=i*10+.4)
        cv2.circle(pallet, center, 48, (242, 242, 242), -1)
        cycle.tick(play(pallet), now=i*10+.5)
    cycle.tick(play(pallet), now=41)
    cycle.tick(play(pallet), now=42)
    transfers = [cmd for cmd in calls if cmd.get("action") in ("pick", "place")]
    assert cycle.state == "FULL" and len(full_alerts) == 1 and len(transfers) == 8


def setup_feed(args):
    if args.pick_above is None:
        raise ValueError("--setup-feed requires six taught --pick-above values.")
    data = json.loads(Path(__file__).with_name("r4_feed_profile.example.json").read_text(encoding="utf-8"))
    recorded_contact = [119.53, -6.59, -96.59, 5.88, -5.36, 82.0]
    if max(abs(a-b) for a, b in zip(args.pick_above, recorded_contact)) <= 3:
        raise ValueError("This matches the pickup approach that contacted the sensor. Teach a clear approach.")
    data["aboveJoints"] = args.pick_above
    if args.pick is not None:
        data["pickJoints"] = args.pick
    if args.pickup_origin is not None:
        data["pickup"]["origin"] = args.pickup_origin
    data["travelSpeed"], data["nearSpeed"] = args.travel_speed, args.near_speed
    Field(data)
    path = Path(args.profile)
    with path.open("x", encoding="utf-8") as output:
        json.dump(data, output, indent=2)
        output.write("\n")
    print(f"FEED PROFILE: {path.resolve()} | Travel {data['travelSpeed']}; near fixtures {data['nearSpeed']}")


def main():
    if "--pallets" in sys.argv[1:] or any(arg.startswith("--pallets=") for arg in sys.argv[1:]):
        from r4_pallets_ab import main as ab_main
        return ab_main(sys.argv[1:])
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    for flag in ("demo", "live", "verify-route", "setup-feed", "pi"):
        mode.add_argument("--" + flag, action="store_true", help=argparse.SUPPRESS if flag == "pi" else None)
    parser.add_argument("--resume-sequence", action="store_true", help="resume from live contiguous occupied slots after confirmed CENTER")
    parser.add_argument("--setup-empty", action="store_true", help="register currently empty measured bench regions once")
    parser.add_argument("--references", default="r4_camera_references.npz",
                        help="camera references saved after each ROI or reference registration")
    parser.add_argument("--verbose", action="store_true", help="print repeated vision diagnostics")
    parser.add_argument("--camera", type=int, default=1)
    parser.add_argument("--backend", choices=("DSHOW", "MSMF", "ANY"), default="MSMF")
    parser.add_argument("--brightness", type=int, default=100, help="starting image brightness in percent (25-400)")
    parser.add_argument("--sequence", action="store_true", help="ordered A1-A4; wait for NEXT between wafers")
    parser.add_argument("--profile")
    parser.add_argument("--pick-above", nargs=6, type=float, help="six safe taught pickup approach joints")
    parser.add_argument("--pick", nargs=6, type=float, help="optional re-taught P0 pickup joints")
    parser.add_argument("--pickup-origin", nargs=2, type=float, help="optional new P0 camera center")
    parser.add_argument("--travel-speed", type=int, default=50, help="speed between CENTER and approach poses")
    parser.add_argument("--near-speed", type=int, default=10, help="speed near a pickup or pallet fixture")
    parser.add_argument("--pallet-plane", default="r4_pallet_plane.json", help="optional measured pallet plane for mm offsets in preview")
    parser.add_argument("--checks")
    parser.add_argument("--host", default="r4-pi")
    parser.add_argument("--pi-folder", default=PI_FOLDER)
    parser.add_argument("--serial-device", default="/dev/ttyAMA0", help=argparse.SUPPRESS)
    args = parser.parse_args()
    if args.profile is None:
        args.profile = "r4_feed_profile.json" if args.sequence or args.setup_feed else "r4_field_profile.json"
    if args.checks is None:
        args.checks = "r4_feed_clear_checks.json" if args.sequence else "r4_clear_checks.json"
    try:
        if args.pi:
            pi_worker(args.serial_device)
        elif args.demo:
            demo(args.sequence)
        elif args.setup_feed:
            setup_feed(args)
        else:
            field = None
            checks = {}
            path = Path(args.profile)
            if (args.live or args.verify_route) and not path.is_file():
                hint = "Use --setup-feed with the taught approach." if args.sequence else "Start with r4_field_profile.example.json."
                raise RuntimeError("Missing field profile. " + hint)
            if path.is_file():
                field = Field(json.loads(path.read_text(encoding="utf-8")))
            if args.verify_route:
                verify_route(args, field)
            else:
                if args.live:
                    checks = json.loads(Path(args.checks).read_text(encoding="utf-8"))
                    if not field.certified(checks):
                        raise RuntimeError("Run --verify-route with the current field profile first.")
                    print("Live supervised cycle. Keep base fixed, belts stopped, clear area. "
                          "Verify empty jaws at CENTER and the A pallet orientation before G.", flush=True)
                    print(f"Travel {field.travel_speed}; pickup {field.pickup_speed}; pallet near {field.near_speed}.", flush=True)
                camera_window(args, field, checks)
    except (Exception, KeyboardInterrupt) as exc:
        if args.pi:
            emit("FAULT", detail=str(exc) or "interrupted")
        else:
            print("ABORT:", str(exc) or "interrupted", flush=True)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
