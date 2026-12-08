// File logger for the native client. Mirrors the probe's probe.log: every line is
// appended to client.log in the app's external files dir, so a crash that never reaches
// the UI still leaves evidence up to the crash point. The path is set from Kotlin once
// the library loads; until then, lines go to logcat only.
#pragma once

#include <cstddef>
#include <string>

namespace pyrolinkvr {

// Sets the log file path (called from JNI after load). Thread-safe enough for the
// single-writer bring-up; the file is opened in append mode per line.
void SetLogPath(const std::string& path);

// Records a static-string-literal stage breadcrumb for the async-signal-safe crash handler.
void LogSetStage(const char* stage_literal);

// Flushes and fsyncs the log file so recent milestones survive a sudden native crash.
void LogFlush();

// Appends a timestamped line to the log file and to logcat. printf-style.
void LogLine(const char* fmt, ...);

// Records the byte offset of the log file at the start of a streaming session, so the
// streamer can be sent just this session's lines instead of the whole history. The file
// is never truncated, so a long-lived install can accumulate megabytes.
void MarkSessionStart();

// Reads the log from the last MarkSessionStart() to the end, capped to the last
// max_bytes. Returns an empty string when no log file is attached or nothing has been
// written since the mark.
std::string ReadLogSinceSessionStart(size_t max_bytes);

} // namespace pyrolinkvr

#define CLOG(...) ::pyrolinkvr::LogLine(__VA_ARGS__)