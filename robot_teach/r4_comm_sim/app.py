"""Desktop entry point for a hardware-free R4 communication rehearsal."""
import argparse
import json
import sys
import time
from pathlib import Path

from core import R4Simulator


SCENARIOS = {
    "ok": "정상 원판 → A1 적재 → 복귀 → 가상 카메라 확인",
    "ng": "불량 원판 → 보조 벨트 놓기 → 구역 이탈 → 복귀",
    "duplicate": "같은 명령 재수신: 작업은 한 번만 실행",
    "unknown": "로봇 복귀와 칸 확인을 분리: UNKNOWN 뒤 같은 ID로 재관측",
    "pick-fail": "집기 중 오류: ERR 보고 후 후속 동작 중지",
    "stale": "카메라 영상 만료: 집기 거부",
    "slot-changed": "ACK 뒤 목표 칸 변경: 이송 전 거부",
    "disconnect": "이송 중 연결 단절: 오류 보관, 자동 재개 없음",
    "verify-first": "카메라 확인이 DONE보다 먼저 와도 별도 보고",
    "state-poll": "이송 중 상태 조회: healthy·ready 구분과 activeCmdId 확인",
}


class Transcript:
    def __init__(self, path=None, quiet=False):
        self.messages = []
        self.quiet = quiet
        self.file = None
        if path:
            path = Path(path)
            path.parent.mkdir(parents=True, exist_ok=True)
            self.file = path.open("a", encoding="utf-8")

    def emit(self, channel, body):
        entry = {"channel": channel, "body": body}
        self.messages.append(entry)
        encoded = json.dumps(entry, ensure_ascii=False, allow_nan=False)
        if not self.quiet:
            print("[SIM R4 → %s] %s" % (channel, json.dumps(body, ensure_ascii=False)), flush=True)
        if self.file:
            self.file.write(encoded + "\n")
            self.file.flush()

    def close(self):
        if self.file:
            self.file.close()


def run_demo(name, delay=0.15, transcript=None):
    transcript = transcript or Transcript()
    options = {}
    if name == "unknown":
        options["verification"] = "UNKNOWN"
    if name == "pick-fail":
        options["fail_at"] = "LIFT"
    if name == "verify-first":
        options["verify_first"] = True
    sim = R4Simulator(transcript.emit, **options)
    print("\n=== SIMULATION ONLY | " + SCENARIOS[name] + " ===", flush=True)
    sim.receive({"cmdId": "mock-state-1", "cmd": "STATE?"})
    sim.slot_states()
    arrival = sim.announce()
    command = {"cmdId": "mock-job-1", "cmd": "PICK_NG" if name == "ng" else "PICK_OK",
               "arrivalId": arrival["arrivalId"]}
    if command["cmd"] == "PICK_OK":
        command.update(slot="A1", targetAngleDeg=0)
    if name == "stale":
        sim.last_frame -= 2
    print("[모의 R1 → R4] " + json.dumps(command, ensure_ascii=False), flush=True)
    sim.receive(command)
    if name == "slot-changed":
        sim.slots["A1"]["state"] = "OCCUPIED"
    while sim.active:
        if name == "disconnect" and sim.stage == "CLOSE":
            sim.disconnect()
            sim.reconnect()
            print("[SIM] 재연결해도 이송을 다시 시작하지 않습니다", flush=True)
            break
        sim.frame()
        sim.advance()
        print("  단계: %s | 집게: %s | 파지: 미확인" % (sim.stage, sim.gripper), flush=True)
        if name == "state-poll" and sim.stage in ("PICK_APPROACH", "RETURN"):
            poll_id = "mock-state-" + sim.stage.lower()
            print("[모의 R1] 이송 중 STATE? 조회: " + poll_id, flush=True)
            sim.receive({"cmdId": poll_id, "cmd": "STATE?"})
        if delay:
            time.sleep(delay)
    if name == "duplicate":
        print("[모의 R1] 같은 명령을 다시 보냅니다", flush=True)
        sim.receive(command)
    if name == "unknown":
        print("[모의 R1] 복귀했어도 칸 확인 미해결인 상태 조회", flush=True)
        sim.receive({"cmdId": "mock-state-unresolved", "cmd": "STATE?"})
        print("[SIM] 가림 해소를 가정해 같은 cmdId로 다시 관측합니다", flush=True)
        sim.frame()
        sim.reobserve(command["cmdId"], "OK")
    if name in ("state-poll", "unknown"):
        sim.receive({"cmdId": "mock-state-final", "cmd": "STATE?"})
    print("[SIM 결과] 실행 횟수=%d, 작업 중=%s, 확인 보류=%s" %
          (sim.executions, sim.active is not None, sim.blocked), flush=True)
    print("이 결과는 가상 장치 결과입니다. 실제 파지·적재·R1 통합 성공을 뜻하지 않습니다.\n", flush=True)
    return sim


