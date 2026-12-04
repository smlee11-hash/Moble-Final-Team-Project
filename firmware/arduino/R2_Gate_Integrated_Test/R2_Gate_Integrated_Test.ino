// R2 김승환 — Timer2 고정부 시험용 통합본, 2026-12-03.
// Base: R2-kimseunghwan @ 6124bd440365f51eda4c3f989def8c96c9195764
// NOT the official firmware. No R1/R2 gate protocol has been agreed.
// All TEST_GATE_* names/fields and settling interval are bench-only.
// No position feedback: OPEN/CLOSED are estimates; positionConfirmed is false.
// Startup commands the original closed angles. Test unloaded first.
#include <Arduino.h>
#include <avr/interrupt.h>
#include <ArduinoJson.h>
#include <string.h>

// Local bench prototype. Official R1/R2 gate protocol: undecided.
// Uses the Timer2 pulse generator physically checked in stage 1.
#if defined(__AVR__) && !defined(R2_GATE_HOST_TEST)
#include <Arduino.h>
#include <avr/interrupt.h>
#include <util/atomic.h>

#if !defined(__AVR_ATmega328P__) || F_CPU != 16000000UL
#error "This test is for a 16 MHz ATmega328P Arduino UNO."
#endif

// A0 = PC0 (left), A1 = PC1 (right).
// Timer2: prescaler 8 -> 0.5 us per tick.
const uint16_t SERVO_FRAME_TICKS = 40000;  // 20 ms
volatile uint16_t servoLeftTicks = 3000;
volatile uint16_t servoRightTicks = 3000;

static uint16_t frameLeftTicks = 3000;
static uint16_t frameRightTicks = 3000;
static uint16_t servoTicksRemaining = 0;
static uint8_t servoPhase = 0;

// Keep every scheduled interval at least 32 us long.
// OCR2A is advanced from its previous value, so chunking does not
// accumulate the execution time of the interrupt handler.
static inline void scheduleServoChunk() {
  uint16_t chunk = servoTicksRemaining;
  if (chunk > 256) {
    chunk = (chunk < 320) ? chunk - 64 : 256;
  }
  servoTicksRemaining -= chunk;
  OCR2A = uint8_t(OCR2A + chunk);
}

static inline void scheduleServoTicks(uint16_t ticks) {
  servoTicksRemaining = ticks;
  scheduleServoChunk();
}

ISR(TIMER2_COMPA_vect) {
  if (servoTicksRemaining != 0) {
    scheduleServoChunk();
    return;
  }

  if (servoPhase == 0) {
    frameLeftTicks = servoLeftTicks;
    frameRightTicks = servoRightTicks;
    PORTC |= _BV(PC0);
    servoPhase = 1;
    scheduleServoTicks(frameLeftTicks);
  } else if (servoPhase == 1) {
    PORTC &= ~_BV(PC0);
    PORTC |= _BV(PC1);
    servoPhase = 2;
    scheduleServoTicks(frameRightTicks);
  } else {
    PORTC &= ~_BV(PC1);
    servoPhase = 0;
    scheduleServoTicks(
        SERVO_FRAME_TICKS - frameLeftTicks - frameRightTicks);
  }
}

void writeServoAngles(int leftAngle, int rightAngle) {
  leftAngle = constrain(leftAngle, 0, 180);
  rightAngle = constrain(rightAngle, 0, 180);

  // Same default angle mapping as Servo.h: 544 .. 2400 us.
  uint16_t leftTicks =
      uint16_t(map(leftAngle, 0, 180, 544, 2400)) * 2;
  uint16_t rightTicks =
      uint16_t(map(rightAngle, 0, 180, 544, 2400)) * 2;

  ATOMIC_BLOCK(ATOMIC_RESTORESTATE) {
    servoLeftTicks = leftTicks;
    servoRightTicks = rightTicks;
  }
}

