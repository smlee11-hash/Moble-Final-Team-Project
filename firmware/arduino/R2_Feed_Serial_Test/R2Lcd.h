#pragma once

// Keep the physically checked library/address, but do at most one character
// per scheduler pass. The A2 pin-change ISR remains active during Wire calls.
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
#include <Wire.h>
#include <hd44780.h>
#include <hd44780ioClass/hd44780_I2Cexp.h>
hd44780_I2Cexp inspectionLcd(0x3F);
bool lcdIoBegin() {
  Wire.setWireTimeout(2000, true);
  Wire.clearWireTimeoutFlag();
  const int status = inspectionLcd.begin(20, 4);
  return status == 0 && !Wire.getWireTimeoutFlag();
}
bool lcdIoClear() {
  Wire.clearWireTimeoutFlag();
  return inspectionLcd.clear() == 0 && !Wire.getWireTimeoutFlag();
}
bool lcdIoWrite(byte value) {
  Wire.clearWireTimeoutFlag();
  return inspectionLcd.write(value) == 1 && !Wire.getWireTimeoutFlag();
}
#else
bool hostLcdIoFails = false;
void (*hostLcdIoHook)() = nullptr;
unsigned int hostLcdClears = 0, hostLcdWrites = 0;
bool lcdIoBegin() { if (hostLcdIoHook) hostLcdIoHook(); return !hostLcdIoFails; }
bool lcdIoClear() {
  if (hostLcdIoHook) hostLcdIoHook();
  ++hostLcdClears; return !hostLcdIoFails;
}
bool lcdIoWrite(byte) {
  if (hostLcdIoHook) hostLcdIoHook();
  ++hostLcdWrites; return !hostLcdIoFails;
}
#endif

enum class LcdState : byte { Clear, Ok, Ng, Unknown, Invalid };
enum class LcdResult : byte { Empty, Pending, Done, Failed, Stopped, Superseded, Expired };
LcdState lcdStateFromText(const char* text) {
  if (COMMAND_EQUALS(text, "CLEAR")) return LcdState::Clear;
  if (COMMAND_EQUALS(text, "OK")) return LcdState::Ok;
  if (COMMAND_EQUALS(text, "NG")) return LcdState::Ng;
  if (COMMAND_EQUALS(text, "UNKNOWN")) return LcdState::Unknown;
  return LcdState::Invalid;
}
R2Text lcdText(LcdState state) {
  return state == LcdState::Ok ? R2_TEXT("OK") : state == LcdState::Ng ? R2_TEXT("NG") : R2_TEXT("UNKNOWN");
}
char lcdRequestId[MAX_ID_BYTES + 1] = {};
bool lcdInitSeen = false;
long lcdSequence = -1;
long lcdActiveSequence = -1;
uint16_t lcdIssuedSession = 0, lcdActiveSession = 0, lcdRequestSession = 0;
LcdState lcdRequested = LcdState::Clear;
LcdResult lcdResult = LcdResult::Empty;
bool lcdReady = false, lcdInitialized = false, lcdVisible = false, lcdExpiryAttempted = false;
byte lcdStep = 0;
unsigned long lcdLastQueryAt = 0;
constexpr unsigned long LCD_QUERY_EXPIRY_MS = 7000;

