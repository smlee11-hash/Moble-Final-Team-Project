#pragma once

// H-013-R1-1, PR #112 draft. No physical position feedback is available.
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
using ClampText = const __FlashStringHelper*;
#define CLAMP_TEXT(value) F(value)
#else
using ClampText = const char*;
#define CLAMP_TEXT(value) value
#endif

// Stream scalar JSON fields instead of allocating a 22-member STATE pool.
// Keys/literals stay in flash on UNO; user strings are escaped as JSON.
class R2JsonStream {
  SerialReplyWriter writer;
  bool first = true;
  void escaped(uint8_t ch) {
    if (ch == '"' || ch == '\\') { writer.write('\\'); writer.write(ch); }
    else if (ch < 32) {
      literal(CLAMP_TEXT("\\u00"));
      writer.write(uint8_t(ch / 16 < 10 ? '0' + ch / 16 : 'a' + ch / 16 - 10));
      writer.write(uint8_t(ch % 16 < 10 ? '0' + ch % 16 : 'a' + ch % 16 - 10));
    } else writer.write(ch);
  }
  void key(ClampText name) {
    if (!first) writer.write(',');
    first = false;
    quoted(name);
    writer.write(':');
  }
public:
  R2JsonStream() { writer.write('{'); }
  void literal(ClampText value) {
    const char* p = reinterpret_cast<const char*>(value);
    for (;;) {
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
      const uint8_t ch = pgm_read_byte(p++);
#else
      const uint8_t ch = *p++;
#endif
      if (!ch) return;
      writer.write(ch);
    }
  }
  void quoted(ClampText value) {
    writer.write('"');
    const char* p = reinterpret_cast<const char*>(value);
    for (;;) {
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
      const uint8_t ch = pgm_read_byte(p++);
#else
      const uint8_t ch = *p++;
#endif
      if (!ch) break;
      escaped(ch);
    }
    writer.write('"');
  }
  void text(ClampText name, ClampText value) { key(name); quoted(value); }
  void field(ClampText name, const char* value) {
    key(name);
    if (!value) { literal(CLAMP_TEXT("null")); return; }
    writer.write('"');
    while (*value) escaped(uint8_t(*value++));
    writer.write('"');
  }
  void field(ClampText name, bool value) {
    key(name); literal(value ? CLAMP_TEXT("true") : CLAMP_TEXT("false"));
  }
  void field(ClampText name, unsigned long value) {
    key(name);
    char digits[10];
    byte count = 0;
    do { digits[count++] = char('0' + value % 10); value /= 10; } while (value);
    while (count) writer.write(uint8_t(digits[--count]));
  }
  void field(ClampText name, long value) {
    key(name);
    if (value < 0) writer.write('-');
    unsigned long magnitude = value < 0 ? 0UL - static_cast<unsigned long>(value)
                                       : static_cast<unsigned long>(value);
    char digits[10];
    byte count = 0;
    do { digits[count++] = char('0' + magnitude % 10); magnitude /= 10; } while (magnitude);
    while (count) writer.write(uint8_t(digits[--count]));
  }
  void end() { writer.write('}'); writer.write('\n'); }
};

constexpr byte CLAMP_LEFT_CLOSE = 170, CLAMP_RIGHT_CLOSE = 160;
constexpr byte CLAMP_LEFT_OPEN = 68, CLAMP_RIGHT_OPEN = 58;
constexpr byte CLAMP_LEFT_PIN = 14, CLAMP_RIGHT_PIN = 15;  // UNO A0 / A1.
constexpr unsigned long CLAMP_STEP_MS = 25;
constexpr unsigned long CLAMP_COMPLETE_MS = 3000;
constexpr byte CLAMP_CACHE_SIZE = 2;
constexpr byte NO_CLAMP_COMMAND = 255;

enum class ClampState : byte { Unknown, Opening, Closing, Open, Closed };
enum class ClampCommand : byte { Open, Close, Stop };
enum class ClampResult : byte { Empty, Running, Done, Stopped, Busy, BeltRunning, Timeout };
struct ClampRecord {
  char id[MAX_ID_BYTES + 1];
  ClampCommand command;
  ClampResult result;
  ClampState finalState;
  bool pending;
};
ClampRecord clampRecords[CLAMP_CACHE_SIZE] = {};
ClampState clampState = ClampState::Unknown;
byte clampActive = NO_CLAMP_COMMAND, nextClampRecord = 0;
byte clampLeftNow = CLAMP_LEFT_CLOSE, clampRightNow = CLAMP_RIGHT_CLOSE;
unsigned long clampStartedAt = 0, clampLastStep = 0;
bool clampServoStarted = false;

