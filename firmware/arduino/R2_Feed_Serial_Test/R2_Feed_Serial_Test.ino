#include <Arduino.h>
#include <avr/interrupt.h>
#include <ArduinoJson.h>

constexpr byte MAIN_PULSE_PIN = 2;
constexpr byte MAIN_DIR_PIN = 3;
constexpr byte EXIT_IR_PIN = 4;
constexpr byte AUX_IA_PIN = 5;
constexpr byte AUX_IB_PIN = 6;
constexpr byte ACT_IN1_PIN = 9;
constexpr byte ACT_IN2_PIN = 11;
constexpr unsigned long SENSOR_FILTER_MS = 5;
constexpr unsigned int MAIN_HALF_PERIOD_US = 248;
constexpr unsigned long MAIN_BENCH_LIMIT_MS = 3000;
constexpr unsigned long FEED_MAIN_LIMIT_MS = 8000;
constexpr unsigned long PUSHER_TRAVEL_MS = 2000;
constexpr unsigned long PUSHER_DWELL_MS = 300;
constexpr unsigned long EXIT_WAIT_MS = 2000;

char inputLine[320];
size_t inputLength = 0;
bool discardLine = false;

bool rawExitBlocked = false;
bool exitBlocked = false;
unsigned long exitChangedAt = 0;
unsigned long mainStartedAt = 0;
unsigned long mainRunLimitMs = MAIN_BENCH_LIMIT_MS;

enum class FeedPhase : byte { Idle, Extending, Dwelling, Retracting, WaitingForExit };
FeedPhase feedPhase = FeedPhase::Idle;
unsigned long phaseStartedAt = 0;
bool feedArmed = false;
bool returnEstimated = false;
bool sawExitBlocked = false;
bool exitPassed = false;
char feedId[33] = {};
const char* feedError = nullptr;
const char* feedFault = nullptr;

ISR(TIMER1_COMPA_vect) {
  PIND = _BV(PD2);
}

bool mainPulseOutput() {
  return (TIMSK1 & _BV(OCIE1A)) != 0;
}

void startMain() {
  if (mainPulseOutput()) return;

  mainStartedAt = millis();
  mainRunLimitMs = MAIN_BENCH_LIMIT_MS;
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

bool validId(const char* value) {
  return value && value[0] != '\0' && strlen(value) <= 32;
}

void writeReply(const JsonDocument& reply) {
  serializeJson(reply, Serial);
  Serial.write('\n');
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

void replyDone(const char* id) {
  StaticJsonDocument<JSON_OBJECT_SIZE(2)> reply;
  reply["cmdId"] = id;
  reply["status"] = "DONE";
  writeReply(reply);
}

void replyFeedResult() {
  if (feedError) {
    replyError(feedId, feedError);
    return;
  }

  StaticJsonDocument<JSON_OBJECT_SIZE(5)> reply;
  reply["cmdId"] = feedId;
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
  replyFeedResult();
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
      if (elapsed >= PUSHER_TRAVEL_MS) {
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
      if (elapsed >= PUSHER_TRAVEL_MS) {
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

void armBench(const char* id) {
  if (feedRunning() || mainPulseOutput() || exitBlocked || rawExitBlocked) {
    replyError(id, "NOT_READY");
    return;
  }

  // The operator has checked the starting position before invoking the bench.
  // There is no home sensor, so report that reference as an estimate.
  feedArmed = true;
  returnEstimated = true;
  feedFault = nullptr;
  replyAck(id);
  replyDone(id);
}

void handleFeed(const char* id) {
  if (strcmp(id, feedId) == 0) {
    replyAck(id);
    if (!feedRunning()) replyFeedResult();
    return;
  }
  if (!feedArmed || feedRunning() || !returnEstimated || feedFault ||
      !mainPulseOutput() || exitBlocked || rawExitBlocked) {
    replyError(id, "NOT_READY");
    return;
  }

  strcpy(feedId, id);
  feedArmed = false;
  sawExitBlocked = false;
  exitPassed = false;
  returnEstimated = false;
  feedError = nullptr;

  replyAck(feedId);
  mainStartedAt = millis();
  mainRunLimitMs = FEED_MAIN_LIMIT_MS;
  drivePusher(true);
  feedPhase = FeedPhase::Extending;
  phaseStartedAt = millis();
}

void handleMainBelt(const char* id, bool run) {
  StaticJsonDocument<JSON_OBJECT_SIZE(4)> reply;
  reply["cmdId"] = id;
  reply["status"] = "ACK";
  writeReply(reply);

  if (run) {
    startMain();
  } else {
    stopMain();
    cancelFeed();
  }
  reply["status"] = "DONE";
  reply["belt"] = "MAIN";
  reply["pulseOutput"] = mainPulseOutput();
  writeReply(reply);
}

void handleRequest() {
  StaticJsonDocument<192> request;
  if (deserializeJson(request, inputLine, inputLength, DeserializationOption::NestingLimit(3)) ||
      !request.is<JsonObject>()) {
    replyError(nullptr, "INVALID_JSON");
    return;
  }

  const char* id = request["cmdId"];
  const char* command = request["cmd"];
  if (!validId(id) || !command || command[0] == '\0') {
    replyError(validId(id) ? id : nullptr, "INVALID_REQUEST");
    return;
  }
  const bool run = strcmp(command, "MAIN_RUN") == 0;
  if (run || strcmp(command, "MAIN_STOP") == 0) {
    if (request.size() != 2) {
      replyError(id, "INVALID_REQUEST");
    } else {
      handleMainBelt(id, run);
    }
    return;
  }
  const bool feed = strcmp(command, "FEED") == 0;
  if (feed || strcmp(command, "BENCH_ARM") == 0) {
    if (request.size() != 2) {
      replyError(id, "INVALID_REQUEST");
    } else if (feed) {
      handleFeed(id);
    } else {
      armBench(id);
    }
    return;
  }
  if (strcmp(command, "STATE?") != 0) {
    replyError(id, "UNSUPPORTED_COMMAND");
    return;
  }

  const char* target = request["targetCmdId"];
  if (request.containsKey("targetCmdId") && !validId(target)) {
    replyError(id, "INVALID_REQUEST");
    return;
  }

  StaticJsonDocument<JSON_OBJECT_SIZE(12)> reply;
  reply["cmdId"] = id;
  reply["type"] = "STATE";
  reply["exitBlocked"] = exitBlocked;
  reply["mainPulseOutput"] = mainPulseOutput();
  reply["auxPulseOutput"] = false;
  reply["pusherOutput"] = pusherOutput();
  reply["returnState"] = returnEstimated ? "ESTIMATED" : "UNKNOWN";
  reply["activeCmdId"] = feedRunning() ? feedId : nullptr;
  reply["fault"] = feedFault;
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
  OCR1A = MAIN_HALF_PERIOD_US * 2UL - 1;
  TCCR1B = _BV(WGM12) | _BV(CS11);
  interrupts();

  pinMode(EXIT_IR_PIN, INPUT_PULLUP);
  rawExitBlocked = exitBlocked = digitalRead(EXIT_IR_PIN) == LOW;
  exitChangedAt = millis();
  Serial.begin(115200);
}

void loop() {
  if (mainPulseOutput() && millis() - mainStartedAt >= mainRunLimitMs) {
    stopMain();
    cancelFeed();
  }
  checkExitSensor();
  checkFeed();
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
