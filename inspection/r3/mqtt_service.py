"""CAM1의 자동 검사 결과와 R1 명령 응답을 MQTT로 보낸다."""
from __future__ import annotations

import argparse
from dataclasses import dataclass
import json
import logging
import os
from queue import Empty, Full, Queue
import time

import cv2

from ..settings import load_config, resolve
from ..sources.base import Frame, SourceError, make_source
from .audit import append_capture_log
from .camera_run import CameraInspection
from .mjpeg_stream import from_args as stream_from_args
from .pass_photos import PassPhotos
from .service import R3Coordinator

COMMAND_TOPIC = "line/r3/cmd"
REPLY_TOPIC = "line/r3/reply"
EVENT_TOPIC = "line/r3/event"
log = logging.getLogger(__name__)


@dataclass
class _SnapTest:
    cmd_id: str
    started_at: float
    saw_frame: bool = False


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
    def __init__(self, client, cfg: dict, *, cpp_pass: bool = False, stream=None):
        self.client = client
        self.stream = stream          # 영상 내보내기 (기본 None = 꺼짐, --stream-port)
        self.incoming: Queue[bytes] = Queue(maxsize=128)
        self.coordinator = R3Coordinator(cfg, on_final_event=self.publish_event)
        self.camera = CameraInspection(cfg, self.coordinator, cpp_pass=cpp_pass)
        output = cfg["output"]
        photo_dir = output.get("cam1_photo_dir")
        directory = resolve(photo_dir) if photo_dir else resolve(output.get("captures_dir", "captures")) / "cam1-inspections"
        self.photos = PassPhotos(directory, self.camera.max_frames)
        self.camera.on_collected_frame = self.photos.remember
        self._recipe_defaults = {key: cfg["judge"][key] for key in ("min_defect_area_mm2", "open_px")}
        self._command_replies: dict[str, tuple[str, dict]] = {}
        self._snap_test: _SnapTest | None = None
        self._snap_holds_zone = False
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
        if cmd not in ("STATE?", "APPLY_RECIPE", "SNAP_TEST"):
            return
        cmd_id = payload.get("cmdId")
        if not isinstance(cmd_id, str) or not cmd_id.strip():
            raise ValueError(f"{cmd}에 cmdId 문자열이 필요합니다")
        if cmd == "STATE?":
            self.publish(REPLY_TOPIC, self.coordinator.handle_command(payload))
            return

        fingerprint = json.dumps(payload, sort_keys=True, separators=(",", ":"))
        previous = self._command_replies.get(cmd_id)
        if previous is not None:
            old_fingerprint, reply = previous
            if old_fingerprint != fingerprint:
                reply = {"cmdId": cmd_id, "status": "ERR", "reason": "CMD_ID_CONFLICT"}
            self.publish(REPLY_TOPIC, reply)
            return
        if cmd == "APPLY_RECIPE":
            reply = self._apply_recipe(cmd_id, payload)
        else:
            reply = self._start_snap_test(cmd_id)
        self._command_replies[cmd_id] = (fingerprint, reply)
        self.publish(REPLY_TOPIC, reply)

    def _apply_recipe(self, cmd_id: str, payload: dict) -> dict:
        try:
            identity, settings = _inspect_recipe(payload, self._recipe_defaults)
        except ValueError as exc:
            return {"cmdId": cmd_id, "status": "ERR", "reason": str(exc)}
        if self.coordinator.zone_occupied or self.coordinator.aggregator.active or self._snap_test is not None:
            return {"cmdId": cmd_id, "status": "ERR", "reason": "ZONE_BUSY"}
        if not self.coordinator.zone_empty():
            return {"cmdId": cmd_id, "status": "ERR", "reason": "ZONE_UNCONFIRMED"}

        self.publish(REPLY_TOPIC, {"cmdId": cmd_id, "status": "ACK"})
        try:
            self.camera.apply_judge_settings(settings)
        except (OSError, ValueError, cv2.error):
            log.exception("검사기 레시피 적용 실패 (%s)", cmd_id)
            return {"cmdId": cmd_id, "status": "ERR", "reason": "RECIPE_APPLY_FAILED"}
        self.coordinator.active_recipe = {
            "cmdId": cmd_id, **identity,
            "inspect": {"min_defect_mm2": settings["min_defect_area_mm2"], "open_px": settings["open_px"]},
        }
        log.info("검사 레시피 적용 완료 · %s %s", cmd_id, identity["lotNo"])
        return {"cmdId": cmd_id, "status": "DONE", **identity}

    def _start_snap_test(self, cmd_id: str) -> dict:
        if self.coordinator.aggregator.active or self._snap_test is not None:
            return {"cmdId": cmd_id, "status": "ERR", "reason": "ZONE_BUSY"}
        self._snap_test = _SnapTest(cmd_id, time.monotonic())
        return {"cmdId": cmd_id, "status": "ACK"}

    def _finish_snap_test(self, test: _SnapTest, **outcome) -> None:
        reply = {"cmdId": test.cmd_id, "status": "ERR" if "reason" in outcome else "DONE", **outcome}
        fingerprint, _ = self._command_replies[test.cmd_id]
        self._command_replies[test.cmd_id] = (fingerprint, reply)
        self._snap_test = None
        self.publish(REPLY_TOPIC, reply)

    def _on_snap_frame(self, frame: Frame, test: _SnapTest) -> None:
        now = time.monotonic()
        fresh = test.started_at <= frame.t and now - frame.t <= self.coordinator.stale_timeout_s
        inspected = None
        if fresh and now <= test.started_at + self.camera.capture_timeout_s:
            test.saw_frame = True
            try:
                inspected = self.camera.inspector.inspect(frame.image)
            except (OSError, ValueError, cv2.error):
                log.exception("CAM1 시험 판정 실패 (%s)", test.cmd_id)
                self._finish_snap_test(test, reason="SNAP_TEST_FAILED")

        # 점유 판정은 계속하고 시험 원판으로 자동 검사 건을 열지 않는다.
        self.camera.on_frame(frame, auto=False, inspected=inspected)
        self._snap_holds_zone = self.coordinator.zone_occupied
        if inspected is None or not inspected.ok:
            return
        if inspected.disc_no is None:
            self._finish_snap_test(test, reason="NO_DISC_ID")
            return
        self._finish_snap_test(test, result={
            "discNo": inspected.disc_no,
            "verdict": inspected.result,
            "dies": {f"D{die.id}": "OK" if die.state == "OK" else "NG" for die in inspected.dies},
        })

    def _expire_snap_test(self) -> None:
        test = self._snap_test
        now = time.monotonic()
        if test is not None and now > test.started_at + self.camera.capture_timeout_s:
            reason = "NO_FIDUCIAL" if test.saw_frame and self.coordinator.camera_fresh(now=now) else "CAM1_STALE"
            self._finish_snap_test(test, reason=reason)

    def publish_event(self, event: dict):
        log.info("%s %s · 원판 %s · %s",
                 event["type"], event["inspectionId"], event["discNo"], event["verdict"])
        self.publish(EVENT_TOPIC, event)
        audit = self.coordinator.aggregator.last_audit
        if audit is not None:
            try:
                self.photos.finish(event, audit)
            except (ValueError, cv2.error):
                log.exception("CAM1 대표 사진 선별 실패 · %s", event["inspectionId"])

    def close(self) -> None:
        self.photos.close()

    def publish(self, topic: str, payload: dict):
        info = self.client.publish(topic, json.dumps(payload, ensure_ascii=False), qos=1, retain=False)
        if info.rc != 0:
            log.warning("MQTT 발행 즉시 완료 불가 (%s): %s", topic, info.rc)

    def step(self, source):
        latest = source.latest_time
        if latest is not None:
            self.coordinator.observe_frame(now=latest)
        frame = source.read(ordered=self._snap_test is None and (
            getattr(source, "track_frames", False) or self.coordinator.aggregator.active
            or self.coordinator.zone_occupied or self._snap_holds_zone
        ))
        if frame is not None:
            if self.stream is not None:
                # 이미 읽은 프레임을 넘기기만 함 (복사·인코딩은 내보내기 쪽, 실패해도 검사는 계속)
                try:
                    self.stream.offer(frame.image)
                except Exception:  # noqa: BLE001
                    pass
            if self._snap_test is not None:
                self._on_snap_frame(frame, self._snap_test)
            else:
                # C++ 운전은 실물 시험 화면과 같은 전체 프레임 판정을 사용한다.
                inspected = (self.camera.inspector.inspect(frame.image)
                             if self.coordinator.pass_engine == "cpp" else None)
                self.camera.on_frame(frame, auto=not self._snap_holds_zone, inspected=inspected)
                self._snap_holds_zone &= self.coordinator.zone_occupied
        else:
            self.camera.expire()
        self._expire_snap_test()
        if getattr(source, "track_frames", False):
            self.coordinator.latest_capture_zone = source.latest_zone_observation
            append_capture_log(self.coordinator.results_dir, self.coordinator.aggregator.session_id,
                               source.drain_capture_log())
        # 현재 영상의 점유 판정을 끝낸 다음 R1 조회와 레시피 명령을 처리한다.
        self.drain()


