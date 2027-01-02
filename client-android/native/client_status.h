#pragma once
// Atomic machine-readable client status file (status.json) for external headset
// launchers and companion managers (e.g. PFDMR Manager) to observe connection
// progress and confirm when the first decoded video frame has been presented.

#include <chrono>
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <string>

#ifdef _WIN32
#include <process.h>
#else
#include <unistd.h>
#endif

namespace pyrolinkvr {

constexpr int kMinStatusHeartbeatMs = 1000;
constexpr int kMaxStatusHeartbeatMs = 60000;

inline int ClampStatusHeartbeatIntervalMs(int interval_ms) {
    if (interval_ms <= 0) return 0;
    if (interval_ms < kMinStatusHeartbeatMs) return kMinStatusHeartbeatMs;
    if (interval_ms > kMaxStatusHeartbeatMs) return kMaxStatusHeartbeatMs;
    return interval_ms;
}

inline bool ShouldEmitStatusHeartbeat(
    bool first_frame_published, int interval_ms, double now_ms, double last_write_ms) {
    if (!first_frame_published || interval_ms <= 0) return false;
    return last_write_ms <= 0.0 || (now_ms - last_write_ms) >= static_cast<double>(interval_ms);
}

struct ClientStatusSnapshot {
    int64_t pid = 0;
    std::string state = "idle";
    bool first_frame_presented = false;
    std::string host;
    std::string transport;
    uint64_t frames_presented = 0;
    std::string error;
    int64_t updated_ms = 0;
};

inline int64_t CurrentProcessId() {
#ifdef _WIN32
    return static_cast<int64_t>(_getpid());
#else
    return static_cast<int64_t>(::getpid());
#endif
}

inline int64_t CurrentEpochMs() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::system_clock::now().time_since_epoch()).count();
}

inline std::string NormalizeClientStatusState(const std::string& raw_state) {
    if (raw_state.empty()) return "idle";
    if (raw_state.rfind("awaiting pairing", 0) == 0) return "awaiting_pairing";
    if (raw_state.rfind("switching codec", 0) == 0) return "switching_codec";
    if (raw_state.rfind("reconnecting", 0) == 0) return "reconnecting";
    if (raw_state.rfind("returning", 0) == 0) return "returning";
    return raw_state;
}

// Resolves the terminal status written by ClientEngine::Stop(): when stopping after
// a fatal error (e.g. auto_connect handshake timeout), preserve "error" and the error
// reason instead of overwriting status.json with "stopped" and an empty error.
inline void ResolveClientStopStatus(const std::string& prev_state,
                                    const std::string& prev_error,
                                    std::string& out_state,
                                    std::string& out_error) {
    if (prev_state == "error" && !prev_error.empty()) {
        out_state = "error";
        out_error = prev_error;
    } else {
        out_state = "stopped";
        out_error.clear();
    }
}

inline std::string JsonEscapeString(const std::string& input) {
    std::string out;
    out.reserve(input.size() + 8);
    for (unsigned char c : input) {
        switch (c) {
            case '"':  out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\b': out += "\\b"; break;
            case '\f': out += "\\f"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                if (c < 0x20) {
                    char buf[8];
                    std::snprintf(buf, sizeof(buf), "\\u%04x", static_cast<unsigned>(c));
                    out += buf;
                } else {
                    out.push_back(static_cast<char>(c));
                }
                break;
        }
    }
    return out;
}

inline std::string FormatClientStatusJson(const ClientStatusSnapshot& snap) {
    const int64_t pid = snap.pid > 0 ? snap.pid : CurrentProcessId();
    const int64_t updated_ms = snap.updated_ms > 0 ? snap.updated_ms : CurrentEpochMs();
    const std::string state = NormalizeClientStatusState(snap.state);

    std::string out;
    out.reserve(256);
    out += "{\n";
    out += "  \"schema\": 1,\n";
    out += "  \"pid\": " + std::to_string(pid) + ",\n";
    out += "  \"state\": \"" + JsonEscapeString(state) + "\",\n";
    out += "  \"first_frame_presented\": " + std::string(snap.first_frame_presented ? "true" : "false") + ",\n";
    out += "  \"host\": \"" + JsonEscapeString(snap.host) + "\",\n";
    out += "  \"transport\": \"" + JsonEscapeString(snap.transport) + "\",\n";
    out += "  \"frames_presented\": " + std::to_string(snap.frames_presented) + ",\n";
    out += "  \"error\": \"" + JsonEscapeString(snap.error) + "\",\n";
    out += "  \"updated_ms\": " + std::to_string(updated_ms) + "\n";
    out += "}\n";
    return out;
}

inline bool WriteClientStatusFileAtomic(const std::string& path, const ClientStatusSnapshot& snap) {
    if (path.empty()) return false;
    const std::string json = FormatClientStatusJson(snap);
    const std::filesystem::path target(path);
    const std::filesystem::path tmp(path + ".tmp");

    std::ofstream f(tmp, std::ios::binary | std::ios::trunc);
    if (!f.is_open()) return false;
    f.write(json.data(), static_cast<std::streamsize>(json.size()));
    f.flush();
    if (!f.good()) {
        f.close();
        std::error_code rm_ec;
        std::filesystem::remove(tmp, rm_ec);
        return false;
    }
    f.close();

    std::error_code ec;
    std::filesystem::rename(tmp, target, ec);
    if (ec) {
        std::error_code rm_ec;
        std::filesystem::remove(tmp, rm_ec);
        return false;
    }
    return true;
}

} // namespace pyrolinkvr
