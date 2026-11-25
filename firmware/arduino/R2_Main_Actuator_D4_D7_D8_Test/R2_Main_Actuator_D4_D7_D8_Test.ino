#include <Arduino.h>
#include <avr/interrupt.h>
#include <avr/pgmspace.h>
#include <string.h>

// Arduino UNO
// Main belt: PUL- D2, DIR- D3, PUL+ / DIR+ 5V
// Actuator: L298N IN1 D9, IN2 D11
const byte MAIN_PULSE_PIN = 2;
const byte MAIN_DIR_PIN = 3;
const byte ACT_IN1 = 9;
const byte ACT_IN2 = 11;
const byte NG_IA_PIN = 5;
const byte NG_IB_PIN = 6;

const unsigned long SENSOR_FILTER_MS = 5;

struct IrInput {
  byte pin;
  byte detectedLevel;
  byte rawLevel;
  byte stableLevel;
  unsigned long changedAt;
  bool reportPending;

  void begin() {
    pinMode(pin, INPUT_PULLUP);
    rawLevel = stableLevel = digitalRead(pin);
    changedAt = millis();
    reportPending = true;
  }

  void update(unsigned long now) {
    const byte level = digitalRead(pin);
    if (level != rawLevel) {
      rawLevel = level;
      changedAt = now;
    }
    if (rawLevel != stableLevel && now - changedAt >= SENSOR_FILTER_MS) {
      stableLevel = rawLevel;
      reportPending = true;
    }
  }

  void printPending() {
    // A full line can be queued without delaying the actuator timer.
    if (!reportPending || Serial.availableForWrite() < 20) return;
    Serial.print(F("D"));
    Serial.print(pin);
    Serial.print(stableLevel == HIGH ? F(" HIGH | ") : F(" LOW | "));
    Serial.println(stableLevel == detectedLevel ? F("DETECTED") : F("CLEAR"));
    reportPending = false;
  }
};

IrInput sensors[] = {
  {4, LOW, 0, 0, 0, false},   // HW-201: feed exit
  {7, LOW, 0, 0, 0, false},   // HW-201: CAM1 entrance
  {8, HIGH, 0, 0, 0, false}   // Existing pickup sensor
};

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
unsigned long lastInputAt = 0;
const unsigned long INPUT_IDLE_MS = 30;

ISR(TIMER1_COMPA_vect) {
  PIND = _BV(PD2);
}

void printStatus(const __FlashStringHelper* message) {
  const size_t bytes = strlen_P(reinterpret_cast<PGM_P>(message)) + 2;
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
  if (mainRunning) {
    printStatus(F("MAIN ALREADY ON"));
    return;
  }

  noInterrupts();
  digitalWrite(MAIN_PULSE_PIN, HIGH);
  TCNT1 = 0;
  TIFR1 = _BV(OCF1A);
  TIMSK1 |= _BV(OCIE1A);
  interrupts();

  mainRunning = true;
  printStatus(F("MAIN START"));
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
    printStatus(F("ACT BUSY"));
    return;
  }
  if (automatic && !mainRunning) {
    printStatus(F("START MAIN WITH j FIRST"));
    return;
  }

  actuatorPhase = automatic ? FEED_EXTEND : MANUAL;
  driveActuator(extend);
  printStatus(extend ? F("ACT EXTEND") : F("ACT RETRACT"));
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
    printStatus(F("ACT DWELL"));
  } else if (actuatorPhase == FEED_WAIT) {
    driveActuator(false);
    actuatorPhase = FEED_RETRACT;
    printStatus(F("ACT RETRACT"));
  } else {
    const bool wasAutomatic = actuatorPhase == FEED_RETRACT;
    stopActuator();
    printStatus(wasAutomatic ? F("FEED DONE") : F("ACT STOP"));
  }
}

void checkSensors() {
  const unsigned long now = millis();
  for (IrInput& sensor : sensors) {
    sensor.update(now);
    sensor.printPending();
  }
}

void handleCommand() {
  if (strcmp(line, "j") == 0) {
    startMain();
  } else if (strcmp(line, "k") == 0) {
    stopMain();
    if (actuatorPhase != IDLE && actuatorPhase != MANUAL) {
      stopActuator();
      printStatus(F("MAIN STOP / FEED CANCELED"));
    } else {
      printStatus(F("MAIN STOP"));
    }
  } else if (strcmp(line, "?") == 0) {
    printStatus(mainRunning ? F("MAIN ON") : F("MAIN OFF"));
    printStatus(actuatorPhase == IDLE ? F("ACT IDLE") : F("ACT BUSY"));
    for (IrInput& sensor : sensors) sensor.reportPending = true;
  } else if (strcmp(line, "f") == 0) {
    startActuator(true, true);
  } else if (strcmp(line, "e") == 0) {
    startActuator(true, false);
  } else if (strcmp(line, "r") == 0) {
    startActuator(false, false);
  } else {
    printStatus(F("j MAIN START / k MAIN STOP / s STOP ALL"));
    printStatus(F("f FEED / e EXTEND / r RETRACT / ? STATUS"));
  }
}

void finishInput() {
  if (overflowed) {
    printStatus(F("ERR LINE TOO LONG"));
  } else if (lineLength > 0) {
    line[lineLength] = '\0';
    handleCommand();
  }

  lineLength = 0;
  overflowed = false;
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

  digitalWrite(NG_IA_PIN, LOW);
  digitalWrite(NG_IB_PIN, LOW);
  pinMode(NG_IA_PIN, OUTPUT);
  pinMode(NG_IB_PIN, OUTPUT);

  setupMainTimer();
  for (IrInput& sensor : sensors) sensor.begin();

  Serial.begin(115200);
  Serial.println(F("R2 D4 / D7 / D8 MONITOR READY"));
  Serial.println(F("115200 baud / New Line or No Line Ending"));
  Serial.println(F("j MAIN START / k MAIN STOP / s STOP ALL"));
  Serial.println(F("f FEED / e EXTEND / r RETRACT / ? STATUS"));
}

void loop() {
  if (Serial.available() > 0) {
    const char ch = Serial.read();

    if (ch == 's' || ch == 'S') {
      stopMain();
      stopActuator();
      lineLength = 0;
      overflowed = false;
      printStatus(F("ALL STOP"));
    } else if (ch == '\r' || ch == '\n') {
      finishInput();
    } else {
      lastInputAt = millis();
      if (!overflowed) {
        if (lineLength < sizeof(line) - 1) line[lineLength++] = ch;
        else overflowed = true;
      }
    }
  } else if ((lineLength > 0 || overflowed) &&
             millis() - lastInputAt >= INPUT_IDLE_MS) {
    finishInput();
  }

  checkActuator();
  checkSensors();
}
