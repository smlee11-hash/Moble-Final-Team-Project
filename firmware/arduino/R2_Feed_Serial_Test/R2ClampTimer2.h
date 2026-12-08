#pragma once

// Timer2 pulse generator: stage-1 standalone motion physically checked.
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
#include <Arduino.h>
#include <avr/interrupt.h>
#include <util/atomic.h>

#if !defined(__AVR_ATmega328P__) || F_CPU != 16000000UL
#error "This driver is for a 16 MHz ATmega328P Arduino UNO."
#endif

// A0 = PC0 (left), A1 = PC1 (right).
// Timer2: prescaler 8 -> 0.5 us per tick.
const uint16_t SERVO_FRAME_TICKS = 40000;  // 20 ms
volatile uint16_t servoLeftTicks = 3000;
volatile uint16_t servoRightTicks = 3000;

static uint16_t frameLeftTicks = 3000;
static uint16_t frameRightTicks = 3000;
static uint16_t servoTicksRemaining = 0;
static uint8_t servoPhase = 0;

// Keep every scheduled interval at least 32 us long.
// OCR2A is advanced from its previous value, so chunking does not
// accumulate the execution time of the interrupt handler.
static inline void scheduleServoChunk() {
  uint16_t chunk = servoTicksRemaining;
  if (chunk > 256) {
    chunk = (chunk < 320) ? chunk - 64 : 256;
  }
  servoTicksRemaining -= chunk;
  const uint8_t prior = OCR2A;
  const uint8_t now = TCNT2;
  // UART/Timer0 service can delay this ISR past a short final chunk. A compare
  // already in the past would extend the pulse by a full 128 us wrap.
  OCR2A = chunk < 256 && uint8_t(now - prior) >= chunk - 8
      ? uint8_t(now + 8) : uint8_t(prior + chunk);
}

static inline void scheduleServoTicks(uint16_t ticks) {
  servoTicksRemaining = ticks;
  scheduleServoChunk();
}

ISR(TIMER2_COMPA_vect) {
  if (servoTicksRemaining != 0) {
    scheduleServoChunk();
    return;
  }

  if (servoPhase == 0) {
    frameLeftTicks = servoLeftTicks;
    frameRightTicks = servoRightTicks;
    PORTC |= _BV(PC0);
    servoPhase = 1;
    scheduleServoTicks(frameLeftTicks);
  } else if (servoPhase == 1) {
    PORTC &= ~_BV(PC0);
    PORTC |= _BV(PC1);
    servoPhase = 2;
    scheduleServoTicks(frameRightTicks);
  } else {
    PORTC &= ~_BV(PC1);
    servoPhase = 0;
    scheduleServoTicks(
        SERVO_FRAME_TICKS - frameLeftTicks - frameRightTicks);
  }
}

void writeServoAngles(int leftAngle, int rightAngle) {
  leftAngle = constrain(leftAngle, 0, 180);
  rightAngle = constrain(rightAngle, 0, 180);

  // Same default angle mapping as Servo.h: 544 .. 2400 us.
  uint16_t leftTicks =
      uint16_t(map(leftAngle, 0, 180, 544, 2400)) * 2;
  uint16_t rightTicks =
      uint16_t(map(rightAngle, 0, 180, 544, 2400)) * 2;

  ATOMIC_BLOCK(ATOMIC_RESTORESTATE) {
    if (motionStopRequested()) return;
    servoLeftTicks = leftTicks;
    servoRightTicks = rightTicks;
  }
}

void beginServoTimer2() {
  digitalWrite(A0, LOW);
  digitalWrite(A1, LOW);
  pinMode(A0, OUTPUT);
  pinMode(A1, OUTPUT);

  ATOMIC_BLOCK(ATOMIC_RESTORESTATE) {
    TCCR2B = 0;
    TIMSK2 = 0;
    TCCR2A = 0;  // Normal mode
    TCNT2 = 0;
    OCR2A = 128;
    servoTicksRemaining = 0;
    servoPhase = 0;
    TIFR2 = _BV(OCF2A) | _BV(OCF2B) | _BV(TOV2);
    TIMSK2 = _BV(OCIE2A);
    TCCR2B = _BV(CS21);  // Prescaler 8
  }
}

#else
// Logic-only host test adapter; it does not simulate physical servo position.
#ifdef R2_CLAMP_HOST_TEST
int hostServoLeft = -1, hostServoRight = -1;
int hostFirstServoLeft = -1, hostFirstServoRight = -1;
void writeServoAngles(int left, int right) {
  if (motionStopRequested()) return;
  hostServoLeft = left; hostServoRight = right;
}
void beginServoTimer2() { hostFirstServoLeft = hostServoLeft; hostFirstServoRight = hostServoRight; }
#else
void writeServoAngles(int, int) {}
void beginServoTimer2() {}
#endif
#endif
