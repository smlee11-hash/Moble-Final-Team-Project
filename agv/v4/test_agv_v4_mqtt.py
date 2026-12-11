import copy
from pathlib import Path
import tempfile
import time
import unittest
from unittest.mock import patch

import agv_v4 as v4
from agv_v4_mqtt import ReceiptJournal, VehicleReceiver, runner_type


class VehicleReceiptTests(unittest.TestCase):
    def setUp(self):
        tmp = self.enterContext(tempfile.TemporaryDirectory())
        root = Path(tmp)
        self.enterContext(patch.multiple(v4, HW_FILE=root / "hw.json", SET_FILE=root / "settings.json",
                                         STATE_FILE=root / "state.json", LOG_DIR=root / "logs"))
        cfg = copy.deepcopy(v4.HW_DEFAULT)
        cfg.update(floor_ok=True, ports_confirmed=True)
        hardware = v4.Hardware(cfg, True)
        self.enterContext(patch.object(hardware, "read_line", return_value=[False, False, True, False, False]))
        self.runner = runner_type(v4)(hardware, True, loop=False)
        self.runner.state.update(pos="XA", A=True, OUT1=False, S1=True)
        self.sent = []
        self.journal_path = root / "receipts.sqlite3"
        self.journal = None
        self.addCleanup(lambda: self.journal.db.close())
        self.reopen()

    def reopen(self):
        if self.journal is not None:
            self.journal.db.close()
        self.journal = ReceiptJournal(self.journal_path)
        self.receiver = VehicleReceiver(self.runner, self.journal, v4.LANES, v4.WAIT_POS,
                                        lambda topic, body: self.sent.append((topic, body)))
        self.runner.receiver = self.receiver
        self.receiver.last_puback = time.monotonic()

    def command(self, id="A1", **changes):
        cmd = dict(cmd="SWAP", id=id, jobId="line-A", dock="A", out="OUT1", spare_dock="S1",
                   pallet="P1", spare="P3", receiptEpoch=self.journal.epoch)
        cmd.update(changes)
        self.receiver.message("agv/cmd", cmd)

    def line(self, run, retained=False):
        self.receiver.message("line/state", {"run": run}, retained)

    def latest(self, name):
        return [body for topic, body in self.sent if topic == "agv/event" and body["name"] == name][-1]

    def test_lost_swap_stays_fenced_through_restart_and_fresh_run(self):
        self.line("ESTOP")
        epoch = self.journal.epoch
        self.command()  # ESTOP 뒤 늦게 도착한 SWAP도 음성 확인 전에 실행되지 않는다.
        self.command(cmd="SWAP_RECEIPT_QUERY", requestId="check-1")
        result = self.latest("SWAP_RECEIPT_RESULT")
        self.assertEqual(("check-1", "NOT_RECEIVED", True, epoch),
                         (result["requestId"], result["status"], result["fenced"], result["receiptEpoch"]))
        self.reopen()
        self.line("RUNNING", retained=True)
        self.command(id="A2")
        self.assertFalse(self.runner.active)
        self.line("RUNNING")
        self.command()
        self.assertFalse(self.runner.active)
        self.command(id="A2")
        self.assertTrue(self.runner.active)
        self.assertEqual("swapA", self.runner.job)
        self.assertEqual("A2", self.latest("ACK")["id"])
        self.runner.abort("simulated stop")

    def test_line_check_off_accepts_swap_without_line_state(self):
        self.command(id="A0")  # 기본: line/state RUNNING 없으면 시작하지 않음
        self.assertFalse(self.runner.active)
        self.receiver.line_check = False  # --no-line-check
        self.command()
        self.assertTrue(self.runner.active)
        self.assertEqual("swapA", self.runner.job)
        self.runner.abort("simulated stop")

    def test_epoch_mismatch_never_confirms_absence_or_starts_old_command(self):
        self.line("RUNNING")
        self.command(cmd="SWAP_RECEIPT_QUERY", requestId="old-check", receiptEpoch="older-vehicle")
        result = self.latest("SWAP_RECEIPT_RESULT")
        self.assertEqual(("UNKNOWN", False), (result["status"], result["fenced"]))
        self.command(receiptEpoch="older-vehicle")
        self.assertFalse(self.runner.active)
        self.command()
        self.assertTrue(self.runner.active)
        self.runner.abort("simulated stop")

    def test_received_and_interrupted_swap_preserves_reservation(self):
        self.line("RUNNING")
        self.command()
        self.assertTrue(self.runner.active)
        started = self.runner.started
        self.command()
        self.assertEqual(started, self.runner.started)
        self.line("ESTOP")
        self.command(cmd="SWAP_RECEIPT_QUERY", requestId="check-received")
        self.assertEqual("RECEIVED", self.latest("SWAP_RECEIPT_RESULT")["status"])
        self.receiver.progress("DONE")
        self.assertFalse(any(body.get("name") == "DONE" for _, body in self.sent))
        self.runner.abort("simulated link loss")
        self.assertEqual("A1", self.latest("SWAP_POSITION_UNCONFIRMED")["id"])
        self.reopen()
        self.line("RUNNING")
        self.command(cmd="SWAP_RECEIPT_QUERY", requestId="check-restarted")
        self.assertEqual("RECEIVED", self.latest("SWAP_RECEIPT_RESULT")["status"])
        self.runner.state["pos"] = "XA"
        self.runner.clear_fail()
        self.command(id="A2")
        self.assertFalse(self.runner.active)

    def test_wpf_pause_preserves_identity_and_manual_completion_requires_verified_park(self):
        self.line("RUNNING")
        self.command()
        self.assertTrue(self.runner.active)
        self.receiver.progress("LIFTED")
        self.command(cmd="PAUSE")
        self.assertFalse(self.runner.active)
        self.receiver.publish_state()
        topic, state = self.sent[-1]
        self.assertEqual("agv/state", topic)
        self.assertEqual(("A1", "line-A", "A", "LIFTED", True),
                         tuple(state[key] for key in ("id", "jobId", "dock", "lastStep", "interrupted")))
        self.assertFalse(state["recoveryReady"])

        confirm = dict(cmd="SWAP_CONFIRM_COMPLETE", requestId="a" * 32, pos="XB", confirm=True)
        self.command(**confirm)
        self.assertEqual([], [body for _, body in self.sent if body.get("name") == "SWAP_MANUAL_DONE"])
        self.reopen()
        self.receiver.publish_state()
        self.assertEqual("LIFTED", self.sent[-1][1]["lastStep"])
        self.line("RUNNING")
        self.command(id="A2")
        self.assertFalse(self.runner.active)

        self.runner.set_state({"pos": "XB", "OUT1": True, "S1": False})
        self.command(**(confirm | {"confirm": False}))
        self.assertEqual([], [body for _, body in self.sent if body.get("name") == "SWAP_MANUAL_DONE"])
        self.command(**confirm)
        self.assertEqual(("A1", "line-A", "XB", "a" * 32), tuple(
            self.latest("SWAP_MANUAL_DONE")[key] for key in ("id", "jobId", "pos", "requestId")))
        self.assertFalse(self.runner.active)
        self.assertFalse(self.journal.unresolved())
        self.command(id="A2")
        self.assertFalse(self.runner.active)

        self.reopen()
        self.command(**(confirm | {"confirm": False}))
        self.assertEqual(2, sum(body.get("name") == "SWAP_MANUAL_DONE" for _, body in self.sent))
        self.line("RUNNING")
        self.command()
        self.assertFalse(self.runner.active)


if __name__ == "__main__":
    unittest.main()
