#include <cstdlib>
#include <iostream>
#include <string>
#include <string_view>
#include <vector>
#include "../R2_Feed_Serial_Test/R2_Feed_Serial_Test.ino"

namespace {
std::string testSession;
void require(bool ok, const char* message) {
  if (!ok) { std::cerr << message << '\n'; std::exit(EXIT_FAILURE); }
}
void tick(unsigned long ms = 1) { Serial.advanceTime(ms * 1000); loop(); }
void send(const std::string& text) {
  for (char c : text + '\n') { Serial.receive(std::string_view(&c, 1)); loop(); }
}
void command(const char* id, const char* cmd) {
  send(std::string("{\"cmdId\":\"") + id + "\",\"cmd\":\"" + cmd + "\"}");
}
void reset(const char* id, const std::string& token) {
  send(std::string("{\"cmdId\":\"") + id + "\",\"cmd\":\"SOFTWARE_STOP_RESET\",\"stopToken\":\"" + token + "\"}");
}
void display(const char* id, long seq, const char* state, const std::string& session = testSession) {
  send(std::string("{\"cmdId\":\"") + id + "\",\"cmd\":\"LCD_DISPLAY\",\"displaySeq\":" +
      std::to_string(seq) + ",\"state\":\"" + state + "\",\"lcdSessionId\":\"" + session + "\"}");
}
std::vector<std::string> wires() {
  std::vector<std::string> lines;
  const std::string& all = Serial.output();
  size_t pos = 0;
  while (pos < all.size()) {
    auto end = all.find('\n', pos); require(end != std::string::npos, "Truncated JSON line");
    lines.push_back(all.substr(pos, end - pos)); pos = end + 1;
  }
  return lines;
}
void expect(const char* id, const char* status, const char* reason = nullptr) {
  auto lines = wires();
  for (auto it = lines.rbegin(); it != lines.rend(); ++it) {
    StaticJsonDocument<2048> doc;
    require(!deserializeJson(doc, *it), "Interleaved or malformed reply JSON");
    if (doc["cmdId"] != id) continue;
    if (doc["status"] != status) {
      std::cerr << id << " expected " << status << ": "; serializeJson(doc, std::cerr); std::cerr << '\n';
      require(false, "Unexpected command status");
    }
    if (reason) require(doc["reason"] == reason, "Unexpected refusal reason");
    return;
  }
  require(false, "Missing command response");
}
void settleLcd() { for (int i = 0; i < 120; ++i) tick(); }
std::string issueSession(const char* id) {
  command(id, "LCD_SESSION?");
  StaticJsonDocument<512> doc;
  require(!deserializeJson(doc, wires().back()), "Invalid LCD session reply");
  require(doc["type"] == "LCD_SESSION" && doc["cmdId"] == id, "Missing session query response");
  return doc["lcdSessionId"].as<std::string>();
}
void pressDuringLcd() {
  digitalWrite(STOP_BUTTON_PIN, HIGH);
  // Models the pin-change interrupt while foreground code is inside I2C.
  cutStopOutputs(); stopTrip = true;
  require(!mainPulseOutput() && !auxPulseOutput() &&
      digitalRead(ACT_IN1_PIN) == LOW && digitalRead(ACT_IN2_PIN) == LOW,
      "Interrupt did not cut motor outputs before LCD returned");
}
}

