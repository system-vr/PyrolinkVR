// File logger implementation. See log.h.
#include "log.h"

#ifdef __ANDROID__
#include <android/log.h>
#endif
#include <atomic>
#include <cstdio>
#include <cstdarg>
#include <cstdlib>
#include <cstring>
#include <chrono>
#include <ctime>
#include <mutex>
#if !defined(_MSC_VER)
#include <csignal>
#include <unistd.h>
#if !defined(__ANDROID__) && defined(__GLIBC__)
#include <execinfo.h>
#endif
#endif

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

std::atomic<const char*> g_crash_stage{"startup"};
std::atomic<int> g_log_fd{-1};

#if !defined(_MSC_VER)
const char* SignalName(int sig) {
    switch (sig) {
        case SIGSEGV: return "SIGSEGV";
        case SIGABRT: return "SIGABRT";
        case SIGBUS:  return "SIGBUS";
        case SIGFPE:  return "SIGFPE";
        case SIGILL:  return "SIGILL";
        default:      return "SIGNAL";
    }
}

void SafeWriteStr(int fd, const char* s) {
    if (fd < 0 || !s) return;
    size_t len = 0;
    while (s[len] != '\0') ++len;
    if (len > 0) {
        (void)::write(fd, s, len);
    }
}

void CrashSignalHandler(int sig) {
    const int fd = g_log_fd.load(std::memory_order_relaxed);
    const char* stage = g_crash_stage.load(std::memory_order_relaxed);
    auto write_both = [&](const char* s) {
        SafeWriteStr(fd, s);
        SafeWriteStr(STDERR_FILENO, s);
    };
    write_both("\n!!! FATAL NATIVE CRASH: ");
    write_both(SignalName(sig));
    write_both(" at stage=");
    write_both(stage ? stage : "unknown");
    write_both(" !!!\n");
#if !defined(__ANDROID__) && defined(__GLIBC__)
    void* frames[48];
    const int nframes = ::backtrace(frames, 48);
    if (nframes > 0) {
        write_both("--- native backtrace ---\n");
        if (fd >= 0) ::backtrace_symbols_fd(frames, nframes, fd);
        ::backtrace_symbols_fd(frames, nframes, STDERR_FILENO);
        write_both("--- end backtrace ---\n");
    }
#endif
    if (fd >= 0) {
        (void)::fsync(fd);
    }
    // SA_RESETHAND restored SIG_DFL; re-raise so Android/Linux writes a tombstone/core.
    ::raise(sig);
}

void InstallCrashHandlers() {
    static std::atomic<bool> installed{false};
    if (installed.exchange(true, std::memory_order_relaxed)) return;
#if !defined(__ANDROID__) && defined(__GLIBC__)
    // Pre-warm glibc backtrace() so libgcc_s.so.1 is loaded eagerly rather than
    // via dlopen()/malloc() inside CrashSignalHandler (which is not async-signal-safe).
    void* warm_frame[1];
    (void)::backtrace(warm_frame, 1);
#endif
    struct sigaction sa{};
    sa.sa_handler = CrashSignalHandler;
    sigemptyset(&sa.sa_mask);
    sa.sa_flags = SA_RESETHAND;
    const int sigs[] = {SIGSEGV, SIGABRT, SIGBUS, SIGFPE, SIGILL};
    for (int sig : sigs) {
        ::sigaction(sig, &sa, nullptr);
    }
}
#endif

void AppendFile(const char* text) {
    if (!g_log_file && !g_log_path.empty()) {
        g_log_file = fopen(g_log_path.c_str(), "a");
        if (g_log_file) {
            setvbuf(g_log_file, nullptr, _IOLBF, 4096);
#if !defined(_MSC_VER)
            g_log_fd.store(::fileno(g_log_file), std::memory_order_relaxed);
#endif
        }
    }
    if (!g_log_file) return;
    fputs(text, g_log_file);
    fputc('\n', g_log_file);
#if !defined(__ANDROID__) && !defined(_MSC_VER)
    fflush(g_log_file);
#endif
}

} // namespace

void LogSetStage(const char* stage_literal) {
    g_crash_stage.store(stage_literal ? stage_literal : "unknown", std::memory_order_relaxed);
}

void LogFlush() {
    std::lock_guard<std::mutex> lk(g_log_mutex);
    if (g_log_file) {
        fflush(g_log_file);
#if !defined(_MSC_VER)
        (void)::fsync(::fileno(g_log_file));
#endif
    }
}

void SetLogPath(const std::string& path) {
    std::lock_guard<std::mutex> lk(g_log_mutex);
    if (g_log_file) {
        fclose(g_log_file);
        g_log_file = nullptr;
        g_log_fd.store(-1, std::memory_order_relaxed);
    }
    g_log_path = path;
    g_session_start_offset = 0;
#if !defined(_MSC_VER)
    if (!path.empty()) {
#if defined(__linux__) && !defined(__ANDROID__)
        std::string prev = path + ".previous";
        std::rename(path.c_str(), prev.c_str());
#endif
        ::setenv("PYROWAVE_LOG_FILE", path.c_str(), 1);
    }
    InstallCrashHandlers();
#endif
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

#ifdef __ANDROID__
    __android_log_print(ANDROID_LOG_INFO, "PyrolinkClient", "%s", buffer);
#elif !defined(_MSC_VER)
    std::fprintf(stderr, "[PyrolinkClient] %s\n", buffer);
#endif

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