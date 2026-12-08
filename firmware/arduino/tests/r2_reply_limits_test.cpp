#include <cstdlib>
#include <fstream>
#include <iostream>
#include <string>
#include <string_view>
#include <vector>
#include "../R2_Feed_Serial_Test/R2_Feed_Serial_Test.ino"

namespace {
void require(bool ok, const char* message) {
  if (!ok) { std::cerr << message << '\n'; std::exit(EXIT_FAILURE); }
}
void tick(unsigned long ms = 1) { Serial.advanceTime(ms * 1000); loop(); }
void send(const std::string& wire) {
  for (char ch : wire + '\n') { Serial.receive(std::string_view(&ch, 1)); loop(); }
}
std::string request(const std::string& id, const char* cmd, const std::string& target = "") {
  StaticJsonDocument<1024> doc;
  doc["cmdId"] = id; doc["cmd"] = cmd;
  if (!target.empty()) doc["targetCmdId"] = target;
  std::string wire; serializeJson(doc, wire); return wire;
}
void last(JsonDocument& doc) {
  const auto& wire = Serial.output();
  require(!wire.empty() && wire.back() == '\n', "Missing reply terminator");
  const auto end = wire.size() - 1, prior = wire.rfind('\n', end - 1);
  const auto begin = prior == std::string::npos ? 0 : prior + 1;
  require(!deserializeJson(doc, wire.data() + begin, end - begin), "Invalid reply JSON");
}
void error(const char* reason) {
  StaticJsonDocument<2048> doc; last(doc);
  require(doc["status"] == "ERR" && doc["reason"] == reason, "Wrong error response");
}
std::string lastWire() {
  const auto& all = Serial.output();
  const auto end = all.size() - 1, prior = all.rfind('\n', end - 1);
  return all.substr(prior == std::string::npos ? 0 : prior + 1);
}
}  // namespace

