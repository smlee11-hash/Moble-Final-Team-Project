#pragma once

// Error/status literals live in flash on UNO, not in the scarce SRAM.
#if defined(__AVR__) && !defined(R2_CLAMP_HOST_TEST)
using R2Text = const __FlashStringHelper*;
#define R2_TEXT(value) F(value)
#else
using R2Text = const char*;
#define R2_TEXT(value) value
#endif

// All strings point into the zero-copy input buffer. Execute only after the
// request JsonDocument has left the stack; inputLine is not read again yet.
enum class PusherCommand : byte { Recover, Extend, Retract };
struct R2UsbRequest {
  const char* id = nullptr;
  const char* command = nullptr;
  const char* target = nullptr;  // STATE target ID or LCD session ID.
  // Recipe lot / LCD state / reset token share the command-specific payload.
  const char* text = nullptr;
  R2Text error = nullptr;
  long number = 0;  // Recipe ID or LCD display sequence, depending on command.
  long recipeVersion = 0;
  byte speed = 0;
};
