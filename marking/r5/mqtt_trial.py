"""Local MQTT test bench for the copied R5 program. Uses virtual devices only."""

from concurrent.futures import ThreadPoolExecutor
import json
import math
from pathlib import Path
import queue
import time
import uuid

from paho.mqtt import client as mqtt
from PySide6.QtCore import QProcess, QTimer, QUrl
from PySide6.QtGui import QDesktopServices, QFont, QFontDatabase
from PySide6.QtWidgets import (
    QApplication, QHBoxLayout, QLabel, QMainWindow, QPlainTextEdit, QPushButton, QVBoxLayout, QWidget,
)

from .camera import Camera
from .geometry import Calibration, DIES, transform, validate_target
from .gui import ImageView
from .plotter import FakePlotter, Profile
from .preview import PreviewDetector
from .workflow import Runner, stable_capture

HOST = "127.0.0.1"
DEFAULT_PORT = 21885
COMMAND = "line/r5/cmd"
REPLY = "line/r5/reply"
EVENT = "line/r5/event"


def mark_targets(message):
    if message.get("markFrame") != "sticker-v0.2":
        raise ValueError("markFrame은 sticker-v0.2여야 합니다.")
    targets = message.get("targets")
    if not isinstance(targets, list) or not 1 <= len(targets) <= len(DIES):
        raise ValueError("targets에 대상 다이를 지정하세요.")
    coordinates = {}
    for target in targets:
        if not isinstance(target, dict):
            raise ValueError("각 대상에는 die와 markMm이 필요합니다.")
        die, point = target.get("die"), target.get("markMm")
        if not isinstance(die, str) or die not in DIES or die in coordinates or not isinstance(point, dict):
            raise ValueError("다이와 좌표를 확인하세요. 같은 다이를 중복 지정할 수 없습니다.")
        xy = [point.get("x"), point.get("y")]
        if any(type(value) not in (float, int) or abs(value) > 20 for value in xy):
            raise ValueError("markMm.x/y는 스티커 기준 숫자입니다.")
        if not all(math.isfinite(value) for value in xy):
            raise ValueError("markMm.x/y가 유효하지 않습니다.")
        validate_target(die, xy)
        coordinates[die] = xy
    return coordinates


