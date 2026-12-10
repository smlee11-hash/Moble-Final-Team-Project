"""R1 MQTT adapter for a supervised one-wafer CAM3/A1 field test."""
from collections import deque
from datetime import datetime, timezone
import json
import math
from pathlib import Path
from queue import Empty, Full, Queue, SimpleQueue
from uuid import uuid4

CMD, REPLY, EVENT = "line/r4/cmd", "line/r4/reply", "line/r4/event"
ARRIVAL_SECONDS = 0.3
MAX_SAMPLE_GAP = 0.25
REPORT_INTERVAL = 2.0
# H-019-R4-2: allow one 2 s reporting interval plus 3 s transport/loop headroom.
# Camera freshness (1 s), faults and command timeouts remain independent.
MAX_STATUS_AGE = 5.0


class DiscReader:
    """Read the same sticker number as CAM1, independently from the CAM3 image."""

    def __init__(self, config_path, diameter_mm):
        import yaml
        self.config = yaml.safe_load(Path(config_path).read_text(encoding="utf-8-sig"))
        self.diameter_mm = diameter_mm

    def __call__(self, frame, roi, contour):
        import cv2
        from inspection.core.align import Rectified, mm_to_image_affine
        from inspection.core.disc_id import read_disc_id
        from inspection.core.fiducials import find_fiducials, to_gray

        x, y, _, _ = roi
        left, top, width, height = cv2.boundingRect(contour)
        # The contour is local to the pickup ROI. Read the sticker inside this
        # wafer instead of accepting a second sticker elsewhere in the image.
        image = frame[y+top:y+top+height, x+left:x+left+width]
        gray = to_gray(image)
        mm_per_px = self.diameter_mm / ((width + height) / 2)
        matches = find_fiducials(gray, self.config, mm_per_px, retry_contrast=True)
        if len(matches) != 1:
            return None
        match = matches[0]
        if math.dist(match.center, (width/2, height/2)) > min(width, height)/4:
            return None
        rect = Rectified(gray, mm_to_image_affine(match), self.config["rectify"]["px_per_mm"])
        result = read_disc_id(rect, self.config)
        return int(result.number) if result.ok and result.number is not None else None


class Broker:
    def __init__(self, host, port):
        import paho.mqtt.client as mqtt

        self.commands = SimpleQueue()
        self.generation = 0
        self.connected = False
        self.state_reports = Queue(maxsize=128)
        self.dropped_state_logs = 0
        self.state_provider = None
        self.control_provider = None
        self.diagnostics = None
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"r4-cam3-{uuid4().hex}")
        self.client.reconnect_delay_set(min_delay=1, max_delay=5)
        self.client.on_connect = self.on_connect
        self.client.on_disconnect = self.on_disconnect
        self.client.on_message = self.on_message
        self.client.connect_async(host, port, keepalive=10)
        self.client.loop_start()

    def on_connect(self, client, _userdata, _flags, reason, _properties):
        if reason == 0:
            client.subscribe(CMD, qos=1)
            self.generation += 1
            self.connected = True
            self.publish_current_state()

    def set_state_provider(self, provider):
        self.state_provider = provider
        if self.connected:self.publish_current_state()

    def publish_current_state(self, cmd_id=None):
        if self.state_provider is None:return
        try:
            fields=dict(self.state_provider())
        except Exception as error:
            fields=dict(healthy=False,ready=False,atStandby=False,busy=True,
                        gripperEmpty=None,activeCmdId=None,reason='R4 status service error: '+str(error))
        fields['type']='STATE'
        if cmd_id is not None:fields['cmdId']=cmd_id
        self.publish(REPLY, fields)
        self.queue_state_log('MQTT_STATE_REPLY', fields)

    def queue_state_log(self, event, fields):
        # Never wait for local disk IO in the MQTT network callback.
        try:self.state_reports.put_nowait(dict(fields, _trace_event=event))
        except Full:self.dropped_state_logs += 1

    def drain_state_logs(self):
        for _ in range(32):
            try:fields=self.state_reports.get_nowait()
            except Empty:break
            event=fields.pop('_trace_event','MQTT_STATE_REPLY')
            if self.diagnostics:self.diagnostics.record(event,**fields)
        if self.dropped_state_logs and self.diagnostics:
            count=self.dropped_state_logs;self.dropped_state_logs=0
            self.diagnostics.record('MQTT_TRACE_DROPPED',count=count)

    def on_disconnect(self, _client, _userdata, _flags, _reason, _properties):
        self.connected = False

    def on_message(self, _client, _userdata, message):
        if message.topic != CMD or message.retain or len(message.payload) > 4096:
            return
        try:
            command = json.loads(message.payload)
        except (ValueError, UnicodeError):
            return
        if isinstance(command, dict):
            cmd_id=command.get('cmdId')
            if getattr(self,'control_provider',None) is not None and self.control_provider(command):
                return
            if (command.get('cmd')=='STATE?' and self.state_provider is not None
                    and isinstance(cmd_id,str) and 0<len(cmd_id)<=256):
                self.queue_state_log('MQTT_STATE_QUERY', {'cmdId':cmd_id,
                    'receivedAtUTC':datetime.now(timezone.utc).isoformat(), 'generation':self.generation})
                self.publish_current_state(cmd_id)
                return
            self.commands.put((self.generation, command))

    def publish(self, topic, fields):
        if not self.connected:
            return
        # Never retain a position, empty observation, or command result.
        payload = dict(fields, ts=datetime.now(timezone.utc).isoformat())
        if fields.get('type')=='AT_PICK_ABOVE':
            payload['ts']=fields['ts']  # R4 PC's confirmed Pi-receipt UTC, not dispatch time.
        # QoS 0 for periodic observations avoids replaying old sensor samples
        # when a broker connection drops. Arrival and final results use QoS 1.
        periodic = fields.get("type") in ("STATE", "STATION_EMPTY", "SLOT_STATE")
        info=self.client.publish(topic, json.dumps(payload), qos=0 if periodic else 1, retain=False)
        if fields.get('type')=='STATION_EMPTY':
            self.queue_state_log('MQTT_STATION_EMPTY_PUBLISH',dict(publishedAtUTC=payload['ts'],
                mqttResult=getattr(info,'rc',None),mqttMid=getattr(info,'mid',None),
                qos=0,generation=self.generation))
        elif fields.get('type')=='AT_PICK_ABOVE':
            self.queue_state_log('MQTT_PICKUP_ABOVE_PUBLISH',dict(cmdId=fields['cmdId'],
                confirmedAtUTC=payload['ts'],mqttResult=getattr(info,'rc',None),
                mqttMid=getattr(info,'mid',None),qos=1,generation=self.generation))

    def close(self):
        self.client.disconnect()
        self.client.loop_stop()