void beginServoTimer2() {
  digitalWrite(A0, LOW);
  digitalWrite(A1, LOW);
  pinMode(A0, OUTPUT);
  pinMode(A1, OUTPUT);

  ATOMIC_BLOCK(ATOMIC_RESTORESTATE) {
    TCCR2B = 0;
    TIMSK2 = 0;
    TCCR2A = 0;  // Normal mode
    TCNT2 = 0;
    OCR2A = 128;
    servoTicksRemaining = 0;
    servoPhase = 0;
    TIFR2 = _BV(OCF2A) | _BV(OCF2B) | _BV(TOV2);
    TIMSK2 = _BV(OCIE2A);
    TCCR2B = _BV(CS21);  // Prescaler 8
  }
}

#else
// Logic-only host test adapter; it does not simulate physical servo position.
void writeServoAngles(int, int) {}
void beginServoTimer2() {}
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

char inputLine[320];
size_t inputLength = 0;
bool discardLine = false;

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
const char* feedError = nullptr;
const char* feedFault = nullptr;

struct ClearFeedFaultResult {
  char id[MAX_ID_BYTES + 1];
  const char* error;
};

constexpr byte CLEAR_FEED_FAULT_CACHE_SIZE = 4;
// Keep the most recent results. A retry does not refresh the insertion order.
ClearFeedFaultResult clearFeedFaultResults[CLEAR_FEED_FAULT_CACHE_SIZE] = {};
byte nextClearFeedFaultResult = 0;

ISR(TIMER1_COMPA_vect) {
  PIND = _BV(PD2);
}

bool mainPulseOutput() {
  return (TIMSK1 & _BV(OCIE1A)) != 0;
}

void startMain() {
  if (mainPulseOutput()) return;

  noInterrupts();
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
  digitalWrite(AUX_IB_PIN, LOW);
#ifdef __AVR__
  analogWrite(AUX_IA_PIN, AUX_PWM);
#else
  digitalWrite(AUX_IA_PIN, AUX_PWM > 0 ? HIGH : LOW);
#endif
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

void checkFeed();
void checkTestGate();

struct SerialReplyWriter {
  size_t write(uint8_t value) {
    while (Serial.availableForWrite() == 0) {
      checkSensors();
      checkFeed();
      checkTestGate();
    }
    return Serial.write(value);
  }

  size_t write(const uint8_t* values, size_t count) {
    for (size_t i = 0; i < count; ++i) write(values[i]);
    return count;
  }
};

void writeReply(const JsonDocument& reply) {
  SerialReplyWriter writer;
  serializeJson(reply, writer);
  writer.write('\n');
}

void replyError(const char* id, const char* reason) {
  StaticJsonDocument<JSON_OBJECT_SIZE(3)> reply;
  reply["cmdId"] = id;
  reply["status"] = "ERR";
  reply["reason"] = reason;
  writeReply(reply);
}

void replyAck(const char* id) {
  StaticJsonDocument<JSON_OBJECT_SIZE(2)> reply;
  reply["cmdId"] = id;
  reply["status"] = "ACK";
  writeReply(reply);
}

bool feedRunning() {
  return feedPhase != FeedPhase::Idle;
}

bool pusherOutput() {
  return feedPhase == FeedPhase::Extending || feedPhase == FeedPhase::Retracting;
}

void drivePusher(bool extend) {
  stopPusher();
  digitalWrite(extend ? ACT_IN2_PIN : ACT_IN1_PIN, HIGH);
}

void replyFeedResult() {
  if (feedError) {
    replyError(feedId, feedError);
    return;
  }

  StaticJsonDocument<JSON_OBJECT_SIZE(5)> reply;
  reply["cmdId"] = static_cast<const char*>(feedId);
  reply["status"] = "DONE";
  reply["exitPassed"] = exitPassed;
  reply["pusherOutput"] = false;
  reply["returnState"] = "ESTIMATED";
  writeReply(reply);
}

void finishFeed(const char* error) {
  stopPusher();
  feedPhase = FeedPhase::Idle;
  feedError = error;
  feedFault = error;
  feedResultPending = true;
}

void cancelFeed() {
  if (!feedRunning()) return;
  finishFeed("FEED_CANCELED");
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
        finishFeed("EXIT_TIMEOUT");
      }
      break;
    case FeedPhase::Idle:
      break;
  }
}

