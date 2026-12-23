#pragma once

#include "vr_platform.h"
#include <openvr_driver.h>

#include <chrono>
#include <cmath>
#include <cstdint>
#include <string>

namespace pyrolinkvr::bridge {

inline void log(const std::string& text) {
    if (vr::VRDriverContext() != nullptr && vr::VRDriverLog() != nullptr) {
        vr::VRDriverLog()->Log(("pyrolinkvr: " + text + "\n").c_str());
    }
}

struct IntervalStats {
    uint64_t count = 0;
    double sum = 0, sum_sq = 0, min = 1e9, max = 0;
    void add(double ms) {
        count++;
        sum += ms;
        sum_sq += ms * ms;
        if (ms < min) min = ms;
        if (ms > max) max = ms;
    }
    double mean() const { return count ? sum / double(count) : 0.0; }
    double stddev() const {
        if (count < 2) return 0.0;
        const double m = mean();
        const double v = sum_sq / double(count) - m * m;
        return v > 0 ? std::sqrt(v) : 0.0;
    }
    void reset() { *this = IntervalStats{}; }
};

inline std::string module_directory() {
    return module_directory_for(reinterpret_cast<const void*>(&module_directory));
}

} // namespace pyrolinkvr::bridge