class Station:
    """Arrival is one report per occupancy, with independent sticker identity."""

    def __init__(self, publish):
        self.publish = publish
        self.samples = deque()
        self.arrival = None
        self.arrival_center = None
        self.last_empty = -math.inf
        self.last_angle = None

    def observe(self, now, center, number, empty, angle=None, require_number=False):
        self.last_angle = angle if type(angle) in (int,float) and math.isfinite(angle) else None
        if center is None:
            self.samples.clear()
            if empty:
                self.arrival = None
                self.arrival_center = None
                if now - self.last_empty >= REPORT_INTERVAL:
                    self.publish(EVENT, {"type": "STATION_EMPTY"})
                    self.last_empty = now
            return
        self.last_empty = -math.inf
        if self.samples and (now - self.samples[-1][0] > MAX_SAMPLE_GAP
                             or math.dist(center, self.samples[0][1]) > 3):
            self.samples.clear()
        self.samples.append((now, center, number))
        while len(self.samples) > 3 and now - self.samples[1][0] >= 1.0:
            self.samples.popleft()
        if self.arrival is not None or len(self.samples) < 3:
            return
        span = now - self.samples[0][0]
        if span < ARRIVAL_SECONDS:
            return
        if require_number and number is None:return
        known = {number for _, _, number in self.samples if number is not None}
        unique = next(iter(known)) if len(known) == 1 else None
        if unique is not None and sum(sample[2] == unique for sample in self.samples) >= 2:
            number = unique
        elif span < 1.0:
            return
        else:
            if require_number:return
            number = None
        if require_number and self.samples[-1][2] != number:return
        self.arrival = {"arrivalId": uuid4().hex, "discNo": number, "angleDeg": self.last_angle if require_number else None}
        self.arrival_center = center
        self.publish(EVENT, {"type": "STATION_ARRIVED", **self.arrival})

    def matches(self, arrival_id):
        if self.arrival is None or not self.samples:
            return False
        return (self.arrival["arrivalId"] == arrival_id
                and self.arrival["discNo"] is not None
                and self.samples[-1][2] == self.arrival["discNo"]
                and math.dist(self.samples[-1][1], self.arrival_center) <= 3)


