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

const byte D4_DETECTED_LEVEL = LOW;
const byte D8_DETECTED_LEVEL = HIGH;
const unsigned long SENSOR_FILTER_MS = 5;

struct IrInput {
  byte pin;
  byte detectedLevel;
  bool rawDetected;
  bool detected;
  unsigned long changedAt;

  void begin() {
    pinMode(pin, INPUT_PULLUP);
    sync(millis());
  }

  void sync(unsigned long now) {
    rawDetected = detected = digitalRead(pin) == detectedLevel;
    changedAt = now;
  }

  bool update(unsigned long now) {
    const bool raw = digitalRead(pin) == detectedLevel;
    if (raw != rawDetected) {
      rawDetected = raw;
      changedAt = now;
    }
    if (rawDetected == detected || now - changedAt < SENSOR_FILTER_MS) {
      return false;
    }
    detected = rawDetected;
    return true;
  }
};

IrInput startIr = {4, D4_DETECTED_LEVEL, false, false, 0};
IrInput finishIr = {8, D8_DETECTED_LEVEL, false, false, 0};

bool measuringTravel = false;
bool travelResultPending = false;
unsigned long travelStartedAt = 0;
unsigned long travelTimeMs = 0;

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

  // Treat D4's level before the first pulse as the baseline for this run.
  startIr.sync(millis());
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
  measuringTravel = false;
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

void checkTravelSensors() {
  const unsigned long now = millis();
  const bool startChanged = startIr.update(now);
  const bool finishChanged = finishIr.update(now);
  const bool timerWasRunning = measuringTravel;

  if (finishChanged) {
    if (!finishIr.detected) {
      printStatus(F("D8 CLEAR"));
    } else if (!timerWasRunning) {
      printStatus(F("D8 DETECTED - WAITING FOR D4"));
    } else {
      travelTimeMs = now - travelStartedAt;
      travelResultPending = true;
      measuringTravel = false;
      printStatus(F("D8 DETECTED - TIMER END"));
    }
  }

  if (startChanged) {
    if (!startIr.detected) {
      printStatus(F("D4 CLEAR"));
    } else if (!mainRunning) {
      printStatus(F("D4 DETECTED - MAIN OFF"));
    } else if (timerWasRunning) {
      printStatus(F("D4 DETECTED - START UNCHANGED"));
    } else {
      travelStartedAt = now;
      measuringTravel = true;
      printStatus(F("D4 DETECTED - TIMER START"));
      if (finishIr.detected) {
        printStatus(F("D8 OCCUPIED - CLEAR THEN DETECT"));
      }
    }
  }
}

void printTravelResult() {
  if (!travelResultPending || Serial.availableForWrite() < 24) return;

  const unsigned long fraction = travelTimeMs % 1000;
  Serial.print(F("D4->D8: "));
  Serial.print(travelTimeMs / 1000);
  Serial.print('.');
  if (fraction < 100) Serial.print('0');
  if (fraction < 10) Serial.print('0');
  Serial.print(fraction);
  Serial.println(F(" s"));
  travelResultPending = false;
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
    printStatus(startIr.detected ? F("D4 DETECTED") : F("D4 CLEAR"));
    printStatus(finishIr.detected ? F("D8 DETECTED") : F("D8 CLEAR"));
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
  startIr.begin();
  finishIr.begin();

  Serial.begin(115200);
  Serial.println(F("R2 D4-D8 TIMING V3 READY"));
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
  checkTravelSensors();
  printTravelResult();
}
