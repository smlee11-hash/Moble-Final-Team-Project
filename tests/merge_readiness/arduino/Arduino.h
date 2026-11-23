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
constexpr byte PD2 = 2;
constexpr byte WGM12 = 3;
constexpr byte CS11 = 1;
constexpr byte OCF1A = 1;
constexpr byte OCIE1A = 1;

#define _BV(bit) (1u << (bit))
#define F(message) (message)

inline std::uint8_t PIND = 0, TCCR1A = 0, TCCR1B = 0, TIMSK1 = 0, TIFR1 = 0;
inline std::uint16_t TCNT1 = 0, OCR1A = 0;

namespace arduino_mock {
inline unsigned long timeMicros = 0;
inline std::array<byte, 32> levels{};
inline std::array<unsigned long, 32> fellAtMillis{};
}

inline unsigned long millis() {
  return arduino_mock::timeMicros / 1000;
}

inline void digitalWrite(byte pin, byte value) {
  if (arduino_mock::levels[pin] == HIGH && value == LOW) {
    arduino_mock::fellAtMillis[pin] = millis();
  }
  arduino_mock::levels[pin] = value;
}

inline void pinMode(byte, byte) {}
inline void noInterrupts() {}
inline void interrupts() {}

class MockSerial {
 public:
  void begin(unsigned long baud) {
    baud_ = baud;
  }

  int available() const {
    return static_cast<int>(rx_.size());
  }

  char read() {
    const char next = rx_.front();
    rx_.pop_front();
    return next;
  }

  void receive(std::string_view input) {
    rx_.insert(rx_.end(), input.begin(), input.end());
  }

  // Keep RX populated as the sketch transmits replies with a full TX buffer.
  void receiveWhileTransmitting(unsigned int commandCount) {
    queuedCommands_ = commandCount - 1;
    timeTransmissions_ = true;
    receive("?\n");
  }

  void print(std::string_view text) {
    transmit(text.size());
  }

  void print(unsigned long value) {
    transmit(std::to_string(value).size());
  }

  void println(std::string_view text) {
    transmit(text.size() + 2);
    if (queuedCommands_ > 0) {
      --queuedCommands_;
      receive("?\n");
    }
  }

 private:
  void transmit(std::size_t bytes) {
    if (timeTransmissions_) {
      // 8-N-1 sends a start bit and a stop bit per byte.
      arduino_mock::timeMicros += static_cast<unsigned long>(bytes * 10'000'000ULL / baud_);
    }
  }

  std::deque<char> rx_;
  unsigned long baud_ = 0;
  unsigned int queuedCommands_ = 0;
  bool timeTransmissions_ = false;
};

inline MockSerial Serial;
