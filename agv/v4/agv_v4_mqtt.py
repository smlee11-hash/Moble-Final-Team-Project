"""Run the existing v4 controller with the R6 MQTT command receiver enabled."""

import argparse
from datetime import datetime, timezone
from dataclasses import dataclass
import json
import os
from pathlib import Path
import signal
import sqlite3
import threading
import time
import uuid


@dataclass(frozen=True)
class Swap:
    id: str
    job_id: str
    dock: str

    @classmethod
    def parse(cls, message):
        fields = tuple(message.get(key) for key in ("id", "jobId", "dock"))
        if any(not isinstance(value, str) or not value.strip() or len(value) > 128 for value in fields):
            return None
        return cls(*fields) if fields[2] in ("A", "B") else None

    def payload(self):
        return {"id": self.id, "jobId": self.job_id, "dock": self.dock}


class ReceiptJournal:
    """All writes use the same lock as vehicle command admission."""

    def __init__(self, path):
        self.db = sqlite3.connect(path, check_same_thread=False)
        self.db.execute("PRAGMA synchronous=FULL")
        with self.db:
            self.db.execute("CREATE TABLE IF NOT EXISTS epoch(id INTEGER PRIMARY KEY CHECK(id=1), value TEXT NOT NULL)")
            self.db.execute("INSERT OR IGNORE INTO epoch VALUES(1, ?)", (uuid.uuid4().hex,))
            self.db.execute("""CREATE TABLE IF NOT EXISTS receipt(
                id TEXT PRIMARY KEY, job TEXT NOT NULL, dock TEXT NOT NULL, phase TEXT NOT NULL, reason TEXT)""")
            columns = {row[1] for row in self.db.execute("PRAGMA table_info(receipt)")}
            for column in ("last_step", "recovery_req", "recovery_pos"):
                if column not in columns:
                    self.db.execute(f"ALTER TABLE receipt ADD COLUMN {column} TEXT")
        self.epoch = self.db.execute("SELECT value FROM epoch WHERE id=1").fetchone()[0]

    def get(self, swap):
        row = self.db.execute("SELECT job,dock,phase,reason FROM receipt WHERE id=?", (swap.id,)).fetchone()
        if row is None:
            return None, None
        return (row[2], row[3]) if row[:2] == (swap.job_id, swap.dock) else ("CONFLICT", None)

    def add(self, swap, phase, reason=None):
        with self.db:
            self.db.execute("INSERT INTO receipt(id,job,dock,phase,reason) VALUES(?,?,?,?,?)",
                            (swap.id, swap.job_id, swap.dock, phase, reason))

    def claim(self, swap):
        with self.db:
            return self.db.execute("""INSERT OR IGNORE INTO receipt(id,job,dock,phase,last_step)
                SELECT ?, ?, ?, 'STARTED', 'ACK' WHERE NOT EXISTS
                (SELECT 1 FROM receipt WHERE phase IN ('STARTED','UNCONFIRMED'))""",
                (swap.id, swap.job_id, swap.dock)).rowcount == 1

    def finish(self, swap, phase):
        with self.db:
            self.db.execute("UPDATE receipt SET phase=? WHERE id=? AND phase='STARTED'", (phase, swap.id))

    def unresolved(self):
        return self.interrupted() is not None

    def interrupted(self):
        row = self.db.execute("""SELECT id,job,dock,last_step FROM receipt
            WHERE phase IN ('STARTED','UNCONFIRMED') LIMIT 1""").fetchone()
        return (Swap(*row[:3]), row[3]) if row else None

    def record_step(self, swap, name):
        with self.db:
            self.db.execute("UPDATE receipt SET last_step=? WHERE id=? AND phase='STARTED'", (name, swap.id))

    def recovered(self, swap, request, pos):
        with self.db:
            return self.db.execute("""UPDATE receipt SET phase='MANUAL_DONE', recovery_req=?, recovery_pos=?
                WHERE id=? AND phase IN ('STARTED','UNCONFIRMED')""", (request, pos, swap.id)).rowcount == 1

    def recovery_result(self, swap):
        return self.db.execute("SELECT recovery_req,recovery_pos FROM receipt WHERE id=?", (swap.id,)).fetchone()


