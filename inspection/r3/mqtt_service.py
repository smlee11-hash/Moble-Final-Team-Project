"""CAM1 자동 검사 결과를 발행하고 R1의 상태 조회에 응답한다."""
from __future__ import annotations

import argparse
import json
import logging
import os
from queue import Empty, Full, Queue

from ..settings import load_config
from ..sources.base import SourceError, make_source
from .camera_run import CameraInspection
from .service import R3Coordinator

COMMAND_TOPIC = "line/r3/cmd"
REPLY_TOPIC = "line/r3/reply"
EVENT_TOPIC = "line/r3/event"
log = logging.getLogger(__name__)


class R3Mqtt:
    def __init__(self, client, cfg: dict):
        self.client = client
        self.incoming: Queue[bytes] = Queue(maxsize=128)
        self.coordinator = R3Coordinator(cfg, on_final_event=self.publish_event)
        self.camera = CameraInspection(cfg, self.coordinator)
        client.on_connect = self.on_connect
        client.on_message = self.on_message

    def on_connect(self, client, userdata, flags, reason_code, properties):
        if reason_code.is_failure:
            log.error("MQTT 연결 거부: %s", reason_code)
            return
        status, _ = client.subscribe([(COMMAND_TOPIC, 1)])
        if status == 0:
            log.info("MQTT 연결: 상태 요청 %s", COMMAND_TOPIC)
        else:
            log.error("MQTT 구독 요청 실패: %s", status)

    def on_message(self, client, userdata, message):
        # 네트워크 콜백에서 영상 처리 상태를 수정하지 않는다.
        if message.retain or message.topic != COMMAND_TOPIC:
            return
        try:
            self.incoming.put_nowait(message.payload)
        except Full:
            log.error("MQTT 수신 대기열이 가득 찼습니다: %s", message.topic)

    def drain(self):
        for _ in range(32):
            try:
                raw = self.incoming.get_nowait()
            except Empty:
                return
            try:
                self.handle_message(raw)
            except ValueError as exc:
                log.warning("잘못된 MQTT 메시지 (%s): %s", COMMAND_TOPIC, exc)

    def handle_message(self, raw: bytes):
        payload = json.loads(raw)
        if not isinstance(payload, dict):
            raise ValueError("JSON 객체가 필요합니다")
        if payload.get("cmd") == "STATE?":
            cmd_id = payload.get("cmdId")
            if not isinstance(cmd_id, str) or not cmd_id.strip():
                raise ValueError("STATE?에 cmdId 문자열이 필요합니다")
            self.publish(REPLY_TOPIC, self.coordinator.handle_command(payload))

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
    ap = argparse.ArgumentParser(description="CAM1 자동 원판 검사 서비스")
    ap.add_argument("--config")
    ap.add_argument("--camera", type=int, help="CAM1 번호. 생략하면 camera.index 사용")
    ap.add_argument("--mqtt-host", required=True, help="R1과 합의한 MQTT 브로커 주소")
    ap.add_argument("--mqtt-port", type=int, default=1883)
    ap.add_argument("--mqtt-tls", action="store_true")
    args = ap.parse_args(argv)
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
    try:
        from paho.mqtt.client import CallbackAPIVersion, Client
    except ImportError:
        log.error("MQTT 의존성을 설치하세요: python -m pip install -r inspection/requirements.txt")
        return 2
    try:
        cfg = load_config(args.config)
        client = Client(CallbackAPIVersion.VERSION2)
        if args.mqtt_tls:
            client.tls_set()
        if user := os.environ.get("R3_MQTT_USER"):
            client.username_pw_set(user, os.environ.get("R3_MQTT_PASSWORD"))
        service = R3Mqtt(client, cfg)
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