int main() {
  digitalWrite(EXIT_IR_PIN, HIGH); digitalWrite(AUX_LOAD_IR_PIN, HIGH);
  digitalWrite(NG_EXIT_IR_PIN, HIGH); digitalWrite(STOP_BUTTON_PIN, LOW);
  setup(); Serial.enableAsyncTransmit(); tick();
  require(softwareStopLocked && !mainPulseOutput() && !clampServoStarted, "Boot must be locked and motionless");
  std::string bootToken = stopToken;
  command("boot-run", "MAIN_RUN"); expect("boot-run", "ERR", "STOP_LOCKED");
  command("details", "SOFTWARE_STOP_STATE?");
  require(wires().back().find("STOP_STATE") != std::string::npos, "20-byte stop query rejected");
  reset("boot-reset", bootToken); expect("boot-reset", "DONE");
  require(!softwareStopLocked && !mainPulseOutput(), "Reset moved a motor");

  command("main-on", "MAIN_RUN"); require(mainPulseOutput(), "Normal run blocked after approval");
  digitalWrite(STOP_BUTTON_PIN, HIGH); tick();
  require(softwareStopLocked && !mainPulseOutput(), "Button did not stop main belt");
  std::string pressedToken = stopToken;
  reset("pressed-reset", pressedToken); expect("pressed-reset", "ERR", "STOP_BUTTON_PRESSED");
  // Contact bounce and repeated IRQ flags belong to the same physical press.
  for (int i = 0; i < 8; ++i) {
    digitalWrite(STOP_BUTTON_PIN, LOW); tick();
    digitalWrite(STOP_BUTTON_PIN, HIGH); cutStopOutputs(); stopTrip = true; tick();
    require(pressedToken == stopToken, "Contact bounce minted another stop token");
    require(softwareStopLocked && !mainPulseOutput(), "Bounce released output lock");
  }
  digitalWrite(STOP_BUTTON_PIN, LOW); tick();
  reset("bouncing-reset", pressedToken); expect("bouncing-reset", "ERR", "STOP_BUTTON_PRESSED");
  digitalWrite(STOP_BUTTON_PIN, HIGH); stopTrip = true; tick();
  digitalWrite(STOP_BUTTON_PIN, LOW); tick();
  tick(49); require(stopPressed, "Release accepted before 50ms of stable LOW");
  tick(); require(!stopPressed, "Stable release not reported");
  require(pressedToken == stopToken, "Release bounce changed the stop token");
  require(softwareStopLocked, "Releasing button automatically unlocked");
  reset("stale-reset", bootToken); expect("stale-reset", "ERR", "STOP_TOKEN_MISMATCH");
  reset("valid-reset", pressedToken); expect("valid-reset", "DONE");
  reset("duplicate-reset", pressedToken); expect("duplicate-reset", "DONE");
  require(!mainPulseOutput(), "Repeated RESET restarted motor");

  // A short IRQ pulse is still a stop, even if LOW is read by foreground code.
  cutStopOutputs(); stopTrip = true; tick();
  require(stopPressed && softwareStopLocked && pressedToken != stopToken,
      "Short IRQ pulse failed to create the next stop episode");
  const std::string pulseToken = stopToken;
  tick(); tick(50);
  require(!stopPressed && pulseToken == stopToken, "Short pulse did not settle as one episode");
  reset("prior-press-reset", pressedToken); expect("prior-press-reset", "ERR", "STOP_TOKEN_MISMATCH");
  reset("pulse-reset", pulseToken); expect("pulse-reset", "DONE");

  command("remote-stop", "SOFTWARE_STOP"); expect("remote-stop", "DONE");
  std::string remoteToken = stopToken;
  command("remote-stop", "SOFTWARE_STOP"); require(remoteToken == stopToken, "Repeated STOP changed episode");
  for (auto cmd : {"MAIN_RUN", "AUX_RUN", "FEED", "RECOVER_PUSHER", "CLEAR_FEED_FAULT", "AUX_CLAMP_OPEN", "AUX_CLAMP_CLOSE"}) {
    command(cmd, cmd); expect(cmd, "ERR", "STOP_LOCKED");
  }
  command("stop-ok", "AUX_STOP"); expect("stop-ok", "DONE");
  reset("remote-reset", remoteToken); expect("remote-reset", "DONE");

  // Stop during active feed + clamp, including a full UART transmit buffer.
  send("{\"cmdId\":\"recipe\",\"cmd\":\"APPLY_RECIPE\",\"lotNo\":\"STOP-TEST\",\"recipeId\":1,\"recipeVersion\":1,\"params\":{\"belt_speed_mm_s\":25}}");
  command("feed-main", "MAIN_RUN"); command("feed-active", "FEED");
  command("clamp-active", "AUX_CLAMP_OPEN");
  require(feedRunning() && clampActive != NO_CLAMP_COMMAND, "Motion fixture did not start");
  Serial.fillTransmitBuffer(); digitalWrite(STOP_BUTTON_PIN, HIGH);
  replyState("stop-while-tx", nullptr); tick();
  require(!feedRunning() && clampActive == NO_CLAMP_COMMAND && !pusherOutput() && !mainPulseOutput(), "UART blocked output stop");
  require(clampState == ClampState::Unknown && !returnEstimated, "Interrupted position reported confirmed");
  digitalWrite(STOP_BUTTON_PIN, LOW); tick(); tick(50); reset("after-feed", stopToken);
  expect("after-feed", "DONE");

  // LCD init/current receipts are separate; old CLEAR must never redraw.
  testSession = issueSession("lcd-session-a");
  send("{\"cmdId\":\"legacy-lcd\",\"cmd\":\"LCD_DISPLAY\",\"displaySeq\":0,\"state\":\"CLEAR\"}");
  expect("legacy-lcd", "ERR", "INVALID_REQUEST");
  display("lcd-init", 0, "CLEAR"); settleLcd(); expect("lcd-init", "DONE");
  display("lcd-ng", 1, "NG"); settleLcd(); expect("lcd-ng", "DONE");
  require(hostLcdWrites == 80 && hostLcdGlyphLoads == 8 && hostLcdCells[0][7] == ' ' &&
      hostLcdCells[1][7] == 6 && hostLcdCells[2][11] == 5 &&
      hostLcdCells[3][11] == ' ' && hostLcdGlyphs[3][3] == 0 && hostLcdGlyphs[5][0] == 31,
      "NG was not centered with rounded two-row glyphs");
  const auto cleared = hostLcdClears, written = hostLcdWrites;
  display("lcd-ng", 1, "NG"); expect("lcd-ng", "DONE");
  display("lcd-init", 0, "CLEAR"); expect("lcd-init", "DONE");
  require(hostLcdClears == cleared && hostLcdWrites == written, "Duplicate display or init redrew LCD");
  display("lcd-stale", 0, "CLEAR"); expect("lcd-stale", "ERR", "LCD_SESSION_UNCONFIRMED");
  display("lcd-same-seq", 1, "OK"); expect("lcd-same-seq", "ERR", "INVALID_REQUEST");
  display("lcd-ng", 1, "OK"); expect("lcd-ng", "ERR", "CMD_ID_CONFLICT");
  command("lcd-ng", "MAIN_RUN"); expect("lcd-ng", "ERR", "CMD_ID_CONFLICT");
  display("lcd-unknown", 2, "UNKNOWN"); settleLcd(); expect("lcd-unknown", "DONE");
  require(hostLcdGlyphLoads == 16 && hostLcdGlyphs[4][0] == 19 && hostLcdGlyphs[7][4] == 10 &&
      hostLcdCells[0][3] == ' ' && hostLcdCells[1][3] == 0 && hostLcdCells[1][7] == 5 &&
      hostLcdCells[2][7] == 6 && hostLcdCells[1][13] == 0 && hostLcdCells[2][13] == 7 &&
      hostLcdCells[1][15] == 3 && hostLcdCells[2][15] == 4 &&
      hostLcdCells[1][16] == ' ' && hostLcdCells[3][15] == ' ',
      "UNKNOWN did not use uniform centered capitals with complete N/K/W shapes");

  // USB reconnect without reboot: issuance does not change the active display.
  const std::string oldSession = testSession;
  const auto visibleClears = hostLcdClears, visibleWrites = hostLcdWrites;
  const std::string pendingSession = issueSession("lcd-session-b");
  require(hostLcdClears == visibleClears && hostLcdWrites == visibleWrites && lcdVisible,
      "Session issuance changed the screen");
  display("pending-display", 1, "NG", pendingSession);
  expect("pending-display", "ERR", "LCD_SESSION_UNCONFIRMED");
  display("pending-init", 0, "CLEAR", pendingSession);
  testSession = issueSession("lcd-session-c");
  expect("pending-init", "ERR", "LCD_SUPERSEDED");
  display("superseded-init", 0, "CLEAR", pendingSession);
  expect("superseded-init", "ERR", "LCD_SESSION_UNCONFIRMED");
  display("reconnect-init", 0, "CLEAR"); settleLcd(); expect("reconnect-init", "DONE");
  command("reconnect-query", "STATE?");
  display("reconnect-ng", 1, "NG"); settleLcd(); expect("reconnect-ng", "DONE");
  const auto reconnectedClears = hostLcdClears, reconnectedWrites = hostLcdWrites;
  display("reconnect-init", 0, "CLEAR"); expect("reconnect-init", "DONE");
  display("lcd-init", 0, "CLEAR", oldSession); expect("lcd-init", "ERR", "LCD_SESSION_UNCONFIRMED");
  display("old-result", 999, "OK", oldSession); expect("old-result", "ERR", "LCD_SESSION_UNCONFIRMED");
  require(hostLcdClears == reconnectedClears && hostLcdWrites == reconnectedWrites && lcdVisible,
      "Old session or initialization replay changed NG display");
  display("reconnect-ng", 1, "OK"); expect("reconnect-ng", "ERR", "CMD_ID_CONFLICT");
  display("dedicated-ok", 2, "OK"); settleLcd(); expect("dedicated-ok", "DONE");
  require(hostLcdCells[1][10] == 0 && hostLcdCells[1][11] == 1 &&
      hostLcdCells[2][10] == 6 && hostLcdCells[2][11] == 7 &&
      hostLcdGlyphs[1][4] == 16 && hostLcdGlyphs[7][3] == 16,
      "OK K used an unrelated ROM or shared glyph fragment");
  display("bad-session", 2, "NG", std::string(33, 'x')); expect("bad-session", "ERR", "INVALID_REQUEST");
  display("bad-session-char", 2, "NG", "lcd_bad"); expect("bad-session-char", "ERR", "INVALID_REQUEST");
  display("negative-sequence", -1, "NG"); expect("negative-sequence", "ERR", "INVALID_REQUEST");
  for (const char* invalid : {"lcd-0-1", "lcd-0001-1", "lcd-4294967296-1", "lcd-1-65537", "lcd-1-3-1"}) {
    display("unissued-session", 2, "NG", invalid);
    expect("unissued-session", "ERR", "LCD_SESSION_UNCONFIRMED");
  }
  command("query-heartbeat", "STATE?");
  tick(6999 - (millis() - lcdLastQueryAt)); require(lcdVisible, "LCD expired before seven seconds");
  tick(1); require(!lcdVisible, "LCD did not clear after query expiry");

  // Simulate the motor-cut IRQ while inside an LCD operation.
  command("io-heartbeat", "STATE?");
  command("io-main", "MAIN_RUN"); require(mainPulseOutput(), "LCD test main fixture did not run");
  hostLcdIoHook = pressDuringLcd;
  display("lcd-interrupted", 3, "OK"); settleLcd();
  hostLcdIoHook = nullptr;
  require(softwareStopLocked && !mainPulseOutput(), "LCD prevented stop lock");
  expect("lcd-interrupted", "ERR", "STOP_LOCKED");
  digitalWrite(STOP_BUTTON_PIN, LOW); tick(); tick(50); reset("after-io", stopToken);
  hostLcdIoFails = true;
  display("lcd-error", 4, "NG"); settleLcd(); expect("lcd-error", "ERR", "LCD_IO_ERROR");
  hostLcdIoFails = false;
  command("io-error-stop", "SOFTWARE_STOP"); expect("io-error-stop", "DONE");
  reset("receipt-reset", stopToken);
  // EEPROM writes must not turn a 2.25-second extension into a full-ID delay.
  command("receipt-main", "MAIN_RUN");
  returnEstimated = true; feedFault = nullptr;
  command("receipt-feed", "FEED"); require(feedRunning(), "Receipt timing fixture did not start");
  const auto receiptFeedStarted = phaseStartedAt;
  tick(PUSHER_EXTEND_MS - 50);
  hostReceiptWriteDelayUs = 3400;
  const std::string longReceiptId(64, 'e');
  send("{\"cmdId\":\"" + longReceiptId + "\",\"cmd\":\"CLEAR_FEED_FAULT\"}");
  require(feedPhase != FeedPhase::Extending &&
      arduino_mock::fellAtMillis[ACT_IN2_PIN] - receiptFeedStarted >= PUSHER_EXTEND_MS &&
      arduino_mock::fellAtMillis[ACT_IN2_PIN] - receiptFeedStarted < PUSHER_EXTEND_MS + 10,
      "EEPROM receipt writing delayed the pusher extension deadline");
  expect(longReceiptId.c_str(), "ERR", "FEED_ACTIVE");
  hostReceiptWriteDelayUs = 0;
  command("receipt-feed-stop", "MAIN_STOP");
  hostReceiptWriteFails = true;
  command("new-receipt-write-fails", "CLEAR_FEED_FAULT");
  expect("new-receipt-write-fails", "ERR", "MARKER_WRITE_FAILED");
  hostReceiptWriteFails = false;

  // Maximum fields fit the existing line limit; failed init cannot activate.
  const std::string maxId(64, 'm');
  const std::string maxSession(32, 's');
  const std::string maxWire = "{\"cmdId\":\"" + maxId + "\",\"cmd\":\"LCD_DISPLAY\",\"lcdSessionId\":\"" +
      maxSession + "\",\"displaySeq\":2147483647,\"state\":\"UNKNOWN\"}";
  require(maxWire.size() + 1 == 189 && maxWire.size() < INPUT_LINE_BYTES, "LCD maximum request exceeded RX limit");
  send(maxWire); expect(maxId.c_str(), "ERR", "LCD_SESSION_UNCONFIRMED");
  command("max-sequence-query", "STATE?");
  display("max-sequence", 2147483647L, "CLEAR"); settleLcd(); expect("max-sequence", "DONE");
  const auto activeBeforeFailure = lcdActiveSession;
  testSession = issueSession("failing-init-session");
  hostReceiptWriteFails = true;
  display("failing-init", 0, "CLEAR"); settleLcd(); expect("failing-init", "ERR", "LCD_IO_ERROR");
  require(lcdActiveSession == activeBeforeFailure, "Failed init activated a new session");
  hostReceiptWriteFails = false;
  testSession = issueSession("restart-session");
  display("restart-init", 0, "CLEAR"); settleLcd(); expect("restart-init", "DONE");

  // Reboot changes token and remains locked; interrupted EEPROM writes fail closed.
  std::string priorBoot = stopToken;
  setup(); tick(); require(softwareStopLocked && priorBoot != stopToken, "Reboot reused a reset token");
  display("previous-boot-init", 0, "CLEAR"); expect("previous-boot-init", "ERR", "LCD_SESSION_UNCONFIRMED");
  const std::string newBootSession = issueSession("new-boot-session");
  require(newBootSession != testSession, "Reboot reused an LCD session");
  display("locked-init", 0, "CLEAR", newBootSession); settleLcd(); expect("locked-init", "DONE");
  require(softwareStopLocked && !mainPulseOutput(), "LCD initialization unlocked or moved outputs");
  lcdIssuedSession = 0xFFFF;
  command("exhausted-session", "LCD_SESSION?"); expect("exhausted-session", "ERR", "LCD_SESSION_UNCONFIRMED");
  reset("old-boot-reset", priorBoot); expect("old-boot-reset", "ERR", "STOP_TOKEN_MISMATCH");
  hostStopStoreFails = true; setup(); tick();
  reset("bad-store-reset", stopToken); expect("bad-store-reset", "ERR", "STOP_RECORD_UNCONFIRMED");
  require(softwareStopLocked, "Failed EEPROM verification unlocked outputs");
  command("bad-store-session", "LCD_SESSION?"); expect("bad-store-session", "ERR", "LCD_SESSION_UNCONFIRMED");
  const std::string failedToken = stopToken;
  hostStopStoreFails = false;
  digitalWrite(STOP_BUTTON_PIN, HIGH); setup(); tick();
  require(softwareStopCode() == 2 && failedToken != stopToken, "Held-button boot or invalid generation was accepted");
  reset("held-boot", stopToken); expect("held-boot", "ERR", "STOP_BUTTON_PRESSED");

  for (const auto& wire : wires()) {
    StaticJsonDocument<2048> doc;
    require(wire.size() + 1 <= 1024 && !deserializeJson(doc, wire), "Invalid or oversized USB response");
  }
  std::cout << "PASS stop/LCD: locked boot, local stop, UART/I2C overlap, reset tokens, duplicate/late LCD, expiry and I/O/storage failure\n";
}
