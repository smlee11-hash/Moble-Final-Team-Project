#pragma once
#include <fstream>

// Included by the existing NG USB suite, so CI exercises the same production .ino.
namespace r2_manual_cases {
void check(bool ok, const char* reason) {
  if (!ok) { std::cerr << "Manual USB: " << reason << '\n'; std::exit(EXIT_FAILURE); }
}
void tick(unsigned long ms = 1) { Serial.advanceTime(ms * 1000); loop(); }
void send(const std::string& wire) {
  for (char ch : wire + '\n') { Serial.receive(std::string_view(&ch, 1)); loop(); }
  loop();
}
void command(const std::string& id, const char* cmd) {
  send("{\"cmdId\":\"" + id + "\",\"cmd\":\"" + cmd + "\"}");
}
StaticJsonDocument<2048> reply(const std::string& id) {
  const auto& wire = Serial.output();
  StaticJsonDocument<2048> result;
  size_t begin = 0; bool found = false;
  while (begin < wire.size()) {
    const auto end = wire.find('\n', begin);
    check(end != std::string::npos, "truncated JSON");
    StaticJsonDocument<2048> doc;
    check(!deserializeJson(doc, wire.data() + begin, end - begin), "malformed JSON");
    if (doc["cmdId"] == id) { result.set(doc); found = true; }
    begin = end + 1;
  }
  check(found, "missing response"); return result;
}
void expect(const std::string& id, const char* status, const char* reason = nullptr) {
  const auto doc = reply(id);
  if (doc["status"] != status || (reason && doc["reason"] != reason)) {
    std::cerr << id << ": "; serializeJson(doc, std::cerr); std::cerr << '\n';
    check(false, "unexpected response");
  }
}
void fixture(bool clearMarker = true) {
  stopMain(); stopAux(); stopPusher();
  feedPhase = FeedPhase::Idle; feedId[0] = '\0';
  feedResultPending = false; feedError = feedFault = nullptr;
  recoverPusherActive = recoverPusherPending = NO_RECOVER_PUSHER;
  recoverPusherResults[0] = {}; nextRecoverPusherResult = 0;
  hostMarkerWriteFails = hostReceiptWriteFails = false;
  hostReceiptWriteDelayUs = 0;
  if (clearMarker) hostRecoverMarker = RECOVER_MARKER_CLEAR;
  appliedLot[0] = '\0'; appliedRecipeId = appliedRecipeVersion = appliedSpeed = 0;
  digitalWrite(EXIT_IR_PIN, HIGH); digitalWrite(AUX_LOAD_IR_PIN, HIGH);
  digitalWrite(NG_EXIT_IR_PIN, HIGH); digitalWrite(STOP_BUTTON_PIN, LOW);
  setup(); hostConfirmBootStop(); Serial.enableAsyncTransmit();
}
void until(unsigned long elapsed) {
  for (unsigned long i = 0; recoveringPusher() && millis() - recoverPusherStartedAt < elapsed && i < 3000; ++i)
    tick();
}
void speed(const std::string& id, const std::string& value) {
  send("{\"cmdId\":\"" + id + "\",\"cmd\":\"MAIN_SET_SPEED\",\"params\":{\"belt_speed_mm_s\":" + value + "}}");
}
void query(const std::string& id, const std::string& target = "") {
  send("{\"cmdId\":\"" + id + "\",\"cmd\":\"STATE?\"" +
      (target.empty() ? "" : ",\"targetCmdId\":\"" + target + "\"") + "}");
}
void donePosition(const std::string& id, bool extended) {
  const auto doc = reply(id);
  check(doc["status"] == "DONE" && doc["pusherOutput"] == false &&
      doc["pusherPosition"] == (extended ? "EXTENDED" : "RETRACTED") &&
      doc["positionBasis"] == "ESTIMATED", "R1 position completion fields");
  check(!pusherOutput() && !mainPulseOutput() && !auxPulseOutput() &&
      !feedRunning() && !recoveringPusher() && returnEstimated != extended && !feedFault,
      "R1 fresh stopped/return state");
}
void run() {
  fixture();
  const std::string extendId(MAX_ID_BYTES, 'E');
  command(extendId, "PUSHER_EXTEND"); expect(extendId, "ACK");
  const auto started = recoverPusherStartedAt;
  check(digitalRead(ACT_IN2_PIN) == HIGH && digitalRead(ACT_IN1_PIN) == LOW &&
      !returnEstimated && recoverMarkerSet(), "extend direction/reset marker");
  command(extendId, "PUSHER_EXTEND"); expect(extendId, "ACK");
  check(recoverPusherStartedAt == started, "retry restarted motion");
  command(extendId, "PUSHER_RETRACT"); expect(extendId, "ERR", "CMD_ID_CONFLICT");
  command("manual-busy", "PUSHER_RETRACT"); expect("manual-busy", "ERR", "RECOVER_ACTIVE");
  command("manual-feed", "FEED"); expect("manual-feed", "ERR", "RECOVER_ACTIVE");
  command("manual-run", "MAIN_RUN"); expect("manual-run", "ERR", "RECOVER_ACTIVE");
  command("manual-clamp", "AUX_CLAMP_OPEN"); expect("manual-clamp", "ERR", "CLAMP_BUSY");
  speed("manual-speed-busy", "25"); expect("manual-speed-busy", "ERR", "RECOVER_ACTIVE");
  query("manual-running", extendId);
  { const auto doc = reply("manual-running");
    check(doc["activeCmdId"] == extendId && doc["targetStatus"] == "RUNNING" &&
        doc["pusherOutput"] == true && doc["returnState"] == "UNKNOWN", "active manual STATE"); }
  until(PUSHER_EXTEND_MS - 1); check(recoveringPusher(), "extend completed before 2250ms");
  until(PUSHER_EXTEND_MS); donePosition(extendId, true);
  query("manual-done", extendId);
  check(reply("manual-done")["targetStatus"] == "DONE", "manual result query");
  command(extendId, "PUSHER_EXTEND"); donePosition(extendId, true);
  check(recoverPusherStartedAt == started, "completed retry moved pusher");
  command(extendId, "MAIN_RUN"); expect(extendId, "ERR", "CMD_ID_CONFLICT");
  check(!mainPulseOutput(), "another command reused the manual motion ID");
  command("extend-twice", "PUSHER_EXTEND"); expect("extend-twice", "ERR", "NOT_READY");
  speed("extended-speed", "25"); expect("extended-speed", "ERR", "NOT_READY");
  command("manual-return", "PUSHER_RETRACT"); expect("manual-return", "ACK");
  check(digitalRead(ACT_IN1_PIN) == HIGH && digitalRead(ACT_IN2_PIN) == LOW, "retract direction");
  until(PUSHER_RETRACT_MS - 1); check(recoveringPusher(), "retract completed before 2450ms");
  until(PUSHER_RETRACT_MS); donePosition("manual-return", false);
  query("manual-returned"); check(reply("manual-returned")["returnState"] == "ESTIMATED", "fresh retracted STATE");
  command("manual-return", "RECOVER_PUSHER"); expect("manual-return", "ERR", "CMD_ID_CONFLICT");

  for (const char* stop : {"MAIN_STOP", "AUX_STOP", "SOFTWARE_STOP"}) {
    fixture(); command("interrupted", "PUSHER_EXTEND"); tick(20);
    command("stop-manual", stop);
    expect("interrupted", "ERR", std::string(stop) == "SOFTWARE_STOP" ? "STOP_LOCKED" : "RECOVER_CANCELED");
    check(!pusherOutput() && !returnEstimated && recoverMarkerSet(), "stop must retain UNKNOWN/reset marker");
    const auto timer = recoverPusherStartedAt;
    command("interrupted", "PUSHER_EXTEND");
    check(!pusherOutput() && recoverPusherStartedAt == timer, "stopped retry restarted motion");
  }
  fixture(); command("pin-stop", "PUSHER_RETRACT");
  digitalWrite(STOP_BUTTON_PIN, HIGH); cutStopOutputs(); stopTrip = true; tick();
  expect("pin-stop", "ERR", "STOP_LOCKED");
  check(softwareStopLocked && !returnEstimated, "button stop failed");
  digitalWrite(STOP_BUTTON_PIN, LOW); tick(); tick(STOP_RELEASE_STABLE_MS + 1);
  check(softwareStopLocked && !pusherOutput(), "button release restarted motion");

  fixture(); digitalWrite(EXIT_IR_PIN, LOW);
  command("blocked-start", "PUSHER_EXTEND"); expect("blocked-start", "ERR", "EXIT_BLOCKED");
  fixture(); command("blocked-moving", "PUSHER_EXTEND"); digitalWrite(EXIT_IR_PIN, LOW); tick();
  expect("blocked-moving", "ERR", "EXIT_BLOCKED");
  fixture(); command("busy-clamp", "AUX_CLAMP_OPEN");
  command("clamp-moving", "PUSHER_EXTEND"); expect("clamp-moving", "ERR", "CLAMP_BUSY");
  fixture(); feedFault = R2_TEXT("FEED_CANCELED");
  command("faulted-manual", "PUSHER_RETRACT"); expect("faulted-manual", "ERR", "NOT_READY");
  fixture(); hostMarkerWriteFails = true;
  command("marker-fail", "PUSHER_EXTEND"); expect("marker-fail", "ERR", "MARKER_WRITE_FAILED");
  check(!pusherOutput(), "unverified marker allowed motion");
  fixture(); command("reset-manual", "PUSHER_EXTEND"); tick(100);
  fixture(false); check(!returnEstimated && !pusherOutput(), "reset falsely restored return estimate");
  command("after-reset-extend", "PUSHER_EXTEND"); expect("after-reset-extend", "ERR", "NOT_READY");
  command("after-reset-return", "PUSHER_RETRACT"); until(PUSHER_RETRACT_MS);
  donePosition("after-reset-return", false);
  fixture(); command("marker-clear-fail", "PUSHER_RETRACT"); hostMarkerWriteFails = true;
  until(PUSHER_RETRACT_MS); expect("marker-clear-fail", "ERR", "MARKER_WRITE_FAILED");
  check(!returnEstimated, "failed marker clear reported a confirmed return");

  fixture();
  for (const auto value : {"9", "61", "-1"}) {
    speed(std::string("range-") + value, value);
    expect(std::string("range-") + value, "ERR", "SPEED_OUT_OF_RANGE");
  }
  for (const auto value : {"true", "null", "\"25\"", "{}", "25.5", "25.0"}) {
    speed("invalid-speed", value); expect("invalid-speed", "ERR", "INVALID_REQUEST");
  }
  send(R"({"cmdId":"extra-speed","cmd":"MAIN_SET_SPEED","params":{"belt_speed_mm_s":25,"extra":1}})");
  expect("extra-speed", "ERR", "INVALID_REQUEST");
  for (const auto value : {"10", "25", "60"}) {
    const std::string id = std::string("speed-") + value;
    speed(id, value); expect(id, "DONE");
    const auto doc = reply(id);
    check(doc["belt"] == "MAIN" && doc["pulseOutput"] == false &&
        doc["belt_speed_mm_s"] == std::stoi(value) && OCR1A == speedToCompare(std::stof(value)),
        "R1 speed completion fields/timer");
    query("speed-state"); check(reply("speed-state")["belt_speed_mm_s"] == std::stoi(value),
        "manual speed missing from STATE without a recipe");
  }
  speed("speed-60", "25"); expect("speed-60", "ERR", "CMD_ID_CONFLICT");
  command("speed-60", "PUSHER_EXTEND"); expect("speed-60", "ERR", "CMD_ID_CONFLICT");
  command("running-main", "MAIN_RUN"); const auto compare = OCR1A;
  speed("moving-speed", "25"); expect("moving-speed", "ERR", "BELT_RUNNING");
  check(mainPulseOutput() && OCR1A == compare, "rejected speed changed moving belt");
  command("stop-main", "MAIN_STOP");
  send(R"({"cmdId":"auto-recipe","cmd":"APPLY_RECIPE","lotNo":"manual-test","recipeId":1,"recipeVersion":2,"params":{"belt_speed_mm_s":32}})");
  expect("auto-recipe", "DONE");
  speed("speed-60", "60"); expect("speed-60", "DONE");
  check(appliedSpeed == 32 && OCR1A == speedToCompare(32), "old speed replay overwrote restored recipe");
  query("restored-speed"); check(reply("restored-speed")["belt_speed_mm_s"] == 32, "automatic recipe restore missing");
  hostReceiptWriteFails = true;
  speed("receipt-fail", "25"); expect("receipt-fail", "ERR", "MARKER_WRITE_FAILED");
  check(appliedSpeed == 32 && OCR1A == speedToCompare(32), "failed receipt changed speed");
  hostReceiptWriteFails = false;
  command("locked-speed-stop", "SOFTWARE_STOP");
  speed("locked-speed", "25"); expect("locked-speed", "ERR", "STOP_LOCKED");
  command("locked-push", "PUSHER_EXTEND"); expect("locked-push", "ERR", "STOP_LOCKED");

  if (const char* file = std::getenv("R2_MANUAL_FIXTURES")) {
    std::ofstream output(file, std::ios::binary); output << Serial.output();
    check(output.good(), "failed to save R1 parser fixtures");
  }
  std::cout << "Manual USB: timed single-direction motion, R1 fields, replay, interlocks, stops/reset, "
               "EEPROM failures, speed bounds/cache/STATE and recipe restore passed.\n";
}
}  // namespace r2_manual_cases
