#include <Arduino.h>

const unsigned long FILTER_MS = 5;

struct Sensor {
  byte pin;
  byte detectedLevel;
  byte rawLevel;
  byte stableLevel;
  unsigned long changedAt;

  void begin() {
    pinMode(pin, INPUT_PULLUP);
    rawLevel = stableLevel = digitalRead(pin);
    changedAt = millis();
    report();
  }

  void update(unsigned long now) {
    const byte level = digitalRead(pin);
    if (level != rawLevel) {
      rawLevel = level;
      changedAt = now;
    }

    if (rawLevel != stableLevel && now - changedAt >= FILTER_MS) {
      stableLevel = rawLevel;
      report();
    }
  }

  void report() const {
    Serial.print(F("D"));
    Serial.print(pin);
    Serial.print(stableLevel == HIGH ? F(" HIGH | ") : F(" LOW | "));
    Serial.println(stableLevel == detectedLevel ? F("DETECTED") : F("CLEAR"));
  }
};

Sensor startSensor = {4, LOW, HIGH, HIGH, 0};    // HW-201
Sensor pickupSensor = {8, HIGH, LOW, LOW, 0};   // Existing pickup sensor

void setup() {
  Serial.begin(115200);
  Serial.println(F("D4 / D8 SENSOR TEST"));
  startSensor.begin();
  pickupSensor.begin();
}

void loop() {
  const unsigned long now = millis();
  startSensor.update(now);
  pickupSensor.update(now);
}
