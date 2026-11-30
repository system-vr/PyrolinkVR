// Shared monotonic steady clock helpers for native client subsystems.
#pragma once

#include <chrono>
#include <cstdint>

namespace pyrolinkvr {

// Returns monotonic steady-clock time in milliseconds.
inline double SteadyNowMs() {
    return std::chrono::duration<double, std::milli>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
}

// Returns monotonic steady-clock time in nanoseconds.
inline int64_t SteadyNowNs() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
}

} // namespace pyrolinkvr
