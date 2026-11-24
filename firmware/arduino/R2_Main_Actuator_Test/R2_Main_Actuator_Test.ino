#include <Arduino.h>
#include <avr/interrupt.h>
#include <avr/pgmspace.h>
#include <string.h>

// Arduino UNO 전용
// 주 컨베이어: PUL- D2 / DIR- D3 / PUL+, DIR+ 5V
// 액추에이터: L298N IN1 D9 / IN2 D11 / GND 공통 / ENA 점퍼 유지
const byte MAIN_PULSE_PIN = 2;
const byte MAIN_DIR_PIN = 3;
const byte ACT_IN1 = 9;
const byte ACT_IN2 = 11;
const byte NG_IA_PIN = 5;
const byte NG_IB_PIN = 6;

// 현재 시험 속도: 펄스 반주기 248 µs
const unsigned int MAIN_HALF_PERIOD_US = 248;
const byte MAIN_DIRECTION = LOW;
bool mainRunning = false;

const unsigned long ACTUATOR_DURATION_MS = 2000;
const unsigned long FEED_WAIT_MS = 300;

enum ActuatorPhase : byte {
  IDLE, MANUAL, FEED_EXTEND, FEED_WAIT, FEED_RETRACT
};

ActuatorPhase actuatorPhase = IDLE;
unsigned long actuatorStartedMs = 0;

char line[16];
byte lineLength = 0;
bool overflowed = false;

ISR(TIMER1_COMPA_vect) {
  PIND = _BV(PD2);
}

void printStatus(const __FlashStringHelper* message) {
  const size_t bytes = strlen_P(reinterpret_cast<PGM_P>(message)) + 2;
  // 실행 중 상태 출력은 송신 버퍼가 찼을 때 기다리지 않는다.
  if (static_cast<size_t>(Serial.availableForWrite()) >= bytes) {
    Serial.println(message);
  }
}

void setupMainTimer() {
  noInterrupts();
  TCCR1A = 0;
  TCCR1B = 0;
  TCNT1 = 0;
  OCR1A = MAIN_HALF_PERIOD_US * 2UL - 1;
  TCCR1B = _BV(WGM12) | _BV(CS11);
  TIMSK1 = 0;
  interrupts();
}

void startMain() {
  if (mainRunning) return;
  noInterrupts();
  digitalWrite(MAIN_PULSE_PIN, HIGH);
  TCNT1 = 0;
  TIFR1 = _BV(OCF1A);
  TIMSK1 |= _BV(OCIE1A);
  interrupts();
  mainRunning = true;
  printStatus(F("주 컨베이어 시작"));
}

void stopMain() {
  noInterrupts();
  TIMSK1 &= ~_BV(OCIE1A);
  digitalWrite(MAIN_PULSE_PIN, HIGH);
  interrupts();
  mainRunning = false;
}

void clearActuatorOutputs() {
  digitalWrite(ACT_IN1, LOW);
  digitalWrite(ACT_IN2, LOW);
}

void stopActuator() {
  clearActuatorOutputs();
  actuatorPhase = IDLE;
}

void driveActuator(bool extend) {
  clearActuatorOutputs();
  digitalWrite(extend ? ACT_IN2 : ACT_IN1, HIGH);
  actuatorStartedMs = millis();
}

void startActuator(bool extend, bool automatic) {
  if (actuatorPhase != IDLE) {
    printStatus(F("액추에이터 동작 중"));
    return;
  }
  if (automatic && !mainRunning) {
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
    actuatorPhase == FEED_WAIT ? FEED_WAIT_MS : ACTUATOR_DURATION_MS;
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

void handleCommand() {
  if (strcmp(line, "j") == 0) startMain();
  else if (strcmp(line, "k") == 0) {
    stopMain();
    if (actuatorPhase != IDLE && actuatorPhase != MANUAL) {
      stopActuator();
      printStatus(F("벨트 정지 / 자동 왕복 취소"));
    } else {
      printStatus(F("주 컨베이어만 정지"));
    }
  }
  else if (strcmp(line, "f") == 0) startActuator(true, true);
  else if (strcmp(line, "e") == 0) startActuator(true, false);
  else if (strcmp(line, "r") == 0) startActuator(false, false);
  else {
    printStatus(F("j 시작 / k 벨트 정지 / s 모두 정지"));
    printStatus(F("f 자동 왕복 / e 내밀기 / r 당기기"));
  }
}

void setup() {
  digitalWrite(MAIN_PULSE_PIN, HIGH);
  digitalWrite(MAIN_DIR_PIN, MAIN_DIRECTION);
  pinMode(MAIN_PULSE_PIN, OUTPUT);
  pinMode(MAIN_DIR_PIN, OUTPUT);

  digitalWrite(ACT_IN1, LOW);
  digitalWrite(ACT_IN2, LOW);
  pinMode(ACT_IN1, OUTPUT);
  pinMode(ACT_IN2, OUTPUT);
  stopActuator();

  // 이번 코드에서 NG 컨베이어는 정지 상태 유지
  digitalWrite(NG_IA_PIN, LOW);
  digitalWrite(NG_IB_PIN, LOW);
  pinMode(NG_IA_PIN, OUTPUT);
  pinMode(NG_IB_PIN, OUTPUT);

  setupMainTimer();
  Serial.begin(115200);
  Serial.println(F("주 컨베이어 + 액추에이터 준비 완료 (모두 정지)"));
  Serial.println(F("115200 baud / New Line"));
  Serial.println(F("j: 벨트 시작 / k: 벨트 정지 / s: 모두 정지"));
  Serial.println(F("f: 자동 왕복 / e: 수동 내밀기 / r: 수동 당기기"));
}

void loop() {
  // 입력이 계속 들어와도 매 바이트 처리 뒤 타이머를 확인한다.
  if (Serial.available() > 0) {
    const char ch = Serial.read();
    // 줄바꿈을 기다리지 않고 s 수신 즉시 두 장치 정지
    if (ch == 's' || ch == 'S') {
      stopMain();
      stopActuator();
      lineLength = 0;
      overflowed = false;
      printStatus(F("주 컨베이어 + 액추에이터 모두 정지"));
    }
    else if (ch == '\r') {
      // CRLF도 허용
    }
    else if (ch == '\n') {
      if (overflowed) printStatus(F("입력이 너무 깁니다. 다시 입력하세요."));
      else if (lineLength) {
        line[lineLength] = '\0';
        handleCommand();
      }
      lineLength = 0;
      overflowed = false;
    }
    else if (!overflowed) {
      if (lineLength < sizeof(line) - 1) line[lineLength++] = ch;
      else overflowed = true;
    }
  }
  checkActuator();
}