ClampText clampStateText(ClampState state) {
  switch (state) {
    case ClampState::Open: return CLAMP_TEXT("OPEN");
    case ClampState::Closed: return CLAMP_TEXT("CLOSED");
    case ClampState::Opening: return CLAMP_TEXT("OPENING");
    case ClampState::Closing: return CLAMP_TEXT("CLOSING");
    default: return CLAMP_TEXT("UNKNOWN");
  }
}
ClampText clampBasisText(ClampState state) {
  return state == ClampState::Open || state == ClampState::Closed
      ? CLAMP_TEXT("ESTIMATED") : CLAMP_TEXT("UNKNOWN");
}
byte findClampRecord(const char* id) {
  if (!id) return NO_CLAMP_COMMAND;
  for (byte i = 0; i < CLAMP_CACHE_SIZE; ++i)
    if (clampRecords[i].result != ClampResult::Empty && strcmp(id, clampRecords[i].id) == 0)
      return i;
  return NO_CLAMP_COMMAND;
}
void replyClampError(const char* id, ClampText reason) {
  R2JsonStream reply;
  reply.field(CLAMP_TEXT("cmdId"), id);
  reply.text(CLAMP_TEXT("status"), CLAMP_TEXT("ERR"));
  reply.text(CLAMP_TEXT("reason"), reason);
  reply.end();
}
void replyClampResult(byte slot) {
  auto& entry = clampRecords[slot];
  entry.pending = false;
  R2JsonStream reply;
  reply.field(CLAMP_TEXT("cmdId"), static_cast<const char*>(entry.id));
  if (entry.result == ClampResult::Done) {
    reply.text(CLAMP_TEXT("status"), CLAMP_TEXT("DONE"));
    reply.text(CLAMP_TEXT("clampState"), clampStateText(entry.finalState));
    reply.text(CLAMP_TEXT("clampBasis"), clampBasisText(entry.finalState));
  } else {
    reply.text(CLAMP_TEXT("status"), CLAMP_TEXT("ERR"));
    ClampText reason = CLAMP_TEXT("CLAMP_TIMEOUT");
    if (entry.result == ClampResult::Stopped) reason = CLAMP_TEXT("CLAMP_STOPPED");
    else if (entry.result == ClampResult::Busy) reason = CLAMP_TEXT("CLAMP_BUSY");
    else if (entry.result == ClampResult::BeltRunning) reason = CLAMP_TEXT("BELT_RUNNING");
    reply.text(CLAMP_TEXT("reason"), reason);
  }
  reply.end();
}
void checkClamp() {
  if (clampActive == NO_CLAMP_COMMAND) return;
  auto& entry = clampRecords[clampActive];
  const bool open = entry.command == ClampCommand::Open;
  const byte left = open ? CLAMP_LEFT_OPEN : CLAMP_LEFT_CLOSE;
  const byte right = open ? CLAMP_RIGHT_OPEN : CLAMP_RIGHT_CLOSE;
  const unsigned long now = millis();
  if (now - clampLastStep >= CLAMP_STEP_MS) {
    clampLastStep = now;
    if (clampLeftNow != left) clampLeftNow += clampLeftNow < left ? 1 : -1;
    if (clampRightNow != right) clampRightNow += clampRightNow < right ? 1 : -1;
    writeServoAngles(clampLeftNow, clampRightNow);
  }
  if (now - clampStartedAt < CLAMP_COMPLETE_MS) return;
  const bool reached = clampLeftNow == left && clampRightNow == right;
  entry.finalState = reached ? (open ? ClampState::Open : ClampState::Closed) : ClampState::Unknown;
  entry.result = reached ? ClampResult::Done : ClampResult::Timeout;
  entry.pending = true;
  clampState = entry.finalState;
  clampActive = NO_CLAMP_COMMAND;
  if (!reached) stopAux();
}
void handleClamp(const char* id, ClampCommand command) {
  const byte prior = findClampRecord(id);
  if (prior != NO_CLAMP_COMMAND) {
    if (clampRecords[prior].command != command) {
      replyClampError(id, CLAMP_TEXT("CMD_ID_CONFLICT"));
      return;
    }
    replyAck(id);
    if (clampRecords[prior].result != ClampResult::Running) replyClampResult(prior);
    return;
  }
  if (strcmp(id, feedId) == 0) {
    replyClampError(id, CLAMP_TEXT("CMD_ID_CONFLICT")); return;
  }
  for (const auto& priorClear : clearFeedFaultResults) {
    if (strcmp(id, priorClear.id) == 0) {
      replyClampError(id, CLAMP_TEXT("CMD_ID_CONFLICT")); return;
    }
  }
  byte slot = nextClampRecord;
  if (slot == clampActive) slot = (slot + 1) % CLAMP_CACHE_SIZE;
  nextClampRecord = (slot + 1) % CLAMP_CACHE_SIZE;
  auto& entry = clampRecords[slot];
  strcpy(entry.id, id);
  entry.command = command;
  entry.finalState = ClampState::Unknown;
  entry.pending = false;
  if (command == ClampCommand::Stop) {
    // Apply stop before ACK even when the UART TX buffer is full.
    stopAux();
    if (clampActive != NO_CLAMP_COMMAND) {
      auto& interrupted = clampRecords[clampActive];
      interrupted.result = ClampResult::Stopped;
      interrupted.finalState = ClampState::Unknown;
      interrupted.pending = true;
      clampActive = NO_CLAMP_COMMAND;
    }
    clampState = ClampState::Unknown;
    entry.result = ClampResult::Done;
  } else if (clampActive != NO_CLAMP_COMMAND) {
    entry.result = ClampResult::Busy;
  } else if (auxPulseOutput()) {
    entry.result = ClampResult::BeltRunning;
  } else {
    entry.result = ClampResult::Running;
    clampState = command == ClampCommand::Open ? ClampState::Opening : ClampState::Closing;
    clampActive = slot;
    clampStartedAt = clampLastStep = millis();
    if (!clampServoStarted) {
      writeServoAngles(clampLeftNow, clampRightNow);
      beginServoTimer2();
      clampServoStarted = true;
    }
  }
  replyAck(id);
  if (entry.result != ClampResult::Running) replyClampResult(slot);
}
void beginClamp() {
  // No automatic motion at boot. R1 requests OPEN after operator approval.
  // Closed angles are only the initial ramp reference, not position feedback.
  setOutput(CLAMP_LEFT_PIN, LOW);
  setOutput(CLAMP_RIGHT_PIN, LOW);
  clampState = ClampState::Unknown;
  clampActive = NO_CLAMP_COMMAND;
  clampServoStarted = false;
  nextClampRecord = 0;
  clampLeftNow = CLAMP_LEFT_CLOSE;
  clampRightNow = CLAMP_RIGHT_CLOSE;
  for (auto& entry : clampRecords) entry.result = ClampResult::Empty;
}