def parser() -> argparse.ArgumentParser:
    ap = argparse.ArgumentParser(description="CAM1 자동 원판 검사 서비스")
    ap.add_argument("--config")
    ap.add_argument("--camera", type=int, help="CAM1 번호. 생략하면 camera.index 사용")
    ap.add_argument("--cpp-pass", action="store_true", help="실물 시험과 같은 전체 프레임 판정 및 C++ 검사 순서")
    ap.add_argument("--mqtt-host", required=True, help="R1과 합의한 MQTT 브로커 주소")
    ap.add_argument("--mqtt-port", type=int, default=1883)
    ap.add_argument("--mqtt-tls", action="store_true")
    ap.add_argument("--stream-port", type=int,
                    help="WPF 운전 화면용 CAM1 영상 내보내기 포트 (생략 = 꺼짐, 번호는 현장에서 정함)")
    return ap


def main(argv=None) -> int:
    args = parser().parse_args(argv)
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
        stream = stream_from_args(args.stream_port, "CAM1")
        service = R3Mqtt(client, cfg, cpp_pass=args.cpp_pass, stream=stream)
        with make_source(cfg, "camera", index=args.camera, pass_buffer=True, track_frames=True) as source:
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
                service.close()
                if stream is not None:
                    stream.close()
    except KeyboardInterrupt:
        return 0
    except (OSError, ValueError, SourceError) as exc:
        log.error("%s", exc)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
