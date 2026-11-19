"""Exercise the R5 window and installed loopback broker without physical devices."""
import json
from pathlib import Path
import sys
import time

from PySide6.QtWidgets import QApplication

from r5.mqtt_trial import COMMAND, TrialWindow


def main(output, broker):
    app = QApplication([])
    window = TrialWindow(output, broker, port=21886)
    window.show()

    def wait_for(condition, message):
        deadline = time.monotonic() + 12
        while time.monotonic() < deadline:
            app.processEvents()
            if condition():
                return
            time.sleep(.01)
        raise AssertionError(f"{message}\n{window.log.toPlainText()}")

    try:
        wait_for(window.sample_button.isEnabled, "Local broker and virtual camera not ready")
        window.sample_button.click()
        wait_for(lambda: window.completed_jobs == 1, "Sample MQTT MARK did not finish")
        last = window.latest_folder
        result = json.loads((last / "result.json").read_text(encoding="utf-8"))
        assert result["simulated"] and result["state"] == "VERIFIED"
        assert result["commanded_dies"] == ["D2"]
        assert result["tracking_id"] == window.demo_request["cmdId"]
        assert (last / "before.png").read_bytes() != (last / "after.png").read_bytes()

        window.repeat_button.click()
        wait_for(lambda: "중복 명령 · 기존 응답 재전송" in window.log.toPlainText(), "Replay was not detected")
        assert window.completed_jobs == 1 and window.latest_folder == last
        assert len(list((output / "jobs").glob("*/result.json"))) == 1

        wrong_wafer = dict(window.demo_request, cmdId="wrong-arrival-test", arrivalId="not-stopped-here")
        assert window.publish(COMMAND, wrong_wafer)
        wait_for(lambda: "ERR · wrong-arrival-test" in window.log.toPlainText(), "Unconfirmed arrival was not rejected")
        assert window.completed_jobs == 1

        window.sample_button.click()
        wait_for(lambda: window.completed_jobs == 2, "Second fresh wafer was not marked")
        assert window.latest_folder != last
        assert json.loads((window.latest_folder / "result.json").read_text(encoding="utf-8"))["state"] == "VERIFIED"
        wait_for(lambda: window.view.pose is not None, "Preview has no wafer pose")
        assert window.grab().save(str(output / "시험화면.png"))
        (output / "시험로그.txt").write_text(window.log.toPlainText(), encoding="utf-8")
        summary = {
            "sample": "VERIFIED",
            "duplicate_same_id": "replayed response, no new job",
            "unconfirmed_arrival": "ERR",
            "fresh_virtual_wafer": "VERIFIED",
        }
        (output / "ui_test.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        print(summary)
    finally:
        window.close()
        app.processEvents()


if __name__ == "__main__":
    main(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve())
