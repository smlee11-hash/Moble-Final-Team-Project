#include <Arduino.h>
#include <avr/interrupt.h>
#include <ArduinoJson.h>
#include <string.h>
#include <stdio.h>
#include "R2UsbRequest.h"
constexpr byte STOP_BUTTON_PIN = 16;  // A2, measured NC contact to GND.
volatile bool stopTrip = false;
bool softwareStopLocked = true, stopReady = false;
bool motionStopRequested() {
  return softwareStopLocked || stopTrip || (stopReady && digitalRead(STOP_BUTTON_PIN) == HIGH);
}
void checkSoftwareStop();
#include "R2ClampTimer2.h"
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
#include <avr/eeprom.h>
#endif

// Command literals stay in flash on UNO to leave RAM for the expanded STATE.
#ifdef __AVR__
#define COMMAND_EQUALS(value, text) (strcmp_P(value, PSTR(text)) == 0)
#else
#define COMMAND_EQUALS(value, text) (strcmp(value, text) == 0)
#endif

constexpr byte MAIN_PULSE_PIN = 2;
constexpr byte MAIN_DIR_PIN = 3;
constexpr byte EXIT_IR_PIN = 4;
constexpr byte AUX_IA_PIN = 5;
constexpr byte AUX_IB_PIN = 6;
constexpr byte AUX_PWM = 108;  // NG speed level 30: 30 * 180 / 50.
constexpr byte AUX_LOAD_IR_PIN = 10;
constexpr byte NG_EXIT_IR_PIN = 12;
// D10 uses LOW detection after sensor replacement. D12 empty HIGH was clarified by the operator
// on 2026-12-01; use LOW detection and verify it with STATE on the real board.
constexpr byte AUX_LOAD_DETECTED_LEVEL = LOW;
constexpr byte NG_EXIT_DETECTED_LEVEL = LOW;
constexpr byte ACT_IN1_PIN = 9;
constexpr byte ACT_IN2_PIN = 11;
constexpr unsigned long SENSOR_FILTER_MS = 5;
constexpr byte MAX_ID_BYTES = 64;
constexpr byte MAX_LOT_BYTES = 48;
constexpr float MIN_SPEED_MM_S = 10.0f;
constexpr float MAX_SPEED_MM_S = 60.0f;
constexpr float BASE_SPEED_MM_S = 25.0f;
constexpr float FAST_REFERENCE_MM_S = 32.0f;
constexpr float BASE_HALF_US = 248.0f;
constexpr float FAST_HALF_US = 186.0f;
constexpr unsigned long PUSHER_EXTEND_MS = 2250;
constexpr unsigned long PUSHER_RETRACT_MS = 2450;
constexpr unsigned long PUSHER_DWELL_MS = 300;
constexpr unsigned long EXIT_WAIT_MS = 2000;

constexpr size_t INPUT_LINE_BYTES = 256;
// Conservative bound including LF, with four 64-byte safe-ASCII IDs, a
// 48-byte lot needing six-byte escapes, and maximum numeric/status fields.
constexpr size_t MAX_STATE_WIRE_BYTES = 1019;
static_assert(MAX_STATE_WIRE_BYTES <= 1024, "R1 reply framer limit exceeded");
char inputLine[INPUT_LINE_BYTES];
size_t inputLength = 0;
bool discardLine = false;
bool inputReady = false, handlingRequest = false;

bool rawExitBlocked = false;
bool exitBlocked = false;
unsigned long exitChangedAt = 0;
bool rawAuxLoadOccupied = false;
bool auxLoadOccupied = false;
unsigned long auxLoadChangedAt = 0;
bool rawNgExitBlocked = false;
bool ngExitBlocked = false;
unsigned long ngExitChangedAt = 0;
bool ngExitPassageStarted = false;
unsigned long ngExitCount = 0;
char appliedLot[MAX_LOT_BYTES + 1] = {};
long appliedRecipeId = 0;
long appliedRecipeVersion = 0;
byte appliedSpeed = 0;

enum class FeedPhase : byte { Idle, Extending, Dwelling, Retracting, WaitingForExit };
FeedPhase feedPhase = FeedPhase::Idle;
unsigned long phaseStartedAt = 0;
// The operator places the pusher at its starting position before powering the line.
// With no home sensor this is an estimate. An interrupted return invalidates it.
bool returnEstimated = true;
bool sawExitBlocked = false;
bool exitPassed = false;
char feedId[MAX_ID_BYTES + 1] = {};
bool feedResultPending = false;
R2Text feedError = nullptr;
R2Text feedFault = nullptr;

constexpr byte CLEAR_FEED_FAULT_CACHE_SIZE = 4;
// Keep the most recent results. A retry does not refresh the insertion order.
#include "R2Receipts.h"
byte nextClearFeedFaultResult = 0;

// Recovery and manual motion share one timed pusher and one replay record.
struct RecoverPusherResult {
  char id[MAX_ID_BYTES + 1];
  R2Text error;
  bool running;
  PusherCommand command;
};
// One shared record keeps UNO stack headroom. Only accepted timed motion is kept;
// refusals and recovery no-motion answers never replace the last executed result.
constexpr byte RECOVER_PUSHER_CACHE_SIZE = 1;
constexpr byte NO_RECOVER_PUSHER = 255;
RecoverPusherResult recoverPusherResults[RECOVER_PUSHER_CACHE_SIZE] = {};
byte nextRecoverPusherResult = 0;
byte recoverPusherActive = NO_RECOVER_PUSHER;
byte recoverPusherPending = NO_RECOVER_PUSHER;
unsigned long recoverPusherStartedAt = 0;

