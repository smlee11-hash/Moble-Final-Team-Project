#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <deque>
#include <string>
#include <string_view>

using byte = std::uint8_t;

constexpr byte LOW = 0;
constexpr byte HIGH = 1;
constexpr byte OUTPUT = 1;
constexpr byte INPUT_PULLUP = 2;
constexpr byte PD2 = 2;
constexpr byte WGM12 = 3;
constexpr byte CS11 = 1;
constexpr byte OCF1A = 1;
constexpr byte OCIE1A = 1;

class __FlashStringHelper;

#define _BV(bit) (1u << (bit))
#define F(message) reinterpret_cast<const __FlashStringHelper*>(message)

inline std::uint8_t PIND = 0, TCCR1A = 0, TCCR1B = 0, TIMSK1 = 0, TIFR1 = 0;
inline std::uint16_t TCNT1 = 0, OCR1A = 0;

namespace arduino_mock {
inline unsigned long timeMicros = 0;
inline std::array<byte, 32> levels{};
inline std::array<unsigned long, 32> roseAtMillis{};
inline std::array<unsigned long, 32> fellAtMillis{};
}

inline unsigned long millis() {
  return arduino_mock::timeMicros / 1000;
}

inline void digitalWrite(byte pin, byte value) {
  if (arduino_mock::levels[pin] != value) {
    auto& edges = value == HIGH ? arduino_mock::roseAtMillis : arduino_mock::fellAtMillis;
    edges[pin] = millis();
  }
  arduino_mock::levels[pin] = value;
}

inline byte digitalRead(byte pin) { return arduino_mock::levels[pin]; }
inline void pinMode(byte, byte) {}
inline void noInterrupts() {}
inline void interrupts() {}

class MockSerial {
 public:
  void begin(unsigned long baud) {
    // 8-N-1 uses ten serial bits per byte. Round up to the next microsecond.
    byteMicros_ = (10'000'000UL + baud - 1) / baud;
    nextByteAt_ = arduino_mock::timeMicros + byteMicros_;
  }

  int available() const {
    return static_cast<int>(rx_.size());
  }

  int availableForWrite() {
    if (asyncTransmit_ && txBytes_ == bufferCapacity) {
      advanceTime(nextByteAt_ - arduino_mock::timeMicros);
    }
    return static_cast<int>(bufferCapacity - txBytes_);
  }

  void enableAsyncTransmit() { asyncTransmit_ = true; }

  char read() {
    const char next = rx_.front();
    rx_.pop_front();
    return next;
  }

  void receive(std::string_view input) {
    for (const char value : input) {
      receiveByte(value);
    }
  }

  void receiveQuestionsFor(unsigned long milliseconds) {
    // Send a whole number of "?\n" commands.
    questionBytes_ = 2 * (milliseconds * 1000 / (2 * byteMicros_));
    nextQuestionByte_ = '?';
  }

  bool receivingQuestions() const {
    return questionBytes_ != 0;
  }

  void fillTransmitBuffer() {
    txBytes_ = bufferCapacity;
  }

  void advanceTime(unsigned long microseconds) {
    const auto until = arduino_mock::timeMicros + microseconds;
    while (nextByteAt_ <= until) {
      arduino_mock::timeMicros = nextByteAt_;
      nextByteAt_ += byteMicros_;
      if (txBytes_ != 0) {
        --txBytes_;
      }
      if (receivingQuestions()) {
        receiveByte(nextQuestionByte_);
        nextQuestionByte_ = nextQuestionByte_ == '?' ? '\n' : '?';
        --questionBytes_;
      }
    }
    arduino_mock::timeMicros = until;
  }

  unsigned long byteIntervalMicros() const {
    return byteMicros_;
  }

  const std::string& output() const {
    return output_;
  }

  std::size_t write(std::uint8_t value) {
    output_.push_back(static_cast<char>(value));
    transmit(1);
    return 1;
  }

  void print(std::string_view text) {
    output_.append(text);
    transmit(text.size());
  }

  void print(const __FlashStringHelper* text) {
    print(reinterpret_cast<const char*>(text));
  }

  void print(unsigned long value) {
    print(std::to_string(value));
  }

  void println(const __FlashStringHelper* text) {
    print(text);
    print("\r\n");
  }

 private:
  // On UNO, each 64-byte UART ring leaves one slot free to distinguish full from empty.
  static constexpr std::size_t bufferCapacity = 63;

  void receiveByte(char value) {
    if (rx_.size() < bufferCapacity) {
      rx_.push_back(value);
    }
  }

  void transmit(std::size_t bytes) {
    if (byteMicros_ == 0) {
      return;
    }
    for (std::size_t sent = 0; sent < bytes; ++sent) {
      if (txBytes_ == bufferCapacity) {
        // HardwareSerial waits for one TX slot, while incoming bytes can still arrive.
        advanceTime(nextByteAt_ - arduino_mock::timeMicros);
      }
      ++txBytes_;
    }
  }

  std::deque<char> rx_;
  std::string output_;
  std::size_t txBytes_ = 0;
  unsigned long byteMicros_ = 0;
  unsigned long nextByteAt_ = 0;
  unsigned long questionBytes_ = 0;
  char nextQuestionByte_ = '?';
  bool asyncTransmit_ = false;
};

inline MockSerial Serial;