class LineTest:
    """Own the line request while the existing field cycle owns robot movement."""

    def __init__(self, broker):
        self.broker = broker
        self.station = Station(broker.publish)
        self.link = self.cycle = self.job = None
        self.faulted = self.returned = False
        self.report = None
        self.last_report = -math.inf
        self.last_status = self.last_query = -math.inf
        self.standby = False
        self.cache = {}
        self.generation = broker.generation
        self.message = "R1 one-wafer mode: press G at CENTER to connect Pi"

    def attach(self, link, cycle):
        if not self.broker.connected or self.faulted:
            raise ValueError("R1 mode needs a live MQTT connection and a fresh session.")
        self.link, self.cycle = link, cycle
        self.message = "R1 linked: waiting for verified robot CENTER"

    def snapshot(self, now, vision_ready):
        healthy = (self.link is not None and self.broker.connected and not self.faulted
                   and now - self.last_status <= MAX_STATUS_AGE and vision_ready)
        busy = self.job is not None and not self.returned
        return {"healthy": healthy, "ready": healthy and self.standby and self.job is None,
                "busy": busy, "atStandby": self.standby and healthy and not busy,
                "activeCmdId": self.job if busy else None}

    def reply(self, cmd_id, status, **extra):
        body = {"cmdId": cmd_id, "status": status, **extra}
        self.cache[cmd_id] = body
        self.broker.publish(REPLY, body)

    def command(self, now, body, vision_ready, scene):
        cmd_id = body.get("cmdId")
        if not isinstance(cmd_id, str) or not cmd_id or len(cmd_id) > 256:
            return
        command = body.get("cmd")
        if command == "STATE?":
            self.broker.publish(REPLY, {"type": "STATE", "cmdId": cmd_id,
                                       **self.snapshot(now, vision_ready)})
        elif cmd_id in self.cache:
            self.broker.publish(REPLY, self.cache[cmd_id])
        elif command != "PICK_OK" or body.get("slot") != "A1":
            self.reply(cmd_id, "ERR", reason="One-wafer test accepts PICK_OK to A1 only")
        elif type(body.get("targetAngleDeg")) not in (int, float) or body["targetAngleDeg"] != 0:
            self.reply(cmd_id, "ERR", reason="This test uses the taught A1 orientation only")
        elif not self.snapshot(now, vision_ready)["ready"]:
            self.reply(cmd_id, "ERR", reason="Robot not ready at CENTER")
        elif (not self.station.matches(body.get("arrivalId")) or not scene.pallet_visible
              or scene.slot_states[0] != "EMPTY" or scene.pick_center is None):
            self.reply(cmd_id, "ERR", reason="Latest numbered wafer or empty A1 unconfirmed")
        else:
            try:
                self.cycle.field.pick.offset(*scene.pick_center)
                if self.cycle.correct_pallet:
                    if scene.pallet_offsets is None:
                        raise ValueError("Stable pallet correction unavailable")
                    self.cycle.field.corrected_place("1", scene.pallet_offsets[0])
            except ValueError as exc:
                self.reply(cmd_id, "ERR", reason=str(exc))
                return
            self.job, self.returned = cmd_id, False
            self.standby = False
            self.cycle.arm(True, target_slot="1")
            self.reply(cmd_id, "ACK")

    def robot_event(self, event, now):
        kind = event["event"]
        if kind == "HEALTH":
            self.last_status = now
        elif kind == "STATUS":
            self.last_status = now
            self.standby = event["atStandby"] is True
        elif kind == "FAULT" and self.job is None:
            self.faulted = True
            self.message = event["detail"]
            self.link.stop()
        elif kind == "AT_CENTER" and self.job is not None and not self.returned:
            self.returned, self.standby, self.last_status = True, True, now
            self.reply(self.job, "DONE")

    def fail(self, reason):
        self.faulted = True
        self.message = reason
        if self.link is not None:
            self.link.stop()
        if self.job is not None:
            if self.returned:
                self.broker.publish(EVENT, {"type": "SLOT_VERIFIED", "cmdId": self.job,
                                            "slot": "A1", "state": "UNKNOWN", "angleResult": "UNKNOWN"})
            else:
                self.reply(self.job, "ERR", reason=reason)
            self.job = None

    def step(self, scene, event, now, vision_ready, disc_no):
        if self.link is not None and (not self.broker.connected or self.broker.generation != self.generation):
            if not self.faulted:
                self.fail("MQTT connection changed; restart after checking equipment.")
        elif self.link is None and self.generation != self.broker.generation:
            self.generation = self.broker.generation
            self.station = Station(self.broker.publish)
        if event is not None and self.link is not None:
            self.robot_event(event, now)
        if not self.faulted and self.link is not None and self.job is None and now - self.last_query >= 0.5:
            try:
                self.link.send({"action": "status"})
                self.last_query = now
            except (OSError, ValueError):
                self.fail("Pi status channel closed.")
        status = self.snapshot(now, vision_ready)
        clear_view = status["atStandby"]
        self.station.observe(now, scene.pick_center if clear_view else None,
                             disc_no, clear_view and scene.pick_cleared)
        slots = scene.slot_states if clear_view and scene.pallet_visible else ("UNKNOWN",)*4
        if slots != self.report or now - self.last_report >= REPORT_INTERVAL:
            for index, state in enumerate(slots, 1):
                self.broker.publish(EVENT, {"type": "SLOT_STATE", "dock": "A", "slot": f"A{index}",
                                           "state": state, "palletPresent": True if clear_view and scene.pallet_visible else None})
            self.report, self.last_report = slots, now
        for _ in range(32):
            try:
                generation, body = self.broker.commands.get_nowait()
            except Empty:
                break
            if self.broker.connected and generation == self.broker.generation:
                self.command(now, body, vision_ready, scene)
        if self.job is not None and not self.faulted:
            motion_event = event if event and event["event"] != "STATUS" else None
            self.cycle.tick(scene, event=motion_event, now=now)
            self.message = self.cycle.message
            if self.cycle.state == "FAULT":
                self.fail(self.message)
            elif self.returned and self.cycle.state == "DONE":
                self.broker.publish(EVENT, {"type": "SLOT_VERIFIED", "cmdId": self.job,
                                            "slot": "A1", "state": "OCCUPIED", "angleResult": "UNKNOWN"})
                self.job = None
