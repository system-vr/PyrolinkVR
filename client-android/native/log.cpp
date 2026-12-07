// File logger implementation. See log.h.
#include "log.h"

#include <android/log.h>
#include <cstdio>
#include <cstdarg>
#include <cstring>
#include <chrono>
#include <ctime>
#include <mutex>

// localtime_r is POSIX; MSVC only has the bounds-checked localtime_s with reversed
// arguments. The host test build compiles this file, so bridge the difference here
// rather than in the test harness.
#if defined(_MSC_VER)
#define PYROLINKVR_LOCALTIME_R(t, tm) localtime_s((tm), (t))
#else
#define PYROLINKVR_LOCALTIME_R(t, tm) localtime_r((t), (tm))
#endif

namespace pyrolinkvr {
namespace {

std::string g_log_path;
FILE* g_log_file = nullptr;
std::mutex g_log_mutex;
// Byte offset of the log file when the current streaming session started. Zero means
// "no mark", which makes ReadLogSinceSessionStart fall back to the whole file.
long long g_session_start_offset = 0;

void AppendFile(const char* text) {
    if (!g_log_file && !g_log_path.empty()) {
        g_log_file = fopen(g_log_path.c_str(), "a");
        if (g_log_file) {
            setvbuf(g_log_file, nullptr, _IOLBF, 4096);
        }
    }
    if (!g_log_file) return;
    fputs(text, g_log_file);
    fputc('\n', g_log_file);
}

} // namespace

void SetLogPath(const std::string& path) {
    std::lock_guard<std::mutex> lk(g_log_mutex);
    if (g_log_file) {
        fclose(g_log_file);
        g_log_file = nullptr;
    }
    g_log_path = path;
    g_session_start_offset = 0;
    AppendFile("--- native client log attached ---");
}

void MarkSessionStart() {
    std::lock_guard<std::mutex> lk(g_log_mutex);
    if (g_log_file) fflush(g_log_file);
    g_session_start_offset = 0;
    if (g_log_path.empty()) return;
    FILE* f = fopen(g_log_path.c_str(), "rb");
    if (!f) return;
    if (fseek(f, 0, SEEK_END) == 0) {
        const long pos = ftell(f);
        if (pos > 0) g_session_start_offset = static_cast<long long>(pos);
    }
    fclose(f);
}

std::string ReadLogSinceSessionStart(size_t max_bytes) {
    std::lock_guard<std::mutex> lk(g_log_mutex);
    if (g_log_file) fflush(g_log_file);
    if (g_log_path.empty()) return std::string();

    FILE* f = fopen(g_log_path.c_str(), "rb");
    if (!f) return std::string();

    std::string out;
    bool capped = false;
    if (fseek(f, 0, SEEK_END) == 0) {
        const long end = ftell(f);
        if (end > 0) {
            long start = g_session_start_offset > 0 && g_session_start_offset <= end
                             ? static_cast<long>(g_session_start_offset)
                             : 0;
            // Cap from the end: the tail is what explains a failure, and the whole file
            // can be tens of megabytes on a long-lived install.
            if (max_bytes > 0 && static_cast<size_t>(end - start) > max_bytes) {
                start = end - static_cast<long>(max_bytes);
                capped = true;
            }
            if (start < end && fseek(f, start, SEEK_SET) == 0) {
                out.resize(static_cast<size_t>(end - start));
                const size_t read = fread(&out[0], 1, out.size(), f);
                out.resize(read);
            }
        }
    }
    fclose(f);

    // A cap that lands mid-line would start the text with a fragment; drop it. The mark
    // itself always sits on a line boundary, so only a capped read needs this.
    if (capped && !out.empty()) {
        const size_t nl = out.find('\n');
        if (nl != std::string::npos && nl + 1 < out.size()) out.erase(0, nl + 1);
    }
    return out;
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
    PYROLINKVR_LOCALTIME_R(&t, &tm);
    char stamped[2200];
    snprintf(stamped, sizeof(stamped), "%02d-%02d %02d:%02d:%02d %s",
             tm.tm_mon + 1, tm.tm_mday, tm.tm_hour, tm.tm_min, tm.tm_sec, buffer);

    std::lock_guard<std::mutex> lk(g_log_mutex);
    AppendFile(stamped);
}

} // namespace pyrolinkvr