void handleFeed(const char* id) {
  if (strcmp(id, feedId) == 0) {
    replyAck(id);
    if (!feedRunning()) replyFeedResult();
    return;
  }
  if (appliedLot[0] == '\0' || feedRunning() || !returnEstimated || feedFault ||
      !mainPulseOutput() || exitBlocked || rawExitBlocked) {
    replyError(id, "NOT_READY");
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

const char* checkClearFeedFault() {
  if (feedRunning()) return "FEED_ACTIVE";
  if (mainPulseOutput() || auxPulseOutput())
    return "BELT_RUNNING";
  if (digitalRead(ACT_IN1_PIN) == HIGH || digitalRead(ACT_IN2_PIN) == HIGH) return "PUSHER_OUTPUT_ON";
  if (exitBlocked || rawExitBlocked || digitalRead(EXIT_IR_PIN) == LOW) return "EXIT_BLOCKED";
  if (!returnEstimated) return "RETURN_UNCONFIRMED";
  return nullptr;
}

void replyClearFeedFault(const char* id, const char* error) {
  if (error) {
    replyError(id, error);
    return;
  }
  StaticJsonDocument<JSON_OBJECT_SIZE(2)> reply;
  reply["cmdId"] = id;
  reply["status"] = "DONE";
  writeReply(reply);
}

void handleClearFeedFault(const char* id) {
  for (const auto& prior : clearFeedFaultResults) {
    if (strcmp(id, prior.id) == 0) {
      replyClearFeedFault(id, prior.error);
      return;
    }
  }
  auto& result = clearFeedFaultResults[nextClearFeedFaultResult];
  nextClearFeedFaultResult = (nextClearFeedFaultResult + 1) % CLEAR_FEED_FAULT_CACHE_SIZE;
  strcpy(result.id, id);
  result.error = checkClearFeedFault();
  if (!result.error) feedFault = nullptr;
  replyClearFeedFault(id, result.error);
}


/* TEST ONLY: gate command names/fields/timing are not a team contract.
   R1/R2 agreement is still required. No position sensor is connected.
   DONE means commanded angles plus a bench settling interval, not feedback. */
#if defined(R2_GATE_HOST_TEST)
using TestGateText = const char*;
#define TEST_GATE_TEXT(text) text
#else
using TestGateText = const __FlashStringHelper*;
#define TEST_GATE_TEXT(text) F(text)
#endif

// Explicit declarations keep Arduino's generated prototypes after this alias.
TestGateText testGateStateText();
void replyTestGateError(const char* id, TestGateText reason);

constexpr byte TEST_LEFT_CLOSE = 170;
constexpr byte TEST_RIGHT_CLOSE = 160;
constexpr byte TEST_LEFT_OPEN = 68;
constexpr byte TEST_RIGHT_OPEN = 58;
constexpr unsigned long TEST_GATE_STEP_MS = 25;
constexpr unsigned long TEST_GATE_SETTLE_MS = 300;  // Bench value only.
constexpr byte TEST_GATE_ID_MAX_BYTES = 16;  // Bench IDs only; legacy IDs stay 64.

enum class TestGateState : byte {
  Unknown, Opening, Closing, OpenEstimated, ClosedEstimated, HeldUnknown
};
enum class TestGateResult : byte { None, Running, Done, Cancelled };
TestGateState testGateState = TestGateState::Unknown;
TestGateResult testGateResult = TestGateResult::None;
byte testGateLeftNow = TEST_LEFT_CLOSE;
byte testGateRightNow = TEST_RIGHT_CLOSE;
bool testGateTargetOpen = false;
bool testGateSettling = false;
bool testGateResultPending = false;
bool testGateRequestPending = false;
unsigned long testGateLastStep = 0;
unsigned long testGateSettledAt = 0;
char testGateId[TEST_GATE_ID_MAX_BYTES + 1] = {};

TestGateText testGateStateText() {
  switch (testGateState) {
    case TestGateState::Opening: return TEST_GATE_TEXT("OPENING");
    case TestGateState::Closing: return TEST_GATE_TEXT("CLOSING");
    case TestGateState::OpenEstimated: return TEST_GATE_TEXT("OPEN_ESTIMATED");
    case TestGateState::ClosedEstimated: return TEST_GATE_TEXT("CLOSED_ESTIMATED");
    case TestGateState::HeldUnknown: return TEST_GATE_TEXT("HELD_UNKNOWN");
    default: return TEST_GATE_TEXT("UNKNOWN");
  }
}

bool testGateAllowsAux() {
  return testGateState == TestGateState::OpenEstimated &&
         testGateResult != TestGateResult::Running;
}

void replyTestGateError(const char* id, TestGateText reason) {
  StaticJsonDocument<JSON_OBJECT_SIZE(3) + 32> reply;
  reply["cmdId"] = id;
  reply["status"] = "ERR";
  reply["reason"] = reason;
  writeReply(reply);
}

void replyTestGateDone(const char* id) {
  StaticJsonDocument<JSON_OBJECT_SIZE(5) + 64> reply;
  reply["cmdId"] = id;
  reply["status"] = "DONE";
  reply[TEST_GATE_TEXT("testOnly")] = true;
  reply[TEST_GATE_TEXT("state")] = testGateStateText();
  reply[TEST_GATE_TEXT("positionConfirmed")] = false;
  writeReply(reply);
}

void replyTestGateState(const char* id) {
  StaticJsonDocument<JSON_OBJECT_SIZE(7) + 96> reply;
  reply["cmdId"] = id;
  reply["type"] = TEST_GATE_TEXT("TEST_GATE_STATE");
  reply[TEST_GATE_TEXT("state")] = testGateStateText();
  reply[TEST_GATE_TEXT("positionConfirmed")] = false;
  reply[TEST_GATE_TEXT("left")] = testGateLeftNow;
  reply[TEST_GATE_TEXT("right")] = testGateRightNow;
  reply[TEST_GATE_TEXT("testOnly")] = true;
  writeReply(reply);
}

// Pure update: never serialize a reply here. This also runs while UART TX
// is full, so sensor/feed/gate progress continues without nested JSON pools.
void checkTestGate() {
  if (testGateResult != TestGateResult::Running) return;
  const unsigned long now = millis();

  if (testGateSettling) {
    if (now - testGateSettledAt >= TEST_GATE_SETTLE_MS) {
      testGateState = testGateTargetOpen
          ? TestGateState::OpenEstimated : TestGateState::ClosedEstimated;
      testGateResult = TestGateResult::Done;
      testGateResultPending = true;
    }
    return;
  }

  const byte leftTarget = testGateTargetOpen ? TEST_LEFT_OPEN : TEST_LEFT_CLOSE;
  const byte rightTarget = testGateTargetOpen ? TEST_RIGHT_OPEN : TEST_RIGHT_CLOSE;
  if (now - testGateLastStep < TEST_GATE_STEP_MS) return;
  testGateLastStep = now;
  if (testGateLeftNow != leftTarget)
    testGateLeftNow += testGateLeftNow < leftTarget ? 1 : -1;
  if (testGateRightNow != rightTarget)
    testGateRightNow += testGateRightNow < rightTarget ? 1 : -1;
  writeServoAngles(testGateLeftNow, testGateRightNow);

  if (testGateLeftNow == leftTarget && testGateRightNow == rightTarget) {
    testGateSettling = true;
    testGateSettledAt = now;
  }
}

void replyTestGateCompletion() {
  testGateResultPending = false;
  if (testGateResult == TestGateResult::Cancelled)
    replyTestGateError(testGateId, TEST_GATE_TEXT("TEST_CANCELLED"));
  else
    replyTestGateDone(testGateId);
}

void handleTestGateMove(const char* id, bool open) {
  if (testGateId[0] != '\0' && strcmp(testGateId, id) == 0) {
    if (testGateTargetOpen != open) {
      replyTestGateError(id, TEST_GATE_TEXT("CMD_ID_CONFLICT"));
      return;
    }
    replyAck(id);
    if (testGateResult == TestGateResult::Done ||
        testGateResult == TestGateResult::Cancelled)
      replyTestGateCompletion();
    return;
  }
  if (testGateResult == TestGateResult::Running) {
    replyTestGateError(id, TEST_GATE_TEXT("TEST_GATE_BUSY"));
    return;
  }
  if (auxPulseOutput()) {
    replyTestGateError(id, TEST_GATE_TEXT("TEST_AUX_RUNNING"));
    return;
  }
  replyAck(id);
  strcpy(testGateId, id);
  testGateTargetOpen = open;
  testGateSettling = false;
  testGateResultPending = false;
  testGateLastStep = millis();
  testGateState = open ? TestGateState::Opening : TestGateState::Closing;
  testGateResult = TestGateResult::Running;
}

void handleTestGateRequest(const char* id, const char* command) {
  if (COMMAND_EQUALS(command, "TEST_GATE_STATE")) {
    replyTestGateState(id);
  } else if (COMMAND_EQUALS(command, "TEST_GATE_HOLD")) {
    // Hold the last commanded angles, keep servo power/pulses, stop AUX.
    stopAux();
    testGateState = TestGateState::HeldUnknown;
    testGateSettling = false;
    const bool cancelled = testGateResult == TestGateResult::Running;
    if (cancelled) testGateResult = TestGateResult::Cancelled;
    replyAck(id);
    if (cancelled) replyTestGateCompletion();
    replyTestGateDone(id);
  } else {
    handleTestGateMove(id, COMMAND_EQUALS(command, "TEST_GATE_OPEN"));
  }
}

void beginTestGate() {
  testGateState = TestGateState::Unknown;
  testGateResult = TestGateResult::None;
  testGateLeftNow = TEST_LEFT_CLOSE;
  testGateRightNow = TEST_RIGHT_CLOSE;
  testGateTargetOpen = false;
  testGateSettling = false;
  testGateResultPending = false;
  testGateRequestPending = false;
  testGateId[0] = '\0';
  writeServoAngles(testGateLeftNow, testGateRightNow);
  beginServoTimer2();
}

void handleBelt(const char* id, bool mainBelt, bool run) {
  if (!mainBelt && run && !testGateAllowsAux()) {
    stopAux();
    replyAck(id);
    replyTestGateError(id, TEST_GATE_TEXT("TEST_GATE_NOT_OPEN"));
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

  StaticJsonDocument<JSON_OBJECT_SIZE(4)> reply;
  reply["cmdId"] = id;
  reply["status"] = "DONE";
  reply["belt"] = mainBelt ? "MAIN" : "AUX";
  reply["pulseOutput"] = mainBelt ? mainPulseOutput() : auxPulseOutput();
  writeReply(reply);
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

void addRecipe(JsonDocument& reply) {
  if (appliedLot[0] != '\0') {
    reply["lotNo"] = static_cast<const char*>(appliedLot);
    reply["recipeId"] = appliedRecipeId;
    reply["recipeVersion"] = appliedRecipeVersion;
    reply["belt_speed_mm_s"] = appliedSpeed;
  } else {
    reply["lotNo"] = nullptr;
    reply["recipeId"] = nullptr;
    reply["recipeVersion"] = nullptr;
    reply["belt_speed_mm_s"] = nullptr;
  }
}

void handleRecipe(const char* id, const JsonDocument& request) {
  if (mainPulseOutput() || auxPulseOutput() || feedRunning()) {
    replyError(id, "BELT_RUNNING");
    return;
  }

  const JsonString lot = request["lotNo"].as<JsonString>();
  const JsonVariantConst recipeId = request["recipeId"];
  const JsonVariantConst version = request["recipeVersion"];
  const JsonVariantConst speed = request["params"]["belt_speed_mm_s"];
  if (!validText(lot, MAX_LOT_BYTES) || !recipeId.is<long>() || recipeId.as<long>() <= 0 ||
      !version.is<long>() || version.as<long>() <= 0 || !speed.is<float>()) {
    replyError(id, "INVALID_RECIPE");
    return;
  }

  const float speedMmS = speed.as<float>();
  if (!(speedMmS >= MIN_SPEED_MM_S && speedMmS <= MAX_SPEED_MM_S) ||
      speedMmS != static_cast<byte>(speedMmS)) {
    replyError(id, "SPEED_OUT_OF_RANGE");
    return;
  }

  replyAck(id);
  strcpy(appliedLot, lot.c_str());
  appliedRecipeId = recipeId.as<long>();
  appliedRecipeVersion = version.as<long>();
  appliedSpeed = static_cast<byte>(speedMmS);
  OCR1A = speedToCompare(speedMmS);

  StaticJsonDocument<JSON_OBJECT_SIZE(8)> reply;
  reply["cmdId"] = id;
  reply["status"] = "DONE";
  addRecipe(reply);
  reply["mainPulseOutput"] = mainPulseOutput();
  reply["auxPulseOutput"] = auxPulseOutput();
  writeReply(reply);
}

// STATE is serialized only after this parser has returned, so its JSON pool
// does not share the UNO stack with the request document.
bool handleRequestOrReadState(const char*& stateId, const char*& stateTarget) {
  StaticJsonDocument<JSON_OBJECT_SIZE(8) + JSON_OBJECT_SIZE(2)> request;
  if (deserializeJson(request, inputLine, inputLength, DeserializationOption::NestingLimit(3)) ||
      !request.is<JsonObject>()) {
    replyError(nullptr, "INVALID_JSON");
    return false;
  }

  const JsonString requestId = request["cmdId"].as<JsonString>();
  const char* id = requestId.c_str();
  const JsonString commandValue = request["cmd"].as<JsonString>();
  if (!validText(requestId, MAX_ID_BYTES) || !validText(commandValue, 16)) {
    replyError(validText(requestId, MAX_ID_BYTES) ? id : nullptr, "INVALID_REQUEST");
    return false;
  }
  const char* command = commandValue.c_str();
  const bool gateCommand =
      COMMAND_EQUALS(command, "TEST_GATE_OPEN") ||
      COMMAND_EQUALS(command, "TEST_GATE_CLOSE") ||
      COMMAND_EQUALS(command, "TEST_GATE_HOLD") ||
      COMMAND_EQUALS(command, "TEST_GATE_STATE");
  if (gateCommand) {
    if (request.size() != 2 || !validText(requestId, TEST_GATE_ID_MAX_BYTES)) {
      replyError(id, "INVALID_REQUEST");
    } else {
      stateId = id;
      stateTarget = command;
      testGateRequestPending = true;
      return true;
    }
    return false;
  }
  const bool mainRun = COMMAND_EQUALS(command, "MAIN_RUN");
  const bool auxRun = COMMAND_EQUALS(command, "AUX_RUN");
  const bool auxStop = COMMAND_EQUALS(command, "AUX_STOP");
  if (mainRun || auxRun || auxStop || COMMAND_EQUALS(command, "MAIN_STOP")) {
    if (request.size() != 2) {
      replyError(id, "INVALID_REQUEST");
    } else {
      handleBelt(id, !(auxRun || auxStop), mainRun || auxRun);
    }
    return false;
  }
  if (COMMAND_EQUALS(command, "FEED")) {
    if (request.size() == 2) {
      handleFeed(id);
    } else {
      replyError(id, "INVALID_REQUEST");
    }
    return false;
  }
  if (COMMAND_EQUALS(command, "CLEAR_FEED_FAULT")) {
    if (request.size() == 2) {
      handleClearFeedFault(id);
    } else {
      replyError(id, "INVALID_REQUEST");
    }
    return false;
  }
  if (COMMAND_EQUALS(command, "APPLY_RECIPE")) {
    handleRecipe(id, request);
    return false;
  }
  if (!COMMAND_EQUALS(command, "STATE?")) {
    replyError(id, "UNSUPPORTED_COMMAND");
    return false;
  }

  const JsonString targetId = request["targetCmdId"].as<JsonString>();
  const char* target = targetId.c_str();
  if (request.containsKey("targetCmdId") && !validText(targetId, MAX_ID_BYTES)) {
    replyError(id, "INVALID_REQUEST");
    return false;
  }

  // Zero-copy parsing leaves both strings in inputLine, valid until next RX.
  stateId = id;
  stateTarget = target;
  return true;
}

void replyState(const char* id, const char* target) {
  StaticJsonDocument<JSON_OBJECT_SIZE(19)> reply;
  reply["cmdId"] = id;
  reply["type"] = "STATE";
  reply["exitBlocked"] = exitBlocked;
  reply["mainPulseOutput"] = mainPulseOutput();
  reply["auxPulseOutput"] = auxPulseOutput();
  reply["auxLoadOccupied"] = auxLoadOccupied;
  reply["ngExitCount"] = ngExitCount;
  reply["ngExitBlocked"] = ngExitBlocked;
  reply["pusherOutput"] = pusherOutput();
  reply["returnState"] = returnEstimated ? "ESTIMATED" : "UNKNOWN";
  reply["activeCmdId"] = feedRunning() ? static_cast<const char*>(feedId) : nullptr;
  reply["fault"] = feedFault;
  addRecipe(reply);
  if (target) {
    reply["targetCmdId"] = target;
    if (strcmp(target, feedId) != 0) {
      reply["targetStatus"] = "UNKNOWN";
    } else if (feedRunning()) {
      reply["targetStatus"] = "RUNNING";
      reply["exitPassed"] = exitPassed;
    } else {
      reply["targetStatus"] = feedError ? "ERR" : "DONE";
      reply["exitPassed"] = exitPassed;
    }
  }
  writeReply(reply);
}

void handleRequest() {
  const char* id = nullptr;
  const char* target = nullptr;
  if (handleRequestOrReadState(id, target)) {
    if (testGateRequestPending) {
      testGateRequestPending = false;
      handleTestGateRequest(id, target);
    } else {
      replyState(id, target);
    }
  }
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
  Serial.begin(115200);
  beginTestGate();
}

void loop() {
  checkSensors();
  checkFeed();
  checkTestGate();
  if (feedResultPending) {
    feedResultPending = false;
    replyFeedResult();
  }
  if (testGateResultPending) replyTestGateCompletion();
  if (Serial.available() == 0) return;

  const char value = Serial.read();
  if (value == '\n') {
    if (discardLine) {
      replyError(nullptr, "LINE_TOO_LONG");
    } else if (inputLength > 0) {
      inputLine[inputLength] = '\0';
      handleRequest();
    }
    inputLength = 0;
    discardLine = false;
  } else if (!discardLine) {
    if (inputLength < sizeof(inputLine) - 1) {
      inputLine[inputLength++] = value;
    } else {
      discardLine = true;
    }
  }
}