class VehicleReceiver:
    def __init__(self, runner, journal, lanes, wait_positions, publish, line_check=True):
        self.runner, self.journal = runner, journal
        self.lanes, self.wait_positions, self.publish = lanes, wait_positions, publish
        self.line_check = line_check  # False = line/state RUNNING 없이도 SWAP 받음 (AGV만 따로 시험·촬영)
        self.current = None
        self.last_step = None
        self.last_line_run = None
        self.paused = False
        self.last_puback = None
        self.pending = []

    def event(self, swap, name, **fields):
        self.publish("agv/event", {**swap.payload(), "name": name, "ts": datetime.now(timezone.utc).isoformat(), **fields})

    def message(self, topic, message, retained=False):
        with self.runner.lock:
            if topic == "line/state":
                self.last_line_run = time.monotonic() if not retained and message.get("run") == "RUNNING" else None
                return
            if topic != "agv/cmd" or retained:
                return
            command = message.get("cmd")
            if command == "PAUSE":
                self.paused = True
                if self.current:
                    self.runner.abort("MQTT AGV 일시정지 · 현장 위치 확인 필요")
                return
            if command == "RESUME" and not message.get("jobId") and not self.journal.unresolved():
                self.paused = False
                return
            swap = Swap.parse(message)
            if swap is None:
                return
            phase, reason = self.journal.get(swap)
            same_epoch = message.get("receiptEpoch") == self.journal.epoch
            if command == "SWAP_RECEIPT_QUERY":
                request_id = message.get("requestId")
                if not isinstance(request_id, str) or not request_id or len(request_id) > 128:
                    return
                if phase is None and same_epoch:
                    self.journal.add(swap, "FENCED")
                    phase = "FENCED"
                fenced = phase == "FENCED" and same_epoch
                status = "NOT_RECEIVED" if fenced else (
                    "RECEIVED" if phase in ("STARTED", "DONE", "MANUAL_DONE", "REJECTED", "UNCONFIRMED") else "UNKNOWN")
                self.event(swap, "SWAP_RECEIPT_RESULT", requestId=request_id, status=status,
                           fenced=fenced, receiptEpoch=self.journal.epoch)
                if phase == "DONE":
                    self.event(swap, "DONE")
                elif phase == "UNCONFIRMED" or phase == "STARTED" and self.current != swap:
                    self.event(swap, "SWAP_POSITION_UNCONFIRMED")
            elif command == "SWAP" and same_epoch:
                self.swap(swap, message, phase, reason)
            elif command == "SWAP_CONFIRM_COMPLETE" and same_epoch:
                self.confirm_complete(swap, message, phase)

    def recovery_position(self, swap):
        lane = self.lanes[swap.dock]
        pos = self.runner.state.get("pos")
        if (self.current is not None or self.runner.active or self.runner.manual is not None
                or self.runner._blocked() or pos not in self.wait_positions
                or self.runner.state.get(lane["out"]) is not True
                or self.runner.state.get(lane["sp"]) is not False):
            return None
        return pos

    def confirm_complete(self, swap, message, phase):
        request = message.get("requestId")
        pos = message.get("pos")
        if not isinstance(request, str) or len(request) != 32 or pos not in self.wait_positions:
            return
        if phase == "MANUAL_DONE":
            if self.journal.recovery_result(swap) != (request, pos):
                return
        elif (message.get("confirm") is not True or phase not in ("STARTED", "UNCONFIRMED")
              or self.recovery_position(swap) != pos
              or not self.journal.recovered(swap, request, pos)):
            return
        else:
            self.paused = True
            self.runner.clear_fail()
        self.event(swap, "SWAP_MANUAL_DONE", requestId=request, pos=pos, receiptEpoch=self.journal.epoch)

    def swap(self, swap, message, phase, reason):
        # 지연·중복 명령은 실제 경로를 두 번 시작할 수 없다.
        if phase in ("FENCED", "CONFLICT", "MANUAL_DONE"):
            return
        if phase == "REJECTED":
            self.event(swap, "ERR", reason=reason)
            return
        if phase is not None:
            self.event(swap, "ACK")
            if phase == "DONE":
                self.event(swap, "DONE")
            elif phase == "UNCONFIRMED" or self.current != swap:
                self.event(swap, "SWAP_POSITION_UNCONFIRMED")
            return
        line_ok = not self.line_check or (
            self.last_line_run is not None and time.monotonic() - self.last_line_run <= 3)
        if (not line_ok
                or self.paused or not self.link_fresh()
                or self.runner.active or self.runner.manual is not None or self.journal.unresolved()
                or self.runner.state.get("pos") not in self.wait_positions):
            return

        lane = self.lanes[swap.dock]
        if (message.get("out") != lane["out"] or message.get("spare_dock") != lane["sp"]
                or not all(isinstance(message.get(key), str) and message[key] for key in ("pallet", "spare"))):
            self.journal.add(swap, "REJECTED", "PALLET_ROUTE_MISMATCH")
            self.event(swap, "ERR", reason="PALLET_ROUTE_MISMATCH")
            return

        if not self.journal.claim(swap):  # 이동을 시작하기 전에 영속 저장한다.
            return
        self.current = swap
        self.last_step = "ACK"
        self.pending.clear()
        try:
            self.runner.begin("swap" + swap.dock, uuid.uuid4().hex)
        except (OSError, ValueError):
            # 실행 시작을 증명할 수 없는 I/O 오류에서도 이전 번호와 예약을 보존한다.
            self.runner.abort("MQTT 교체 시작 실패 · 현장 상태 확인 필요")
            if self.current is not None:
                self.finished(False)
            return
        if self.current is not None:
            self.event(swap, "ACK")

    def progress(self, name):
        if self.current and name and name != "DONE":
            self.pending.append(name)

    def flush_progress(self):
        for name in self.pending:
            self.journal.record_step(self.current, name)
            self.event(self.current, name)
            self.last_step = name
        self.pending.clear()

    def finished(self, success):
        if self.current is None:
            return
        swap = self.current
        self.flush_progress()
        self.journal.finish(swap, "DONE" if success else "UNCONFIRMED")
        self.current = None
        if success:
            self.event(swap, "DONE")
        else:
            self.event(swap, "SWAP_POSITION_UNCONFIRMED")

    def link_fresh(self):
        return self.last_puback is not None and time.monotonic() - self.last_puback < 1.0

    def publish_state(self):
        with self.runner.lock:
            self.flush_progress()
            pos = self.runner.state.get("pos")
            if self.runner.active or self.runner.manual is not None:
                state = "BUSY"
            elif self.runner.fail or self.runner.fault or self.paused or self.journal.unresolved():
                state = "ERROR"
            else:
                state = "IDLE" if pos in self.wait_positions and self.runner.ready() and not self.runner._blocked() else "UNKNOWN"
            payload = {"state": state, "pos": pos, "receiptEpoch": self.journal.epoch}
            if self.current:
                payload.update(self.current.payload(), lastStep=self.last_step)
            elif interrupted := self.journal.interrupted():
                swap, last_step = interrupted
                payload.update(swap.payload(), lastStep=last_step, interrupted=True,
                               recoveryReady=self.recovery_position(swap) is not None)
            self.publish("agv/state", payload)


