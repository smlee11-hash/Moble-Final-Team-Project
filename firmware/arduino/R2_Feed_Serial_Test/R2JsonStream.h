#pragma once

using ClampText = R2Text;
#define CLAMP_TEXT(value) R2_TEXT(value)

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
