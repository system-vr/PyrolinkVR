// File logger for the native client. Mirrors the probe's probe.log: every line is
// appended to client.log in the app's external files dir, so a crash that never reaches
// the UI still leaves evidence up to the crash point. The path is set from Kotlin once
// the library loads; until then, lines go to logcat only.
#pragma once

#include <string>

namespace pyrolinkvr {

// Sets the log file path (called from JNI after load). Thread-safe enough for the
// single-writer bring-up; the file is opened in append mode per line.
void SetLogPath(const std::string& path);

// Appends a timestamped line to the log file and to logcat. printf-style.
void LogLine(const char* fmt, ...);

} // namespace pyrolinkvr

#define CLOG(...) ::pyrolinkvr::LogLine(__VA_ARGS__)