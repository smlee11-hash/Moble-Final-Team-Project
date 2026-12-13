#include <cstdlib>
#include <iostream>
#include <string>
#include <string_view>

#include "../R2_Feed_Serial_Test/R2_Feed_Serial_Test.ino"
#include "r2_manual_serial_cases.h"

namespace {
void require(bool condition, const char* message) {
  if (!condition) {
    std::cerr << message << '\n';
    std::exit(EXIT_FAILURE);
  }
}

void advance(unsigned long milliseconds) {
  Serial.advanceTime(milliseconds * 1000);
  loop();
}

std::size_t send(const std::string& request) {
  const auto offset = Serial.output().size();
  for (char value : request + '\n') {
    Serial.receive(std::string_view(&value, 1));
    loop();
  }
  return offset;
}

void readLastReply(JsonDocument& reply) {
  const std::string_view output(Serial.output());
  require(!output.empty() && output.back() == '\n', "Missing JSON reply");
  const auto end = output.size() - 1;
  const auto previous = output.rfind('\n', end - 1);
  const auto start = previous == std::string_view::npos ? 0 : previous + 1;
  require(!deserializeJson(reply, output.data() + start, end - start), "Invalid JSON reply");
}

void command(const char* id, const char* cmd, const char* belt, bool output) {
  const auto offset = send(std::string("{\"cmdId\":\"") + id + "\",\"cmd\":\"" + cmd + "\"}");
  StaticJsonDocument<512> reply;
  readLastReply(reply);
  require(reply["cmdId"] == id && reply["status"] == "DONE", "Belt DONE/id mismatch");
  require(reply["belt"] == belt && reply["pulseOutput"].is<bool>() &&
          reply["pulseOutput"] == output, "Belt DONE output mismatch");
  const std::string ack = std::string("{\"cmdId\":\"") + id + "\",\"status\":\"ACK\"}\n";
  require(Serial.output().compare(offset, ack.size(), ack) == 0, "ACK must precede DONE");
}

void state(bool occupied, bool blocked, unsigned long count, bool auxOutput) {
  send(R"({"cmdId":"query","cmd":"STATE?"})");
  StaticJsonDocument<2048> reply;
  readLastReply(reply);
  require(reply["type"] == "STATE", "Missing STATE type");
  require(reply["auxLoadOccupied"].is<bool>() && reply["auxLoadOccupied"] == occupied,
          "D10 occupied state mismatch");
  require(reply["ngExitBlocked"].is<bool>() && reply["ngExitBlocked"] == blocked,
          "D12 blocked state mismatch");
  require(reply["ngExitCount"].is<unsigned long>() && reply["ngExitCount"] == count,
          "Exit counter mismatch");
  require(reply["auxPulseOutput"].is<bool>() && reply["auxPulseOutput"] == auxOutput,
          "STATE must reflect actual auxiliary driver output");
}

void setSensor(byte pin, bool blocked, byte level) {
  digitalWrite(pin, blocked ? level : (level == HIGH ? LOW : HIGH));
  loop();
  advance(SENSOR_FILTER_MS);
}
}  // namespace