class TrialWindow(QMainWindow):
    def __init__(self, output, broker_path, port=DEFAULT_PORT):
        font_file = Path("C:/Windows/Fonts/malgun.ttf")
        if font_file.is_file():
            font_id = QFontDatabase.addApplicationFont(str(font_file))
            families = QFontDatabase.applicationFontFamilies(font_id)
            if families:
                QApplication.setFont(QFont(families[0], 10))
        super().__init__()
        self.output = Path(output)
        self.output.mkdir(parents=True, exist_ok=True)
        self.port = port
        self.incoming = queue.SimpleQueue()
        self.online = False
        self.started_client = False
        self.executor = ThreadPoolExecutor(max_workers=1)
        self.camera = Camera()
        self.camera.start(simulated=True)
        self.profile = Profile("M5", "M3 S90", -50, 50, -50, 50, -40, -35, 900, .15, .15, True)
        self.plotter = self.parked_plotter()
        self.detector = PreviewDetector()
        self.last_preview = 0.0
        self.arrival = None
        self.stopped_arrival = None
        self.task = None
        self.jobs = {}
        self.latest_folder = None
        self.completed_jobs = 0
        self.demo_request = None
        self.demo_check_id = None
        self.demo_sent = False

        self.client = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id="r5-virtual-" + uuid.uuid4().hex[:12])
        self.client.on_connect = self.on_connect
        self.client.on_disconnect = self.on_disconnect
        self.client.on_subscribe = self.on_subscribe
        self.client.on_message = self.on_message

        self.build_ui()
        self.timer = QTimer(self)
        self.timer.timeout.connect(self.tick)
        self.timer.start(30)
        self.broker = None
        self.broker_notice = b""
        if broker_path is None:
            self.start_client()
        else:
            self.broker = QProcess(self)
            self.broker.setProgram(str(broker_path))
            self.broker.setArguments([str(port)])
            self.broker.readyReadStandardOutput.connect(self.broker_output)
            self.broker.errorOccurred.connect(lambda _: self.broker_failed("로컬 브로커를 시작할 수 없습니다."))
            self.broker.finished.connect(lambda *_: self.broker_failed("로컬 브로커가 종료되었습니다."))
            self.broker.start()

    def build_ui(self):
        self.setWindowTitle("R5 Station v0.4.2 | MQTT 가상 마킹 시험")
        self.resize(1250, 760)
        shell = QWidget()
        self.setCentralWidget(shell)
        layout = QVBoxLayout(shell)
        layout.setContentsMargins(20, 16, 20, 16)
        shell.setStyleSheet(
            "QWidget#trialShell {background:#f2f6f6}"
            "QPushButton {padding:7px 10px; background:white; border:1px solid #b9cdcf; border-radius:5px}"
            "QPushButton:hover {background:#e8f4f4}"
            "QPushButton:disabled {background:#e9eeee; color:#657577}"
            "QPushButton#sendSample:enabled {background:#116b74; color:white; border-color:#116b74}"
            "QPushButton#sendSample:hover:enabled {background:#0d5860}"
        )
        shell.setObjectName("trialShell")
        heading = QLabel("R5  |  MQTT 가상 마킹")
        heading.setStyleSheet("font-size: 24px; font-weight: 700; color: #163f44")
        layout.addWidget(heading)
        self.status = QLabel(f"로컬 MQTT 연결 대기 · {HOST}:{self.port}")
        self.status.setStyleSheet("background:#e4f2ec; padding:10px; color:#195b50; border-radius:5px")
        layout.addWidget(self.status)

        controls = QHBoxLayout()
        self.sample_button = QPushButton("새 가상 원판에 D2 MARK 보내기")
        self.sample_button.setObjectName("sendSample")
        self.sample_button.clicked.connect(self.send_sample)
        self.repeat_button = QPushButton("같은 명령 다시 보내기")
        self.repeat_button.clicked.connect(self.repeat_sample)
        self.stop_button = QPushButton("가상 작업 중지")
        self.stop_button.clicked.connect(self.stop_mark)
        self.open_button = QPushButton("최근 결과 폴더 열기")
        self.open_button.clicked.connect(self.open_result)
        for button in (self.sample_button, self.repeat_button, self.stop_button, self.open_button):
            button.setEnabled(False)
            controls.addWidget(button)
        layout.addLayout(controls)

        sides = QHBoxLayout()
        self.view = ImageView()
        sides.addWidget(self.view, 3)
        details = QVBoxLayout()
        self.result = QLabel("명령 대기 · 완료한 가상 작업 0건")
        self.result.setWordWrap(True)
        self.result.setStyleSheet("font-weight: 700; color: #163f44")
        details.addWidget(self.result)
        self.log = QPlainTextEdit()
        self.log.setReadOnly(True)
        self.log.setMaximumBlockCount(400)
        self.log.setStyleSheet("background:#163038;color:#e2eef1")
        details.addWidget(self.log, 1)
        sides.addLayout(details, 2)
        layout.addLayout(sides, 1)
        layout.addWidget(QLabel("가상 카메라 · 가상 플로터   |   새 점 확인 결과와 마킹 전후 영상은 작업 폴더에 저장됩니다."))

    def broker_output(self):
        self.broker_notice += bytes(self.broker.readAllStandardOutput())
        if b"READY" in self.broker_notice.splitlines():
            self.start_client()
            self.broker_notice = b""

    def broker_failed(self, message):
        self.online = False
        self.status.setText(message)
        if self.broker:
            details = bytes(self.broker.readAllStandardError()).decode("utf-8", "replace").strip()
            if details:
                self.log.appendPlainText(details)

    def start_client(self):
        if self.started_client:
            return
        self.started_client = True
        self.client.connect_async(HOST, self.port)
        self.client.loop_start()

    def on_connect(self, client, _userdata, _flags, reason, _properties):
        if not reason.is_failure:
            client.subscribe([(COMMAND, 1), (REPLY, 1)])
        else:
            self.incoming.put(("offline", str(reason)))

    def on_subscribe(self, _client, _userdata, _mid, reasons, _properties):
        if reasons and all(not reason.is_failure for reason in reasons):
            self.incoming.put(("online", None))
        else:
            self.incoming.put(("offline", "MQTT 구독 실패"))

    def on_disconnect(self, _client, _userdata, _flags, reason, _properties):
        self.incoming.put(("offline", str(reason)))

    def on_message(self, _client, _userdata, message):
        if message.retain or len(message.payload) > 16384:
            return
        try:
            body = json.loads(message.payload)
        except (UnicodeDecodeError, ValueError):
            return
        if isinstance(body, dict):
            self.incoming.put((message.topic, body))

    def publish(self, topic, body):
        if self.online:
            return self.client.publish(topic, json.dumps(body, ensure_ascii=False, allow_nan=False),
                                       qos=1, retain=False).rc == mqtt.MQTT_ERR_SUCCESS
        return False

    def send_sample(self):
        if not self.sample_button.isEnabled():
            return
        self.sample_button.setEnabled(False)
        token = uuid.uuid4().hex[:10]
        arrival = "demo-arrival-" + token
        self.demo_request = {
            "cmdId": "demo-mark-" + token, "cmd": "MARK", "arrivalId": arrival,
            "discNo": 5, "markFrame": "sticker-v0.2",
            "targets": [{"die": "D2", "markMm": {"x": 5.25, "y": 5.25}}],
        }
        self.demo_check_id = "demo-stop-" + token
        self.demo_sent = False
        if not self.publish(COMMAND, {"cmdId": self.demo_check_id, "cmd": "CHECK_DISC_STOP", "arrivalId": arrival}):
            self.demo_check_id = None
            self.log.appendPlainText("시험 송신 실패 · MQTT 연결을 확인하세요.")
            return
        self.log.appendPlainText("시험 송신 · 5번 원판 가상 정지 확인 요청")

    def repeat_sample(self):
        if self.demo_request and self.demo_sent:
            self.publish(COMMAND, self.demo_request)
            self.log.appendPlainText("시험 송신 · 같은 MARK ID 재전송")

    def process_demo_reply(self, body):
        if body.get("cmdId") != self.demo_check_id or not self.demo_request:
            return
        if body.get("type") == "AUX_DISC_STOPPED" and not self.demo_sent:
            if body.get("stopped") is True and body.get("arrivalId") == self.demo_request["arrivalId"]:
                self.demo_sent = self.publish(COMMAND, self.demo_request)
                if self.demo_sent:
                    self.log.appendPlainText("시험 송신 · 5번 원판 D2 MARK")
            else:
                self.log.appendPlainText("시험 보류 · 가상 정지를 확인하지 못했습니다.")
            self.demo_check_id = None
        elif body.get("status") == "ERR":
            self.demo_check_id = None

    def parked_plotter(self):
        plotter = FakePlotter()
        plotter.xy = [self.profile.park_x, self.profile.park_y]
        return plotter

    def pen_parked(self):
        return (not self.plotter.cancel.is_set()
                and self.plotter.xy == [self.profile.park_x, self.profile.park_y])

    def trial_ready(self):
        frame, stamp = self.camera.snapshot(copy_frame=False)
        return self.online and frame is not None and time.monotonic() - stamp <= .65 and not self.camera.error

    def open_result(self):
        if self.latest_folder:
            QDesktopServices.openUrl(QUrl.fromLocalFile(str(self.latest_folder.resolve())))

    def stop_mark(self):
        if self.task and self.task[0] == "mark":
            self.plotter.stop()
            self.stopped_arrival = None
            self.log.appendPlainText("가상 작업 중지 요청")

    def tick(self):
        for _ in range(60):
            try:
                topic, body = self.incoming.get_nowait()
            except queue.Empty:
                break
            if topic == "online":
                self.online = True
                self.status.setText(f"MQTT 수신 중 · {HOST}:{self.port} · line/r5/cmd")
            elif topic == "offline":
                self.online = False
                self.stopped_arrival = None
                self.demo_check_id = None
                self.demo_sent = False
                self.status.setText(f"로컬 MQTT 연결 대기 · {HOST}:{self.port}")
            elif topic == COMMAND and self.online:
                self.handle_command(body)
            elif topic == REPLY and self.online:
                self.process_demo_reply(body)

        if self.task and self.task[2].done():
            self.finish_task()

        frame, stamp = self.camera.snapshot(copy_frame=False)
        if frame is not None:
            if stamp - self.last_preview >= .10:
                self.detector.submit(frame, stamp)
                self.last_preview = stamp
            detection = self.detector.latest()
            self.view.frame = frame
            self.view.pose = detection[1].pose if detection and detection[1] else None
            self.view.update()

        awaiting_mark = self.demo_sent and self.demo_request["cmdId"] not in self.jobs
        self.sample_button.setEnabled(self.trial_ready() and self.task is None
                                      and self.demo_check_id is None and not awaiting_mark)
        self.repeat_button.setEnabled(self.online and self.demo_sent)
        self.stop_button.setEnabled(bool(self.task and self.task[0] == "mark"))
        self.open_button.setEnabled(self.latest_folder is not None)

    def handle_command(self, body):
        cmd_id = body.get("cmdId")
        if not isinstance(cmd_id, str) or not cmd_id.strip() or len(cmd_id) > 192:
            return
        action = body.get("cmd")
        if action == "STATE?":
            ready = self.trial_ready()
            busy = self.task is not None and self.task[0] == "mark"
            # The existing R1 test treats ready as availability, including while marking.
            # Busy handling stays local until the shared STATE contract is agreed.
            self.publish(REPLY, {
                "cmdId": cmd_id, "ready": ready,
                "penClear": ready and not busy and self.pen_parked(),
                "loadPositionClear": ready and not busy,
            })
        elif action == "CHECK_DISC_STOP":
            self.check_stopped(body)
        elif action == "MARK":
            self.handle_mark(body)

    def check_stopped(self, body):
        cmd_id, arrival = body["cmdId"], body.get("arrivalId")
        if not isinstance(arrival, str) or not arrival.strip() or not self.trial_ready() or self.task:
            self.publish(REPLY, {"type": "AUX_DISC_STOPPED", "cmdId": cmd_id,
                                 "arrivalId": arrival if isinstance(arrival, str) else None, "stopped": False})
            return
        if arrival != self.arrival:
            self.camera.clear_ink()
            self.arrival = arrival
            self.plotter = self.parked_plotter()
        self.stopped_arrival = None
        self.log.appendPlainText(f"수신 · CHECK_DISC_STOP · {arrival}")
        self.task = ("check", body, self.executor.submit(stable_capture, self.camera))

    def handle_mark(self, body):
        cmd_id = body["cmdId"]
        try:
            signature = json.dumps(body, sort_keys=True, allow_nan=False)
        except ValueError:
            self.reply_error(cmd_id, "유효하지 않은 숫자가 있습니다.")
            return
        if cmd_id in self.jobs:
            existing_signature, messages = self.jobs[cmd_id]
            if signature != existing_signature:
                self.reply_error(cmd_id, "같은 cmdId의 내용이 바뀌었습니다.")
                return
            for topic, message in messages:
                self.publish(topic, message)
            self.log.appendPlainText(f"중복 명령 · 기존 응답 재전송 · {cmd_id}")
            return
        if self.task or not self.trial_ready() or not self.stopped_arrival or body.get("arrivalId") != self.stopped_arrival:
            self.reply_error(cmd_id, "작업 중이거나 해당 가상 원판의 정지 확인이 필요합니다.")
            return
        try:
            coordinates = mark_targets(body)
        except ValueError as error:
            self.reply_error(cmd_id, str(error))
            return
        if self.plotter.cancel.is_set():
            self.reply_error(cmd_id, "가상 플로터가 중지되었습니다. 새 가상 원판으로 시험하세요.")
            return
        self.jobs[cmd_id] = (signature, [(REPLY, {"cmdId": cmd_id, "status": "ACK"})])
        self.publish(REPLY, {"cmdId": cmd_id, "status": "ACK"})
        self.result.setText(f"MARK 실행 중 · {', '.join(coordinates)}\n{cmd_id}")
        self.log.appendPlainText(f"수신 · MARK · {' / '.join(coordinates)} · {cmd_id}")
        self.task = ("mark", body, self.executor.submit(self.run_mark, cmd_id, coordinates))

    def run_mark(self, cmd_id, coordinates):
        reference = [[1 / 17, 0, -500 / 17], [0, -1 / 17, 400 / 17], [0, 0, 1]]
        pixels = [[120, 80], [880, 80], [880, 720], [120, 720], [500, 400]]
        calibration = Calibration.fit(pixels, transform(reference, pixels), self.camera.binding(), [0, 0, 0])
        calibration.check([600, 400], transform(reference, [[600, 400]])[0])
        runner = Runner(self.camera, self.plotter, self.profile, calibration, self.output / "jobs")
        return runner.run(list(coordinates), coordinates, permit=True, session_confirmed=True, tracking_id=cmd_id)

    def reply_error(self, cmd_id, reason):
        self.publish(REPLY, {"cmdId": cmd_id, "status": "ERR", "reason": reason})
        if self.demo_request and self.demo_request["cmdId"] == cmd_id and cmd_id not in self.jobs:
            self.demo_sent = False
        self.log.appendPlainText(f"ERR · {cmd_id} · {reason}")

    def finish_task(self):
        action, body, future = self.task
        self.task = None
        cmd_id = body["cmdId"]
        if action == "check":
            stopped = future.exception() is None and self.online
            self.stopped_arrival = body["arrivalId"] if stopped else None
            self.publish(REPLY, {"type": "AUX_DISC_STOPPED", "cmdId": cmd_id,
                                 "arrivalId": body["arrivalId"], "stopped": stopped})
            self.log.appendPlainText("응답 · 가상 정지 확인" if stopped else "응답 · 가상 정지 확인 실패")
            return
        try:
            record, self.latest_folder = future.result()
        except Exception as error:
            self.jobs[cmd_id][1][:] = [(REPLY, {"cmdId": cmd_id, "status": "ERR", "reason": str(error)})]
            self.reply_error(cmd_id, str(error))
            self.result.setText(f"가상 마킹 중단 · {error}")
            return

        self.completed_jobs += 1
        # This trial retains the existing vision check. An inconclusive result is UNKNOWN.
        results = [{"die": row["die"], "result": "OK" if row["verified"] else "UNKNOWN"}
                   for row in record["verified_marks"]]
        labels = " / ".join(f'{row["die"]} = {row["result"]}' for row in results)
        self.result.setText(f"{labels} · 완료한 가상 작업 {self.completed_jobs}건\n{cmd_id}")
        self.log.appendPlainText(f"응답 · DONE / MARK_VERIFIED · {labels}")
        messages = [
            (REPLY, {"cmdId": cmd_id, "status": "DONE"}),
            (EVENT, {"type": "MARK_VERIFIED", "cmdId": cmd_id, "results": results}),
        ]
        if self.pen_parked():
            messages.append((EVENT, {"type": "PEN_CLEAR", "cmdId": cmd_id, "basis": "SIMULATED_PARK"}))
        self.jobs[cmd_id][1][:] = messages
        try:
            exchange = {"request": body, "responses": messages}
            (self.latest_folder / "mqtt_messages.json").write_text(
                json.dumps(exchange, ensure_ascii=False, indent=2), encoding="utf-8"
            )
        except OSError as error:
            self.log.appendPlainText(f"MQTT 기록 저장 실패 · {error}")
        for topic, message in messages:
            self.publish(topic, message)

    def closeEvent(self, event):
        if self.task:
            self.stop_mark()
            event.ignore()
            QTimer.singleShot(100, self.close)
            return
        self.timer.stop()
        if self.started_client:
            self.client.disconnect()
            self.client.loop_stop()
        if self.broker and self.broker.state() != QProcess.ProcessState.NotRunning:
            self.broker.closeWriteChannel()
            if not self.broker.waitForFinished(1200):
                self.broker.kill()
                self.broker.waitForFinished(1200)
        self.executor.shutdown()
        self.detector.close()
        self.camera.close()
        self.plotter.close()
        event.accept()
