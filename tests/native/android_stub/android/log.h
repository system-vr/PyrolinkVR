// Minimal stand-in for the NDK's <android/log.h> so log.cpp can be compiled and
// exercised on the host. Only the symbols log.cpp actually references are declared.
#pragma once

#define ANDROID_LOG_INFO 4

inline int __android_log_print(int, const char*, const char*, ...) { return 0; }
