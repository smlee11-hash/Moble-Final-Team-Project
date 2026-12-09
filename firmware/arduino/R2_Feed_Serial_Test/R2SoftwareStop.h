#pragma once

// The ISR only cuts outputs and latches a flag: never JSON, Wire, or EEPROM.
void cutStopOutputs() {
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
  TIMSK1 &= ~_BV(OCIE1A);
  PORTD |= _BV(PD2);
  TCCR0A &= ~_BV(COM0B1);
  PORTD &= ~(_BV(PD5) | _BV(PD6));
  PORTB &= ~(_BV(PB1) | _BV(PB3));
#else
  stopMain(); stopAux(); stopPusher();
#endif
}
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
ISR(PCINT1_vect) {
  if (PINC & _BV(PC2)) { cutStopOutputs(); stopTrip = true; }
}
byte readStopByte(byte address) { return eeprom_read_byte(reinterpret_cast<uint8_t*>(address)); }
void writeStopByte(byte address, byte value) {
  eeprom_update_byte(reinterpret_cast<uint8_t*>(address), value);
  eeprom_busy_wait();
}
#else
byte hostStopEeprom[32] = {0};
bool hostStopStoreFails = false;
byte readStopByte(byte address) { return hostStopEeprom[address]; }
void writeStopByte(byte address, byte value) {
  if (!hostStopStoreFails) hostStopEeprom[address] = value;
}
#endif

// Two committed boot-generation slots. EEPROM 0 is the existing pusher marker.
// A new generation is verified before it can be used in a reset token.
bool readStopGeneration(byte slot, uint32_t& generation) {
  const byte base = 8 + slot * 9;
  if (readStopByte(base) != 0xC7) return false;
  generation = 0; uint32_t inverse = 0;
  for (byte i = 0; i < 4; ++i) {
    generation |= uint32_t(readStopByte(base + 1 + i)) << (8 * i);
    inverse |= uint32_t(readStopByte(base + 5 + i)) << (8 * i);
  }
  return generation != 0 && inverse == ~generation;
}
bool nextStopGeneration(uint32_t& result) {
  uint32_t a = 0, b = 0;
  const bool haveA = readStopGeneration(0, a), haveB = readStopGeneration(1, b);
  if (!haveA && !haveB) {
    // Only pristine storage (or the zero-filled host fixture) may start at one.
    for (byte i = 8; i < 26; ++i)
      if (readStopByte(i) != 0xFF && readStopByte(i) != 0) return false;
  }
  const uint32_t previous = a > b ? a : b;
  if (previous == 0xFFFFFFFFUL) return false;
  result = previous + 1;
  const byte slot = !haveA || (haveB && b >= a) ? 0 : 1;
  const byte base = 8 + slot * 9;
  writeStopByte(base, 0);
  if (readStopByte(base) != 0) return false;
  for (byte i = 0; i < 4; ++i) {
    writeStopByte(base + 1 + i, byte(result >> (8 * i)));
    writeStopByte(base + 5 + i, byte(~result >> (8 * i)));
  }
  writeStopByte(base, 0xC7);
  uint32_t verified = 0;
  return readStopGeneration(slot, verified) && verified == result;
}