// A retraction cut by a reset must not look complete after boot, so the
// marker survives power loss until the retraction finishes. Only the erased
// value counts as "no retraction pending"; any other value boots as UNKNOWN.
constexpr byte RECOVER_MARKER_SET = 0xA5;
constexpr byte RECOVER_MARKER_CLEAR = 0xFF;
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
uint8_t* const RECOVER_MARKER_ADDRESS = nullptr;  // EEPROM byte 0.
byte readRecoverMarker() { return eeprom_read_byte(RECOVER_MARKER_ADDRESS); }
bool writeRecoverMarker(bool set) {
  const byte value = set ? RECOVER_MARKER_SET : RECOVER_MARKER_CLEAR;
  eeprom_update_byte(RECOVER_MARKER_ADDRESS, value);
  eeprom_busy_wait();
  return readRecoverMarker() == value;  // Verified before any motion depends on it.
}
#else
byte hostRecoverMarker = RECOVER_MARKER_CLEAR;
bool hostMarkerWriteFails = false;
byte readRecoverMarker() { return hostRecoverMarker; }
bool writeRecoverMarker(bool set) {
  const byte value = set ? RECOVER_MARKER_SET : RECOVER_MARKER_CLEAR;
  hostRecoverMarker = hostMarkerWriteFails ? 0x5A : value;
  return readRecoverMarker() == value;
}
#endif
bool recoverMarkerSet() { return readRecoverMarker() == RECOVER_MARKER_SET; }

ISR(TIMER1_COMPA_vect) {
  PIND = _BV(PD2);
}

bool mainPulseOutput() {
  return (TIMSK1 & _BV(OCIE1A)) != 0;
}

void startMain() {
  if (mainPulseOutput()) return;

  noInterrupts();
  if (motionStopRequested()) { interrupts(); return; }
  TCNT1 = 0;
  TIFR1 = _BV(OCF1A);
  TIMSK1 |= _BV(OCIE1A);
  interrupts();
}

void stopMain() {
  noInterrupts();
  TIMSK1 &= ~_BV(OCIE1A);
  digitalWrite(MAIN_PULSE_PIN, HIGH);
  interrupts();
}

void setOutput(byte pin, byte level) {
  digitalWrite(pin, level);
  pinMode(pin, OUTPUT);
}

void stopPusher() {
  digitalWrite(ACT_IN1_PIN, LOW);
  digitalWrite(ACT_IN2_PIN, LOW);
}

bool auxPulseOutput() {
  // Driver input output state; this does not prove physical belt movement.
#ifdef __AVR__
  // digitalRead() disables AVR PWM, so check active PWM before reading D5.
  if ((TCCR0A & _BV(COM0B1)) != 0) return OCR0B > 0;
#endif
  return digitalRead(AUX_IA_PIN) == HIGH || digitalRead(AUX_IB_PIN) == HIGH;
}

void startAux() {
  noInterrupts();
  if (motionStopRequested()) { interrupts(); return; }
  digitalWrite(AUX_IB_PIN, LOW);
#ifdef __AVR__
  analogWrite(AUX_IA_PIN, AUX_PWM);
#else
  digitalWrite(AUX_IA_PIN, AUX_PWM > 0 ? HIGH : LOW);
#endif
  interrupts();
}

void stopAux() {
  digitalWrite(AUX_IA_PIN, LOW);
  digitalWrite(AUX_IB_PIN, LOW);
}

void updateIrSensor(byte pin, byte detectedLevel, bool& raw, bool& stable,
                    unsigned long& changedAt) {
  const bool sample = digitalRead(pin) == detectedLevel;
  const unsigned long now = millis();
  if (sample != raw) {
    raw = sample;
    changedAt = now;
  }
  if (now - changedAt >= SENSOR_FILTER_MS) stable = raw;
}

void checkExitSensor() {
  updateIrSensor(EXIT_IR_PIN, LOW, rawExitBlocked, exitBlocked, exitChangedAt);
}

void checkSensors() {
  checkExitSensor();
  updateIrSensor(AUX_LOAD_IR_PIN, AUX_LOAD_DETECTED_LEVEL,
                 rawAuxLoadOccupied, auxLoadOccupied, auxLoadChangedAt);
  const bool wasNgExitBlocked = ngExitBlocked;
  updateIrSensor(NG_EXIT_IR_PIN, NG_EXIT_DETECTED_LEVEL,
                 rawNgExitBlocked, ngExitBlocked, ngExitChangedAt);
  if (ngExitBlocked != wasNgExitBlocked) {
    if (ngExitBlocked) {
      ngExitPassageStarted = true;
    } else if (ngExitPassageStarted) {
      ngExitPassageStarted = false;
      ++ngExitCount;
    }
  }
}

bool validText(JsonString value, byte maximumBytes) {
  const char* text = value.c_str();
  return text && value.size() > 0 && value.size() <= maximumBytes &&
    strlen(text) == value.size();
}

