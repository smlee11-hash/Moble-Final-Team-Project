#include <avr/interrupt.h>

// Arduino UNO (ATmega328P, 16 MHz) only.
// Existing common-anode wiring: PUL- -> D2, DIR- -> D3,
// PUL+ / DIR+ -> UNO 5V.
const byte MAIN_PULSE_PIN = 2;
const byte MAIN_DIR_PIN = 3;
const byte NG_IA_PIN = 5;
const byte NG_IB_PIN = 6;

// Half the previous reference speed (186 us -> 372 us).
// Direction unchanged. Travel time at this setting has not been measured.
const unsigned int MAIN_HALF_PERIOD_US = 372;
const byte MAIN_DIRECTION = LOW;
bool running = false;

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
  if (running) return;
  noInterrupts();
  digitalWrite(MAIN_PULSE_PIN, HIGH);
  TCNT1 = 0;
  TIFR1 = _BV(OCF1A);
  TIMSK1 |= _BV(OCIE1A);
  interrupts();
  running = true;
  Serial.println(F("주 컨베이어 시작"));
}

void stopMain() {
  noInterrupts();
  TIMSK1 &= ~_BV(OCIE1A);
  digitalWrite(MAIN_PULSE_PIN, HIGH);
  interrupts();
  running = false;
  Serial.println(F("주 컨베이어 정지"));
}

void setup() {
  digitalWrite(MAIN_PULSE_PIN, HIGH);
  digitalWrite(MAIN_DIR_PIN, MAIN_DIRECTION);
  pinMode(MAIN_PULSE_PIN, OUTPUT);
  pinMode(MAIN_DIR_PIN, OUTPUT);

  // Keep the existing NG motor driver stopped throughout this sketch.
  digitalWrite(NG_IA_PIN, LOW);
  digitalWrite(NG_IB_PIN, LOW);
  pinMode(NG_IA_PIN, OUTPUT);
  pinMode(NG_IB_PIN, OUTPUT);

  setupMainTimer();
  Serial.begin(115200);
  Serial.println(F("주 컨베이어 전용 준비 완료 (현재 정지)"));
  Serial.println(F("j: 시작 / s: 정지 / ?: 상태"));
}

void loop() {
  if (Serial.available() <= 0) return;
  const char command = Serial.read();
  if (command == 'j' || command == 'J') startMain();
  else if (command == 's' || command == 'S') stopMain();
  else if (command == '?') {
    Serial.println(running ? F("주 컨베이어 동작 중") : F("주 컨베이어 정지 중"));
  }
}
