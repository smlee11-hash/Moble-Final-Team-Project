#include <cstdlib>
#include <iostream>
#include <string>
#include <string_view>
#include "../R2_Feed_Serial_Test/R2_Feed_Serial_Test.ino"

namespace {
void require(bool ok, const char* message) {
  if (!ok) { std::cerr << message << '\n'; std::exit(EXIT_FAILURE); }
}
void tick(unsigned long ms = 1) { Serial.advanceTime(ms * 1000); loop(); }
void send(const std::string& request) {
  for (char ch : request + '\n') { Serial.receive(std::string_view(&ch, 1)); loop(); }
}
void command(const std::string& id, const char* cmd) {
  StaticJsonDocument<256> request;
  request["cmdId"] = id; request["cmd"] = cmd;
  std::string wire; serializeJson(request, wire); send(wire);
}
void query(const std::string& target = "", const std::string& id = "q") {
  StaticJsonDocument<512> request;
  request["cmdId"] = id; request["cmd"] = "STATE?";
  if (!target.empty()) request["targetCmdId"] = target;
  std::string wire; serializeJson(request, wire); send(wire);
}
void last(JsonDocument& doc) {
  const auto& wire = Serial.output();
  require(!wire.empty() && wire.back() == '\n', "Incomplete JSON reply");
  const auto end = wire.size() - 1, prior = wire.rfind('\n', end - 1);
  const auto begin = prior == std::string::npos ? 0 : prior + 1;
  require(!deserializeJson(doc, wire.data() + begin, end - begin), "Malformed reply JSON");
}
void expect(const char* field, const char* value) {
  StaticJsonDocument<2048> doc; last(doc);
  if (doc[field] != value) {
    std::cerr << "Expected " << field << '=' << value << ", last reply: ";
    serializeJson(doc, std::cerr); std::cerr << '\n'; std::exit(EXIT_FAILURE);
  }
}
void waitMove() {
  const auto started = clampStartedAt;
  for (unsigned int i = 0; i < CLAMP_COMPLETE_MS + 200 && clampActive != NO_CLAMP_COMMAND; ++i) tick();
  require(clampActive == NO_CLAMP_COMMAND, "Clamp failed to finish");
  require(millis() - started >= CLAMP_COMPLETE_MS, "Clamp reported DONE before CLAMP_COMPLETE_MS (4.5 s)");
}
void ngPass() {
  digitalWrite(NG_EXIT_IR_PIN, LOW); tick(); tick(SENSOR_FILTER_MS);
  digitalWrite(NG_EXIT_IR_PIN, HIGH); tick(); tick(SENSOR_FILTER_MS);
}
}  // namespace

