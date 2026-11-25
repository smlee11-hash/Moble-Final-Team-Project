#include <Arduino.h>

const byte SENSOR_PIN = 7;
const unsigned long FILTER_MS = 5;

byte rawLevel;
byte stableLevel;
unsigned long changedAt;

void printSensor() {
  if (stableLevel == LOW) {
    Serial.println(F("D7 LOW | DETECTED"));
  } else {
    Serial.println(F("D7 HIGH | CLEAR"));
  }
}

void setup() {
  pinMode(SENSOR_PIN, INPUT_PULLUP);
  rawLevel = stableLevel = digitalRead(SENSOR_PIN);
  changedAt = millis();

  Serial.begin(115200);
  Serial.println(F("D7 HW-201 SENSOR TEST"));
  printSensor();
}

void loop() {
  const unsigned long now = millis();
  const byte level = digitalRead(SENSOR_PIN);

  if (level != rawLevel) {
    rawLevel = level;
    changedAt = now;
  }

  if (rawLevel != stableLevel && now - changedAt >= FILTER_MS) {
    stableLevel = rawLevel;
    printSensor();
  }
}
