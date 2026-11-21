#include <Arduino.h>
#include <stdlib.h>
#include <string.h>

// UNO D9 -> L298N IN1, UNO D11 -> L298N IN2
const byte IN1 = 9;
const byte IN2 = 11;
unsigned long durationMs = 500;
unsigned long startedMs = 0;
bool moving = false;
char line[16];
byte length = 0;
bool overflowed = false;

void stopActuator() {
  digitalWrite(IN1, LOW);
  digitalWrite(IN2, LOW);
  moving = false;
}

void startActuator(bool extend) {
  if (moving) {
    Serial.println(F("동작 중입니다. 정지 후 다시 입력하세요."));
    return;
  }
  stopActuator();
  digitalWrite(extend ? IN2 : IN1, HIGH);
  startedMs = millis();
  moving = true;
  Serial.print(extend ? F("내밀기: ") : F("당기기: "));
  Serial.print(durationMs);
  Serial.println(F(" ms"));
}

void checkMotion() {
  if (moving && millis() - startedMs >= durationMs) {
    stopActuator();
    Serial.println(F("설정 시간 종료 -> 정지"));
  }
}

void handleCommand() {
  if (strcmp(line, "e") == 0) startActuator(true);
  else if (strcmp(line, "r") == 0) startActuator(false);
  else if (line[0] == 't') {
    if (moving) {
      Serial.println(F("정지 후 시간을 변경하세요."));
      return;
    }
    bool valid = line[1] != '\0';
    for (byte i = 1; line[i]; ++i) {
      if (line[i] < '0' || line[i] > '9') valid = false;
    }
    const unsigned long value = strtoul(line + 1, nullptr, 10);
    if (!valid || value < 1 || value > 30000) {
      Serial.println(F("시간은 1~30000 ms. 예: t1000"));
      return;
    }
    durationMs = value;
    Serial.print(F("동작 시간 설정: "));
    Serial.print(durationMs);
    Serial.println(F(" ms"));
  } else {
    Serial.println(F("e: 내밀기 / r: 당기기 / s: 정지 / t1000: 시간 설정"));
  }
}

void setup() {
  digitalWrite(IN1, LOW);
  digitalWrite(IN2, LOW);
  pinMode(IN1, OUTPUT);
  pinMode(IN2, OUTPUT);
  stopActuator();
  Serial.begin(115200);
  Serial.println(F("액추에이터 시험 준비 완료 (현재 정지)"));
  Serial.println(F("115200 baud / New Line"));
  Serial.println(F("e: 내밀기 / r: 당기기 / s: 즉시 정지"));
  Serial.println(F("t1000: 동작 시간 1초로 설정 (기본 0.5초)"));
}

void loop() {
  checkMotion();
  while (Serial.available() > 0) {
    const char ch = Serial.read();
    if (ch == 's' || ch == 'S') {
      stopActuator();
      length = 0;
      overflowed = false;
      Serial.println(F("정지"));
    } else if (ch == '\r') {
      // CRLF도 허용
    } else if (ch == '\n') {
      if (overflowed) Serial.println(F("입력이 너무 깁니다. 다시 입력하세요."));
      else if (length) {
        line[length] = '\0';
        handleCommand();
      }
      length = 0;
      overflowed = false;
    } else if (!overflowed) {
      if (length < sizeof(line) - 1) line[length++] = ch;
      else overflowed = true;
    }
    checkMotion();
  }
}
