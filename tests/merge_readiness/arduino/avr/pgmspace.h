#pragma once

#include <cstring>

using PGM_P = const char*;

inline std::size_t strlen_P(PGM_P text) {
  return std::strlen(text);
}
