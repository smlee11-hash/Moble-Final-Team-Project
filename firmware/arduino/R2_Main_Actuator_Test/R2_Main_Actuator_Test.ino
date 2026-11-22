#include <Arduino.h>
#include <avr/interrupt.h>
#include <stdlib.h>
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

// 이전 186us의 절반 속도. 방향은 유지.
const unsigned int MAIN_HALF_PERIOD_US = 372;
const byte MAIN_DIRECTION = LOW;
bool mainRunning = false;

unsigned long actuatorDurationMs = 2000;
unsigned long actuatorStartedMs = 0;
bool actuatorMoving = false;

char line[16];
byte lineLength = 0;
bool overflowed = false;

ISR(TIMER1_COMPA_vect) {
  PIND = _BV(PD2);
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
  Serial.println(F("주 컨베이어 시작"));
}

void stopMain() {
  noInterrupts();
  TIMSK1 &= ~_BV(OCIE1A);
  digitalWrite(MAIN_PULSE_PIN, HIGH);
  interrupts();
  mainRunning = false;
}

void stopActuator() {
  digitalWrite(ACT_IN1, LOW);
  digitalWrite(ACT_IN2, LOW);
  actuatorMoving = false;
}

void startActuator(bool extend) {
  if (actuatorMoving) {
    Serial.println(F("액추에이터 동작 중. 멈춘 뒤 다시 입력하세요."));
    return;
  }
  stopActuator();
  digitalWrite(extend ? ACT_IN2 : ACT_IN1, HIGH);
  actuatorStartedMs = millis();
  actuatorMoving = true;
  Serial.print(extend ? F("내밀기: ") : F("당기기: "));
  Serial.print(actuatorDurationMs);
  Serial.println(F(" ms"));
}

void checkActuator() {
  if (actuatorMoving && millis() - actuatorStartedMs >= actuatorDurationMs) {
    stopActuator();
    Serial.println(F("액추에이터 설정 시간 종료 -> 정지"));
  }
}

void handleCommand() {
  if (strcmp(line, "j") == 0) startMain();
  else if (strcmp(line, "k") == 0) {
    stopMain();
    Serial.println(F("주 컨베이어만 정지"));
  }
  else if (strcmp(line, "e") == 0) startActuator(true);
  else if (strcmp(line, "r") == 0) startActuator(false);
  else if (line[0] == 't') {
    if (actuatorMoving) {
      Serial.println(F("액추에이터 정지 후 시간을 변경하세요."));
      return;
    }
    bool valid = line[1] != '\0';
    for (byte i = 1; line[i]; ++i) {
      if (line[i] < '0' || line[i] > '9') valid = false;
    }
    const unsigned long value = strtoul(line + 1, nullptr, 10);
    if (!valid || value < 1 || value > 30000) {
      Serial.println(F("시간은 1~30000 ms. 예: t2000"));
      return;
    }
    actuatorDurationMs = value;
    Serial.print(F("내밀기/당기기 시간 설정: "));
    Serial.print(actuatorDurationMs);
    Serial.println(F(" ms"));
  }
  else {
    Serial.println(F("j: 벨트 시작 / k: 벨트만 정지 / e: 내밀기 / r: 당기기"));
    Serial.println(F("s: 모두 정지 / t2000: 액추에이터 시간 2초"));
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
  Serial.println(F("j: 벨트 시작 / k: 벨트만 정지"));
  Serial.println(F("e: 2초 내밀기 / r: 2초 당기기 / s: 모두 정지"));
  Serial.println(F("t2000: 내밀기/당기기 시간 설정 (ms)"));
}

void loop() {
  checkActuator();
  while (Serial.available() > 0) {
    const char ch = Serial.read();
    // 줄바꿈을 기다리지 않고 s 수신 즉시 두 장치 정지
    if (ch == 's' || ch == 'S') {
      stopMain();
      stopActuator();
      lineLength = 0;
      overflowed = false;
      Serial.println(F("주 컨베이어 + 액추에이터 모두 정지"));
    }
    else if (ch == '\r') {
      // CRLF도 허용
    }
    else if (ch == '\n') {
      if (overflowed) Serial.println(F("입력이 너무 깁니다. 다시 입력하세요."));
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
    checkActuator();
  }
}
