#pragma once

#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
#define R2_LCD_FONT_STORAGE PROGMEM
#else
#define R2_LCD_FONT_STORAGE
#endif
// Rounded two-row letters, with consistent width/height and a blank top/bottom row.
const byte lcdDisplayGlyphs[8][8] R2_LCD_FONT_STORAGE = {
  {24,24,24,24,24,24,24,24}, {3,3,3,3,3,3,3,3},
  {7,15,28,24,24,24,24,24}, {28,30,7,3,3,3,3,3},
  {24,24,24,24,24,28,15,7}, {3,3,3,3,3,7,30,28},
  {24,24,28,28,26,26,25,25}, {19,19,11,11,7,7,3,3}
};
const byte lcdDisplayNgGlyphs[2][8] R2_LCD_FONT_STORAGE = {
  {28,30,7,0,0,0,0,0}, {31,31,3,3,3,7,30,28}
};
// Dedicated K quadrants replace ROM fragments; the O quadrants are unchanged.
const byte lcdOkKGlyphs[4][8] R2_LCD_FONT_STORAGE = {
  {24,24,24,24,24,25,26,28}, {3,6,12,24,16,0,0,0},
  {28,26,25,24,24,24,24,24}, {0,0,0,16,24,12,6,3}
};
// UNKNOWN: uniform 5x7 capitals doubled vertically (14 dots), centered in 13 cells.
// U/O share their lower half; U/W share their upper half, fitting all letters in CGRAM.
const byte lcdUnknownGlyphs[8][8] R2_LCD_FONT_STORAGE = {
  {17,17,17,17,17,17,17,17}, {17,17,17,17,14,14,0,0},
  {14,14,17,17,17,17,17,17}, {17,17,25,25,25,25,21,21},
  {19,19,19,19,17,17,0,0}, {17,17,18,18,20,20,24,24},
  {20,20,18,18,17,17,0,0}, {21,21,21,21,10,10,0,0}
};
const byte lcdUnknownCells[2][13] R2_LCD_FONT_STORAGE = {
  {0,' ',3,' ',5,' ',3,' ',2,' ',0,' ',3},
  {1,' ',4,' ',6,' ',4,' ',1,' ',7,' ',4}
};
const byte* lcdGlyphData(byte index, byte style) {
  if (style == 2) return lcdUnknownGlyphs[index];
  if (style == 0 && (index < 2 || index > 5))
    return lcdOkKGlyphs[index < 2 ? index : index - 4];
  if (style == 1 && (index == 3 || index == 5))
    return lcdDisplayNgGlyphs[index == 3 ? 0 : 1];
  return lcdDisplayGlyphs[index];
}
// U, N, K, O, W, G: top-left, top-right, bottom-left, bottom-right.
const byte lcdDisplayLetters[6][4] R2_LCD_FONT_STORAGE = {
  {0,1,4,5}, {6,1,0,7}, {4,'/',2,7}, {2,3,4,5}, {0,1,'V','V'}, {2,3,4,5}
};
byte lcdFontByte(const byte* value) {
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
  return pgm_read_byte(value);
#else
  return *value;
#endif
}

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
bool lcdIoPosition(byte row) {
  Wire.clearWireTimeoutFlag();
  return inspectionLcd.setCursor(0, row) == 0 && !Wire.getWireTimeoutFlag();
}
__attribute__((noinline)) bool lcdIoGlyph(byte index, byte style) {
  byte glyph[8];
  const byte* data = lcdGlyphData(index, style);
  for (byte row = 0; row < 8; ++row) glyph[row] = lcdFontByte(data + row);
  Wire.clearWireTimeoutFlag();
  return inspectionLcd.createChar(index, glyph) == 0 && !Wire.getWireTimeoutFlag();
}
#else
bool hostLcdIoFails = false;
void (*hostLcdIoHook)() = nullptr;
unsigned int hostLcdClears = 0, hostLcdWrites = 0;
byte hostLcdRow = 0, hostLcdColumn = 0;
byte hostLcdCells[4][20] = {};
byte hostLcdGlyphs[8][8] = {};
unsigned int hostLcdGlyphLoads = 0;
bool lcdIoBegin() { if (hostLcdIoHook) hostLcdIoHook(); return !hostLcdIoFails; }
bool lcdIoClear() {
  if (hostLcdIoHook) hostLcdIoHook();
  ++hostLcdClears; return !hostLcdIoFails;
}
bool lcdIoPosition(byte row) {
  if (hostLcdIoHook) hostLcdIoHook();
  hostLcdRow = row; hostLcdColumn = 0;
  return !hostLcdIoFails;
}
bool lcdIoGlyph(byte index, byte style) {
  if (hostLcdIoHook) hostLcdIoHook();
  ++hostLcdGlyphLoads;
  if (!hostLcdIoFails) {
    const byte* data = lcdGlyphData(index, style);
    for (byte row = 0; row < 8; ++row) hostLcdGlyphs[index][row] = data[row];
  }
  return !hostLcdIoFails;
}
bool lcdIoWrite(byte value) {
  if (hostLcdIoHook) hostLcdIoHook();
  ++hostLcdWrites;
  if (!hostLcdIoFails && hostLcdRow < 4 && hostLcdColumn < 20)
    hostLcdCells[hostLcdRow][hostLcdColumn++] = value;
  return !hostLcdIoFails;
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
byte lcdLargeCell(LcdState state, byte row, byte column) {
  if (row == 0 || row == 3) return ' ';
  if (state == LcdState::Unknown) {
    if (column < 3 || column > 15) return ' ';
    return lcdFontByte(&lcdUnknownCells[row - 1][column - 3]);
  }
  const byte count = 2;
  const byte width = count * 3 - 1, start = (20 - width) / 2;
  if (column < start || column >= start + width) return ' ';
  const byte position = column - start;
  if (position % 3 == 2) return ' ';
  const byte ordinal = position / 3;
  if (state == LcdState::Ok && ordinal == 1)
    return (row == 1 ? 0 : 6) + position % 3;
  const byte letter = state == LcdState::Ok ? 3 : (ordinal == 0 ? 1 : 5);
  return lcdFontByte(&lcdDisplayLetters[letter][(row - 1) * 2 + position % 3]);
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
  return findClearFeedFault(id) != 255 || isManualSpeedId(id);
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
  const byte glyphSteps = 8;
  if (lcdStep <= glyphSteps) {
    const byte style = lcdRequested == LcdState::Ok ? 0 : lcdRequested == LcdState::Ng ? 1 : 2;
    const bool ok = lcdIoGlyph(lcdStep - 1, style); checkSoftwareStop();
    if (!ok) { lcdReady = false; finishLcd(LcdResult::Failed); return; }
    ++lcdStep; return;
  }
  const byte cell = lcdStep - 1 - glyphSteps;
  if (cell >= 84) { finishLcd(LcdResult::Done); return; }
  const byte row = cell / 21, column = cell % 21;
  const bool ok = column == 0 ? lcdIoPosition(row) :
      lcdIoWrite(lcdLargeCell(lcdRequested, row, column - 1));
  checkSoftwareStop();
  if (!ok) { lcdReady = false; finishLcd(LcdResult::Failed); return; }
  if (column != 0) lcdVisible = true;
  ++lcdStep;
}
