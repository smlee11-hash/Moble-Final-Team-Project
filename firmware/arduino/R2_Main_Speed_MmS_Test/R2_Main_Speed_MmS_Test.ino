#include <Arduino.h>
#include <avr/interrupt.h>
#include <avr/pgmspace.h>
#include <stdlib.h>
#include <string.h>

constexpr byte PULSE_PIN = 2;
constexpr byte DIRECTION_PIN = 3;
constexpr byte AUX_IA_PIN = 5;
constexpr byte AUX_IB_PIN = 6;
constexpr byte ACT_IN1_PIN = 9;
constexpr byte ACT_IN2_PIN = 11;

constexpr float MIN_SPEED_MM_S = 10.0f;
constexpr float MAX_SPEED_MM_S = 60.0f;
constexpr float BASE_SPEED_MM_S = 25.0f;
constexpr float FAST_REFERENCE_MM_S = 32.0f;
constexpr float BASE_HALF_US = 248.0f;
constexpr float FAST_HALF_US = 186.0f;

float targetSpeedMmS = BASE_SPEED_MM_S;
volatile uint16_t requestedCompare = static_cast<uint16_t>(BASE_HALF_US * 2.0f) - 1;
bool running = false;

const unsigned long EXTEND_MS = 2350;
const unsigned long RETRACT_MS = 2550;
const unsigned long FEED_WAIT_MS = 300;

enum ActuatorPhase : byte {
  IDLE, MANUAL, FEED_EXTEND, FEED_WAIT, FEED_RETRACT
};

ActuatorPhase actuatorPhase = IDLE;
unsigned long actuatorStartedMs = 0;
unsigned long actuatorMotionMs = 0;

char input[20];
byte inputLength = 0;
bool discardLine = false;

ISR(TIMER1_COMPA_vect) {
  PIND = _BV(PD2);
  // Change the period at a pulse edge, when Timer1 has just reset in CTC mode.
  OCR1A = requestedCompare;
}

void printStatus(const __FlashStringHelper* message) {
  const size_t bytes = strlen_P(reinterpret_cast<PGM_P>(message)) + 2;
  // 실행 중 상태 출력은 송신 버퍼가 찼을 때 기다리지 않는다.
  if (static_cast<size_t>(Serial.availableForWrite()) >= bytes) {
    Serial.println(message);
  }
}

void setOutput(byte pin, byte level) {
  digitalWrite(pin, level);
  pinMode(pin, OUTPUT);
}

void startBelt() {
  if (running) return;

  noInterrupts();
  TCNT1 = 0;
  OCR1A = requestedCompare;
  TIFR1 = _BV(OCF1A);
  TIMSK1 |= _BV(OCIE1A);
  interrupts();

  running = true;
  printStatus(F("MAIN START"));
}

void stopBelt() {
  noInterrupts();
  TIMSK1 &= ~_BV(OCIE1A);
  digitalWrite(PULSE_PIN, HIGH);
  interrupts();

  running = false;
}

void clearActuatorOutputs() {
  digitalWrite(ACT_IN1_PIN, LOW);
  digitalWrite(ACT_IN2_PIN, LOW);
}

void stopActuator() {
  clearActuatorOutputs();
  actuatorPhase = IDLE;
}

void driveActuator(bool extend) {
  clearActuatorOutputs();
  digitalWrite(extend ? ACT_IN2_PIN : ACT_IN1_PIN, HIGH);
  actuatorStartedMs = millis();
  actuatorMotionMs = extend ? EXTEND_MS : RETRACT_MS;
}

void startActuator(bool extend, bool automatic) {
  if (actuatorPhase != IDLE) {
    printStatus(F("액추에이터 동작 중"));
    return;
  }
  if (automatic && !running) {
    printStatus(F("j로 벨트를 먼저 시작하세요."));
    return;
  }

  actuatorPhase = automatic ? FEED_EXTEND : MANUAL;
  driveActuator(extend);
  printStatus(extend ? F("내밀기 시작") : F("당기기 시작"));
}