bool validCommandId(JsonString value) {
  if (!validText(value, MAX_ID_BYTES)) return false;
  for (size_t i = 0; i < value.size(); ++i) {
    const char ch = value.c_str()[i];
    if (!((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') ||
          (ch >= '0' && ch <= '9') || ch == '-' || ch == '_' || ch == '.' || ch == ':'))
      return false;
  }
  return true;
}

void checkFeed();
void checkRecoverPusher();
void checkClamp();
void receiveInput();

struct SerialReplyWriter {
  size_t write(uint8_t value) {
    // Service motion for every byte, including writers/backends that release
    // a TX slot while availableForWrite() is checked.
    do {
      checkSoftwareStop();
      checkSensors();
      checkFeed();
      checkRecoverPusher();
      checkClamp();
      // Unsolicited DONE may overlap R1's next query. Drain the RX ring into
      // the existing line buffer, but never overwrite a zero-copy request.
      if (!handlingRequest) receiveInput();
    } while (Serial.availableForWrite() == 0);
    return Serial.write(value);
  }

  size_t write(const uint8_t* values, size_t count) {
    for (size_t i = 0; i < count; ++i) write(values[i]);
    return count;
  }
};

#include "R2JsonStream.h"

void replyError(const char* id, R2Text reason) {
  R2JsonStream reply;
  reply.field(CLAMP_TEXT("cmdId"), id);
  reply.text(CLAMP_TEXT("status"), CLAMP_TEXT("ERR"));
  reply.text(CLAMP_TEXT("reason"), reason);
  reply.end();
}

void replyAck(const char* id) {
  R2JsonStream reply;
  reply.field(CLAMP_TEXT("cmdId"), id);
  reply.text(CLAMP_TEXT("status"), CLAMP_TEXT("ACK"));
  reply.end();
}

bool feedRunning() {
  return feedPhase != FeedPhase::Idle;
}

bool recoveringPusher() {
  return recoverPusherActive != NO_RECOVER_PUSHER;
}

bool pusherOutput() {
  return feedPhase == FeedPhase::Extending || feedPhase == FeedPhase::Retracting ||
      recoveringPusher();
}

void drivePusher(bool extend) {
  stopPusher();
  noInterrupts();
  if (motionStopRequested()) { interrupts(); return; }
  digitalWrite(extend ? ACT_IN2_PIN : ACT_IN1_PIN, HIGH);
  interrupts();
}

void replyFeedResult() {
  if (feedError) { replyError(feedId, feedError); return; }
  R2JsonStream reply;
  reply.field(CLAMP_TEXT("cmdId"), static_cast<const char*>(feedId));
  reply.text(CLAMP_TEXT("status"), CLAMP_TEXT("DONE"));
  reply.field(CLAMP_TEXT("exitPassed"), exitPassed);
  reply.field(CLAMP_TEXT("pusherOutput"), false);
  reply.text(CLAMP_TEXT("returnState"), CLAMP_TEXT("ESTIMATED"));
  reply.end();
}

void finishFeed(R2Text error) {
  stopPusher();
  feedPhase = FeedPhase::Idle;
  feedError = error;
  feedFault = error;
  feedResultPending = true;
}

void cancelFeed() {
  if (!feedRunning()) return;
  finishFeed(R2_TEXT("FEED_CANCELED"));
}

void checkFeed() {
  if (!feedRunning()) return;

  if (exitBlocked) {
    sawExitBlocked = true;
  } else if (sawExitBlocked) {
    exitPassed = true;
  }

  const unsigned long now = millis();
  const unsigned long elapsed = now - phaseStartedAt;
  switch (feedPhase) {
    case FeedPhase::Extending:
      if (elapsed >= PUSHER_EXTEND_MS) {
        stopPusher();
        feedPhase = FeedPhase::Dwelling;
        phaseStartedAt = millis();
      }
      break;
    case FeedPhase::Dwelling:
      if (elapsed >= PUSHER_DWELL_MS) {
        drivePusher(false);
        feedPhase = FeedPhase::Retracting;
        phaseStartedAt = millis();
      }
      break;
    case FeedPhase::Retracting:
      if (elapsed >= PUSHER_RETRACT_MS) {
        stopPusher();
        returnEstimated = true;
        feedPhase = FeedPhase::WaitingForExit;
        phaseStartedAt = millis();
      }
      break;
    case FeedPhase::WaitingForExit:
      if (exitPassed && !exitBlocked && !rawExitBlocked) {
        finishFeed(nullptr);
      } else if (elapsed >= EXIT_WAIT_MS) {
        stopMain();
        finishFeed(R2_TEXT("EXIT_TIMEOUT"));
      }
      break;
    case FeedPhase::Idle:
      break;
  }
}

byte findRecoverPusher(const char* id);

void handleFeed(const char* id) {
  if (strcmp(id, feedId) == 0) {
    replyAck(id);
    if (!feedRunning()) replyFeedResult();
    return;
  }
  if (recoveringPusher()) {
    replyError(id, R2_TEXT("RECOVER_ACTIVE"));
    return;
  }
  if (findRecoverPusher(id) != NO_RECOVER_PUSHER) {
    replyError(id, R2_TEXT("CMD_ID_CONFLICT"));
    return;
  }
  if (appliedLot[0] == '\0' || feedRunning() || !returnEstimated || feedFault ||
      !mainPulseOutput() || exitBlocked || rawExitBlocked) {
    replyError(id, R2_TEXT("NOT_READY"));
    return;
  }

  strcpy(feedId, id);
  sawExitBlocked = false;
  exitPassed = false;
  returnEstimated = false;
  feedError = nullptr;

  replyAck(feedId);
  drivePusher(true);
  feedPhase = FeedPhase::Extending;
  phaseStartedAt = millis();
}

R2Text checkClearFeedFault() {
  if (feedRunning()) return R2_TEXT("FEED_ACTIVE");
  if (recoveringPusher()) return R2_TEXT("RECOVER_ACTIVE");
  if (mainPulseOutput() || auxPulseOutput())
    return R2_TEXT("BELT_RUNNING");
  if (digitalRead(ACT_IN1_PIN) == HIGH || digitalRead(ACT_IN2_PIN) == HIGH) return R2_TEXT("PUSHER_OUTPUT_ON");
  if (exitBlocked || rawExitBlocked || digitalRead(EXIT_IR_PIN) == LOW) return R2_TEXT("EXIT_BLOCKED");
  if (!returnEstimated) return R2_TEXT("RETURN_UNCONFIRMED");
  return nullptr;
}

void replyClearFeedFault(const char* id, R2Text error) {
  if (error) { replyError(id, error); return; }
  R2JsonStream reply;
  reply.field(CLAMP_TEXT("cmdId"), id);
  reply.text(CLAMP_TEXT("status"), CLAMP_TEXT("DONE"));
  reply.end();
}

void handleClearFeedFault(const char* id) {
  const byte prior = findClearFeedFault(id);
  if (prior != 255) { replyClearFeedFault(id, clearFeedFaultErrors[prior]); return; }
  const byte slot = nextClearFeedFaultResult;
  R2Text error = checkClearFeedFault();
  clearFeedFaultValid &= ~_BV(slot);
  if (!storeReceiptId(CLEAR_RECEIPT_ADDRESS + slot * (MAX_ID_BYTES + 1), id)) {
    replyError(id, R2_TEXT("MARKER_WRITE_FAILED")); return;
  }
  checkSoftwareStop();
  if (motionStopRequested()) { replyError(id, R2_TEXT("STOP_LOCKED")); return; }
  nextClearFeedFaultResult = (nextClearFeedFaultResult + 1) % CLEAR_FEED_FAULT_CACHE_SIZE;
  clearFeedFaultErrors[slot] = error ? error : checkClearFeedFault();
  clearFeedFaultValid |= _BV(slot);
  if (!clearFeedFaultErrors[slot]) feedFault = nullptr;
  replyClearFeedFault(id, clearFeedFaultErrors[slot]);
}

byte findRecoverPusher(const char* id) {
  if (!id) return NO_RECOVER_PUSHER;
  for (byte i = 0; i < RECOVER_PUSHER_CACHE_SIZE; ++i)
    if (recoverPusherResults[i].id[0] != '\0' && strcmp(id, recoverPusherResults[i].id) == 0)
      return i;
  return NO_RECOVER_PUSHER;
}

void replyRecoverPusher(byte slot) {
  const auto& result = recoverPusherResults[slot];
  if (result.error) { replyError(result.id, result.error); return; }
  R2JsonStream reply;
  reply.field(CLAMP_TEXT("cmdId"), static_cast<const char*>(result.id));
  reply.text(CLAMP_TEXT("status"), CLAMP_TEXT("DONE"));
  reply.field(CLAMP_TEXT("pusherOutput"), false);
  const bool extend = result.command == PusherCommand::Extend;
  reply.text(CLAMP_TEXT("returnState"), extend ? CLAMP_TEXT("UNKNOWN") : CLAMP_TEXT("ESTIMATED"));
  if (result.command != PusherCommand::Recover) {
    reply.text(R2_TEXT("pusherPosition"), extend ? R2_TEXT("EXTENDED") : R2_TEXT("RETRACTED"));
    reply.text(R2_TEXT("positionBasis"), R2_TEXT("ESTIMATED"));
  }
  reply.end();
}

void finishRecoverPusher(R2Text error) {
  stopPusher();
  auto& result = recoverPusherResults[recoverPusherActive];
  result.running = false;
  result.error = error;
  // Only a full retraction restores the estimate. Interrupted motion stays UNKNOWN.
  returnEstimated = error == nullptr && result.command != PusherCommand::Extend;
  if (returnEstimated && !writeRecoverMarker(false)) {
    returnEstimated = false;
    result.error = R2_TEXT("MARKER_WRITE_FAILED");
  }
  recoverPusherPending = recoverPusherActive;
  recoverPusherActive = NO_RECOVER_PUSHER;
}

void cancelRecoverPusher(R2Text reason) {
  if (recoveringPusher()) finishRecoverPusher(reason);
}

void checkRecoverPusher() {
  if (!recoveringPusher()) return;
  if (exitBlocked || rawExitBlocked) {
    finishRecoverPusher(R2_TEXT("EXIT_BLOCKED"));
  } else if (millis() - recoverPusherStartedAt >=
      (recoverPusherResults[recoverPusherActive].command == PusherCommand::Extend
          ? PUSHER_EXTEND_MS : PUSHER_RETRACT_MS)) {
    finishRecoverPusher(nullptr);
  }
}

R2Text checkRecoverPusherStart() {
  if (feedRunning()) return R2_TEXT("FEED_ACTIVE");
  if (recoveringPusher()) return R2_TEXT("RECOVER_ACTIVE");
  if (mainPulseOutput() || auxPulseOutput()) return R2_TEXT("BELT_RUNNING");
  if (digitalRead(ACT_IN1_PIN) == HIGH || digitalRead(ACT_IN2_PIN) == HIGH) return R2_TEXT("PUSHER_OUTPUT_ON");
  if (exitBlocked || rawExitBlocked || digitalRead(EXIT_IR_PIN) == LOW) return R2_TEXT("EXIT_BLOCKED");
  return nullptr;
}

bool clampMotionRunning();
void handleRecoverPusher(const char* id, PusherCommand command) {
  const byte prior = findRecoverPusher(id);
  if (prior != NO_RECOVER_PUSHER) {
    if (recoverPusherResults[prior].command != command) {
      replyError(id, R2_TEXT("CMD_ID_CONFLICT")); return;
    }
    // Same ID: report the existing progress or result and never move again.
    replyAck(id);
    if (!recoverPusherResults[prior].running) replyRecoverPusher(prior);
    return;
  }
  // A different ID while retracting is refused without replacing the active record.
  if (recoveringPusher()) { replyError(id, R2_TEXT("RECOVER_ACTIVE")); return; }
  if (strcmp(id, feedId) == 0) { replyError(id, R2_TEXT("CMD_ID_CONFLICT")); return; }
  if (findClearFeedFault(id) != 255) { replyError(id, R2_TEXT("CMD_ID_CONFLICT")); return; }
  replyAck(id);
  // Return already estimated and the pusher output off: nothing to retract.
  // This also makes an unknown retransmission harmless after the last run finished.
  if (command == PusherCommand::Recover && returnEstimated && !feedRunning() &&
      digitalRead(ACT_IN1_PIN) == LOW && digitalRead(ACT_IN2_PIN) == LOW) {
    R2JsonStream reply;
    reply.field(CLAMP_TEXT("cmdId"), id);
    reply.text(CLAMP_TEXT("status"), CLAMP_TEXT("DONE"));
    reply.field(CLAMP_TEXT("pusherOutput"), false);
    reply.text(CLAMP_TEXT("returnState"), CLAMP_TEXT("ESTIMATED"));
    reply.end();
    return;
  }
  // Refusals are answered but never stored over the last executed retraction.
  if (const R2Text refused = checkRecoverPusherStart()) { replyError(id, refused); return; }
  if (command != PusherCommand::Recover) {
    if (clampMotionRunning()) { replyError(id, R2_TEXT("CLAMP_BUSY")); return; }
    if (feedFault || (command == PusherCommand::Extend && !returnEstimated)) {
      replyError(id, R2_TEXT("NOT_READY")); return;
    }
  }
  // feedFault stays set. CLEAR_FEED_FAULT remains a separate request.
  if (!writeRecoverMarker(true)) { replyError(id, R2_TEXT("MARKER_WRITE_FAILED")); return; }
  checkSoftwareStop();
  if (motionStopRequested()) { replyError(id, R2_TEXT("STOP_LOCKED")); return; }
  if (const R2Text refused = checkRecoverPusherStart()) { replyError(id, refused); return; }

  const byte slot = nextRecoverPusherResult;
  nextRecoverPusherResult = (slot + 1) % RECOVER_PUSHER_CACHE_SIZE;
  if (slot == recoverPusherPending) recoverPusherPending = NO_RECOVER_PUSHER;
  auto& result = recoverPusherResults[slot];
  strcpy(result.id, id);
  result.error = nullptr;
  result.running = true;
  result.command = command;
  returnEstimated = false;
  recoverPusherActive = slot;
  recoverPusherStartedAt = millis();
  drivePusher(command == PusherCommand::Extend);
}

#include "R2Clamp.h"
bool clampMotionRunning() { return clampActive != NO_CLAMP_COMMAND; }
#include "R2SoftwareStop.h"
#include "R2Lcd.h"

void serviceReceiptWait() {
  // EEPROM updates may take milliseconds per byte. Keep the existing motion
  // deadlines/sensor sampling alive instead of blocking them for an entire ID.
  checkSoftwareStop(); checkSensors(); checkFeed(); checkRecoverPusher(); checkClamp();
}

void handleBelt(const char* id, bool mainBelt, bool run) {
  if (run && recoveringPusher()) {
    replyError(id, R2_TEXT("RECOVER_ACTIVE"));
    return;
  }
  // A stop request also interrupts an operator-approved retraction.
  if (!run) cancelRecoverPusher(R2_TEXT("RECOVER_CANCELED"));
  // Only the NG/AUX belt is interlocked; main feed stays independent.
  if (!mainBelt && run && clampState != ClampState::Open) {
    stopAux();
    replyAck(id);
    replyClampError(id, CLAMP_TEXT("CLAMP_NOT_OPEN"));
    return;
  }
  if (mainBelt && !run) {
    stopMain();
    cancelFeed();
  } else if (!mainBelt) {
    // Apply stop before sending an ACK, including with a full TX buffer.
    if (!run) stopAux();
  }

  replyAck(id);
  if (run) {
    if (mainBelt) startMain();
    else startAux();
  }

  const bool output = mainBelt ? mainPulseOutput() : auxPulseOutput();
  R2JsonStream reply;
  reply.field(CLAMP_TEXT("cmdId"), id);
  reply.text(CLAMP_TEXT("status"), CLAMP_TEXT("DONE"));
  reply.text(CLAMP_TEXT("belt"), mainBelt ? CLAMP_TEXT("MAIN") : CLAMP_TEXT("AUX"));
  reply.field(CLAMP_TEXT("pulseOutput"), output);
  reply.end();
}

uint16_t speedToCompare(float speed) {
  float halfUs = BASE_HALF_US * BASE_SPEED_MM_S / speed;
  if (speed >= FAST_REFERENCE_MM_S) {
    halfUs = FAST_HALF_US * FAST_REFERENCE_MM_S / speed;
  } else if (speed > BASE_SPEED_MM_S) {
    // Pulse frequency and belt speed are approximately proportional.
    const float fraction = (speed - BASE_SPEED_MM_S) / (FAST_REFERENCE_MM_S - BASE_SPEED_MM_S);
    const float reciprocalHalfUs =
        (1.0f - fraction) / BASE_HALF_US + fraction / FAST_HALF_US;
    halfUs = 1.0f / reciprocalHalfUs;
  }

  // Prescaler 8 on a 16 MHz UNO gives 0.5 microseconds per Timer1 tick.
  return static_cast<uint16_t>(halfUs * 2.0f + 0.5f) - 1;
}

R2Text checkManualSpeed() {
  if (feedRunning()) return R2_TEXT("FEED_ACTIVE");
  if (recoveringPusher()) return R2_TEXT("RECOVER_ACTIVE");
  if (mainPulseOutput()) return R2_TEXT("BELT_RUNNING");
  if (digitalRead(ACT_IN1_PIN) == HIGH || digitalRead(ACT_IN2_PIN) == HIGH)
    return R2_TEXT("PUSHER_OUTPUT_ON");
  if (exitBlocked || rawExitBlocked || digitalRead(EXIT_IR_PIN) == LOW) return R2_TEXT("EXIT_BLOCKED");
  if (!returnEstimated || feedFault) return R2_TEXT("NOT_READY");
  return nullptr;
}

void replyManualSpeed(const char* id) {
  R2JsonStream reply;
  reply.field(R2_TEXT("cmdId"), id);
  reply.text(R2_TEXT("status"), R2_TEXT("DONE"));
  reply.text(R2_TEXT("belt"), R2_TEXT("MAIN"));
  reply.field(R2_TEXT("pulseOutput"), false);
  reply.field(R2_TEXT("belt_speed_mm_s"), static_cast<unsigned long>(manualSpeedValue));
  reply.end();
}

void handleManualSpeed(const R2UsbRequest& request) {
  if (isManualSpeedId(request.id)) {
    if (request.speed != manualSpeedValue) { replyError(request.id, R2_TEXT("CMD_ID_CONFLICT")); return; }
    replyAck(request.id); replyManualSpeed(request.id); return;
  }
  if (!strcmp(request.id, feedId) || findRecoverPusher(request.id) != NO_RECOVER_PUSHER ||
      findClearFeedFault(request.id) != 255) { replyError(request.id, R2_TEXT("CMD_ID_CONFLICT")); return; }
  if (const R2Text error = checkManualSpeed()) { replyError(request.id, error); return; }
  manualSpeedValid = false;
  if (!storeReceiptId(MANUAL_SPEED_RECEIPT_ADDRESS, request.id)) {
    replyError(request.id, R2_TEXT("MARKER_WRITE_FAILED")); return;
  }
  checkSoftwareStop();
  if (motionStopRequested()) { replyError(request.id, R2_TEXT("STOP_LOCKED")); return; }
  if (const R2Text error = checkManualSpeed()) { replyError(request.id, error); return; }
  const uint16_t compare = speedToCompare(request.speed);
  noInterrupts();
  OCR1A = compare;
  interrupts();
  appliedSpeed = manualSpeedValue = request.speed;
  manualSpeedValid = true;
  replyAck(request.id); replyManualSpeed(request.id);
}

void handleRecipe(const R2UsbRequest& request) {
  replyAck(request.id);
  strcpy(appliedLot, request.text);
  appliedRecipeId = request.number;
  appliedRecipeVersion = request.recipeVersion;
  appliedSpeed = request.speed;
  OCR1A = speedToCompare(request.speed);
  const bool mainOutput = mainPulseOutput(), auxOutput = auxPulseOutput();
  R2JsonStream reply;
  reply.field(CLAMP_TEXT("cmdId"), request.id);
  reply.text(CLAMP_TEXT("status"), CLAMP_TEXT("DONE"));
  reply.field(CLAMP_TEXT("lotNo"), static_cast<const char*>(appliedLot));
  reply.field(CLAMP_TEXT("recipeId"), appliedRecipeId);
  reply.field(CLAMP_TEXT("recipeVersion"), appliedRecipeVersion);
  reply.field(CLAMP_TEXT("belt_speed_mm_s"), static_cast<unsigned long>(appliedSpeed));
  reply.field(CLAMP_TEXT("mainPulseOutput"), mainOutput);
  reply.field(CLAMP_TEXT("auxPulseOutput"), auxOutput);
  reply.end();
}

// Destroy the request pool before serializing any response, to leave stack
// room for 64-byte IDs, replay records, and the AVR interrupt handlers.
void parseRequest(R2UsbRequest& parsed) {
  // APPLY_RECIPE has six root members and one member inside params.
  StaticJsonDocument<JSON_OBJECT_SIZE(7)> request;
  // The deepest valid request is the root object plus APPLY_RECIPE.params.
  // Reject a third object level before allocating another parser stack frame.
  if (deserializeJson(request, inputLine, inputLength, DeserializationOption::NestingLimit(2)) ||
      !request.is<JsonObject>()) {
    parsed.error = R2_TEXT("INVALID_JSON"); return;
  }
  const JsonString id = request["cmdId"].as<JsonString>();
  const JsonString command = request["cmd"].as<JsonString>();
  if (!validCommandId(id) || !validText(command, 20)) {
    parsed.id = validCommandId(id) ? id.c_str() : nullptr;
    parsed.error = R2_TEXT("INVALID_REQUEST"); return;
  }
  parsed.id = id.c_str();
  parsed.command = command.c_str();
  if (COMMAND_EQUALS(parsed.command, "LCD_SESSION?")) {
    if (request.size() != 2) parsed.error = R2_TEXT("INVALID_REQUEST");
    return;
  }
  if (COMMAND_EQUALS(parsed.command, "LCD_DISPLAY")) {
    const JsonVariantConst sequence = request[R2_TEXT("displaySeq")];
    const JsonString state = request[R2_TEXT("state")].as<JsonString>();
    const JsonString session = request[R2_TEXT("lcdSessionId")].as<JsonString>();
    if (request.size() != 5 || !validLcdSessionText(session.c_str()) ||
        !sequence.is<long>() || sequence.as<long>() < 0 ||
        !validText(state, 7)) { parsed.error = R2_TEXT("INVALID_REQUEST"); return; }
    parsed.number = sequence.as<long>();
    parsed.text = state.c_str();
    parsed.target = session.c_str();
    if (lcdStateFromText(parsed.text) == LcdState::Invalid)
      parsed.error = R2_TEXT("INVALID_REQUEST");
    return;
  }
  if (COMMAND_EQUALS(parsed.command, "SOFTWARE_STOP_RESET")) {
    const JsonString token = request["stopToken"].as<JsonString>();
    if (request.size() != 3 || !validText(token, 48))
      parsed.error = R2_TEXT("INVALID_REQUEST");
    else parsed.text = token.c_str();
    return;
  }
  if (COMMAND_EQUALS(parsed.command, "STATE?")) {
    const JsonString target = request["targetCmdId"].as<JsonString>();
    if (request.containsKey("targetCmdId") && !validCommandId(target))
      parsed.error = R2_TEXT("INVALID_REQUEST");
    else parsed.target = target.c_str();
    return;
  }
  if (COMMAND_EQUALS(parsed.command, "MAIN_SET_SPEED")) {
    const JsonVariantConst params = request["params"];
    const JsonVariantConst speed = params["belt_speed_mm_s"];
    if (request.size() != 3 || !params.is<JsonObjectConst>() || params.size() != 1 || !speed.is<long>()) {
      parsed.error = R2_TEXT("INVALID_REQUEST"); return;
    }
    const long value = speed.as<long>();
    if (value < 10 || value > 60) {
      parsed.error = R2_TEXT("SPEED_OUT_OF_RANGE"); return;
    }
    parsed.speed = static_cast<byte>(value); return;
  }
  if (COMMAND_EQUALS(parsed.command, "APPLY_RECIPE")) {
    if (mainPulseOutput() || auxPulseOutput() || feedRunning() || recoveringPusher()) {
      parsed.error = R2_TEXT("BELT_RUNNING"); return;
    }
    const JsonString lot = request["lotNo"].as<JsonString>();
    const JsonVariantConst recipeId = request["recipeId"], version = request["recipeVersion"];
    const JsonVariantConst speed = request["params"]["belt_speed_mm_s"];
    if (!validText(lot, MAX_LOT_BYTES) || !recipeId.is<long>() || recipeId.as<long>() <= 0 ||
        !version.is<long>() || version.as<long>() <= 0 || !speed.is<float>()) {
      parsed.error = R2_TEXT("INVALID_RECIPE"); return;
    }
    const float speedMmS = speed.as<float>();
    if (!(speedMmS >= MIN_SPEED_MM_S && speedMmS <= MAX_SPEED_MM_S) ||
        speedMmS != static_cast<byte>(speedMmS)) {
      parsed.error = R2_TEXT("SPEED_OUT_OF_RANGE"); return;
    }
    parsed.text = lot.c_str(); parsed.number = recipeId.as<long>();
    parsed.recipeVersion = version.as<long>(); parsed.speed = static_cast<byte>(speedMmS);
    return;
  }
  const bool supported = COMMAND_EQUALS(parsed.command, "MAIN_RUN") ||
      COMMAND_EQUALS(parsed.command, "SOFTWARE_STOP") ||
      COMMAND_EQUALS(parsed.command, "SOFTWARE_STOP_STATE?") ||
      COMMAND_EQUALS(parsed.command, "MAIN_STOP") || COMMAND_EQUALS(parsed.command, "AUX_RUN") ||
      COMMAND_EQUALS(parsed.command, "AUX_STOP") || COMMAND_EQUALS(parsed.command, "FEED") ||
      COMMAND_EQUALS(parsed.command, "CLEAR_FEED_FAULT") ||
      COMMAND_EQUALS(parsed.command, "RECOVER_PUSHER") ||
      COMMAND_EQUALS(parsed.command, "PUSHER_EXTEND") || COMMAND_EQUALS(parsed.command, "PUSHER_RETRACT") ||
      COMMAND_EQUALS(parsed.command, "AUX_CLAMP_OPEN") || COMMAND_EQUALS(parsed.command, "AUX_CLAMP_CLOSE") ||
      COMMAND_EQUALS(parsed.command, "AUX_CLAMP_STOP");
  if (!supported) parsed.error = R2_TEXT("UNSUPPORTED_COMMAND");
  else if (request.size() != 2) parsed.error = R2_TEXT("INVALID_REQUEST");
}

void replyState(const char* id, const char* target) {
  // Snapshot before the first byte: a full TX buffer still services all motion.
  const bool flags[] = {exitBlocked, mainPulseOutput(), auxPulseOutput(), auxLoadOccupied,
      ngExitBlocked, pusherOutput(), returnEstimated, feedRunning(), exitPassed};
  const byte recovering = recoverPusherActive, recoverRecord = findRecoverPusher(target);
  const unsigned long count = ngExitCount;
  R2Text fault = feedFault;
  R2Text feedFailure = feedError;
  const ClampState state = clampState;
  const byte active = clampActive, record = findClampRecord(target);
  const ClampResult result = record == NO_CLAMP_COMMAND ? ClampResult::Empty : clampRecords[record].result;
  R2JsonStream reply;
  reply.field(CLAMP_TEXT("cmdId"), id);
  reply.text(CLAMP_TEXT("type"), CLAMP_TEXT("STATE"));
  reply.field(CLAMP_TEXT("exitBlocked"), flags[0]);
  reply.field(CLAMP_TEXT("mainPulseOutput"), flags[1]);
  reply.field(CLAMP_TEXT("auxPulseOutput"), flags[2]);
  reply.field(CLAMP_TEXT("auxLoadOccupied"), flags[3]);
  reply.field(CLAMP_TEXT("ngExitCount"), count);
  reply.field(CLAMP_TEXT("ngExitBlocked"), flags[4]);
  reply.field(CLAMP_TEXT("stop"), static_cast<unsigned long>(softwareStopCode()));
  reply.field(CLAMP_TEXT("pusherOutput"), flags[5]);
  reply.text(CLAMP_TEXT("returnState"), flags[6] ? CLAMP_TEXT("ESTIMATED") : CLAMP_TEXT("UNKNOWN"));
  reply.field(CLAMP_TEXT("activeCmdId"), flags[7] ? static_cast<const char*>(feedId) :
      recovering != NO_RECOVER_PUSHER ? static_cast<const char*>(recoverPusherResults[recovering].id) : nullptr);
  if (fault) reply.text(CLAMP_TEXT("fault"), fault);
  else reply.field(CLAMP_TEXT("fault"), static_cast<const char*>(nullptr));
  const bool recipe = appliedLot[0] != '\0';
  reply.field(CLAMP_TEXT("lotNo"), recipe ? static_cast<const char*>(appliedLot) : nullptr);
  if (recipe) {
    reply.field(CLAMP_TEXT("recipeId"), appliedRecipeId);
    reply.field(CLAMP_TEXT("recipeVersion"), appliedRecipeVersion);
  } else {
    reply.field(CLAMP_TEXT("recipeId"), static_cast<const char*>(nullptr));
    reply.field(CLAMP_TEXT("recipeVersion"), static_cast<const char*>(nullptr));
  }
  if (appliedSpeed) reply.field(CLAMP_TEXT("belt_speed_mm_s"), static_cast<unsigned long>(appliedSpeed));
  else reply.field(CLAMP_TEXT("belt_speed_mm_s"), static_cast<const char*>(nullptr));
  reply.text(CLAMP_TEXT("clampState"), clampStateText(state));
  reply.text(CLAMP_TEXT("clampBasis"), clampBasisText(state));
  reply.field(CLAMP_TEXT("clampActiveCmdId"),
      active == NO_CLAMP_COMMAND ? nullptr : static_cast<const char*>(clampRecords[active].id));
  if (target) {
    reply.field(CLAMP_TEXT("targetCmdId"), target);
    if (record != NO_CLAMP_COMMAND) {
      reply.text(CLAMP_TEXT("targetStatus"), result == ClampResult::Running ? CLAMP_TEXT("RUNNING") :
          result == ClampResult::Done ? CLAMP_TEXT("DONE") : CLAMP_TEXT("ERR"));
    } else if (strcmp(target, feedId) == 0) {
      reply.text(CLAMP_TEXT("targetStatus"), flags[7] ? CLAMP_TEXT("RUNNING") :
          feedFailure ? CLAMP_TEXT("ERR") : CLAMP_TEXT("DONE"));
      reply.field(CLAMP_TEXT("exitPassed"), flags[8]);
    } else if (recoverRecord != NO_RECOVER_PUSHER) {
      reply.text(CLAMP_TEXT("targetStatus"), recoverRecord == recovering ? CLAMP_TEXT("RUNNING") :
          recoverPusherResults[recoverRecord].error ? CLAMP_TEXT("ERR") : CLAMP_TEXT("DONE"));
    } else reply.text(CLAMP_TEXT("targetStatus"), CLAMP_TEXT("UNKNOWN"));
  }
  reply.end();
}

void handleRequest() {
  R2UsbRequest request;
  parseRequest(request);
  if (request.error) { replyError(request.id, request.error); return; }
  const char* command = request.command;
  checkSoftwareStop();
  if (!COMMAND_EQUALS(command, "LCD_DISPLAY") &&
      ((lcdRequestId[0] && !strcmp(request.id, lcdRequestId)) ||
       (lcdInitSeen && receiptIdEquals(LCD_INIT_RECEIPT_ADDRESS, request.id)))) {
    replyError(request.id, R2_TEXT("CMD_ID_CONFLICT")); return;
  }
  if (COMMAND_EQUALS(command, "SOFTWARE_STOP_STATE?")) { replySoftwareStop(request.id, true); return; }
  if (COMMAND_EQUALS(command, "SOFTWARE_STOP")) { handleSoftwareStop(request.id); return; }
  if (COMMAND_EQUALS(command, "SOFTWARE_STOP_RESET")) { handleSoftwareStopReset(request.id, request.text); return; }
  if (COMMAND_EQUALS(command, "LCD_SESSION?")) { handleLcdSession(request.id); return; }
  if (COMMAND_EQUALS(command, "LCD_DISPLAY")) { handleLcd(request.id, request.number, request.text, request.target); return; }
  if (COMMAND_EQUALS(command, "STATE?")) { noteLcdQuery(); replyState(request.id, request.target); return; }
  if (motionStopRequested() && !COMMAND_EQUALS(command, "MAIN_STOP") &&
      !COMMAND_EQUALS(command, "AUX_STOP") && !COMMAND_EQUALS(command, "AUX_CLAMP_STOP")) {
    replyError(request.id, R2_TEXT("STOP_LOCKED")); return;
  }
  if (isManualSpeedId(request.id) && !COMMAND_EQUALS(command, "MAIN_SET_SPEED")) {
    replyError(request.id, R2_TEXT("CMD_ID_CONFLICT")); return;
  }
  if (COMMAND_EQUALS(command, "AUX_CLAMP_OPEN")) { handleClamp(request.id, ClampCommand::Open); return; }
  if (COMMAND_EQUALS(command, "AUX_CLAMP_CLOSE")) { handleClamp(request.id, ClampCommand::Close); return; }
  if (COMMAND_EQUALS(command, "AUX_CLAMP_STOP")) { handleClamp(request.id, ClampCommand::Stop); return; }
  if (findClampRecord(request.id) != NO_CLAMP_COMMAND) {
    replyClampError(request.id, CLAMP_TEXT("CMD_ID_CONFLICT")); return;
  }
  if (COMMAND_EQUALS(command, "RECOVER_PUSHER")) { handleRecoverPusher(request.id, PusherCommand::Recover); return; }
  if (COMMAND_EQUALS(command, "PUSHER_EXTEND")) { handleRecoverPusher(request.id, PusherCommand::Extend); return; }
  if (COMMAND_EQUALS(command, "PUSHER_RETRACT")) { handleRecoverPusher(request.id, PusherCommand::Retract); return; }
  if (findRecoverPusher(request.id) != NO_RECOVER_PUSHER) {
    replyError(request.id, R2_TEXT("CMD_ID_CONFLICT")); return;
  }
  if (COMMAND_EQUALS(command, "APPLY_RECIPE")) { handleRecipe(request); return; }
  if (COMMAND_EQUALS(command, "MAIN_SET_SPEED")) { handleManualSpeed(request); return; }
  if (COMMAND_EQUALS(command, "FEED")) { handleFeed(request.id); return; }
  if (COMMAND_EQUALS(command, "CLEAR_FEED_FAULT")) { handleClearFeedFault(request.id); return; }
  const bool main = COMMAND_EQUALS(command, "MAIN_RUN") || COMMAND_EQUALS(command, "MAIN_STOP");
  const bool run = COMMAND_EQUALS(command, "MAIN_RUN") || COMMAND_EQUALS(command, "AUX_RUN");
  handleBelt(request.id, main, run);
}

void setup() {
  // Start with every motor output inactive.
  setOutput(MAIN_PULSE_PIN, HIGH);
  setOutput(MAIN_DIR_PIN, LOW);
  setOutput(AUX_IA_PIN, LOW);
  setOutput(AUX_IB_PIN, LOW);
  setOutput(ACT_IN1_PIN, LOW);
  setOutput(ACT_IN2_PIN, LOW);

  noInterrupts();
  TIMSK1 = 0;
  TCCR1A = 0;
  TCCR1B = 0;
  TCNT1 = 0;
  OCR1A = speedToCompare(BASE_SPEED_MM_S);
  TCCR1B = _BV(WGM12) | _BV(CS11);
  interrupts();

  pinMode(EXIT_IR_PIN, INPUT_PULLUP);
  rawExitBlocked = exitBlocked = digitalRead(EXIT_IR_PIN) == LOW;
  exitChangedAt = millis();
  pinMode(AUX_LOAD_IR_PIN, INPUT_PULLUP);
  rawAuxLoadOccupied = auxLoadOccupied = digitalRead(AUX_LOAD_IR_PIN) == AUX_LOAD_DETECTED_LEVEL;
  auxLoadChangedAt = millis();
  pinMode(NG_EXIT_IR_PIN, INPUT_PULLUP);
  rawNgExitBlocked = ngExitBlocked = digitalRead(NG_EXIT_IR_PIN) == NG_EXIT_DETECTED_LEVEL;
  ngExitChangedAt = millis();
  // An object already blocking the exit at boot is not a new complete passage.
  ngExitPassageStarted = false;
  ngExitCount = 0;
  // Pusher position is estimated at boot unless a retraction was cut by a reset.
  returnEstimated = readRecoverMarker() == RECOVER_MARKER_CLEAR;
  Serial.begin(115200);
  clearFeedFaultValid = 0; nextClearFeedFaultResult = 0;
  manualSpeedValid = false;
  beginClamp();
  beginSoftwareStop();
  beginLcd();
}

void receiveInput() {
  // Callers already service the stop latch. Keep this bounded RX drain short;
  // the pin-change IRQ cuts motor outputs even while the batch is being read.
  for (byte received = 0; received < 16 && !inputReady && Serial.available(); ++received) {
    const char value = Serial.read();
    if (value == '\n') inputReady = true;
    else if (!discardLine) {
      if (inputLength < sizeof(inputLine) - 1) inputLine[inputLength++] = value;
      else discardLine = true;
    }
  }
}

void loop() {
  checkSoftwareStop();
  serviceSoftwareStop();
  checkSensors();
  checkFeed();
  checkRecoverPusher();
  checkClamp();
  if (feedResultPending) {
    feedResultPending = false;
    replyFeedResult();
  }
  if (recoverPusherPending != NO_RECOVER_PUSHER) {
    const byte slot = recoverPusherPending;
    recoverPusherPending = NO_RECOVER_PUSHER;
    replyRecoverPusher(slot);
  }
  for (byte i = 0; i < CLAMP_CACHE_SIZE; ++i) {
    if (clampRecords[i].pending) replyClampResult(i);
  }
  if (!inputReady && Serial.available() == 0) { serviceLcd(); return; }
  receiveInput();
  if (inputReady) {
    handlingRequest = true;
    if (discardLine) {
      replyError(nullptr, R2_TEXT("LINE_TOO_LONG"));
    } else if (inputLength > 0) {
      inputLine[inputLength] = '\0';
      handleRequest();
    }
    handlingRequest = false;
    inputReady = false;
    inputLength = 0;
    discardLine = false;
  }
}
