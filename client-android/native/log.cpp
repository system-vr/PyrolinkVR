// File logger implementation. See log.h.
#include "log.h"

#include <android/log.h>
#include <cstdio>
#include <cstdarg>
#include <cstring>
#include <chrono>
#include <mutex>

namespace pyrolinkvr {
namespace {

std::string g_log_path;
std::mutex g_log_mutex;

void AppendFile(const char* text) {
    if (g_log_path.empty()) return;
    FILE* f = fopen(g_log_path.c_str(), "a");
    if (!f) return;
    fputs(text, f);
    fputc('\n', f);
    fclose(f);
}

} // namespace

void SetLogPath(const std::string& path) {
    std::lock_guard<std::mutex> lk(g_log_mutex);
    g_log_path = path;
    AppendFile("--- native client log attached ---");
}

void LogLine(const char* fmt, ...) {
    char buffer[2048];
    va_list args;
    va_start(args, fmt);
    vsnprintf(buffer, sizeof(buffer), fmt, args);
    va_end(args);

    __android_log_print(ANDROID_LOG_INFO, "PyrolinkClient", "%s", buffer);

    // Timestamp prefix, matching the probe's MM-dd HH:mm:ss format.
    auto now = std::chrono::system_clock::now();
    std::time_t t = std::chrono::system_clock::to_time_t(now);
    std::tm tm{};
    localtime_r(&t, &tm);
    char stamped[2200];
    snprintf(stamped, sizeof(stamped), "%02d-%02d %02d:%02d:%02d %s",
             tm.tm_mon + 1, tm.tm_mday, tm.tm_hour, tm.tm_min, tm.tm_sec, buffer);

    std::lock_guard<std::mutex> lk(g_log_mutex);
    AppendFile(stamped);
}

} // namespace pyrolinkvr