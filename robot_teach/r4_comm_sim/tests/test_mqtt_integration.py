"""Real MQTT packets over loopback; never connects to the team broker."""
import asyncio
import importlib.util
import logging
import socket
import sys
import threading
import time
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from mqtt_transport import MockR1, MqttService

HAS_DEPS = importlib.util.find_spec("amqtt") is not None and importlib.util.find_spec("paho") is not None


@unittest.skipUnless(HAS_DEPS, "Optional MQTT test dependencies not installed")
class MqttTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        from amqtt.broker import Broker
        logging.getLogger("amqtt").setLevel(logging.ERROR)
        with socket.socket() as temporary:
            temporary.bind(("127.0.0.1", 0))
            self.port = temporary.getsockname()[1]
        self.broker = Broker({
            "listeners": {"default": {"type": "tcp", "bind": "127.0.0.1:%d" % self.port}},
            "plugins": {"amqtt.plugins.authentication.AnonymousAuthPlugin": {"allow_anonymous": True}},
        })
        await self.broker.start()

    async def asyncTearDown(self):
        await self.broker.shutdown()

    async def exercise(self, mode):
        def conversation():
            messages, errors = [], []
            service = MqttService(port=self.port, step_seconds=0.35 if mode == "state-poll" else 0.02,
                                  output=lambda c, b: messages.append((c, b)),
                                  verification="UNKNOWN" if mode == "unknown" else "OK")
            client = MockR1(port=self.port)
            thread = None

            def worker():
                try:
                    service.run()
                except BaseException as exc:
                    errors.append(exc)

            try:
                client.start()
                if mode == "retained":
                    info = client.client.publish("sim/r4/cmd",
                                                 '{"cmdId":"old-job","cmd":"PICK_NG","arrivalId":"old"}',
                                                 qos=1, retain=True)
                    info.wait_for_publish(timeout=3)
                thread = threading.Thread(target=worker, daemon=True)
                thread.start()
                arrival = client.wait(lambda t, b: b.get("type") == "STATION_ARRIVED")
                client.send({"cmdId": "poll-1", "cmd": "STATE?"})
                state = client.wait(lambda t, b: b.get("cmdId") == "poll-1")
                self.assertEqual("STATE", state["type"])
                self.assertNotIn("status", state)
                self.assertTrue(state["simulation"])
                self.assertTrue(state["healthy"])
                self.assertTrue(state["ready"])
                self.assertFalse(state["busy"])
                self.assertTrue(state["atStandby"])
                self.assertIsNone(state["activeCmdId"])
                if mode == "retained":
                    self.assertNotIn("old-job", service.sim.cache)
                    # Clear ONLY the temporary loopback broker's test message.
                    info = client.client.publish("sim/r4/cmd", b"", qos=1, retain=True)
                    info.wait_for_publish(timeout=3)
                cmd = {"cmdId": "net-job", "cmd": "PICK_NG" if mode in ("ng", "disconnect") else "PICK_OK",
                       "arrivalId": arrival["arrivalId"]}
                if cmd["cmd"] == "PICK_OK":
                    cmd.update(slot="A1", targetAngleDeg=0)
                client.send(cmd)
                ack = client.wait(lambda t, b: b.get("cmdId") == "net-job")
                self.assertEqual("ACK", ack["status"])
                if mode == "state-poll":
                    # Poll via real MQTT until the virtual arm has left standby.
                    for index in range(25):
                        poll_id = "during-%d" % index
                        client.send({"cmdId": poll_id, "cmd": "STATE?"})
                        moving = client.wait(lambda t, b: b.get("cmdId") == poll_id)
                        if not moving["atStandby"]:
                            break
                        time.sleep(0.05)
                    self.assertFalse(moving["atStandby"])
                    self.assertTrue(moving["healthy"])
                    self.assertFalse(moving["ready"])
                    self.assertTrue(moving["busy"])
                    self.assertEqual("net-job", moving["activeCmdId"])
                    time.sleep(2.05)
                    client.send({"cmdId": "during-later", "cmd": "STATE?"})
                    moving = client.wait(lambda t, b: b.get("cmdId") == "during-later")
                    self.assertTrue(moving["healthy"])
                    self.assertFalse(moving["ready"])
                    self.assertTrue(moving["busy"])
                    self.assertEqual("net-job", moving["activeCmdId"])
                if mode == "disconnect":
                    service.client.disconnect()
                    thread.join(timeout=5)
                    self.assertFalse(thread.is_alive())
                    self.assertTrue(service.sim.blocked)
                    self.assertIsNone(service.sim.active)
                    self.assertEqual("ERR", service.sim.previous_result("net-job")["reply"]["status"])
                    self.assertFalse(any(b.get("status") == "DONE" for c, b in messages))
                    self.assertTrue(errors)
                    return
                done = client.wait(lambda t, b: b.get("cmdId") == "net-job" and b.get("status") == "DONE")
                self.assertEqual("STANDBY", done["stage"])
                if cmd["cmd"] == "PICK_OK":
                    verified = client.wait(lambda t, b: b.get("type") == "SLOT_VERIFIED")
                    self.assertEqual("UNKNOWN" if mode == "unknown" else "OCCUPIED", verified["state"])
                else:
                    signals = [b.get("type", b.get("status")) for c, b in messages]
                    self.assertLess(signals.index("RELEASED"), signals.index("CLEAR_AUX"))
                    self.assertLess(signals.index("CLEAR_AUX"), signals.index("DONE"))
                client.send(cmd)
                repeated = client.wait(lambda t, b: b.get("cmdId") == "net-job")
                self.assertEqual("DONE", repeated["status"])
                client.send({"cmdId": "poll-final", "cmd": "STATE?"})
                final = client.wait(lambda t, b: b.get("cmdId") == "poll-final")
                self.assertTrue(final["healthy"])
                self.assertFalse(final["busy"])
                self.assertTrue(final["atStandby"])
                self.assertIsNone(final["activeCmdId"])
                self.assertEqual(mode != "unknown", final["ready"])
                self.assertEqual(1, service.sim.executions)
                self.assertFalse(errors)
            finally:
                client.stop()
                service.stopping.set()
                if thread:
                    thread.join(timeout=5)
                    self.assertFalse(thread.is_alive(), "MQTT service did not stop")

        await asyncio.get_running_loop().run_in_executor(None, conversation)

    async def test_ok_and_duplicate_over_mqtt(self):
        await self.exercise("ok")

    async def test_ng_signals_over_mqtt(self):
        await self.exercise("ng")

    async def test_unknown_camera_result_over_mqtt(self):
        await self.exercise("unknown")

    async def test_retained_command_not_executed(self):
        await self.exercise("retained")

    async def test_disconnect_stops_virtual_job(self):
        await self.exercise("disconnect")

    async def test_state_poll_during_long_transfer_over_mqtt(self):
        await self.exercise("state-poll")


if __name__ == "__main__":
    unittest.main()
