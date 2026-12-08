#include <cstdlib>
#include <iostream>
#include <string>
#include <string_view>

#include "../../../firmware/arduino/R2_Feed_Serial_Test/R2_Feed_Serial_Test.ino"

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

void readLastReply(std::size_t offset, JsonDocument& reply) {
  const std::string_view output(Serial.output());
  require(output.size() > offset && output.back() == '\n', "Expected a complete JSON reply.");
  const auto previousEnd = output.rfind('\n', output.size() - 2);
  const auto start = previousEnd == std::string_view::npos ? 0 : previousEnd + 1;
  const auto line = output.substr(start, output.size() - 1 - start);
  require(!deserializeJson(reply, line.data(), line.size()), "The reply must be valid JSON.");
}

std::size_t send(std::string_view request) {
  const auto offset = Serial.output().size();
  for (std::size_t i = 0; i < request.size(); ++i) {
    Serial.receive(request.substr(i, 1));
    loop();
  }
  Serial.receive("\n");
  loop();
  return offset;
}

void expectText(const JsonDocument& reply, const char* field, std::string_view expected) {
  const char* actual = reply[field].as<const char*>();
  require(actual && actual == expected, field);
}

void expectResult(std::size_t offset, std::string_view id, const char* error = nullptr) {
  StaticJsonDocument<384> reply;
  readLastReply(offset, reply);
  expectText(reply, "cmdId", id);
  expectText(reply, "status", error ? "ERR" : "DONE");
  if (error) expectText(reply, "reason", error);
}

void clearFault(std::string_view id, const char* error = nullptr) {
  expectResult(send(std::string(R"({"cmdId":")") + std::string(id) + R"(","cmd":"CLEAR_FEED_FAULT"})"), id, error);
}

void failFeed(std::string_view id) {
  expectResult(send(R"({"cmdId":"run","cmd":"MAIN_RUN"})"), "run");
  const auto offset = send(std::string(R"({"cmdId":")") + std::string(id) + R"(","cmd":"FEED"})");
  StaticJsonDocument<256> ack;
  readLastReply(offset, ack);
  expectText(ack, "status", "ACK");
  advance(PUSHER_EXTEND_MS);
  advance(PUSHER_DWELL_MS);
  advance(PUSHER_RETRACT_MS);
  advance(EXIT_WAIT_MS);
  expectResult(offset, id, "EXIT_TIMEOUT");
  require(!mainPulseOutput(), "Timeout must stop the main belt.");
}

void expectState(std::string_view feed, const char* fault) {
  StaticJsonDocument<2048> reply;
  readLastReply(send(std::string(R"({"cmdId":"state","cmd":"STATE?","targetCmdId":")") +
                    std::string(feed) + R"("})"), reply);
  require(reply.containsKey("fault") && reply.containsKey("activeCmdId"), "STATE must report both fields.");
  if (fault) {
    expectText(reply, "fault", fault);
  } else {
    require(reply["fault"].isNull(), "The feed fault must be cleared.");
  }
  require(reply["activeCmdId"].isNull(), "No feed may be active.");
  expectText(reply, "returnState", "ESTIMATED");
  expectText(reply, "targetCmdId", feed);
  expectText(reply, "targetStatus", "ERR");
  expectText(reply, "lotNo", "test-lot");
  require(reply["recipeId"] == 4 && reply["recipeVersion"] == 2 && reply["belt_speed_mm_s"] == 25,
          "Clearing a fault must preserve the applied recipe.");
}

}  // namespace

int main() {
  digitalWrite(EXIT_IR_PIN, HIGH);
  setup(); hostConfirmBootStop();
  Serial.enableAsyncTransmit();
  expectResult(send(R"({"cmdId":"recipe","cmd":"APPLY_RECIPE","lotNo":"test-lot","recipeId":4,"recipeVersion":2,"params":{"belt_speed_mm_s":25}})"), "recipe");
  failFeed("failed-feed-1");

  digitalWrite(EXIT_IR_PIN, LOW);
  loop();
  advance(SENSOR_FILTER_MS);
  clearFault("blocked-clear", "EXIT_BLOCKED");
  expectState("failed-feed-1", "EXIT_TIMEOUT");
  digitalWrite(EXIT_IR_PIN, HIGH);
  loop();
  advance(SENSOR_FILTER_MS);
  clearFault("blocked-clear", "EXIT_BLOCKED");

  const std::string firstId(MAX_ID_BYTES, 'a');
  clearFault(firstId);
  expectState("failed-feed-1", nullptr);
  clearFault("second-clear");

  failFeed("failed-feed-2");
  clearFault(firstId);
  expectState("failed-feed-2", "EXIT_TIMEOUT");
  expectResult(send(R"({"cmdId":"run","cmd":"MAIN_RUN"})"), "run");
  clearFault("moving-belt", "BELT_RUNNING");
  expectResult(send(R"({"cmdId":"stop","cmd":"MAIN_STOP"})"), "stop");
  clearFault("fifth-clear");
  expectState("failed-feed-2", nullptr);

  failFeed("failed-feed-3");
  clearFault(firstId);
  expectState("failed-feed-3", "EXIT_TIMEOUT");
  // The oldest entry was a cached ERR. Its ID is new again after eviction.
  clearFault("blocked-clear");
  expectState("failed-feed-3", nullptr);

  for (int round = 4; round <= 7; ++round) {
    const std::string suffix = std::to_string(round);
    const std::string feed = "failed-feed-" + suffix;
    failFeed(feed);
    clearFault("clear-after-failure-" + suffix);
    expectState(feed, nullptr);
  }
  std::cout << "CLEAR_FEED_FAULT replay, oldest-entry eviction, and seven recoveries passed.\n";
  return EXIT_SUCCESS;
}
