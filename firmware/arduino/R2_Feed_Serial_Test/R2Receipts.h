#pragma once

// Rare operator/LCD-init IDs use EEPROM, not 325 bytes of SRAM. Validity and
// results are boot-local, so old boot/firmware receipts never replay.
// EEPROM 0 is the pusher marker; 8..25 are stop boot generations.
constexpr uint16_t LCD_INIT_RECEIPT_ADDRESS = 32;
constexpr uint16_t MANUAL_SPEED_RECEIPT_ADDRESS = 128;
constexpr uint16_t CLEAR_RECEIPT_ADDRESS = 256;
void serviceReceiptWait();
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
byte readReceiptByte(uint16_t address) { return eeprom_read_byte(reinterpret_cast<uint8_t*>(address)); }
void writeReceiptByte(uint16_t address, byte value) {
  eeprom_update_byte(reinterpret_cast<uint8_t*>(address), value); eeprom_busy_wait();
}
#else
byte hostReceiptEeprom[516] = {};
bool hostReceiptWriteFails = false;
unsigned long hostReceiptWriteDelayUs = 0;
byte readReceiptByte(uint16_t address) { return hostReceiptEeprom[address]; }
void writeReceiptByte(uint16_t address, byte value) {
  if (!hostReceiptWriteFails) hostReceiptEeprom[address] = value;
  if (hostReceiptWriteDelayUs) Serial.advanceTime(hostReceiptWriteDelayUs);
}
#endif
bool receiptIdEquals(uint16_t address, const char* id) {
  for (byte i = 0; i <= MAX_ID_BYTES; ++i) {
    const byte saved = readReceiptByte(address + i);
    if (saved != byte(id[i])) return false;
    if (!saved) return true;
  }
  return false;
}
bool storeReceiptId(uint16_t address, const char* id) {
  for (byte i = 0; i <= MAX_ID_BYTES; ++i) {
    writeReceiptByte(address + i, byte(id[i]));
    if (readReceiptByte(address + i) != byte(id[i])) return false;
    serviceReceiptWait();
    if (!id[i]) return true;
  }
  return false;
}
R2Text clearFeedFaultErrors[CLEAR_FEED_FAULT_CACHE_SIZE] = {};
byte clearFeedFaultValid = 0;
bool manualSpeedValid = false;
byte manualSpeedValue = 0;
bool isManualSpeedId(const char* id) {
  return manualSpeedValid && receiptIdEquals(MANUAL_SPEED_RECEIPT_ADDRESS, id);
}
byte findClearFeedFault(const char* id) {
  for (byte i = 0; i < CLEAR_FEED_FAULT_CACHE_SIZE; ++i)
    if ((clearFeedFaultValid & _BV(i)) && receiptIdEquals(CLEAR_RECEIPT_ADDRESS + i * (MAX_ID_BYTES + 1), id)) return i;
  return 255;
}
