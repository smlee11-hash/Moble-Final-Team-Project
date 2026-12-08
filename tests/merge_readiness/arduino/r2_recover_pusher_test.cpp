#include <cstdlib>
#include <iostream>
#include <string>
#include <string_view>

#include "../../../firmware/arduino/R2_Feed_Serial_Test/R2_Feed_Serial_Test.ino"

// R2-13 RECOVER_PUSHER: start conditions, same-ID replay, motion interlocks,
// interruption to UNKNOWN, reset marker, and the STATE size limit.
namespace {

void require(bool condition, const char* message) {
  if (!condition) {
    std::cerr << message << '\n';
    std::exit(EXIT_FAILURE);
  }
}

void advance(unsigned long milliseconds) {
  for (unsigned long i = 0; i < milliseconds; ++i) {
    Serial.advanceTime(1000);
    loop();
  }
}

std::string_view lastLine() {
  const std::string_view output(Serial.output());
  require(!output.empty() && output.back() == '\n', "Expected a complete JSON reply.");
  const auto previousEnd = output.rfind('\n', output.size() - 2);
  const auto start = previousEnd == std::string_view::npos ? 0 : previousEnd + 1;
  return output.substr(start, output.size() - 1 - start);
}

void readLastReply(JsonDocument& reply) {
  const auto line = lastLine();
  require(!deserializeJson(reply, line.data(), line.size()), "The reply must be valid JSON.");
}

void send(std::string_view request) {
  for (std::size_t i = 0; i < request.size(); ++i) {
    Serial.receive(request.substr(i, 1));
    loop();
  }
  Serial.receive("\n");
  loop();
}

void command(const std::string& id, const char* cmd) {
  send(std::string(R"({"cmdId":")") + id + R"(","cmd":")" + cmd + R"("})");
}

void expectText(const JsonDocument& reply, const char* field, std::string_view expected) {
  const char* actual = reply[field].as<const char*>();
  if (!actual || actual != expected) {
    std::cerr << "field " << field << " expected " << expected << " got "
              << (actual ? actual : "(null)") << '\n';
    std::exit(EXIT_FAILURE);
  }
}

void expectReply(const std::string& id, const char* status, const char* reason = nullptr) {
  StaticJsonDocument<384> reply;
  readLastReply(reply);
  expectText(reply, "cmdId", id);
  expectText(reply, "status", status);
  if (reason) expectText(reply, "reason", reason);
}

void expectDone(const std::string& id) {
  StaticJsonDocument<384> reply;
  readLastReply(reply);
  expectText(reply, "cmdId", id);
  expectText(reply, "status", "DONE");
  require(reply["pusherOutput"] == false, "DONE must report the pusher output off.");
  expectText(reply, "returnState", "ESTIMATED");
}

bool retractOutput() {
  return digitalRead(ACT_IN1_PIN) == HIGH && digitalRead(ACT_IN2_PIN) == LOW;
}

bool pusherIdle() {
  return digitalRead(ACT_IN1_PIN) == LOW && digitalRead(ACT_IN2_PIN) == LOW;
}

void state(StaticJsonDocument<2048>& reply, const std::string& target = "") {
  if (target.empty()) send(R"({"cmdId":"state","cmd":"STATE?"})");
  else send(std::string(R"({"cmdId":"state","cmd":"STATE?","targetCmdId":")") + target + R"("})");
  readLastReply(reply);
}

void setExit(bool blocked) {
  digitalWrite(EXIT_IR_PIN, blocked ? LOW : HIGH);
  loop();
  advance(SENSOR_FILTER_MS);
}

// FEED stopped during extension leaves the pusher out with returnState UNKNOWN.
void interruptFeed(const std::string& id) {
  command("run-" + id, "MAIN_RUN");
  command(id, "FEED");
  advance(PUSHER_EXTEND_MS / 2);
  command("stop-" + id, "MAIN_STOP");
  advance(1);
  require(pusherIdle() && !returnEstimated, "Stopped FEED must leave the return UNKNOWN.");
}

}  // namespace

int main() {
  digitalWrite(EXIT_IR_PIN, HIGH);
  setup(); hostConfirmBootStop();
  Serial.enableAsyncTransmit();

  send(R"({"cmdId":"recipe","cmd":"APPLY_RECIPE","lotNo":"test-lot","recipeId":4,"recipeVersion":2,"params":{"belt_speed_mm_s":25}})");
  interruptFeed("feed-1");

  StaticJsonDocument<2048> doc;
  state(doc);
  expectText(doc, "returnState", "UNKNOWN");
  expectText(doc, "fault", "FEED_CANCELED");

  // Start conditions are checked before any output.
  command("run-check", "MAIN_RUN");
  command("rec-belt", "RECOVER_PUSHER");
  expectReply("rec-belt", "ERR", "BELT_RUNNING");
  require(pusherIdle(), "A rejected retraction moved the pusher.");
  command("stop-check", "MAIN_STOP");

  setExit(true);
  command("rec-exit", "RECOVER_PUSHER");
  expectReply("rec-exit", "ERR", "EXIT_BLOCKED");
  require(pusherIdle(), "A rejected retraction moved the pusher.");
  setExit(false);
  // Refusals are not stored; a later request is checked again (README: R1 queries STATE? instead of resending).

  // A marker that cannot be verified in EEPROM refuses motion.
  hostMarkerWriteFails = true;
  command("rec-marker", "RECOVER_PUSHER");
  expectReply("rec-marker", "ERR", "MARKER_WRITE_FAILED");
  require(pusherIdle(), "An unverified reset marker must not allow motion.");
  hostMarkerWriteFails = false;

  // Normal retraction.
  const std::string recoverId(MAX_ID_BYTES, 'r');
  command(recoverId, "RECOVER_PUSHER");
  expectReply(recoverId, "ACK");
  require(retractOutput(), "RECOVER_PUSHER must drive the retraction output.");
  require(recoverMarkerSet(), "Retraction must set the reset marker before motion.");
  state(doc, recoverId);
  expectText(doc, "activeCmdId", recoverId);
  require(doc["pusherOutput"] == true, "STATE must report the retraction output.");
  expectText(doc, "returnState", "UNKNOWN");
  expectText(doc, "targetStatus", "RUNNING");

  command("feed-during", "FEED");
  expectReply("feed-during", "ERR", "RECOVER_ACTIVE");
  command("belt-during", "MAIN_RUN");
  expectReply("belt-during", "ERR", "RECOVER_ACTIVE");
  require(!mainPulseOutput(), "Belt must stay stopped while retracting.");
  command("aux-during", "AUX_RUN");
  expectReply("aux-during", "ERR", "RECOVER_ACTIVE");
  command("clear-during", "CLEAR_FEED_FAULT");
  expectReply("clear-during", "ERR", "RECOVER_ACTIVE");
  command("other-recover", "RECOVER_PUSHER");
  expectReply("other-recover", "ERR", "RECOVER_ACTIVE");
  const auto startedAt = recoverPusherStartedAt;
  command(recoverId, "RECOVER_PUSHER");
  expectReply(recoverId, "ACK");
  require(recoverPusherStartedAt == startedAt, "Same-ID retry restarted the retraction.");

  advance(PUSHER_RETRACT_MS);
  expectDone(recoverId);
  require(pusherIdle(), "Retraction output must be off after DONE.");
  require(!recoverMarkerSet(), "A completed retraction must clear the reset marker.");
  state(doc, recoverId);
  require(doc["activeCmdId"].isNull(), "No command may be active after DONE.");
  require(doc["pusherOutput"] == false, "STATE must report the output off after DONE.");
  expectText(doc, "returnState", "ESTIMATED");
  expectText(doc, "targetStatus", "DONE");
  // RECOVER_PUSHER does not clear the feed fault.
  expectText(doc, "fault", "FEED_CANCELED");
  require(lastLine().size() + 1 <= MAX_STATE_WIRE_BYTES, "STATE exceeded the reply limit.");

  command(recoverId, "RECOVER_PUSHER");
  expectDone(recoverId);
  advance(10);
  require(pusherIdle(), "A completed ID replay moved the pusher again.");

  command("feed-id-reuse", "FEED");
  expectReply("feed-id-reuse", "ERR", "NOT_READY");
  command("clear-1", "CLEAR_FEED_FAULT");
  expectReply("clear-1", "DONE");
  state(doc);
  require(doc["fault"].isNull(), "CLEAR_FEED_FAULT must clear after the retraction.");

  // A stop interrupts the retraction: outputs off and UNKNOWN.
  interruptFeed("feed-2");
  command("rec-stop", "RECOVER_PUSHER");
  expectReply("rec-stop", "ACK");
  advance(PUSHER_RETRACT_MS / 2);
  command("stop-during", "MAIN_STOP");
  advance(1);
  require(pusherIdle(), "Stop must turn the retraction output off.");
  state(doc, "rec-stop");
  expectText(doc, "returnState", "UNKNOWN");
  expectText(doc, "targetStatus", "ERR");
  require(doc["activeCmdId"].isNull(), "Interrupted retraction must not stay active.");
  command("rec-stop", "RECOVER_PUSHER");
  expectReply("rec-stop", "ERR", "RECOVER_CANCELED");
  require(pusherIdle(), "Replay of an interrupted ID moved the pusher.");

  // A reset after the interrupted retraction must still report UNKNOWN.
  require(recoverMarkerSet(), "Interrupted retraction must keep the reset marker.");
  returnEstimated = true;
  setup(); hostConfirmBootStop();
  state(doc);
  expectText(doc, "returnState", "UNKNOWN");
  command("clear-blocked", "CLEAR_FEED_FAULT");
  expectReply("clear-blocked", "ERR", "RETURN_UNCONFIRMED");

  // An exit sensor blocked during retraction also interrupts it.
  command("rec-ir", "RECOVER_PUSHER");
  expectReply("rec-ir", "ACK");
  advance(100);
  setExit(true);
  require(pusherIdle(), "Exit blocked must turn the retraction output off.");
  state(doc, "rec-ir");
  expectText(doc, "returnState", "UNKNOWN");
  expectText(doc, "targetStatus", "ERR");
  setExit(false);

  // A completed retraction after reset clears the marker; the next boot is ESTIMATED.
  command("rec-ok", "RECOVER_PUSHER");
  advance(PUSHER_RETRACT_MS);
  expectDone("rec-ok");
  setup(); hostConfirmBootStop();
  state(doc);
  expectText(doc, "returnState", "ESTIMATED");

  // Return already estimated: a new request answers DONE without driving or replacing the last run.
  const auto lastStart = recoverPusherStartedAt;
  command("rec-noop", "RECOVER_PUSHER");
  expectDone("rec-noop");
  advance(10);
  require(pusherIdle() && recoverPusherStartedAt == lastStart, "An estimated return must not be driven again.");
  state(doc, "rec-ok");
  expectText(doc, "targetStatus", "DONE");

  // A refusal for another ID does not replace the last executed run: replaying it never drives again.
  command("clear-before-feed-3", "CLEAR_FEED_FAULT");
  expectReply("clear-before-feed-3", "DONE");
  interruptFeed("feed-3");
  command("run-feed-3-check", "MAIN_RUN");
  command("rec-refused", "RECOVER_PUSHER");
  expectReply("rec-refused", "ERR", "BELT_RUNNING");
  command("stop-feed-3-check", "MAIN_STOP");
  command("rec-ok", "RECOVER_PUSHER");
  expectDone("rec-ok");
  advance(10);
  require(pusherIdle() && recoverPusherStartedAt == lastStart, "Replaying the last completed ID must not drive again.");
  state(doc);
  expectText(doc, "returnState", "UNKNOWN");

  // A marker value outside the defined set boots as UNKNOWN.
  command("rec-final", "RECOVER_PUSHER");
  advance(PUSHER_RETRACT_MS);
  expectDone("rec-final");
  hostRecoverMarker = 0x12;
  setup(); hostConfirmBootStop();
  state(doc);
  expectText(doc, "returnState", "UNKNOWN");

  std::cout << "RECOVER_PUSHER start checks, replay, interlocks, interruption, and reset marker passed.\n";
  return EXIT_SUCCESS;
}