def runner_type(v4):
    class MqttRunner(v4.Runner):
        receiver = None

        def _agv_event(self, now, name):
            super()._agv_event(now, name)
            if self.receiver:
                self.receiver.progress(name)

        def _finish(self, outcome, detail, now=None):
            super()._finish(outcome, detail, now)
            if self.receiver:
                stopped_at_wait = (outcome == "완료" and not self.fault and not self.fail
                                   and self.state.get("pos") in v4.WAIT_POS)
                self.receiver.finished(stopped_at_wait)

        def _tick(self, now):
            if self.active and self.receiver and self.receiver.current:
                if self.receiver.last_puback is not None:
                    self.alive = self.receiver.last_puback
            result = super()._tick(now)
            if self.receiver and self.receiver.current and not self.active:
                self.receiver.finished(False)
            return result

    return MqttRunner


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, default=8004)
    parser.add_argument("--mqtt-host", required=True)
    parser.add_argument("--mqtt-port", type=int, default=1883)
    parser.add_argument("--fake", "--sim", dest="fake", action="store_true")
    parser.add_argument("--no-line-check", dest="line_check", action="store_false",
                        help="라인 line/state RUNNING 확인 없이 SWAP을 받음 (AGV만 따로 시험·촬영할 때)")
    args = parser.parse_args()
    if not args.line_check:
        print("[MQTT] 라인 RUNNING 확인 끔 (--no-line-check): 라인 상태와 상관없이 SWAP을 받습니다", flush=True)
    if args.fake and args.mqtt_host not in ("127.0.0.1", "localhost", "::1"):
        parser.error("가상 AGV는 로컬 시험 브로커에서만 실행합니다.")

    import agv_v4 as v4
    from paho.mqtt import client as mqtt

    root = Path(v4.__file__).resolve().parent
    if args.fake:
        root = root / "mqtt-sim"
        root.mkdir(exist_ok=True)
        v4.HW_FILE = root / v4.HW_FILE.name
        v4.SET_FILE = root / v4.SET_FILE.name
        v4.STATE_FILE = root / v4.STATE_FILE.name
        v4.LOG_DIR = root / "logs"
    journal = ReceiptJournal(root / "agv_v4_receipts.sqlite3")
    cfg = json.loads(json.dumps(v4.HW_DEFAULT)) if args.fake else v4.load_hw()
    hardware = v4.Hardware(cfg, args.fake)
    runner = runner_type(v4)(hardware, args.fake)
    client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id="agv-v4-sim" if args.fake else "agv-v4")
    if os.getenv("AGV_MQTT_USER"):
        client.username_pw_set(os.environ["AGV_MQTT_USER"], os.getenv("AGV_MQTT_PASSWORD"))
    client.will_set("agv/state", '{"state":"OFFLINE"}', qos=1)
    receiver = VehicleReceiver(runner, journal, v4.LANES, v4.WAIT_POS,
                               lambda topic, body: client.publish(topic, json.dumps(body), qos=1),
                               line_check=args.line_check)
    runner.receiver = receiver
    shutdown = threading.Event()

    def connected(client, userdata, flags, reason, properties):
        if not reason.is_failure:
            client.subscribe([("line/state", 1), ("agv/cmd", 1)])

    def disconnected(client, userdata, flags, reason, properties):
        with runner.lock:
            receiver.last_line_run = None
            receiver.last_puback = None
            if runner.active and receiver.current:
                runner.abort("MQTT 연결 끊김 · 현장 위치 확인 필요")

    def on_message(client, userdata, message):
        try:
            body = json.loads(message.payload)
            if isinstance(body, dict):
                receiver.message(message.topic, body, message.retain)
        except (ValueError, OSError, sqlite3.Error) as error:
            print(f"AGV MQTT 처리 실패: {error}", flush=True)
            if runner.active and receiver.current:
                runner.abort("MQTT 상태 기록 실패 · 현장 위치 확인 필요")

    def publish_states():
        while not shutdown.wait(0.25):
            if client.is_connected():
                receiver.publish_state()

    client.on_connect, client.on_disconnect, client.on_message = connected, disconnected, on_message

    def published(client, userdata, mid, reason, properties):
        if not reason.is_failure:
            receiver.last_puback = time.monotonic()

    client.on_publish = published
    client.connect_async(args.mqtt_host, args.mqtt_port)
    client.loop_start()
    worker = threading.Thread(target=publish_states, daemon=True)
    worker.start()
    for name in ("SIGTERM", "SIGHUP"):
        if hasattr(signal, name):
            signal.signal(getattr(signal, name), lambda *_: (_ for _ in ()).throw(KeyboardInterrupt))
    try:
        with v4.ThreadingHTTPServer(("127.0.0.1", args.port), v4.Handler) as server:
            server.runner = runner
            server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        shutdown.set()
        runner.abort("프로그램 종료")
        hardware.stop(force=True)
        client.disconnect()
        client.loop_stop()
        worker.join()
        journal.db.close()


if __name__ == "__main__":
    main()
