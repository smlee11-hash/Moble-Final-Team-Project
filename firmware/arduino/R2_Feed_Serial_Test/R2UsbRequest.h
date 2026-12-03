#pragma once

// All strings point into the zero-copy input buffer. Execute only after the
// request JsonDocument has left the stack; inputLine is not read again yet.
struct R2UsbRequest {
  const char* id = nullptr;
  const char* command = nullptr;
  const char* target = nullptr;
  const char* lot = nullptr;
  const char* error = nullptr;
  long recipeId = 0;
  long recipeVersion = 0;
  byte speed = 0;
};