void checkActuator() {
  if (actuatorPhase == IDLE) return;

  const unsigned long duration =
    actuatorPhase == FEED_WAIT ? FEED_WAIT_MS : actuatorMotionMs;
  if (millis() - actuatorStartedMs < duration) return;

  if (actuatorPhase == FEED_EXTEND) {
    clearActuatorOutputs();
    actuatorStartedMs = millis();
    actuatorPhase = FEED_WAIT;
    printStatus(F("밀기 종료 / 대기"));
  } else if (actuatorPhase == FEED_WAIT) {
    driveActuator(false);
    actuatorPhase = FEED_RETRACT;
    printStatus(F("당기기 시작"));
  } else {
    const bool wasAutomatic = actuatorPhase == FEED_RETRACT;
    stopActuator();
    printStatus(wasAutomatic ? F("자동 왕복 종료") : F("액추에이터 정지"));
  }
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

void printSpeed() {
  // Leave enough TX space for the full speed line while the actuator is running.
  if (Serial.availableForWrite() < 55) return;

  Serial.print(F("TARGET "));
  Serial.print(targetSpeedMmS, 2);
  Serial.print(F(" mm/s | PULSE HALF PERIOD "));
  Serial.print((requestedCompare + 1) * 0.5f, 1);
  Serial.println(F(" us"));
}

void handleLine() {
  if (strcmp(input, "j") == 0) {
    startBelt();
    return;
  }
  if (strcmp(input, "k") == 0) {
    stopBelt();
    if (actuatorPhase != IDLE && actuatorPhase != MANUAL) {
      stopActuator();
      printStatus(F("MAIN STOP / FEED CANCELED"));
    } else {
      printStatus(F("MAIN STOP"));
    }
    return;
  }
  if (strcmp(input, "f") == 0) {
    startActuator(true, true);
    return;
  }
  if (strcmp(input, "e") == 0) {
    startActuator(true, false);
    return;
  }
  if (strcmp(input, "r") == 0) {
    startActuator(false, false);
    return;
  }
  if (strcmp(input, "?") == 0) {
    printStatus(running ? F("MAIN ON") : F("MAIN OFF"));
    printSpeed();
    return;
  }

  char* end;
  const float speed = strtod(input, &end);
  while (*end == ' ' || *end == '\t') ++end;
  if (end == input || *end != '\0' ||
      !(speed >= MIN_SPEED_MM_S && speed <= MAX_SPEED_MM_S)) {
    printStatus(F("Enter a speed between 10 and 60 mm/s (example: 27.5)"));
    return;
  }

  const uint16_t compare = speedToCompare(speed);
  noInterrupts();
  requestedCompare = compare;
  if (!running) OCR1A = compare;
  interrupts();

  targetSpeedMmS = speed;
  printSpeed();
}

void setup() {
  setOutput(PULSE_PIN, HIGH);
  setOutput(DIRECTION_PIN, LOW);
  setOutput(AUX_IA_PIN, LOW);
  setOutput(AUX_IB_PIN, LOW);
  setOutput(ACT_IN1_PIN, LOW);
  setOutput(ACT_IN2_PIN, LOW);

  noInterrupts();
  TIMSK1 = 0;
  TCCR1A = 0;
  TCCR1B = 0;
  TCNT1 = 0;
  OCR1A = requestedCompare;
  TCCR1B = _BV(WGM12) | _BV(CS11);
  interrupts();

  Serial.begin(115200);
  Serial.println(F("j START / k BELT STOP / s ALL STOP / ? STATUS"));
  Serial.println(F("f FEED / e EXTEND 2.35 s / r RETRACT 2.55 s"));
  Serial.println(F("Enter mm/s (10-60), for example 27.5"));
  printSpeed();
}

void loop() {
  if (Serial.available() > 0) {
    const char ch = Serial.read();
    if (ch == 's' || ch == 'S') {
      stopBelt();
      stopActuator();
      inputLength = 0;
      discardLine = true;
      printStatus(F("ALL STOP"));
    } else if (ch == '\n' || ch == '\r') {
      if (!discardLine && inputLength > 0) {
        input[inputLength] = '\0';
        handleLine();
      }
      inputLength = 0;
      discardLine = false;
    } else if (!discardLine) {
      if (inputLength < sizeof(input) - 1) {
        input[inputLength++] = ch;
      } else {
        printStatus(F("Input too long"));
        discardLine = true;
      }
    }
  }

  checkActuator();
}
