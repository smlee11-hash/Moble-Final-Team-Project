#include <Arduino.h>
#include <avr/interrupt.h>
#include <ArduinoJson.h>
#include <string.h>
#include "R2UsbRequest.h"
#include "R2ClampTimer2.h"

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
void checkClamp();

struct SerialReplyWriter {
  size_t write(uint8_t value) {
    // Service motion for every byte, including writers/backends that release
    // a TX slot while availableForWrite() is checked.
    do {
      checkSensors();
      checkFeed();
      checkClamp();
    } while (Serial.availableForWrite() == 0);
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

#include "R2Clamp.h"

void handleBelt(const char* id, bool mainBelt, bool run) {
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

void handleRecipe(const R2UsbRequest& request) {
  replyAck(request.id);
  strcpy(appliedLot, request.lot);
  appliedRecipeId = request.recipeId;
  appliedRecipeVersion = request.recipeVersion;
  appliedSpeed = request.speed;
  OCR1A = speedToCompare(request.speed);
  StaticJsonDocument<JSON_OBJECT_SIZE(8)> reply;
  reply["cmdId"] = request.id;
  reply["status"] = "DONE";
  addRecipe(reply);
  reply["mainPulseOutput"] = mainPulseOutput();
  reply["auxPulseOutput"] = auxPulseOutput();
  writeReply(reply);
}

// Destroy the request pool before serializing any response, to leave stack
// room for 64-byte IDs, replay records, and the AVR interrupt handlers.
void parseRequest(R2UsbRequest& parsed) {
  StaticJsonDocument<JSON_OBJECT_SIZE(8) + JSON_OBJECT_SIZE(2)> request;
  if (deserializeJson(request, inputLine, inputLength, DeserializationOption::NestingLimit(3)) ||
      !request.is<JsonObject>()) {
    parsed.error = "INVALID_JSON"; return;
  }
  const JsonString id = request["cmdId"].as<JsonString>();
  const JsonString command = request["cmd"].as<JsonString>();
  if (!validText(id, MAX_ID_BYTES) || !validText(command, 16)) {
    parsed.id = validText(id, MAX_ID_BYTES) ? id.c_str() : nullptr;
    parsed.error = "INVALID_REQUEST"; return;
  }
  parsed.id = id.c_str();
  parsed.command = command.c_str();
  if (COMMAND_EQUALS(parsed.command, "STATE?")) {
    const JsonString target = request["targetCmdId"].as<JsonString>();
    if (request.containsKey("targetCmdId") && !validText(target, MAX_ID_BYTES))
      parsed.error = "INVALID_REQUEST";
    else parsed.target = target.c_str();
    return;
  }
  if (COMMAND_EQUALS(parsed.command, "APPLY_RECIPE")) {
    if (mainPulseOutput() || auxPulseOutput() || feedRunning()) {
      parsed.error = "BELT_RUNNING"; return;
    }
    const JsonString lot = request["lotNo"].as<JsonString>();
    const JsonVariantConst recipeId = request["recipeId"], version = request["recipeVersion"];
    const JsonVariantConst speed = request["params"]["belt_speed_mm_s"];
    if (!validText(lot, MAX_LOT_BYTES) || !recipeId.is<long>() || recipeId.as<long>() <= 0 ||
        !version.is<long>() || version.as<long>() <= 0 || !speed.is<float>()) {
      parsed.error = "INVALID_RECIPE"; return;
    }
    const float speedMmS = speed.as<float>();
    if (!(speedMmS >= MIN_SPEED_MM_S && speedMmS <= MAX_SPEED_MM_S) ||
        speedMmS != static_cast<byte>(speedMmS)) {
      parsed.error = "SPEED_OUT_OF_RANGE"; return;
    }
    parsed.lot = lot.c_str(); parsed.recipeId = recipeId.as<long>();
    parsed.recipeVersion = version.as<long>(); parsed.speed = static_cast<byte>(speedMmS);
    return;
  }
  const bool supported = COMMAND_EQUALS(parsed.command, "MAIN_RUN") ||
      COMMAND_EQUALS(parsed.command, "MAIN_STOP") || COMMAND_EQUALS(parsed.command, "AUX_RUN") ||
      COMMAND_EQUALS(parsed.command, "AUX_STOP") || COMMAND_EQUALS(parsed.command, "FEED") ||
      COMMAND_EQUALS(parsed.command, "CLEAR_FEED_FAULT") ||
      COMMAND_EQUALS(parsed.command, "AUX_CLAMP_OPEN") || COMMAND_EQUALS(parsed.command, "AUX_CLAMP_CLOSE") ||
      COMMAND_EQUALS(parsed.command, "AUX_CLAMP_STOP");
  if (!supported) parsed.error = "UNSUPPORTED_COMMAND";
  else if (request.size() != 2) parsed.error = "INVALID_REQUEST";
}

void replyState(const char* id, const char* target) {
  // Snapshot before the first byte: a full TX buffer still services all motion.
  const bool flags[] = {exitBlocked, mainPulseOutput(), auxPulseOutput(), auxLoadOccupied,
      ngExitBlocked, pusherOutput(), returnEstimated, feedRunning(), exitPassed};
  const unsigned long count = ngExitCount;
  const char* fault = feedFault;
  const char* feedFailure = feedError;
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
  reply.field(CLAMP_TEXT("pusherOutput"), flags[5]);
  reply.text(CLAMP_TEXT("returnState"), flags[6] ? CLAMP_TEXT("ESTIMATED") : CLAMP_TEXT("UNKNOWN"));
  reply.field(CLAMP_TEXT("activeCmdId"), flags[7] ? static_cast<const char*>(feedId) : nullptr);
  reply.field(CLAMP_TEXT("fault"), fault);
  const bool recipe = appliedLot[0] != '\0';
  reply.field(CLAMP_TEXT("lotNo"), recipe ? static_cast<const char*>(appliedLot) : nullptr);
  if (recipe) {
    reply.field(CLAMP_TEXT("recipeId"), appliedRecipeId);
    reply.field(CLAMP_TEXT("recipeVersion"), appliedRecipeVersion);
    reply.field(CLAMP_TEXT("belt_speed_mm_s"), static_cast<unsigned long>(appliedSpeed));
  } else {
    reply.field(CLAMP_TEXT("recipeId"), static_cast<const char*>(nullptr));
    reply.field(CLAMP_TEXT("recipeVersion"), static_cast<const char*>(nullptr));
    reply.field(CLAMP_TEXT("belt_speed_mm_s"), static_cast<const char*>(nullptr));
  }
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
    } else reply.text(CLAMP_TEXT("targetStatus"), CLAMP_TEXT("UNKNOWN"));
  }
  reply.end();
}

void handleRequest() {
  R2UsbRequest request;
  parseRequest(request);
  if (request.error) { replyError(request.id, request.error); return; }
  const char* command = request.command;
  if (COMMAND_EQUALS(command, "STATE?")) { replyState(request.id, request.target); return; }
  if (COMMAND_EQUALS(command, "AUX_CLAMP_OPEN")) { handleClamp(request.id, ClampCommand::Open); return; }
  if (COMMAND_EQUALS(command, "AUX_CLAMP_CLOSE")) { handleClamp(request.id, ClampCommand::Close); return; }
  if (COMMAND_EQUALS(command, "AUX_CLAMP_STOP")) { handleClamp(request.id, ClampCommand::Stop); return; }
  if (findClampRecord(request.id) != NO_CLAMP_COMMAND) {
    replyClampError(request.id, CLAMP_TEXT("CMD_ID_CONFLICT")); return;
  }
  if (COMMAND_EQUALS(command, "APPLY_RECIPE")) { handleRecipe(request); return; }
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
  Serial.begin(115200);
  beginClamp();
}

void loop() {
  checkSensors();
  checkFeed();
  checkClamp();
  if (feedResultPending) {
    feedResultPending = false;
    replyFeedResult();
  }
  for (byte i = 0; i < CLAMP_CACHE_SIZE; ++i) {
    if (clampRecords[i].pending) replyClampResult(i);
  }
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