int main() {
  digitalWrite(EXIT_IR_PIN, HIGH); digitalWrite(AUX_LOAD_IR_PIN, HIGH);
  digitalWrite(NG_EXIT_IR_PIN, HIGH); setup(); hostConfirmBootStop(); Serial.enableAsyncTransmit();
  query(); expect("clampState", "UNKNOWN"); expect("clampBasis", "UNKNOWN");
  require(!clampServoStarted, "Startup must not automatically move a servo");
  command("boot-run", "AUX_RUN"); expect("reason", "CLAMP_NOT_OPEN");
  command("main", "MAIN_RUN"); require(mainPulseOutput(), "Clamp interlock changed main belt");

  // Exact 64-byte safe-ASCII identifier, and live sensor/state traffic.
  std::string openId = "open-_.:"; openId.resize(MAX_ID_BYTES, 'x');
  command(openId, "AUX_CLAMP_OPEN"); expect("status", "ACK");
#ifdef R2_CLAMP_HOST_TEST
  require(hostFirstServoLeft == CLAMP_LEFT_OPEN && hostFirstServoRight == CLAMP_RIGHT_OPEN,
      "First OPEN output an opposite-direction pulse");
#endif
  const auto started = clampStartedAt;
  query(openId, std::string(MAX_ID_BYTES, 'q'));
  { StaticJsonDocument<2048> doc; last(doc);
    require(doc["clampActiveCmdId"] == openId && doc["targetStatus"] == "RUNNING" &&
        doc["clampState"] == "OPENING" && doc["clampBasis"] == "UNKNOWN" &&
        doc["activeCmdId"].isNull() && doc["cmdId"] == std::string(MAX_ID_BYTES, 'q'),
        "64-byte clamp/query IDs or active feed/clamp separation changed"); }
  command(openId, "AUX_CLAMP_OPEN"); expect("status", "ACK");
  require(clampStartedAt == started, "Duplicate restarted the 4.5-second timer");
  command(openId, "AUX_CLAMP_CLOSE"); expect("reason", "CMD_ID_CONFLICT");
  command("busy", "AUX_CLAMP_CLOSE"); expect("reason", "CLAMP_BUSY");
  ngPass();
  while (clampActive != NO_CLAMP_COMMAND) { query(openId); tick(); }
  if (clampState != ClampState::Open)
    std::cerr << "Open ended at " << millis() - started << "ms; angles " << int(clampLeftNow)
              << '/' << int(clampRightNow) << "; state " << int(clampState) << '\n';
  require(millis() - started >= CLAMP_COMPLETE_MS && millis() - started < CLAMP_COMPLETE_MS + 120, "Polling delayed clamp timing");
  require(clampState == ClampState::Open && clampLeftNow == 170 && clampRightNow == 160,
      "Opening angles changed");
  tick(); query(openId); expect("targetStatus", "DONE"); expect("clampBasis", "ESTIMATED");
  require(ngExitCount == 1 && mainPulseOutput(), "Clamp movement lost NG count or main output");
  const auto afterOpen = clampStartedAt;
  command(openId, "AUX_CLAMP_OPEN"); expect("status", "DONE");
  require(clampStartedAt == afterOpen, "Completed retry moved clamp");

  command("ng-on", "AUX_RUN"); expect("status", "DONE");
  require(auxPulseOutput(), "Open clamp did not allow NG belt");
#ifdef __AVR__
  require((TCCR0A & _BV(COM0B1)) && OCR0B == AUX_PWM, "NG PWM changed");
#endif
  query(); require(auxPulseOutput(), "STATE disabled NG PWM");
  command("reject-close", "AUX_CLAMP_CLOSE"); expect("reason", "BELT_RUNNING");
  require(clampState == ClampState::Open && auxPulseOutput(), "Rejected close changed outputs");
  command("ng-off", "AUX_STOP");
  command("reject-close", "AUX_CLAMP_CLOSE"); expect("reason", "BELT_RUNNING");
  require(clampState == ClampState::Open, "Rejected command retry executed later");

  command("close-1", "AUX_CLAMP_CLOSE");
  for (unsigned int i = 0; i < 180; ++i) tick();
  send(R"({"cmdId":"bad-stop","cmd":"AUX_CLAMP_STOP","extra":true})");
  expect("reason", "INVALID_REQUEST");
  require(clampActive != NO_CLAMP_COMMAND, "Malformed STOP interrupted movement");
  command("stop-1", "AUX_CLAMP_STOP"); expect("clampState", "UNKNOWN");
  require(!auxPulseOutput() && mainPulseOutput(), "Clamp STOP motor scope changed");
  const auto heldLeft = clampLeftNow, heldRight = clampRightNow;
  for (unsigned int i = 0; i < 200; ++i) tick();
  require(clampLeftNow == heldLeft && clampRightNow == heldRight, "STOP failed to hold last angles");
  query("close-1"); expect("targetStatus", "ERR");
  command("close-1", "AUX_CLAMP_CLOSE"); expect("reason", "CLAMP_STOPPED");
  command("stop-1", "AUX_CLAMP_STOP"); expect("status", "DONE");
  command("held-run", "AUX_RUN"); expect("reason", "CLAMP_NOT_OPEN");
  command("recovery", "AUX_CLAMP_OPEN"); waitMove();
  command("stop-1", "AUX_CLAMP_STOP"); expect("clampState", "UNKNOWN");
  require(clampState == ClampState::Open, "Cached STOP retry performed another stop");
  query(); expect("clampState", "OPEN");
  command("close-2", "AUX_CLAMP_CLOSE"); waitMove();
  require(clampLeftNow == 68 && clampRightNow == 58, "Closing angles changed");
  query("close-2"); expect("clampState", "CLOSED"); expect("targetStatus", "DONE");
  command("closed-run", "AUX_RUN"); expect("reason", "CLAMP_NOT_OPEN");

  command(std::string(MAX_ID_BYTES + 1, 'z'), "AUX_CLAMP_OPEN"); expect("reason", "INVALID_REQUEST");
  require(clampState == ClampState::Closed, "Overlong ID moved clamp");
  query(openId); expect("targetStatus", "UNKNOWN");  // Explicit replay retention boundary.

  // Feed and clamp proceed together while the largest STATE is transmitted.
  command("main-off", "MAIN_STOP");
  send(R"({"cmdId":"recipe","cmd":"APPLY_RECIPE","lotNo":"lot-\"\\\n\t\u0001","recipeId":2147483647,"recipeVersion":2,"params":{"belt_speed_mm_s":32}})");
  expect("status", "DONE");
  command("main-feed", "MAIN_RUN");
  const std::string feed(MAX_ID_BYTES, 'f');
  command(feed, "FEED"); expect("status", "ACK");
  command("concurrent-open", "AUX_CLAMP_OPEN");
  digitalWrite(EXIT_IR_PIN, LOW); tick(); tick(SENSOR_FILTER_MS);
  digitalWrite(EXIT_IR_PIN, HIGH); tick(); tick(SENSOR_FILTER_MS);
  query(feed, std::string(MAX_ID_BYTES, 'q'));
  { StaticJsonDocument<4096> doc; last(doc);
    require(doc.size() == 23 && doc["stop"] == 0 && doc["activeCmdId"] == feed && doc["clampActiveCmdId"] == "concurrent-open" &&
        doc["targetStatus"] == "RUNNING" && doc["recipeId"] == 2147483647L &&
        doc["lotNo"] == "lot-\"\\\n\t\x01", "Largest STATE snapshot or escaped recipe string changed"); }
  const auto feedStarted = phaseStartedAt;
  while (feedRunning()) { query(feed, std::string(MAX_ID_BYTES, 'q')); tick(); }
  require(millis() - feedStarted < PUSHER_EXTEND_MS + PUSHER_DWELL_MS + PUSHER_RETRACT_MS + 150 &&
      returnEstimated && !feedFault && exitPassed, "Expanded STATE or clamp delayed original FEED");
  query(feed); expect("targetStatus", "DONE");
  command(feed, "AUX_CLAMP_OPEN"); expect("reason", "CMD_ID_CONFLICT");
  command("concurrent-open", "FEED"); expect("reason", "CMD_ID_CONFLICT");
  command("concurrent-open", "AUX_CLAMP_OPEN"); expect("status", "DONE");

  // A stalled main loop must not claim position reached when 4.5 seconds expire.
  command("stalled-close", "AUX_CLAMP_CLOSE"); tick(CLAMP_COMPLETE_MS + 1);
  expect("reason", "CLAMP_TIMEOUT"); query("stalled-close");
  expect("clampState", "UNKNOWN"); expect("targetStatus", "ERR");
  command("timeout-run", "AUX_RUN"); expect("reason", "CLAMP_NOT_OPEN");
  command("main-final", "MAIN_STOP");
  require(ngExitCount == 1, "Clamp activity reset NG counter");

  const auto& all = Serial.output(); std::size_t offset = 0, replies = 0;
  while (offset < all.size()) {
    const auto end = all.find('\n', offset); require(end != std::string::npos, "Truncated output");
    StaticJsonDocument<4096> doc;
    require(!deserializeJson(doc, all.data() + offset, end - offset) &&
        (doc.containsKey("cmdId") || (doc["type"] == "STOP_BUTTON" && doc["stopLocked"].is<bool>())),
        "Interleaved or invalid JSON under UART backpressure");
    offset = end + 1; ++replies;
  }
  std::cout << "H-013 USB commands, 64-byte IDs/escaping, 3s timing, STOP/replay, cache, "
               "NG interlocks, sensors, concurrent FEED and STATE passed (" << replies << " replies).\n";
}