def menu(delay, transcript):
    names = list(SCENARIOS)
    while True:
        print("\nR4 통신 연습 — PC에서만 실행, 로봇 연결 없음")
        for index, name in enumerate(names, 1):
            print("%d. %s" % (index, SCENARIOS[name]))
        print("0. 종료")
        choice = input("번호 선택: ").strip()
        if choice == "0":
            return
        if choice.isdigit() and 1 <= int(choice) <= len(names):
            run_demo(names[int(choice) - 1], delay, transcript)
        else:
            print("목록의 번호를 입력하세요")


def mock_r1(args):
    from mqtt_transport import MockR1
    client = MockR1(args.host, args.port, args.prefix)
    print("모의 R1입니다. 실제 R1 프로그램이 아닙니다.")
    try:
        client.start()
        print("이제 다른 터미널에서 app.py mqtt를 실행하세요. 가상 원판 도착을 기다립니다.")
        arrival = client.wait(lambda t, b: b.get("type") == "STATION_ARRIVED", timeout=120)
        client.send({"cmdId": "mock-state-1", "cmd": "STATE?"})
        state = client.wait(lambda t, b: b.get("cmdId") == "mock-state-1")
        print("R4 상태:", json.dumps(state, ensure_ascii=False))
        cmd_id = "mock-" + arrival["arrivalId"]
        command = {"cmdId": cmd_id, "cmd": "PICK_NG" if args.ng else "PICK_OK",
                   "arrivalId": arrival["arrivalId"]}
        if not args.ng:
            command.update(slot="A1", targetAngleDeg=0)
        client.send(command)
        print("명령 발행:", json.dumps(command, ensure_ascii=False))
        deadline = time.monotonic() + 30
        done = False
        verified = False
        while time.monotonic() < deadline:
            body = client.wait(lambda t, b: b.get("cmdId") == cmd_id, timeout=10)
            print("수신:", json.dumps(body, ensure_ascii=False))
            if body.get("status") == "ERR":
                return 1
            done = done or body.get("status") == "DONE"
            verified = verified or body.get("type") == "SLOT_VERIFIED"
            if done and (args.ng or verified):
                return 0
        raise TimeoutError("모의 이송 종료 시간 초과")
    finally:
        client.stop()


def main():
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description="R4 통신 시뮬레이터: 실제 하드웨어/운영 토픽 접근 없음")
    sub = parser.add_subparsers(dest="mode")
    demo = sub.add_parser("demo", help="설치·브로커 없이 시나리오 실행")
    demo.add_argument("scenario", choices=SCENARIOS, nargs="?", default="ok")
    demo.add_argument("--delay", type=float, default=0.15)
    demo.add_argument("--log", type=Path)
    interactive = sub.add_parser("menu", help="번호로 시나리오 선택")
    interactive.add_argument("--delay", type=float, default=0.15)
    interactive.add_argument("--log", type=Path)
    for name in ("mqtt", "mock-r1"):
        mqtt = sub.add_parser(name)
        mqtt.add_argument("--host", default="127.0.0.1")
        mqtt.add_argument("--port", type=int, default=18883)
        mqtt.add_argument("--prefix", default="sim/r4")
        if name == "mqtt":
            mqtt.add_argument("--step-seconds", type=float, default=0.15)
            mqtt.add_argument("--verification", choices=("OK", "NG", "UNKNOWN", "EMPTY"), default="OK")
            mqtt.add_argument("--verify-first", action="store_true")
            mqtt.add_argument("--log", type=Path)
        else:
            mqtt.add_argument("--ng", action="store_true")
    args = parser.parse_args()
    if args.mode is None:
        args = parser.parse_args(["menu"])
    if hasattr(args, "delay") and not 0 <= args.delay <= 5:
        parser.error("delay 범위: 0~5초")
    transcript = Transcript(getattr(args, "log", None))
    try:
        if args.mode == "demo":
            run_demo(args.scenario, args.delay, transcript)
        elif args.mode == "menu":
            menu(args.delay, transcript)
        elif args.mode == "mock-r1":
            return mock_r1(args)
        else:
            from mqtt_transport import MqttService
            print("SIMULATION ONLY. 명령 토픽: " + args.prefix + "/cmd", flush=True)
            service = MqttService(args.host, args.port, args.prefix, transcript.emit,
                                  args.step_seconds, verification=args.verification,
                                  verify_first=args.verify_first)
            service.run()
        return 0
    except (KeyboardInterrupt, EOFError):
        print("\n시뮬레이터 종료. 실제 장치에 보낸 명령은 없습니다.")
        return 0
    except (RuntimeError, ValueError, OSError) as exc:
        print("중단:", exc, file=sys.stderr)
        return 1
    finally:
        transcript.close()


if __name__ == "__main__":
    raise SystemExit(main())
