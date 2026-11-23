"""CAM1 자동 검사 결과를 발행하고 R1의 상태 조회와 레시피 적용에 응답한다."""
from __future__ import annotations

import argparse
import json
import logging
import os
from queue import Empty, Full, Queue

import cv2

from ..settings import load_config
from ..sources.base import SourceError, make_source
from .camera_run import CameraInspection
from .service import R3Coordinator

COMMAND_TOPIC = "line/r3/cmd"
REPLY_TOPIC = "line/r3/reply"
EVENT_TOPIC = "line/r3/event"
log = logging.getLogger(__name__)


def _inspect_recipe(payload: dict, defaults: dict) -> tuple[dict, dict]:
    lot_no = payload.get("lotNo")
    recipe_id = payload.get("recipeId")
    version = payload.get("recipeVersion")
    if (
        not isinstance(lot_no, str) or not lot_no.strip()
        or type(recipe_id) is not int or recipe_id < 1
        or type(version) is not int or version < 1
    ):
        raise ValueError("INVALID_RECIPE_METADATA")

    params = payload.get("params")
    inspect = params.get("inspect") if isinstance(params, dict) else None
    if not isinstance(inspect, dict) or inspect.keys() - {"min_defect_mm2", "open_px"}:
        raise ValueError("INVALID_INSPECT_PARAMS")
    min_area = inspect.get("min_defect_mm2", defaults["min_defect_area_mm2"])
    open_px = inspect.get("open_px", defaults["open_px"])
    if (
        type(min_area) not in (int, float) or not 0.02 <= min_area <= 0.60
        or type(open_px) is not int or not 1 <= open_px <= 15
    ):
        raise ValueError("INVALID_INSPECT_PARAMS")

    identity = {"lotNo": lot_no, "recipeId": recipe_id, "recipeVersion": version}
    return identity, {"min_defect_area_mm2": float(min_area), "open_px": open_px}


class R3Mqtt:
    def __init__(self, client, cfg: dict, *, cpp_pass: bool = False):
        self.client = client
        self.incoming: Queue[bytes] = Queue(maxsize=128)
        self.coordinator = R3Coordinator(cfg, on_final_event=self.publish_event)
        self.camera = CameraInspection(cfg, self.coordinator, cpp_pass=cpp_pass)
        self._recipe_defaults = {key: cfg["judge"][key] for key in ("min_defect_area_mm2", "open_px")}
        self._recipe_responses: dict[str, tuple[str, dict]] = {}
        client.on_connect = self.on_connect
        client.on_message = self.on_message

    def on_connect(self, client, userdata, flags, reason_code, properties):
        if reason_code.is_failure:
            log.error("MQTT 연결 거부: %s", reason_code)
            return
        status, _ = client.subscribe([(COMMAND_TOPIC, 1)])
        if status == 0:
            log.info("MQTT 연결: R1 명령 수신 %s", COMMAND_TOPIC)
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
        cmd = payload.get("cmd")
        if cmd not in ("STATE?", "APPLY_RECIPE"):
            return
        cmd_id = payload.get("cmdId")
        if not isinstance(cmd_id, str) or not cmd_id.strip():
            raise ValueError(f"{cmd}에 cmdId 문자열이 필요합니다")
        if cmd == "STATE?":
            self.publish(REPLY_TOPIC, self.coordinator.handle_command(payload))
        else:
            self._apply_recipe(cmd_id, payload)

    def _apply_recipe(self, cmd_id: str, payload: dict) -> None:
        fingerprint = json.dumps(payload, sort_keys=True, separators=(",", ":"))
        previous = self._recipe_responses.get(cmd_id)
        if previous is not None:
            old_fingerprint, reply = previous
            if old_fingerprint != fingerprint:
                reply = {"cmdId": cmd_id, "status": "ERR", "reason": "CMD_ID_CONFLICT"}
            self.publish(REPLY_TOPIC, reply)
            return

        try:
            identity, settings = _inspect_recipe(payload, self._recipe_defaults)
        except ValueError as exc:
            reply = {"cmdId": cmd_id, "status": "ERR", "reason": str(exc)}
        else:
            if self.coordinator.zone_occupied or self.coordinator.aggregator.active:
                reply = {"cmdId": cmd_id, "status": "ERR", "reason": "ZONE_BUSY"}
            else:
                self.publish(REPLY_TOPIC, {"cmdId": cmd_id, "status": "ACK"})
                try:
                    self.camera.apply_judge_settings(settings)
                except (OSError, ValueError, cv2.error):
                    log.exception("검사기 레시피 적용 실패 (%s)", cmd_id)
                    reply = {"cmdId": cmd_id, "status": "ERR", "reason": "RECIPE_APPLY_FAILED"}
                else:
                    self.coordinator.active_recipe = {
                        "cmdId": cmd_id, **identity,
                        "inspect": {"min_defect_mm2": settings["min_defect_area_mm2"], "open_px": settings["open_px"]},
                    }
                    log.info("검사 레시피 적용 완료 · %s %s", cmd_id, identity["lotNo"])
                    reply = {"cmdId": cmd_id, "status": "DONE", **identity}

        self._recipe_responses[cmd_id] = (fingerprint, reply)
        self.publish(REPLY_TOPIC, reply)

    def publish_event(self, event: dict):
        log.info("%s %s · 원판 %s · %s",
                 event["type"], event["inspectionId"], event["discNo"], event["verdict"])
        self.publish(EVENT_TOPIC, event)

    def publish(self, topic: str, payload: dict):
        info = self.client.publish(topic, json.dumps(payload, ensure_ascii=False), qos=1, retain=False)
        if info.rc != 0:
            log.warning("MQTT 발행 즉시 완료 불가 (%s): %s", topic, info.rc)

    def step(self, source):
        latest = source.latest_time
        if latest is not None:
            self.coordinator.observe_frame(now=latest)
        self.drain()
        frame = source.read(ordered=self.coordinator.aggregator.active or self.camera.handled)
        if frame is not None:
            # C++ 운전은 실물 시험 화면과 같은 전체 프레임 판정을 사용한다.
            inspected = self.camera.inspector.inspect(frame.image) if self.coordinator.pass_engine == "cpp" else None
            self.camera.on_frame(frame, inspected=inspected)
        else:
            self.camera.expire()


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description="CAM1 자동 원판 검사 서비스")
    ap.add_argument("--config")
    ap.add_argument("--camera", type=int, help="CAM1 번호. 생략하면 camera.index 사용")
    ap.add_argument("--cpp-pass", action="store_true", help="실물 시험과 같은 전체 프레임 판정 및 C++ 검사 순서")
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
        service = R3Mqtt(client, cfg, cpp_pass=args.cpp_pass)
        with make_source(cfg, "camera", index=args.camera, pass_buffer=True) as source:
            client.connect(args.mqtt_host, args.mqtt_port, keepalive=30)
            client.loop_start()
            try:
                log.info("CAM1 %s · 세션 %s · 검사 순서 %s", source.info(),
                         service.coordinator.aggregator.session_id, service.coordinator.pass_engine)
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