bool validLcdSessionText(const char* text) {
  if (!text || !*text) return false;
  byte count = 0;
  for (; *text; ++text) {
    const char c = *text;
    if (++count > 32 || !((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
        (c >= '0' && c <= '9') || c == '-')) return false;
  }
  return true;
}
void formatLcdSession(char* text, uint16_t number) {
  text[0] = 'l'; text[1] = 'c'; text[2] = 'd'; text[3] = '-';
  char* out = appendStopNumber(text + 4, stopBoot);
  *out++ = '-'; out = appendStopNumber(out, number); *out = '\0';
}
bool matchLcdNumber(const char*& text, uint32_t expected) {
  if (*text < '0' || *text > '9' || (*text == '0' && text[1] >= '0' && text[1] <= '9')) return false;
  uint32_t value = 0;
  do {
    const byte digit = *text++ - '0';
    if (value > 429496729UL || (value == 429496729UL && digit > 5)) return false;
    value = value * 10 + digit;
  } while (*text >= '0' && *text <= '9');
  return value == expected;
}
bool matchesLcdSession(const char* text, uint16_t number) {
  if (!number || !stopBoot) return false;
  if (*text++ != 'l' || *text++ != 'c' || *text++ != 'd' || *text++ != '-') return false;
  return matchLcdNumber(text, stopBoot) && *text++ == '-' && matchLcdNumber(text, number) && !*text;
}

bool knownMotionId(const char* id) {
  if (feedId[0] && !strcmp(id, feedId)) return true;
  if (findClampRecord(id) != NO_CLAMP_COMMAND || findRecoverPusher(id) != NO_RECOVER_PUSHER) return true;
  return findClearFeedFault(id) != 255;
}
void replyLcdResult(const char* id, LcdResult result) {
  if (result == LcdResult::Failed) { replyError(id, R2_TEXT("LCD_IO_ERROR")); return; }
  if (result == LcdResult::Stopped) { replyError(id, R2_TEXT("STOP_LOCKED")); return; }
  if (result == LcdResult::Superseded) { replyError(id, R2_TEXT("LCD_SUPERSEDED")); return; }
  if (result == LcdResult::Expired) { replyError(id, R2_TEXT("LCD_QUERY_EXPIRED")); return; }
  if (result != LcdResult::Done) return;
  R2JsonStream reply;
  reply.field(R2_TEXT("cmdId"), id);
  reply.text(R2_TEXT("status"), R2_TEXT("DONE")); reply.end();
}
void finishLcd(LcdResult result) {
  if (lcdSequence == 0 && result == LcdResult::Done) {
    if (lcdRequestSession != lcdIssuedSession || lcdRequestSession == lcdActiveSession)
      result = LcdResult::Superseded;
    else {
      lcdInitSeen = false;
      if (!storeReceiptId(LCD_INIT_RECEIPT_ADDRESS, lcdRequestId)) result = LcdResult::Failed;
      else {
        lcdActiveSession = lcdRequestSession; lcdActiveSequence = 0;
        lcdInitialized = true; lcdInitSeen = true;
      }
    }
  }
  lcdResult = result;
  replyLcdResult(lcdRequestId, result);
}
#if defined(__AVR__)
// Keep the formatting buffer out of the long-lived foreground stack frame.
__attribute__((noinline))
#endif
void handleLcdSession(const char* id) {
  if (knownMotionId(id)) { replyError(id, R2_TEXT("CMD_ID_CONFLICT")); return; }
  if (!stopStoreOk || !stopBoot || lcdIssuedSession == 0xFFFF) {
    replyError(id, R2_TEXT("LCD_SESSION_UNCONFIRMED")); return;
  }
  if (lcdResult == LcdResult::Pending && lcdSequence == 0) finishLcd(LcdResult::Superseded);
  ++lcdIssuedSession;
  char session[21]; formatLcdSession(session, lcdIssuedSession);
  R2JsonStream reply;
  reply.field(R2_TEXT("cmdId"), id);
  reply.text(R2_TEXT("type"), R2_TEXT("LCD_SESSION"));
  reply.field(R2_TEXT("lcdSessionId"), session); reply.end();
}
void handleLcd(const char* id, long sequence, const char* stateText, const char* sessionText) {
  const LcdState state = lcdStateFromText(stateText);
  const uint16_t session = matchesLcdSession(sessionText, lcdIssuedSession) ? lcdIssuedSession :
      matchesLcdSession(sessionText, lcdActiveSession) ? lcdActiveSession : 0;
  if (!session) { replyError(id, R2_TEXT("LCD_SESSION_UNCONFIRMED")); return; }
  // Retain the active session's initialization separately from the latest request.
  if (lcdInitSeen && receiptIdEquals(LCD_INIT_RECEIPT_ADDRESS, id)) {
    if (session != lcdActiveSession || sequence != 0 || state != LcdState::Clear) {
      replyError(id, R2_TEXT("CMD_ID_CONFLICT")); return;
    }
    replyAck(id); replyLcdResult(id, LcdResult::Done); return;
  }
  if (lcdRequestId[0] && !strcmp(id, lcdRequestId)) {
    if (session != lcdRequestSession || sequence != lcdSequence || state != lcdRequested) {
      replyError(id, R2_TEXT("CMD_ID_CONFLICT")); return;
    }
    replyAck(id); replyLcdResult(id, lcdResult); return;
  }
  if (knownMotionId(id)) { replyError(id, R2_TEXT("CMD_ID_CONFLICT")); return; }
  if (sequence == 0) {
    if (state != LcdState::Clear || session != lcdIssuedSession || session == lcdActiveSession) {
      replyError(id, R2_TEXT("LCD_SESSION_UNCONFIRMED")); return;
    }
  } else if (session != lcdActiveSession || !lcdInitialized) {
    replyError(id, R2_TEXT("LCD_SESSION_UNCONFIRMED")); return;
  } else if (sequence <= lcdActiveSequence) {
    replyError(id, R2_TEXT("INVALID_REQUEST")); return;
  }
  if (motionStopRequested() && state != LcdState::Clear) {
    replyError(id, R2_TEXT("STOP_LOCKED")); return;
  }
  if (lcdResult == LcdResult::Pending) finishLcd(LcdResult::Superseded);
  strcpy(lcdRequestId, id);
  lcdRequestSession = session;
  lcdSequence = sequence; lcdRequested = state;
  if (sequence != 0) lcdActiveSequence = sequence;
  lcdResult = LcdResult::Pending; lcdStep = 0;
  replyAck(id);
}
void beginLcd() {
  lcdRequestId[0] = '\0'; lcdInitSeen = false; lcdSequence = -1;
  lcdActiveSequence = -1;
  lcdIssuedSession = lcdActiveSession = lcdRequestSession = 0;
  lcdResult = LcdResult::Empty;
  lcdReady = lcdInitialized = lcdVisible = lcdExpiryAttempted = false;
  lcdLastQueryAt = millis();
}
void noteLcdQuery() { lcdLastQueryAt = millis(); lcdExpiryAttempted = false; }
void serviceLcd() {
  checkSoftwareStop();
  const bool expired = millis() - lcdLastQueryAt >= LCD_QUERY_EXPIRY_MS;
  if (lcdResult == LcdResult::Pending && motionStopRequested() && lcdRequested != LcdState::Clear)
    finishLcd(LcdResult::Stopped);
  if (lcdResult == LcdResult::Pending && expired && lcdRequested != LcdState::Clear)
    finishLcd(LcdResult::Expired);
  if (lcdResult != LcdResult::Pending) {
    if (lcdReady && lcdVisible && (motionStopRequested() || (expired && !lcdExpiryAttempted))) {
      lcdExpiryAttempted = true;
      if (lcdIoClear()) lcdVisible = false;
      else lcdReady = false;
      checkSoftwareStop();
    }
    return;
  }
  if (!lcdReady) {
    lcdReady = lcdIoBegin(); checkSoftwareStop();
    if (!lcdReady) { finishLcd(LcdResult::Failed); return; }
    return;
  }
  if (lcdStep == 0) {
    const bool ok = lcdIoClear(); checkSoftwareStop();
    if (!ok) { lcdReady = false; finishLcd(LcdResult::Failed); return; }
    lcdVisible = false; lcdStep = 1;
    if (lcdRequested == LcdState::Clear) finishLcd(LcdResult::Done);
    return;
  }
  if (motionStopRequested()) { finishLcd(LcdResult::Stopped); return; }
  const R2Text text = lcdText(lcdRequested);
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
  const byte ch = pgm_read_byte(reinterpret_cast<const char*>(text) + lcdStep - 1);
#else
  const byte ch = reinterpret_cast<const char*>(text)[lcdStep - 1];
#endif
  if (!ch) { finishLcd(LcdResult::Done); return; }
  const bool ok = lcdIoWrite(ch); checkSoftwareStop();
  if (!ok) { lcdReady = false; finishLcd(LcdResult::Failed); return; }
  lcdVisible = true; ++lcdStep;
}
