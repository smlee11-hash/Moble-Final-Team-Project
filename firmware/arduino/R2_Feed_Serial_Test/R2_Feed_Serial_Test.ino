#include <Arduino.h>
#include <avr/interrupt.h>
#include <ArduinoJson.h>
#include <string.h>

constexpr byte MAIN_PULSE_PIN = 2;
constexpr byte MAIN_DIR_PIN = 3;
constexpr byte EXIT_IR_PIN = 4;
constexpr byte AUX_IA_PIN = 5;
constexpr byte AUX_IB_PIN = 6;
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
constexpr unsigned long PUSHER_EXTEND_MS = 2000;
constexpr unsigned long PUSHER_RETRACT_MS = 2200;
constexpr unsigned long PUSHER_DWELL_MS = 300;
constexpr unsigned long EXIT_WAIT_MS = 2000;

char inputLine[320];
size_t inputLength = 0;
bool discardLine = false;

bool rawExitBlocked = false;
bool exitBlocked = false;
unsigned long exitChangedAt = 0;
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

// Keep exact IDs for the entire boot. Evicting an ID would let an old retry clear a new fault.
ClearFeedFaultResult clearFeedFaultResults[4] = {};
byte clearFeedFaultResultCount = 0;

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

void checkExitSensor() {
  const bool sample = digitalRead(EXIT_IR_PIN) == LOW;
  const unsigned long now = millis();
  if (sample != rawExitBlocked) {
    rawExitBlocked = sample;
    exitChangedAt = now;
  }
  if (now - exitChangedAt >= SENSOR_FILTER_MS) {
    exitBlocked = rawExitBlocked;
  }
}

bool validText(JsonString value, byte maximumBytes) {
  const char* text = value.c_str();
  return text && value.size() > 0 && value.size() <= maximumBytes &&
    strlen(text) == value.size();
}

void checkFeed();

struct SerialReplyWriter {
  size_t write(uint8_t value) {
    while (Serial.availableForWrite() == 0) {
      checkExitSensor();
      checkFeed();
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
  if (mainPulseOutput() || digitalRead(AUX_IA_PIN) == HIGH || digitalRead(AUX_IB_PIN) == HIGH)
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
  for (byte i = 0; i < clearFeedFaultResultCount; ++i) {
    const auto& prior = clearFeedFaultResults[i];
    if (strcmp(id, prior.id) == 0) {
      replyClearFeedFault(id, prior.error);
      return;
    }
  }
  if (clearFeedFaultResultCount == sizeof(clearFeedFaultResults) / sizeof(clearFeedFaultResults[0])) {
    replyError(id, "CLEAR_RESULT_CACHE_FULL");
    return;
  }

  auto& result = clearFeedFaultResults[clearFeedFaultResultCount++];
  strcpy(result.id, id);
  result.error = checkClearFeedFault();
  if (!result.error) feedFault = nullptr;
  replyClearFeedFault(id, result.error);
}

void handleBelt(const char* id, bool mainBelt, bool run) {
  if (mainBelt && !run) {
    stopMain();
    cancelFeed();
  } else if (!mainBelt) {
    digitalWrite(AUX_IA_PIN, LOW);
    digitalWrite(AUX_IB_PIN, LOW);
  }

  replyAck(id);
  if (run) startMain();

  StaticJsonDocument<JSON_OBJECT_SIZE(4)> reply;
  reply["cmdId"] = id;
  reply["status"] = "DONE";
  reply["belt"] = mainBelt ? "MAIN" : "AUX";
  reply["pulseOutput"] = mainBelt && mainPulseOutput();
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
  if (mainPulseOutput() || feedRunning()) {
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
  reply["mainPulseOutput"] = false;
  reply["auxPulseOutput"] = false;
  writeReply(reply);
}

void handleRequest() {
  StaticJsonDocument<JSON_OBJECT_SIZE(8) + JSON_OBJECT_SIZE(2)> request;
  if (deserializeJson(request, inputLine, inputLength, DeserializationOption::NestingLimit(3)) ||
      !request.is<JsonObject>()) {
    replyError(nullptr, "INVALID_JSON");
    return;
  }

  const JsonString requestId = request["cmdId"].as<JsonString>();
  const char* id = requestId.c_str();
  const JsonString commandValue = request["cmd"].as<JsonString>();
  if (!validText(requestId, MAX_ID_BYTES) || !validText(commandValue, 16)) {
    replyError(validText(requestId, MAX_ID_BYTES) ? id : nullptr, "INVALID_REQUEST");
    return;
  }
  const char* command = commandValue.c_str();
  const bool run = strcmp(command, "MAIN_RUN") == 0;
  const bool auxStop = strcmp(command, "AUX_STOP") == 0;
  if (run || auxStop || strcmp(command, "MAIN_STOP") == 0) {
    if (request.size() != 2) {
      replyError(id, "INVALID_REQUEST");
    } else {
      handleBelt(id, !auxStop, run);
    }
    return;
  }
  if (strcmp(command, "FEED") == 0) {
    if (request.size() == 2) {
      handleFeed(id);
    } else {
      replyError(id, "INVALID_REQUEST");
    }
    return;
  }
  if (strcmp(command, "CLEAR_FEED_FAULT") == 0) {
    if (request.size() == 2) {
      handleClearFeedFault(id);
    } else {
      replyError(id, "INVALID_REQUEST");
    }
    return;
  }
  if (strcmp(command, "APPLY_RECIPE") == 0) {
    handleRecipe(id, request);
    return;
  }
  if (strcmp(command, "STATE?") != 0) {
    replyError(id, "UNSUPPORTED_COMMAND");
    return;
  }

  const JsonString targetId = request["targetCmdId"].as<JsonString>();
  const char* target = targetId.c_str();
  if (request.containsKey("targetCmdId") && !validText(targetId, MAX_ID_BYTES)) {
    replyError(id, "INVALID_REQUEST");
    return;
  }

  StaticJsonDocument<JSON_OBJECT_SIZE(16)> reply;
  reply["cmdId"] = id;
  reply["type"] = "STATE";
  reply["exitBlocked"] = exitBlocked;
  reply["mainPulseOutput"] = mainPulseOutput();
  reply["auxPulseOutput"] = false;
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
  Serial.begin(115200);
}

void loop() {
  checkExitSensor();
  checkFeed();
  if (feedResultPending) {
    feedResultPending = false;
    replyFeedResult();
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
