#include <Arduino.h>

const byte SENSOR_PIN = 12;
const byte DETECTED_LEVEL = LOW;
const unsigned long FILTER_MS = 5;

byte lastRawLevel = LOW;
byte stableLevel = LOW;
unsigned long rawChangedMs = 0;

bool passageStarted = false;
unsigned long passageCount = 0;

void printSensorState() {
  Serial.print(F("D12 값: "));
  Serial.print(stableLevel == HIGH ? F("HIGH") : F("LOW"));
  Serial.print(F(" | "));

  if (stableLevel == DETECTED_LEVEL) {
    Serial.println(F("감지됨"));
  } else {
    Serial.println(F("감지 해제"));
  }
}

void setup() {
  // 센서 단독 시험 중 기존 모터 출력을 정지 상태로 둡니다.
  digitalWrite(2, HIGH);
  pinMode(2, OUTPUT);
  digitalWrite(5, LOW);
  digitalWrite(6, LOW);
  pinMode(5, OUTPUT);
  pinMode(6, OUTPUT);

  pinMode(SENSOR_PIN, INPUT_PULLUP);
  Serial.begin(115200);

  lastRawLevel = digitalRead(SENSOR_PIN);
  stableLevel = lastRawLevel;
  rawChangedMs = millis();

  Serial.println(F("NG 수거함 입구 D12 센서 시험"));
  Serial.println(F("감지 후 해제되면 통과 횟수 +1"));
  Serial.println(F("통과 횟수는 재부팅하면 0으로 초기화됩니다."));
  printSensorState();
}

void loop() {
  const unsigned long now = millis();
  const byte rawLevel = digitalRead(SENSOR_PIN);

  if (rawLevel != lastRawLevel) {
    lastRawLevel = rawLevel;
    rawChangedMs = now;
  }

  if (rawLevel != stableLevel && now - rawChangedMs >= FILTER_MS) {
    stableLevel = rawLevel;
    printSensorState();

    if (stableLevel == DETECTED_LEVEL) {
      passageStarted = true;
    } else if (passageStarted) {
      passageStarted = false;
      ++passageCount;

      Serial.print(F("수거함 입구 통과 횟수: "));
      Serial.print(passageCount);
      Serial.println(F("회"));
    }
  }
}
