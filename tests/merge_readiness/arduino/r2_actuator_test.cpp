#include <Arduino.h>

#include <cstdlib>
#include <iostream>

#include "../../../firmware/arduino/R2_Main_Actuator_Test/R2_Main_Actuator_Test.ino"

namespace {

constexpr unsigned long actuatorDurationMs = 2000;
constexpr unsigned long feedWaitMs = 300;
constexpr unsigned long serialResponseAllowanceMs = 25;
constexpr unsigned long serialBurstMs = 5200;

void require(bool condition, const char* description) {
  if (!condition) {
    std::cerr << description << '\n';
    std::exit(EXIT_FAILURE);
  }
}

void command(std::string_view input) {
  Serial.receive(input);
  for (std::size_t calls = 0; Serial.available() > 0 && calls < input.size(); ++calls) {
    loop();
  }
  require(Serial.available() == 0, "The sketch processes every command byte.");
}

void advance(unsigned long milliseconds) {
  Serial.advanceTime(milliseconds * 1000);
  loop();
}

bool conveyorRunning() {
  return (TIMSK1 & _BV(OCIE1A)) != 0;
}

bool pusherStopped() {
  return arduino_mock::levels[ACT_IN1] == LOW && arduino_mock::levels[ACT_IN2] == LOW;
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

  Serial.fillTransmitBuffer();
  command("k\n");
  require(!conveyorRunning() && arduino_mock::levels[ACT_IN1] == HIGH,
          "k stops the conveyor and leaves manual retraction running.");

  command("j\n");
  Serial.fillTransmitBuffer();
  command("xxxxxxxxxxxxxxxxs");
  require(!conveyorRunning() && pusherStopped(),
          "s stops both devices without a line ending.");
}

void runSerialBurst() {
  const unsigned long started = millis();
  Serial.fillTransmitBuffer();
  Serial.receiveQuestionsFor(serialBurstMs);
  while (Serial.receivingQuestions() || Serial.available() > 0) {
    Serial.advanceTime(Serial.byteIntervalMicros());
    loop();
  }
  require(millis() - started > actuatorDurationMs + serialResponseAllowanceMs,
          "Simulated serial traffic extends beyond the motion limit.");
  // An overflowing RX ring can lose a line ending and leave a partial command.
  command("\n");
}

void requireActuatorDuration(const char* motion, byte pin) {
  const unsigned long elapsed = arduino_mock::fellAtMillis[pin] - arduino_mock::roseAtMillis[pin];
  std::cout << motion << ": " << elapsed << " ms" << std::endl;
  require(elapsed >= actuatorDurationMs && elapsed <= actuatorDurationMs + serialResponseAllowanceMs,
          "Serial traffic must not postpone the 2000 ms pusher limit.");
}

void testManualDeadlineUnderSerialTraffic(std::string_view input, byte pin, const char* motion) {
  advance(serialResponseAllowanceMs);
  command(input);
  require(arduino_mock::levels[pin] == HIGH, "The pusher starts before the serial burst.");
  runSerialBurst();
  require(pusherStopped(), "The manual pusher output turns off.");
  requireActuatorDuration(motion, pin);
}

void testAutomaticDeadlinesUnderSerialTraffic() {
  advance(serialResponseAllowanceMs);
  command("f\n");
  require(pusherStopped(), "Automatic feed requires the conveyor.");
  command("j\n");
  command("f\n");
  require(arduino_mock::levels[ACT_IN2] == HIGH, "Automatic feed starts with extension.");
  const unsigned long started = arduino_mock::roseAtMillis[ACT_IN2];
  command("f\n");
  require(arduino_mock::roseAtMillis[ACT_IN2] == started, "Duplicate f must not restart extension.");

  runSerialBurst();
  require(conveyorRunning() && pusherStopped(), "Automatic feed completes without stopping the conveyor.");
  requireActuatorDuration("Automatic extension under serial traffic", ACT_IN2);
  requireActuatorDuration("Automatic retraction under serial traffic", ACT_IN1);
  const unsigned long waited = arduino_mock::roseAtMillis[ACT_IN1] - arduino_mock::fellAtMillis[ACT_IN2];
  std::cout << "Automatic wait under serial traffic: " << waited << " ms" << std::endl;
  require(waited >= feedWaitMs && waited <= feedWaitMs + serialResponseAllowanceMs,
          "Automatic feed waits for 300 ms before retracting.");
  command("s");
}

enum class FeedPhase { Extending, Waiting, Retracting };

void testAutomaticCancellation(FeedPhase phase, std::string_view stop) {
  advance(serialResponseAllowanceMs);
  command("j\nf\n");
  require(arduino_mock::levels[ACT_IN2] == HIGH, "Automatic extension starts before cancellation.");
  if (phase != FeedPhase::Extending) {
    advance(actuatorDurationMs);
    require(pusherStopped(), "Both outputs are off during the automatic wait.");
  }
  if (phase == FeedPhase::Retracting) {
    advance(feedWaitMs);
    require(arduino_mock::levels[ACT_IN1] == HIGH, "Automatic retraction starts before cancellation.");
  }

  const auto extendedAt = arduino_mock::roseAtMillis[ACT_IN2];
  const auto retractedAt = arduino_mock::roseAtMillis[ACT_IN1];
  Serial.fillTransmitBuffer();
  command(stop);
  require(!conveyorRunning() && pusherStopped(), "Stopping automatic feed cancels the motion and stops the conveyor.");
  advance(actuatorDurationMs + feedWaitMs);
  require(arduino_mock::roseAtMillis[ACT_IN2] == extendedAt && arduino_mock::roseAtMillis[ACT_IN1] == retractedAt
              && pusherStopped(),
          "Cancelled automatic feed does not resume at the next deadline.");
}

}  // namespace

int main() {
  setup();
  require(Serial.byteIntervalMicros() != 0, "setup must call Serial.begin before the serial tests.");
  // The earlier manual-only sketch does not offer the f command.
  const bool automaticFeed = Serial.output().find("\nf:") != std::string::npos;
  advance(serialResponseAllowanceMs);
  testExtensionDuration();
  testConveyorStopAndImmediateStop();
  testManualDeadlineUnderSerialTraffic("e\n", ACT_IN2, "Manual extension under serial traffic");
  testManualDeadlineUnderSerialTraffic("r\n", ACT_IN1, "Manual retraction under serial traffic");
  if (automaticFeed) {
    testAutomaticDeadlinesUnderSerialTraffic();
    for (const auto phase : {FeedPhase::Extending, FeedPhase::Waiting, FeedPhase::Retracting}) {
      testAutomaticCancellation(phase, "s");
      testAutomaticCancellation(phase, "k\r\n");
    }
    std::cout << "Automatic feed cancellation under full TX passed.\n";
  } else {
    std::cout << "Manual-only sketch. Automatic feed tests are unavailable.\n";
  }
  return EXIT_SUCCESS;
}
