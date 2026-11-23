#include <Arduino.h>

#include <cstdlib>
#include <iostream>

#include "../../../firmware/arduino/R2_Main_Actuator_Test/R2_Main_Actuator_Test.ino"

namespace {

constexpr unsigned long actuatorDurationMs = 2000;
constexpr unsigned long serialResponseAllowanceMs = 25;
constexpr unsigned int burstCommands = 650;

void require(bool condition, const char* description) {
  if (!condition) {
    std::cerr << description << '\n';
    std::exit(EXIT_FAILURE);
  }
}

void command(std::string_view input) {
  Serial.receive(input);
  loop();
}

void advance(unsigned long milliseconds) {
  arduino_mock::timeMicros += milliseconds * 1000;
  loop();
}

bool conveyorRunning() {
  return (TIMSK1 & _BV(OCIE1A)) != 0;
}

void testExtensionDuration() {
  command("e\n");
  require(arduino_mock::levels[ACT_IN2] == HIGH, "e starts the pusher.");
  advance(actuatorDurationMs - 1);
  require(arduino_mock::levels[ACT_IN2] == HIGH, "The pusher is active at 1999 ms.");
  advance(1);
  require(arduino_mock::levels[ACT_IN2] == LOW, "The pusher stops at 2000 ms.");
}

void testConveyorStopAndImmediateStop() {
  command("j\r\n");
  command("r\n");
  require(conveyorRunning() && arduino_mock::levels[ACT_IN1] == HIGH,
          "The conveyor and manual retraction can run together.");

  command("k\n");
  require(!conveyorRunning() && arduino_mock::levels[ACT_IN1] == HIGH,
          "k stops the conveyor and leaves manual retraction running.");

  command("j\n");
  command("s");
  require(!conveyorRunning() && arduino_mock::levels[ACT_IN1] == LOW
              && arduino_mock::levels[ACT_IN2] == LOW,
          "s stops both devices without a line ending.");
}

void testExtensionDeadlineUnderSerialTraffic() {
  const unsigned long started = millis();
  command("e\n");
  require(arduino_mock::levels[ACT_IN2] == HIGH, "The pusher starts before the serial burst.");

  Serial.receiveWhileTransmitting(burstCommands);
  for (unsigned int calls = 0; Serial.available() > 0 && calls < burstCommands * 2; ++calls) {
    loop();
  }

  require(Serial.available() == 0, "The sketch eventually processes all incoming commands.");
  require(millis() - started > actuatorDurationMs + serialResponseAllowanceMs,
          "Simulated serial traffic extends beyond the motion limit.");
  require(arduino_mock::levels[ACT_IN2] == LOW, "The extension output turns off.");
  const unsigned long elapsed = arduino_mock::fellAtMillis[ACT_IN2] - started;
  std::cout << "Pusher output under serial traffic: " << elapsed << " ms\n";
  require(elapsed >= actuatorDurationMs && elapsed <= actuatorDurationMs + serialResponseAllowanceMs,
          "Serial traffic must not postpone the 2000 ms pusher limit.");
}

}  // namespace

int main() {
  setup();
  testExtensionDuration();
  testConveyorStopAndImmediateStop();
  testExtensionDeadlineUnderSerialTraffic();
  return EXIT_SUCCESS;
}
