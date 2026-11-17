"""R4 communication rehearsal. All observations and actions are simulated.

Python 3.8+. No robot, serial, GPIO, webcam, belt or production MQTT access.
"""
import copy
import json
import math
import time
import uuid
from datetime import datetime, timezone


def utc_now():
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds")


def number(value):
    return type(value) in (int, float) and math.isfinite(value)


def text(value):
    return isinstance(value, str) and 0 < len(value.strip()) <= 160


class R4Simulator:
    """Single-owner state machine; receive(), advance() and controls are serialized.

    A real adapter must replace virtual feedback and observations, not merely
    substitute robot calls for advance(). No physical adapter is provided here.
    """

    def __init__(self, emit, clock=time.monotonic, verification="OK",
                 verify_first=False, fail_at=None):
        if verification not in ("OK", "NG", "UNKNOWN", "EMPTY"):
            raise ValueError("Unsupported virtual verification")
        self.emit = emit
        self.clock = clock
        self.session_id = "sim-" + uuid.uuid4().hex[:12]
        self.connected = True
        self.camera_online = True
        self.last_frame = None
        self.last_frame_utc = None
        self.robot_online = True
        self.robot_fault = False
        self.at_standby = True
        self.arm_clear = True
        self.gripper = "OPEN"
        self.stage = "STANDBY"
        self.object_location = "UNKNOWN"
        self.blocked = False
        self.arrival = None
        self.arrivals_seen = set()
        self.slots = {dock + str(i): {"state": "EMPTY", "palletPresent": True}
                      for dock in ("A", "B") for i in range(1, 5)}
        self.cache = {}
        self.active = None
        self.executions = 0
        self.verification = verification
        self.verify_first = verify_first
        self.fail_at = fail_at
        self.frame()

    def frame(self):
        """A virtual camera heartbeat, never a real camera-readiness claim."""
        if self.camera_online:
            self.last_frame = self.clock()
            self.last_frame_utc = utc_now()

    def camera_fresh(self):
        return (self.camera_online and self.last_frame is not None
                and 0 <= self.clock() - self.last_frame <= 1.0)

    def send(self, channel, body):
        message = dict(body, simulation=True, sessionId=self.session_id, ts=utc_now())
        self.emit(channel, copy.deepcopy(message))
        return message

    def reply(self, cmd_id, status, **extra):
        body = self.send("reply", dict(cmdId=cmd_id, status=status, **extra))
        if cmd_id in self.cache:
            self.cache[cmd_id]["reply"] = body
        return body

    def event(self, kind, **extra):
        body = self.send("event", dict(type=kind, **extra))
        cmd_id = extra.get("cmdId")
        if cmd_id in self.cache:
            self.cache[cmd_id]["events"].append(body)
        return body

    def snapshot(self):
        healthy = bool(self.connected and self.robot_online and not self.robot_fault
                       and self.camera_fresh())
        return {
            "healthy": healthy,
            "ready": bool(healthy and self.at_standby
                          and not self.blocked and self.active is None
                          and self.gripper != "UNKNOWN"),
            "robotOnline": self.robot_online,
            "atStandby": self.at_standby,
            "busy": self.active is not None,
            "activeCmdId": self.active["command"]["cmdId"] if self.active else None,
            "heldForReview": self.blocked,
            "stage": self.stage,
            "gripperState": self.gripper,
            "grasp": "UNCONFIRMED",
            "cam3Fresh": self.camera_fresh(),
            "cam3LastFrameAt": self.last_frame_utc,
            "frameAgeMs": (round((self.clock() - self.last_frame) * 1000)
                           if self.last_frame is not None else None),
            "objectLocation": self.object_location,
            "reportedRobotAngles": None,
            "reportedRobotCoords": None,
            "feedbackSource": "VIRTUAL_ONLY",
        }

    def announce(self, disc_no=1, angle=32.0, x=1.2, y=-0.8):
        """Explicit fake CAM3 stimulus; stable/range are scenario assumptions."""
        if self.active or self.blocked or self.arrival is not None:
            raise ValueError("Previous arrival/job must be resolved first")
        if not self.camera_fresh():
            raise ValueError("Virtual camera frame is stale")
        if disc_no is not None and (type(disc_no) is not int or disc_no < 0):
            raise ValueError("discNo must be an integer or null")
        if angle is not None and not number(angle):
            raise ValueError("angle must be finite or null")
        if not number(x) or not number(y):
            raise ValueError("center must be finite")
        self.arrival = {
            "arrivalId": self.session_id + "-arrival-" + uuid.uuid4().hex[:8],
            "discNo": disc_no, "centerMm": {"x": x, "y": y},
            "angleDeg": angle,
        }
        self.object_location = "STATION"
        self.announce_existing()
        return copy.deepcopy(self.arrival)

    def announce_existing(self):
        if self.arrival and self.arrival["arrivalId"] not in self.arrivals_seen:
            self.arrivals_seen.add(self.arrival["arrivalId"])
            self.event("STATION_ARRIVED", **self.arrival)

    def slot_states(self):
        for slot, observation in self.slots.items():
            visible = self.camera_fresh() and self.arm_clear
            self.event("SLOT_STATE", dock=slot[0], slot=slot,
                       state=observation["state"] if visible else "UNKNOWN",
                       palletPresent=observation["palletPresent"] if visible else None)

    @staticmethod
    def validate(command):
        if not isinstance(command, dict) or not text(command.get("cmdId")):
            raise ValueError("cmdId 문자열이 필요합니다")
        if command.get("cmd") not in ("STATE?", "PICK_OK", "PICK_NG"):
            raise ValueError("지원 명령: STATE?, PICK_OK, PICK_NG")
        if command["cmd"] == "STATE?":
            return
        if not text(command.get("arrivalId")):
            raise ValueError("arrivalId 문자열이 필요합니다")
        if command["cmd"] == "PICK_OK":
            if command.get("slot") not in tuple(d + str(i) for d in ("A", "B") for i in range(1, 5)):
                raise ValueError("slot은 A1~A4 또는 B1~B4입니다")
            if not number(command.get("targetAngleDeg")):
                raise ValueError("유한한 targetAngleDeg 숫자가 필요합니다")

    def receive(self, command, retained=False):
        if retained:
            return  # A stored command must never start a new job.
        cmd_id = command.get("cmdId") if isinstance(command, dict) else None
        try:
            self.validate(command)
            fingerprint = json.dumps(command, sort_keys=True, allow_nan=False)
        except (ValueError, TypeError) as exc:
            if text(cmd_id):
                # A malformed packet sharing a job ID must not rewrite its result.
                self.send("reply", dict(cmdId=cmd_id, status="ERR", reason=str(exc),
                                        **self.snapshot()))
            return
        if command["cmd"] == "STATE?":
            # The poll ID identifies this query; the active job ID is separate.
            # Do not replace an existing job's cached ACK/DONE/ERR with a STATE.
            self.send("reply", dict(type="STATE", cmdId=cmd_id, **self.snapshot()))
            return
        previous = self.cache.get(cmd_id)
        if previous:
            if previous["fingerprint"] != fingerprint:
                # Do not overwrite the original job's cached outcome.
                self.send("reply", {"cmdId": cmd_id, "status": "ERR",
                                    "reason": "동일 cmdId의 본문이 다릅니다"})
            else:
                self.emit("reply", copy.deepcopy(previous["reply"]))
            return
        if len(self.cache) >= 1000:
            self.reply(cmd_id, "ERR", reason="시험 세션 요청 기록 한도 초과")
            return
        self.cache[cmd_id] = {"fingerprint": fingerprint, "reply": None, "events": []}
        self.reply(cmd_id, "ACK")
        if self.active:
            self.reply(cmd_id, "ERR", reason="다른 이송 작업 진행 중", **self.snapshot())
            return
        if not self.snapshot()["ready"]:
            self.reply(cmd_id, "ERR", reason="대기 자세·카메라·보류 상태를 확인하세요", **self.snapshot())
            return
        if self.arrival is None or self.arrival["arrivalId"] != command["arrivalId"]:
            self.reply(cmd_id, "ERR", reason="현재 도착 건과 arrivalId 불일치", **self.snapshot())
            return
        self.active = {"command": copy.deepcopy(command),
                       "arrival": copy.deepcopy(self.arrival), "index": 0}
        steps = ["REVALIDATE", "PICK_APPROACH", "PICK", "CLOSE", "LIFT",
                 "TRANSFER", "PLACE", "OPEN", "CLEAR"]
        if command["cmd"] == "PICK_OK" and self.verify_first:
            steps += ["VERIFY", "RETURN"]
        else:
            steps += ["RETURN"]
            if command["cmd"] == "PICK_OK":
                steps += ["VERIFY"]
        self.active["steps"] = steps

    def fail(self, reason):
        self.blocked = True
        if self.active:
            cmd_id = self.active["command"]["cmdId"]
            self.active = None
            self.reply(cmd_id, "ERR", reason=reason, **self.snapshot())

    def advance(self):
        """Advance ONE simulated feedback step. No sleeping and no hardware."""
        if not self.active:
            return
        if not self.connected:
            self.fail("통신 단절: 자동 재개하지 않습니다")
            return
        if not self.robot_online:
            self.fail("가상 로봇 응답 실패")
            return
        if self.robot_fault:
            self.fail("가상 로봇 오류 상태")
            return
        if not self.camera_fresh():
            self.fail("CAM3 가상 영상 수신 만료")
            return
        job = self.active
        command = job["command"]
        step = job["steps"][job["index"]]
        cmd_id = command["cmdId"]
        if self.fail_at == step:
            self.robot_fault = True
            self.fail("시험용 오류 주입: " + step)
            return
        if step == "REVALIDATE":
            if self.arrival != job["arrival"]:
                self.fail("접수 후 원판 위치·번호·각도 변경")
                return
            if command["cmd"] == "PICK_OK":
                observation = self.slots[command["slot"]]
                if observation != {"state": "EMPTY", "palletPresent": True}:
                    self.fail("최신 목표 칸이 비어 있지 않거나 팔레트 미확인")
                    return
                if self.arrival["discNo"] is None or self.arrival["angleDeg"] is None:
                    self.fail("정상 적재의 원판 번호 또는 방향 미확인")
                    return
            self.executions += 1
        self.stage = step
        if step == "PICK_APPROACH":
            self.at_standby = False
            self.arm_clear = False
        elif step == "CLOSE":
            self.gripper = "CLOSED"
            # Closing alone supplies no observation of a successful grasp.
            self.object_location = "UNKNOWN"
        elif step == "LIFT":
            self.arrival = None
        elif step == "OPEN":
            self.gripper = "OPEN"
            if command["cmd"] == "PICK_NG":
                self.event("RELEASED", cmdId=cmd_id)
        elif step == "CLEAR":
            self.arm_clear = True  # Virtual whole-arm feedback, not a timer proof.
            if command["cmd"] == "PICK_NG":
                self.event("CLEAR_AUX", cmdId=cmd_id)
        elif step == "RETURN":
            self.at_standby = True  # Virtual standby feedback.
            self.reply(cmd_id, "DONE", stage="STANDBY", grasp="UNCONFIRMED")
        elif step == "VERIFY":
            self.verify_slot(cmd_id, command["slot"], self.verification)
        job["index"] += 1
        if job["index"] == len(job["steps"]):
            self.active = None
            self.stage = "STANDBY"

    def verify_slot(self, cmd_id, slot, result):
        if not self.arm_clear or not self.camera_fresh():
            result = "UNKNOWN"
        state = {"OK": "OCCUPIED", "NG": "OCCUPIED", "EMPTY": "EMPTY"}.get(result, "UNKNOWN")
        angle = result if result in ("OK", "NG") else "UNKNOWN"
        self.slots[slot]["state"] = state
        self.event("SLOT_VERIFIED", cmdId=cmd_id, slot=slot, state=state,
                   angleResult=angle,
                   reason="가상 CAM3 확인" if state != "UNKNOWN" else "가상 가림/미확인")
        self.object_location = slot if state == "OCCUPIED" else "UNKNOWN"
        # Reservations and final completion remain R1's decision.
        self.blocked = result != "OK"

    def reobserve(self, cmd_id, result="OK"):
        """Explicit local fake-camera stimulus for the SAME original request."""
        record = self.cache.get(cmd_id)
        if record is None or record["reply"].get("status") != "DONE" or self.active:
            raise ValueError("완료된 정상 이송 요청만 재관측할 수 있습니다")
        command = json.loads(record["fingerprint"])
        if command["cmd"] != "PICK_OK" or result not in ("OK", "NG", "EMPTY", "UNKNOWN"):
            raise ValueError("정상 적재의 유효한 관측 결과가 필요합니다")
        self.verify_slot(cmd_id, command["slot"], result)

    def disconnect(self):
        self.connected = False
        if self.active:
            self.fail("MQTT 연결 단절: 마지막 상태 유지, 자동 재개 없음")

    def reconnect(self):
        self.connected = True  # No action/step/retry is scheduled here.

    def previous_result(self, cmd_id):
        """Local diagnostic only. R1 has not agreed a result-query wire schema."""
        return copy.deepcopy(self.cache.get(cmd_id))
