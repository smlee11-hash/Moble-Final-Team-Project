"""R1의 D7 진입 메시지와 상태 요청을 받아 CAM1 검사 결과를 발행한다."""
from __future__ import annotations

import argparse
import json
import logging
import math
import os
from queue import Empty, Full, Queue
import time

from ..settings import load_config, with_overrides
from ..sources.base import SourceError, make_source
from .camera_run import TriggeredCamera
from .service import R3Coordinator
from .triggers import TriggerIgnored

COMMAND_TOPIC = "line/r3/cmd"
REPLY_TOPIC = "line/r3/reply"
EVENT_TOPIC = "line/r3/event"
log = logging.getLogger(__name__)


class R3Mqtt:
    def __init__(self, client, cfg: dict, entry_topic: str):
        if (not entry_topic or any(char in entry_topic for char in "+#\0")
                or entry_topic in {COMMAND_TOPIC, REPLY_TOPIC, EVENT_TOPIC}):
            raise ValueError("별도의 D7 진입 MQTT 토픽을 지정하세요")
        self.client = client
        self.entry_topic = entry_topic
        self.incoming: Queue[tuple[str, bytes, float]] = Queue(maxsize=128)
        self.coordinator = R3Coordinator(cfg, on_final_event=self.publish_event)
        self.camera = TriggeredCamera(cfg, self.coordinator)
        client.on_connect = self.on_connect
        client.on_message = self.on_message

    def on_connect(self, client, userdata, flags, reason_code, properties):
        if reason_code.is_failure:
            log.error("MQTT 연결 거부: %s", reason_code)
            return
        status, _ = client.subscribe([(COMMAND_TOPIC, 1), (self.entry_topic, 1)])
        if status == 0:
            log.info("MQTT 연결: 상태 요청 %s, D7 진입 %s", COMMAND_TOPIC, self.entry_topic)
        else:
            log.error("MQTT 구독 요청 실패: %s", status)

    def on_message(self, client, userdata, message):
        # 네트워크 콜백에서 영상 처리 상태를 수정하지 않는다.
        if message.retain:
            return
        try:
            self.incoming.put_nowait((message.topic, message.payload, time.monotonic()))
        except Full:
            log.error("MQTT 수신 대기열이 가득 찼습니다: %s", message.topic)

    def drain(self):
        for _ in range(32):
            try:
                topic, raw, received_at = self.incoming.get_nowait()
            except Empty:
                return
            try:
                self.handle_message(topic, raw, received_at=received_at)
            except TriggerIgnored as exc:
                log.info("D7 진입 신호 무시: %s", exc)
            except ValueError as exc:
                log.warning("잘못된 MQTT 메시지 (%s): %s", topic, exc)

    def handle_message(self, topic: str, raw: bytes, *, received_at: float):
        payload = json.loads(raw)
        if not isinstance(payload, dict):
            raise ValueError("JSON 객체가 필요합니다")
        if topic == COMMAND_TOPIC and payload.get("cmd") == "STATE?":
            cmd_id = payload.get("cmdId")
            if not isinstance(cmd_id, str) or not cmd_id.strip():
                raise ValueError("STATE?에 cmdId 문자열이 필요합니다")
            self.publish(REPLY_TOPIC, self.coordinator.handle_command(payload))
        elif topic == self.entry_topic:
            trigger_id = payload.get("triggerId")
            if type(trigger_id) not in (str, int) or not str(trigger_id).strip():
                raise ValueError("DISC_ENTERED에 triggerId가 필요합니다")
            receipt = self.camera.start(payload, received_at=received_at)
            log.info("D7 진입: %s (%s), 프레임 수집까지 %.3f초",
                     receipt.inspection_id, trigger_id, receipt.capture_delay_s)

    def publish_event(self, event: dict):
        log.info("%s %s · 원판 %s · %s",
                 event["type"], event["inspectionId"], event["discNo"], event["verdict"])
        self.publish(EVENT_TOPIC, event)

    def publish(self, topic: str, payload: dict):
        info = self.client.publish(topic, json.dumps(payload, ensure_ascii=False), qos=1, retain=False)
        if info.rc != 0:
            log.warning("MQTT 발행 즉시 완료 불가 (%s): %s", topic, info.rc)

    def step(self, source):
        self.drain()
        frame = source.read()
        if frame is not None:
            self.camera.on_frame(frame)
        self.camera.expire()


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description="CAM1 D7 센서 연동 서비스")
    ap.add_argument("--config")
    ap.add_argument("--camera", type=int, help="CAM1 번호. 생략하면 camera.index 사용")
    ap.add_argument("--mqtt-host", required=True, help="R1과 합의한 MQTT 브로커 주소")
    ap.add_argument("--mqtt-port", type=int, default=1883)
    ap.add_argument("--mqtt-tls", action="store_true")
    ap.add_argument("--entry-topic", required=True, help="R1과 합의한 D7 진입 메시지 토픽")
    ap.add_argument("--sensor-distance-mm", type=float, help="D7 감지 시점부터 촬영을 시작할 위치까지 이동 거리")
    ap.add_argument("--belt-speed-mm-s", type=float, help="시험 중 실제 벨트 속도")
    args = ap.parse_args(argv)
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
    try:
        from paho.mqtt.client import CallbackAPIVersion, Client
    except ImportError:
        log.error("MQTT 의존성을 설치하세요: python -m pip install -r inspection/requirements.txt")
        return 2
    try:
        cfg = load_config(args.config)
        overrides = {key: val for key, val in {
            "sensor_to_camera_mm": args.sensor_distance_mm,
            "belt_speed_mm_s": args.belt_speed_mm_s,
        }.items() if val is not None}
        if not all(math.isfinite(val) for val in overrides.values()):
            raise ValueError("센서 거리와 벨트 속도는 유한한 숫자여야 합니다")
        cfg = with_overrides(cfg, r3=overrides)
        client = Client(CallbackAPIVersion.VERSION2)
        if args.mqtt_tls:
            client.tls_set()
        if user := os.environ.get("R3_MQTT_USER"):
            client.username_pw_set(user, os.environ.get("R3_MQTT_PASSWORD"))
        service = R3Mqtt(client, cfg, args.entry_topic)
        with make_source(cfg, "camera", index=args.camera) as source:
            client.connect(args.mqtt_host, args.mqtt_port, keepalive=30)
            client.loop_start()
            try:
                log.info("CAM1 %s · 세션 %s", source.info(), service.coordinator.aggregator.session_id)
                while True:
                    service.step(source)
            finally:
                client.disconnect()
                client.loop_stop()
    except KeyboardInterrupt:
        return 0
    except (OSError, ValueError, SourceError) as exc:
        log.error("%s", exc)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