bool stopPressed = false, stopEventPending = false, stopStoreOk = false;
// Assert immediately; re-arm a new press only after a stable closed NC input.
constexpr unsigned long STOP_RELEASE_STABLE_MS = 50;
bool stopReleasePending = false;
unsigned long stopReleaseSince = 0;
uint32_t stopBoot = 0;
uint16_t stopEpisode = 0;
char stopToken[21] = {};
char* appendStopNumber(char* out, uint32_t value) {
  char digits[10]; byte n = 0;
  do { digits[n++] = char('0' + value % 10); value /= 10; } while (value);
  while (n) *out++ = digits[--n];
  return out;
}
void updateStopToken() {
  stopToken[0] = 'u'; stopToken[1] = 'n'; stopToken[2] = 'o'; stopToken[3] = '-';
  char* out = appendStopNumber(stopToken + 4, stopBoot);
  *out++ = '-'; out = appendStopNumber(out, stopEpisode); *out = '\0';
}
void lockSoftwareStop(bool newEpisode) {
  // Physical output cut must precede bookkeeping or any serial write.
  cutStopOutputs();
  if (newEpisode || !softwareStopLocked) {
    if (stopEpisode == 0xFFFF) stopStoreOk = false;
    else ++stopEpisode;
    updateStopToken();
  }
  softwareStopLocked = true;
  if (feedRunning()) { cancelFeed(); returnEstimated = false; }
  cancelRecoverPusher(R2_TEXT("STOP_LOCKED"));
  if (clampActive != NO_CLAMP_COMMAND) {
    auto& entry = clampRecords[clampActive];
    entry.result = ClampResult::Stopped; entry.finalState = ClampState::Unknown;
    entry.pending = true;
    clampActive = NO_CLAMP_COMMAND; clampState = ClampState::Unknown;
  }
  stopEventPending = true;
}
void checkSoftwareStop() {
  if (!stopReady) return;
  const bool pressed = digitalRead(STOP_BUTTON_PIN) == HIGH;
  noInterrupts();
  const bool tripped = stopTrip;
  stopTrip = false;
  interrupts();
  if (tripped || pressed) {
    stopReleasePending = false;
    if (!stopPressed || !softwareStopLocked) {
      stopPressed = true;
      lockSoftwareStop(true);
    }
    return;
  }
  if (!stopPressed) return;
  if (!stopReleasePending) {
    stopReleasePending = true;
    stopReleaseSince = millis();
  } else if (millis() - stopReleaseSince >= STOP_RELEASE_STABLE_MS) {
    // An IRQ after the sample above must not be mistaken for stable release.
    noInterrupts();
    if (!stopTrip && digitalRead(STOP_BUTTON_PIN) == LOW) {
      stopPressed = false;
      stopEventPending = true;
    }
    stopReleasePending = false;
    interrupts();
  }
}
byte softwareStopCode() { return stopPressed ? 2 : softwareStopLocked ? 1 : 0; }
void replySoftwareStop(const char* id, bool detailed) {
  checkSoftwareStop();
  const bool pressed = stopPressed, locked = softwareStopLocked;
  const bool main = mainPulseOutput(), aux = auxPulseOutput(), pusher = pusherOutput();
  // The token can change while UART is blocked; keep a coherent reply snapshot.
  char token[sizeof(stopToken)]; strcpy(token, stopToken);
  R2JsonStream reply;
  if (id) reply.field(R2_TEXT("cmdId"), id);
  if (detailed) reply.text(R2_TEXT("type"), R2_TEXT("STOP_STATE"));
  else if (id) reply.text(R2_TEXT("status"), R2_TEXT("DONE"));
  else reply.text(R2_TEXT("type"), R2_TEXT("STOP_BUTTON"));
  reply.field(R2_TEXT("stopPressed"), pressed);
  reply.field(R2_TEXT("stopLocked"), locked);
  reply.field(R2_TEXT("stopToken"), token);
  if (detailed) {
    reply.field(R2_TEXT("mainPulseOutput"), main);
    reply.field(R2_TEXT("auxPulseOutput"), aux);
    reply.field(R2_TEXT("pusherOutput"), pusher);
    reply.field(R2_TEXT("activeCmdId"), feedRunning() ? feedId :
        recoveringPusher() ? recoverPusherResults[recoverPusherActive].id : nullptr);
    reply.field(R2_TEXT("clampActiveCmdId"),
        clampActive == NO_CLAMP_COMMAND ? nullptr : clampRecords[clampActive].id);
  }
  reply.end();
}
void serviceSoftwareStop() {
  if (!stopEventPending) return;
  stopEventPending = false;
  replySoftwareStop(nullptr, false);
}
void handleSoftwareStop(const char* id) {
  checkSoftwareStop();
  if (!softwareStopLocked) lockSoftwareStop(true);
  else lockSoftwareStop(false);
  replyAck(id); replySoftwareStop(id, false);
}
void handleSoftwareStopReset(const char* id, const char* token) {
  checkSoftwareStop();
  if (stopPressed) { replyError(id, R2_TEXT("STOP_BUTTON_PRESSED")); return; }
  if (!token || strcmp(token, stopToken)) { replyError(id, R2_TEXT("STOP_TOKEN_MISMATCH")); return; }
  if (!stopStoreOk) { replyError(id, R2_TEXT("STOP_RECORD_UNCONFIRMED")); return; }
  replyAck(id);
  // ACK may block. Recheck both input and episode at the actual unlock point.
  checkSoftwareStop();
  noInterrupts();
  const bool allowed = !stopTrip && digitalRead(STOP_BUTTON_PIN) == LOW && !strcmp(token, stopToken);
  if (allowed) softwareStopLocked = false;
  interrupts();
  if (!allowed) { checkSoftwareStop(); replyError(id, R2_TEXT("STOP_TOKEN_MISMATCH")); return; }
  replySoftwareStop(id, false);
}
void beginSoftwareStop() {
  stopReady = false; softwareStopLocked = true; stopTrip = false;
  cutStopOutputs();
  pinMode(STOP_BUTTON_PIN, INPUT_PULLUP);
  stopPressed = digitalRead(STOP_BUTTON_PIN) == HIGH;
  stopReleasePending = false;
  stopStoreOk = nextStopGeneration(stopBoot);
  if (!stopStoreOk) stopBoot = 0;  // Never expose an uncommitted generation as a valid token.
  stopEpisode = 1; updateStopToken();
  stopEventPending = true; stopReady = true;
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
  PCIFR = _BV(PCIF1);
  PCMSK1 |= _BV(PCINT10);
  PCICR |= _BV(PCIE1);
#endif
  checkSoftwareStop();
}
#if !defined(__AVR__) || defined(R2_CLAMP_HOST_TEST)
// Existing motion regression fixtures explicitly model operator boot approval.
// New stop tests exercise the actual locked startup before invoking RESET.
void hostConfirmBootStop() {
  Serial.enableAsyncTransmit();
  serviceSoftwareStop(); handleSoftwareStopReset("fixture-boot-unlock", stopToken);
}
#endif