int main() {
  digitalWrite(EXIT_IR_PIN, HIGH);
  digitalWrite(AUX_LOAD_IR_PIN, AUX_LOAD_DETECTED_LEVEL == HIGH ? LOW : HIGH);
  // Occupied at boot: releasing this object must not count as a fresh passage.
  digitalWrite(NG_EXIT_IR_PIN, NG_EXIT_DETECTED_LEVEL);
  setup(); hostConfirmBootStop();
  Serial.enableAsyncTransmit();
  state(false, true, 0, false);
  setSensor(NG_EXIT_IR_PIN, false, NG_EXIT_DETECTED_LEVEL);
  state(false, false, 0, false);

  // H-013: the NG belt needs an explicit completed opening after startup.
  send(R"({"cmdId":"initial-open","cmd":"AUX_CLAMP_OPEN"})");
  for (unsigned int i = 0; i < CLAMP_COMPLETE_MS + 50; ++i) advance(1);
  require(clampState == ClampState::Open, "Initial clamp opening must finish");

  command("aux-run", "AUX_RUN", "AUX", true);
  require(!mainPulseOutput(), "AUX_RUN must not start the main belt");
  require(digitalRead(AUX_IA_PIN) == HIGH && digitalRead(AUX_IB_PIN) == LOW,
          "Auxiliary drive direction mismatch");
  state(false, false, 0, true);
  command("aux-run", "AUX_RUN", "AUX", true);

  const char* recipe = R"({"cmdId":"recipe","cmd":"APPLY_RECIPE","lotNo":"test-lot","recipeId":4,"recipeVersion":2,"params":{"belt_speed_mm_s":32}})";
  send(recipe);
  StaticJsonDocument<2048> reply;
  readLastReply(reply);
  require(reply["status"] == "ERR" && reply["reason"] == "BELT_RUNNING",
          "Recipe changes must be rejected while auxiliary output is active");
  send(R"({"cmdId":"clear-moving","cmd":"CLEAR_FEED_FAULT"})");
  readLastReply(reply);
  require(reply["reason"] == "BELT_RUNNING", "Fault clearing must reject an active auxiliary belt");

  command("main-run", "MAIN_RUN", "MAIN", true);
  command("aux-stop", "AUX_STOP", "AUX", false);
  require(mainPulseOutput(), "AUX_STOP must not stop the main belt");
  command("aux-run-2", "AUX_RUN", "AUX", true);
  command("main-stop", "MAIN_STOP", "MAIN", false);
  require(auxPulseOutput(), "MAIN_STOP must not stop the auxiliary belt");
  command("aux-stop-2", "AUX_STOP", "AUX", false);

  // Raw driver state is read back even if changed outside the command handler.
  digitalWrite(AUX_IB_PIN, HIGH);
  state(false, false, 0, true);
  digitalWrite(AUX_IB_PIN, LOW);
  state(false, false, 0, false);

  send(R"({"cmdId":"bad","cmd":"AUX_RUN","extra":true})");
  readLastReply(reply);
  require(reply["reason"] == "INVALID_REQUEST" && !auxPulseOutput(),
          "Invalid AUX_RUN must leave outputs off");
  setSensor(AUX_LOAD_IR_PIN, true, AUX_LOAD_DETECTED_LEVEL);
  state(true, false, 0, false);
  setSensor(AUX_LOAD_IR_PIN, false, AUX_LOAD_DETECTED_LEVEL);
  state(false, false, 0, false);

  // Short noise is rejected; sustained occupancy is not a completed passage.
  digitalWrite(NG_EXIT_IR_PIN, NG_EXIT_DETECTED_LEVEL);
  loop();
  advance(SENSOR_FILTER_MS - 1);
  require(!ngExitBlocked && ngExitCount == 0, "Short pulse must not count");
  digitalWrite(NG_EXIT_IR_PIN, NG_EXIT_DETECTED_LEVEL == HIGH ? LOW : HIGH);
  loop();
  advance(SENSOR_FILTER_MS);
  state(false, false, 0, false);
  setSensor(NG_EXIT_IR_PIN, true, NG_EXIT_DETECTED_LEVEL);
  state(false, true, 0, false);
  advance(100);
  state(false, true, 0, false);
  digitalWrite(NG_EXIT_IR_PIN, NG_EXIT_DETECTED_LEVEL == HIGH ? LOW : HIGH);
  loop();
  advance(SENSOR_FILTER_MS - 1);
  require(ngExitBlocked && ngExitCount == 0, "Short release must not complete a passage");
  digitalWrite(NG_EXIT_IR_PIN, NG_EXIT_DETECTED_LEVEL);
  loop();
  advance(SENSOR_FILTER_MS);
  setSensor(NG_EXIT_IR_PIN, false, NG_EXIT_DETECTED_LEVEL);
  state(false, false, 1, false);
  state(false, false, 1, false);
  setSensor(NG_EXIT_IR_PIN, true, NG_EXIT_DETECTED_LEVEL);
  setSensor(NG_EXIT_IR_PIN, false, NG_EXIT_DETECTED_LEVEL);
  state(false, false, 2, false);

  send(recipe);
  readLastReply(reply);
  require(reply["status"] == "DONE" && reply["auxPulseOutput"] == false,
          "Stopped recipe application must succeed");
  command("feed-main", "MAIN_RUN", "MAIN", true);
  const std::string feed(MAX_ID_BYTES, 'f');
  send(std::string("{\"cmdId\":\"") + feed + "\",\"cmd\":\"FEED\"}");
  setSensor(EXIT_IR_PIN, true, LOW);
  setSensor(EXIT_IR_PIN, false, LOW);
  send(std::string("{\"cmdId\":\"") + std::string(MAX_ID_BYTES, 'q') +
       "\",\"cmd\":\"STATE?\",\"targetCmdId\":\"" + feed + "\"}");
  readLastReply(reply);
  require(reply.size() == 23 && reply["stop"] == 0 && reply["activeCmdId"] == feed && reply["targetCmdId"] == feed &&
          reply["targetStatus"] == "RUNNING" && reply["exitPassed"] == true &&
          reply["ngExitCount"] == 2 && reply["belt_speed_mm_s"] == 32,
          "Full STATE must retain recipe, 64-byte IDs, feed and NG fields");

  // Slow replies still service pusher timing and both NG sensors.
  const auto started = phaseStartedAt;
  while (feedRunning()) {
    send(R"({"cmdId":"poll","cmd":"STATE?"})");
    advance(1);
  }
  require(exitPassed && !pusherOutput() && returnEstimated && feedFault == nullptr,
          "FEED must finish under continuous larger STATE replies");
  require(millis() - started < PUSHER_EXTEND_MS + PUSHER_DWELL_MS + PUSHER_RETRACT_MS + 150,
          "Larger replies must not delay pusher timing materially");
  command("done-stop", "MAIN_STOP", "MAIN", false);
  std::cout << "NG USB commands, output independence, debounced sensors, boot handling, "
               "passage counts, full STATE and feed timing passed.\n";
  r2_manual_cases::run();
}