int main(int argc, char** argv) {
  digitalWrite(EXIT_IR_PIN, HIGH); digitalWrite(AUX_LOAD_IR_PIN, HIGH); digitalWrite(NG_EXIT_IR_PIN, HIGH);
  setup(); hostConfirmBootStop(); Serial.enableAsyncTransmit();
  require(!clampServoStarted && clampState == ClampState::Unknown, "Startup must remain UNKNOWN without pulses");
  send(request("boot", "AUX_RUN")); error("CLAMP_NOT_OPEN");

  // Verify first CLOSE independently of the OPEN-first test in the other suite.
  send(request("first-close", "AUX_CLAMP_CLOSE"));
#ifdef R2_CLAMP_HOST_TEST
  require(hostFirstServoLeft == CLAMP_LEFT_CLOSE && hostFirstServoRight == CLAMP_RIGHT_CLOSE,
      "First CLOSE emitted the opposite target");
#endif
  for (unsigned int i = 0; i < CLAMP_COMPLETE_MS + 20; ++i) tick();
  require(clampState == ClampState::Closed, "First CLOSE completion missing");

  // Whitelist every byte, including NUL, JSON metacharacters and UTF-8 bytes.
  const std::string allowed = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._:-";
  for (unsigned int value = 0; value <= 255; ++value) {
    const std::string id(1, static_cast<char>(value));
    const bool valid = allowed.find(static_cast<char>(value)) != std::string::npos;
    send(request(id, "STATE?"));
    StaticJsonDocument<4096> doc; last(doc);
    require(valid ? doc["type"] == "STATE" && doc["cmdId"] == id : doc["status"] == "ERR",
        "Command ID whitelist mismatch");
    send(request("safe-query", "STATE?", id)); last(doc);
    require(valid ? doc["type"] == "STATE" : doc["status"] == "ERR",
        "Target ID whitelist mismatch");
  }
  send(request(std::string(MAX_ID_BYTES, 'x'), "STATE?"));
  { StaticJsonDocument<2048> doc; last(doc); require(doc["type"] == "STATE", "64-byte ID must remain supported"); }
  send(request(std::string(MAX_ID_BYTES + 1, 'x'), "STATE?")); error("INVALID_REQUEST");

  // The maximum legitimate R1 recipe (7 JSON nodes) still fits the smaller RX buffer.
  StaticJsonDocument<2048> recipe;
  recipe["cmdId"] = std::string(MAX_ID_BYTES, 'r'); recipe["cmd"] = "APPLY_RECIPE";
  recipe["lotNo"] = std::string(MAX_LOT_BYTES, 'L'); recipe["recipeId"] = 2147483647L;
  recipe["recipeVersion"] = 2147483647L; recipe["params"]["belt_speed_mm_s"] = 60;
  std::string recipeWire; serializeJson(recipe, recipeWire);
  require(recipeWire.size() < INPUT_LINE_BYTES, "Maximum recipe cannot fit");
  recipeWire.resize(INPUT_LINE_BYTES - 1, ' '); send(recipeWire);
  { StaticJsonDocument<2048> doc; last(doc);
    require(doc["status"] == "DONE" && doc["lotNo"] == std::string(MAX_LOT_BYTES, 'L'),
        "255-byte valid recipe failed"); }
  send(recipeWire + ' '); error("LINE_TOO_LONG");
  send(request("after-overflow", "STATE?"));
  { StaticJsonDocument<2048> doc; last(doc); require(doc["type"] == "STATE", "RX did not recover after overlong line"); }

  // R1 generates 32-character GUID IDs. System.Text.Json's default Unicode
  // escaping of a 48-UTF8-byte Korean lot must still fit (253 wire bytes).
  std::string unicodeWire = "{\"cmdId\":\"" + std::string(32, 'A') +
      "\",\"cmd\":\"APPLY_RECIPE\",\"lotNo\":\"";
  for (unsigned int i = 0; i < 16; ++i) unicodeWire += "\\uAC00";
  unicodeWire += "\",\"recipeId\":2147483647,\"recipeVersion\":2147483647,\"params\":{\"belt_speed_mm_s\":60}}";
  require(unicodeWire.size() == 253, "R1 Unicode recipe fixture changed");
  send(unicodeWire);
  { StaticJsonDocument<2048> doc; last(doc);
    require(doc["status"] == "DONE" && strlen(appliedLot) == MAX_LOT_BYTES,
        "R1 GUID/Unicode recipe no longer fits RX"); }

  const std::string queryId(MAX_ID_BYTES, 'q'), target(MAX_ID_BYTES, 'f');
  strcpy(feedId, target.c_str());
  strcpy(clampRecords[0].id, std::string(MAX_ID_BYTES, 'c').c_str());
  clampRecords[0].command = ClampCommand::Close;
  ngExitCount = 4294967295UL;
  appliedRecipeId = appliedRecipeVersion = 2147483647L;
  appliedSpeed = 60;
  std::size_t maximum = 0, cases = 0;
  std::vector<std::string> fixtures;
  for (unsigned int byteValue = 1; byteValue <= 255; ++byteValue) {
    // Field-by-field envelope: every non-NUL byte in a 48-byte lot, longest
    // IDs/numbers/status fields, with all clamp/feed states. This deliberately
    // includes combinations a real recipe or state machine cannot reach.
    for (const auto state : {ClampState::Unknown, ClampState::Open, ClampState::Closed,
                            ClampState::Opening, ClampState::Closing}) {
      memset(appliedLot, byteValue, MAX_LOT_BYTES); appliedLot[MAX_LOT_BYTES] = '\0';
      clampState = state; clampActive = 0; clampRecords[0].result = ClampResult::Running;
      clampStartedAt = clampLastStep = millis();
      feedPhase = FeedPhase::WaitingForExit; phaseStartedAt = millis();
      returnEstimated = true; exitPassed = false; feedFault = "FEED_CANCELED";
      replyState(queryId.c_str(), target.c_str());
      const auto wire = lastWire();
      maximum = wire.size() > maximum ? wire.size() : maximum;
      require(wire.size() <= MAX_STATE_WIRE_BYTES && wire.size() <= 1024,
          "STATE exceeded the R1 1024-byte framer limit");
      StaticJsonDocument<4096> doc; last(doc);
      require(doc.size() == 23 && doc["stop"] == 0 && doc["cmdId"] == queryId && doc["activeCmdId"] == target &&
          doc["clampActiveCmdId"] == std::string(MAX_ID_BYTES, 'c') &&
          doc["targetCmdId"] == target && doc["recipeId"] == 2147483647L &&
          doc["ngExitCount"] == 4294967295UL, "Maximum reply lost fields or values");
      if (byteValue == 1) fixtures.push_back(wire);
      ++cases;
    }
  }
  // The algebraic bound also uses the longer basis independent of state.
  // CLOSED+ESTIMATED is the longest real pair: one byte below that bound.
  require(maximum == MAX_STATE_WIRE_BYTES - 1, "Wire bound changed; recalculate the documented proof");
  if (argc > 1) {
    std::ofstream output(argv[1], std::ios::binary);
    for (const auto& fixture : fixtures) output << fixture;
    require(output.good(), "Cannot write R1 parser fixtures");
  }
  std::cout << "ID byte whitelist, RX boundary/recovery, first CLOSE, " << cases
            << " STATE envelopes passed; maximum=" << maximum << " bytes including LF; bound="
            << MAX_STATE_WIRE_BYTES << ".\n";
}
