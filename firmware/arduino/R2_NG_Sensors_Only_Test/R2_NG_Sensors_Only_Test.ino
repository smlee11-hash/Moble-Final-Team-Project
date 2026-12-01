#include <Arduino.h>

// No motor commands: observe empty / covered / empty on D10 and D12.
constexpr byte AUX_LOAD_IR_PIN = 10;
constexpr byte NG_EXIT_IR_PIN = 12;
byte previousLoad = 255;
byte previousExit = 255;

void setup() {
  digitalWrite(2, HIGH);
  pinMode(2, OUTPUT);
  const byte stoppedPins[] = {5, 6, 9, 11};
  for (byte pin : stoppedPins) {
    digitalWrite(pin, LOW);
    pinMode(pin, OUTPUT);
  }
  pinMode(AUX_LOAD_IR_PIN, INPUT_PULLUP);
  pinMode(NG_EXIT_IR_PIN, INPUT_PULLUP);
  Serial.begin(115200);
  Serial.println(F("NG IR raw levels | motors OFF | empty -> covered -> empty"));
}

void loop() {
  const byte load = digitalRead(AUX_LOAD_IR_PIN);
  const byte exit = digitalRead(NG_EXIT_IR_PIN);
  if (load == previousLoad && exit == previousExit) return;
  previousLoad = load;
  previousExit = exit;
  Serial.print(F("D10="));
  Serial.print(load == HIGH ? F("HIGH") : F("LOW"));
  Serial.print(F(" D12="));
  Serial.println(exit == HIGH ? F("HIGH") : F("LOW"));
}
