"""Optional MQTT transport, restricted to sim/* topics. No hardware adapters."""
import json
import queue
import threading
import time
import uuid

from core import R4Simulator


def mqtt_module():
    try:
        import paho.mqtt.client as mqtt
    except ImportError as exc:
        raise RuntimeError("MQTT 모드에는 pip install -r requirements.txt가 필요합니다") from exc
    return mqtt


def checked_prefix(prefix):
    parts = prefix.split("/")
    if (len(parts) < 2 or parts[0] != "sim" or
            any(not p or not all(c.isalnum() or c in "-_" for c in p) for p in parts)):
        raise ValueError("시뮬레이터 토픽은 sim/ 으로 시작해야 합니다. 예: sim/r4")
    return prefix


def parse_json(payload):
    if len(payload) > 16384:
        raise ValueError("메시지 크기 제한 초과")

    def bad_constant(value):
        raise ValueError("JSON 비유한 숫자: " + value)

    return json.loads(payload.decode("utf-8"), parse_constant=bad_constant)


class MqttService:
    def __init__(self, host="127.0.0.1", port=18883, prefix="sim/r4",
                 output=None, step_seconds=0.15, **scenario):
        if not 0.01 <= step_seconds <= 30:
            raise ValueError("step_seconds 범위: 0.01~30")
        self.host, self.port = host, port
        self.prefix = checked_prefix(prefix)
        self.output = output or (lambda channel, body: None)
        self.step_seconds = step_seconds
        self.inbox = queue.Queue(maxsize=256)
        self.connected = threading.Event()
        self.subscribed = threading.Event()
        self.lost = threading.Event()
        self.stopping = threading.Event()
        self.error = None
        mqtt = mqtt_module()
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2,
                                  client_id="r4-sim-" + uuid.uuid4().hex[:12],
                                  clean_session=True, reconnect_on_failure=False)
        self.client.connect_timeout = 3.0
        self.client.on_connect = self.on_connect
        self.client.on_subscribe = self.on_subscribe
        self.client.on_disconnect = self.on_disconnect
        self.client.on_message = self.on_message
        self.sim = R4Simulator(self.publish, **scenario)

    def on_connect(self, client, userdata, flags, reason_code, properties):
        if reason_code.is_failure:
            self.error = "브로커 연결 거절: " + str(reason_code)
            self.lost.set()
            return
        self.connected.set()
        client.subscribe(self.prefix + "/cmd", qos=1)

    def on_subscribe(self, client, userdata, mid, reason_codes, properties):
        if any(code.is_failure for code in reason_codes):
            self.error = "명령 토픽 구독 거절"
            self.lost.set()
        else:
            self.subscribed.set()

    def on_disconnect(self, client, userdata, flags, reason_code, properties):
        self.connected.clear()
        if not self.stopping.is_set():
            self.lost.set()

    def on_message(self, client, userdata, message):
        # Network callback only queues bytes; it never advances equipment state.
        if message.topic != self.prefix + "/cmd":
            return
        try:
            self.inbox.put_nowait((bytes(message.payload), message.retain))
        except queue.Full:
            self.error = "수신 큐 초과: 작업을 보류합니다"
            self.lost.set()

    def publish(self, channel, body):
        self.output(channel, body)
        if not self.connected.is_set() or self.lost.is_set():
            return  # Local ERR/result retained in this process; never auto replay.
        info = self.client.publish(self.prefix + "/" + channel,
                                   json.dumps(body, ensure_ascii=False, allow_nan=False),
                                   qos=1, retain=False)
        info.wait_for_publish(timeout=3)
        if info.rc != 0 or not info.is_published():
            raise RuntimeError("MQTT 발행 확인 실패: " + channel)

    def start(self):
        try:
            self.client.connect(self.host, self.port, keepalive=15)
            self.client.loop_start()
            if not self.subscribed.wait(5) or self.lost.is_set():
                raise RuntimeError(self.error or "브로커 연결/구독 시간 초과")
            self.sim.slot_states()
            self.sim.announce()
        except BaseException:
            self.stop()
            raise

    def run(self):
        try:
            self.start()
            deadline = time.monotonic() + self.step_seconds
            while not self.stopping.is_set():
                if self.lost.is_set():
                    self.sim.disconnect()
                    raise RuntimeError(self.error or "MQTT 연결 단절. 자동 재접속/재개 없음")
                try:
                    payload, retained = self.inbox.get(timeout=0.02)
                except queue.Empty:
                    pass
                else:
                    try:
                        command = parse_json(payload)
                    except (ValueError, UnicodeError):
                        print("[SIM] 잘못된 JSON 무시", flush=True)
                    else:
                        self.sim.receive(command, retained=retained)
                self.sim.frame()
                if time.monotonic() >= deadline:
                    self.sim.advance()
                    deadline = time.monotonic() + self.step_seconds
        except BaseException:
            if self.sim.active:
                # Stop the virtual operation and keep the terminal ERR locally.
                self.lost.set()
                self.sim.disconnect()
            raise
        finally:
            self.stop()

    def stop(self):
        self.stopping.set()
        self.client.disconnect()
        self.client.loop_stop()


class MockR1:
    """Test client, not the team's actual R1 controller."""

    def __init__(self, host="127.0.0.1", port=18883, prefix="sim/r4"):
        self.host, self.port = host, port
        self.prefix = checked_prefix(prefix)
        self.messages = queue.Queue()
        self.subscribed = threading.Event()
        mqtt = mqtt_module()
        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2,
                                  client_id="mock-r1-" + uuid.uuid4().hex[:12],
                                  reconnect_on_failure=False)
        self.client.connect_timeout = 3.0
        self.client.on_connect = self.on_connect
        self.client.on_subscribe = self.on_subscribe
        self.client.on_message = self.on_message

    def on_connect(self, client, userdata, flags, reason_code, properties):
        if not reason_code.is_failure:
            client.subscribe([(self.prefix + "/reply", 1), (self.prefix + "/event", 1)])

    def on_subscribe(self, client, userdata, mid, reason_codes, properties):
        if not any(code.is_failure for code in reason_codes):
            self.subscribed.set()

    def on_message(self, client, userdata, message):
        try:
            self.messages.put((message.topic, parse_json(message.payload)))
        except (ValueError, UnicodeError):
            pass

    def start(self):
        try:
            self.client.connect(self.host, self.port, keepalive=15)
            self.client.loop_start()
            if not self.subscribed.wait(5):
                raise RuntimeError("모의 R1 연결/구독 시간 초과")
        except BaseException:
            self.stop()
            raise

    def send(self, command):
        info = self.client.publish(self.prefix + "/cmd", json.dumps(command, allow_nan=False),
                                   qos=1, retain=False)
        info.wait_for_publish(timeout=3)
        if not info.is_published():
            raise RuntimeError("모의 R1 명령 발행 실패")

    def wait(self, predicate, timeout=8):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            try:
                topic, body = self.messages.get(timeout=max(0.01, deadline - time.monotonic()))
            except queue.Empty:
                break
            if predicate(topic, body):
                return body
        raise TimeoutError("응답 시간 초과")

    def stop(self):
        self.client.disconnect()
        self.client.loop_stop()
