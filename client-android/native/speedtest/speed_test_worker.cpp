#include "speed_test_worker.h"
#include "clock.h"
#include "log.h"
#include "transport.h"

#include <arpa/inet.h>
#include <netdb.h>
#include <netinet/in.h>
#include <poll.h>
#include <sodium.h>
#include <sys/socket.h>
#include <unistd.h>

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>

namespace pyrolinkvr {
namespace {

void WriteU16Le(uint8_t* p, uint16_t v) {
    p[0] = uint8_t(v & 0xFFu);
    p[1] = uint8_t((v >> 8) & 0xFFu);
}

void WriteU32Le(uint8_t* p, uint32_t v) {
    p[0] = uint8_t(v & 0xFFu);
    p[1] = uint8_t((v >> 8) & 0xFFu);
    p[2] = uint8_t((v >> 16) & 0xFFu);
    p[3] = uint8_t((v >> 24) & 0xFFu);
}

uint32_t ReadU32Le(const uint8_t* p) {
    return uint32_t(p[0]) | (uint32_t(p[1]) << 8) | (uint32_t(p[2]) << 16) | (uint32_t(p[3]) << 24);
}

bool ResolveNumericTarget(const std::string& host_ip, int port, sockaddr_storage& out_addr, socklen_t& out_len) {
    sockaddr_in sa4{};
    if (inet_pton(AF_INET, host_ip.c_str(), &sa4.sin_addr) == 1) {
        sa4.sin_family = AF_INET;
        sa4.sin_port = htons(uint16_t(port));
        std::memcpy(&out_addr, &sa4, sizeof(sa4));
        out_len = sizeof(sa4);
        return true;
    }
    struct addrinfo hints{};
    hints.ai_family = AF_UNSPEC;
    hints.ai_socktype = SOCK_DGRAM;
    hints.ai_flags = AI_NUMERICHOST;
    struct addrinfo* res = nullptr;
    char port_buf[16];
    snprintf(port_buf, sizeof(port_buf), "%d", port);
    if (getaddrinfo(host_ip.c_str(), port_buf, &hints, &res) != 0 || !res) {
        return false;
    }
    std::memcpy(&out_addr, res->ai_addr, res->ai_addrlen);
    out_len = socklen_t(res->ai_addrlen);
    freeaddrinfo(res);
    return true;
}

} // namespace

SpeedTestWorker::~SpeedTestWorker() {
    StopWorker();
}

void SpeedTestWorker::StopWorker() {
    worker_stop_.store(true, std::memory_order_release);
    if (thread_.joinable()) {
        thread_.join();
    }
}

void SpeedTestWorker::Start(const std::string& host_ip, int port, int duration_ms, int max_mbps,
                            const std::atomic<bool>& engine_stop_requested) {
    StopWorker();
    const bool was_ui_active = ui_active_.exchange(true, std::memory_order_acq_rel);
    if (!was_ui_active) {
        vortex_start_ms_.store(SteadyNowMs(), std::memory_order_relaxed);
    }
    worker_stop_.store(false, std::memory_order_release);
    const int clamped_duration = std::clamp(duration_ms, 1000, 15000);
    const int clamped_mbps = std::clamp(max_mbps, 25, 2500);
    {
        std::lock_guard<std::mutex> lk(mutex_);
        stats_ = Stats{};
        stats_.ui_active = true;
        stats_.running = true;
    }
    CLOG("StartSpeedTest: host=%s port=%d durationMs=%d maxMbps=%d",
         host_ip.c_str(), port, clamped_duration, clamped_mbps);
    thread_ = std::thread([this, host_ip, port, clamped_duration, clamped_mbps, &engine_stop_requested] {
        RunWorker(host_ip, port, clamped_duration, clamped_mbps, engine_stop_requested);
    });
}

bool SpeedTestWorker::Stop(bool exit_ui_mode) {
    StopWorker();
    if (exit_ui_mode) {
        const bool was_active = ui_active_.exchange(false, std::memory_order_acq_rel);
        {
            std::lock_guard<std::mutex> lk(mutex_);
            stats_.ui_active = false;
            stats_.running = false;
        }
        return was_active;
    }
    std::lock_guard<std::mutex> lk(mutex_);
    stats_.running = false;
    return false;
}

SpeedTestWorker::Stats SpeedTestWorker::GetStats() const {
    std::lock_guard<std::mutex> lk(mutex_);
    return stats_;
}

void SpeedTestWorker::RunWorker(std::string host_ip, int port, int duration_ms, int max_mbps,
                                const std::atomic<bool>& engine_stop_requested) {
    auto fail = [&](const std::string& msg) {
        CLOG("SpeedTest error: %s", msg.c_str());
        std::lock_guard<std::mutex> lk(mutex_);
        stats_.running = false;
        stats_.completed = false;
        stats_.error = msg;
    };

    const bool use_tcp = (host_ip == "127.0.0.1");
    int fd = -1;
    FramedTcpSocket tcp;
    sockaddr_storage remote_addr{};
    socklen_t remote_len = 0;

    auto close_transport = [&]() {
        if (use_tcp) {
            tcp.Close();
        } else if (fd >= 0) {
            close(fd);
            fd = -1;
        }
    };

    if (use_tcp) {
        if (!tcp.Connect(host_ip.c_str(), static_cast<uint16_t>(port), 1500)) {
            fail("USB tunnel not connected");
            return;
        }
    } else {
        if (!ResolveNumericTarget(host_ip, port, remote_addr, remote_len)) {
            fail("Invalid PC IP address: " + host_ip);
            return;
        }

        fd = socket(remote_addr.ss_family, SOCK_DGRAM, 0);
        if (fd < 0) {
            fail("Failed to create UDP socket");
            return;
        }

        int rcvbuf = 16 << 20;
        setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &rcvbuf, sizeof(rcvbuf));

        if (remote_addr.ss_family == AF_INET6) {
            sockaddr_in6 bind6{};
            bind6.sin6_family = AF_INET6;
            bind6.sin6_addr = in6addr_any;
            bind(fd, reinterpret_cast<const sockaddr*>(&bind6), sizeof(bind6));
        } else {
            sockaddr_in bind4{};
            bind4.sin_family = AF_INET;
            bind4.sin_addr.s_addr = INADDR_ANY;
            bind(fd, reinterpret_cast<const sockaddr*>(&bind4), sizeof(bind4));
        }
    }

    uint32_t nonce = 0;
    while (nonce == 0) {
        randombytes_buf(&nonce, sizeof(nonce));
    }

    uint8_t start_pkt[14]{};
    WriteU32Le(start_pkt + 0, 0x31445053u); // 'SPD1'
    WriteU32Le(start_pkt + 4, nonce);
    WriteU16Le(start_pkt + 8, uint16_t(duration_ms));
    WriteU16Le(start_pkt + 10, uint16_t(max_mbps));
    WriteU16Le(start_pkt + 12, 1400u);

    auto send_start = [&]() -> bool {
        if (use_tcp) {
            return tcp.SendDatagram(start_pkt, sizeof(start_pkt));
        }
        sendto(fd, start_pkt, sizeof(start_pkt), 0, reinterpret_cast<const sockaddr*>(&remote_addr), remote_len);
        return true;
    };
    auto send_stop = [&]() {
        if (use_tcp) return;
        uint8_t stop_pkt[8]{};
        WriteU32Le(stop_pkt + 0, 0x30445053u); // 'SPD0'
        WriteU32Le(stop_pkt + 4, nonce);
        sendto(fd, stop_pkt, sizeof(stop_pkt), 0, reinterpret_cast<const sockaddr*>(&remote_addr), remote_len);
    };

    if (!send_start()) {
        close_transport();
        fail("USB speed test send failed");
        return;
    }
    const double start_wait_ms = SteadyNowMs();
    double first_rx_ms = 0.0;
    double win_start_ms = 0.0;
    int start_retries = 0;

    bool have_first = false;
    uint32_t first_seq = 0;
    uint32_t highest_seq = 0;
    uint32_t win_first_seq = 0;
    uint32_t win_last_seq = 0;
    bool have_win_seq = false;
    uint64_t win_bytes = 0;
    uint64_t win_pkts = 0;
    uint64_t total_bytes = 0;
    uint64_t total_pkts = 0;
    float current_mbps = 0.0f;
    float peak_clean_mbps = 0.0f;
    float offered_mbps = 0.0f;
    double prev_pkt_ms = 0.0;
    double prev_gap_ms = 0.0;
    uint32_t prev_seq = 0;
    bool have_prev_gap = false;
    double jitter_ms = 0.0;
    bool saw_end = false;
    uint8_t buf[2048];
    double last_publish_ms = SteadyNowMs();

    while (!worker_stop_.load(std::memory_order_acquire) &&
           !engine_stop_requested.load(std::memory_order_acquire)) {
        const double now = SteadyNowMs();
        if (!have_first) {
            if (!use_tcp && (now - start_wait_ms) >= (start_retries + 1) * 280.0 && start_retries < 4) {
                start_retries++;
                send_start();
            }
            if ((now - start_wait_ms) >= 2400.0) {
                close_transport();
                fail(use_tcp
                    ? "No response from PC streamer over USB"
                    : ("No response from PC streamer on UDP " + std::to_string(port)));
                return;
            }
        } else if ((now - first_rx_ms) >= double(duration_ms) + 2500.0) {
            break;
        }

        pollfd pfd{};
        pfd.fd = use_tcp ? tcp.NativeFd() : fd;
        pfd.events = POLLIN;
        int pr = poll(&pfd, 1, 20);
        if (pr > 0 && (pfd.revents & (POLLIN | POLLHUP | POLLERR))) {
            int tcp_batch = 0;
            while (!worker_stop_.load(std::memory_order_acquire)) {
                ssize_t n = 0;
                if (use_tcp) {
                    if (++tcp_batch > 256) break;
                    const int r = tcp.RecvDatagram(buf, sizeof(buf), 0);
                    if (r < 0) {
                        if (have_first) {
                            saw_end = true;
                            break;
                        }
                        close_transport();
                        fail("USB speed test connection closed");
                        return;
                    }
                    if (r == 0) break;
                    n = r;
                } else {
                    n = recvfrom(fd, buf, sizeof(buf), MSG_DONTWAIT, nullptr, nullptr);
                    if (n < 0) break;
                }
                if (n == 5 && std::memcmp(buf, "SPDE", 4) == 0) {
                    const uint8_t reason = buf[4];
                    std::string msg;
                    if (reason == 1) {
                        // Keep <= 35 chars so VrSpeedTestUi.kt does not clip with "..."
                        msg = "Pair first: connect to PC once";
                    } else if (reason == 2) {
                        msg = "PC busy: another test running";
                    } else if (reason == 3) {
                        msg = "Cooldown active: retry in 5s";
                    } else {
                        msg = "Speed test rejected (code " + std::to_string(reason) + ")";
                    }
                    close_transport();
                    fail(msg);
                    return;
                }
                if (n < 16) continue;
                const uint32_t magic = ReadU32Le(buf);
                const uint32_t pkt_nonce = ReadU32Le(buf + 4);
                if (pkt_nonce != nonce) continue;

                const double rx_now = SteadyNowMs();
                if (magic == 0x45445053u) { // 'SPDE'
                    saw_end = true;
                    break;
                }
                if (magic != 0x32445053u) continue; // 'SPD2'

                const uint32_t seq = ReadU32Le(buf + 8);
                const uint32_t offered_x10 = ReadU32Le(buf + 12);
                offered_mbps = float(offered_x10) * 0.1f;

                if (!have_first) {
                    have_first = true;
                    first_seq = seq;
                    highest_seq = seq;
                    first_rx_ms = rx_now;
                    win_start_ms = rx_now;
                } else {
                    if (seq > highest_seq) highest_seq = seq;
                    if (seq == prev_seq + 1) {
                        const double gap_ms = rx_now - prev_pkt_ms;
                        if (have_prev_gap) {
                            const double diff = std::abs(gap_ms - prev_gap_ms);
                            jitter_ms += (diff - jitter_ms) * 0.0625;
                        }
                        prev_gap_ms = gap_ms;
                        have_prev_gap = true;
                    } else {
                        have_prev_gap = false;
                    }
                }
                prev_seq = seq;
                prev_pkt_ms = rx_now;

                total_bytes += uint64_t(n);
                total_pkts++;
                win_bytes += uint64_t(n);
                win_pkts++;
                if (!have_win_seq) {
                    have_win_seq = true;
                    win_first_seq = seq;
                    win_last_seq = seq;
                } else {
                    if (seq < win_first_seq) win_first_seq = seq;
                    if (seq > win_last_seq) win_last_seq = seq;
                }
            }
        }

        const double post_now = SteadyNowMs();
        if (have_first && (post_now - win_start_ms) >= 220.0) {
            const double win_ms = std::max(1.0, post_now - win_start_ms);
            const float win_mbps = float((double(win_bytes) * 8.0) / (win_ms * 1000.0));
            const uint64_t win_exp = have_win_seq && (win_last_seq >= win_first_seq)
                ? uint64_t(win_last_seq - win_first_seq + 1)
                : win_pkts;
            const double win_loss = win_exp > win_pkts
                ? 100.0 * double(win_exp - win_pkts) / double(win_exp)
                : 0.0;
            current_mbps = current_mbps > 0.0f ? (0.35f * current_mbps + 0.65f * win_mbps) : win_mbps;
            if (win_loss < 1.0 && win_mbps > peak_clean_mbps) {
                peak_clean_mbps = win_mbps;
            }
            win_start_ms = post_now;
            win_bytes = 0;
            win_pkts = 0;
            have_win_seq = false;
        }

        if (saw_end) break;

        if (post_now - last_publish_ms >= 50.0) {
            last_publish_ms = post_now;
            const uint64_t expected = have_first && (highest_seq >= first_seq)
                ? uint64_t(highest_seq - first_seq + 1)
                : 0;
            const uint64_t lost = expected > total_pkts ? (expected - total_pkts) : 0;
            const float loss_pct = expected > 0 ? float(100.0 * double(lost) / double(expected)) : 0.0f;
            const double elapsed_ms = have_first ? std::max(1.0, post_now - first_rx_ms) : 0.0;
            const float avg_mbps = have_first ? float((double(total_bytes) * 8.0) / (elapsed_ms * 1000.0)) : 0.0f;
            const float progress = have_first
                ? std::clamp(float(elapsed_ms / double(duration_ms)), 0.0f, 0.99f)
                : 0.0f;

            std::lock_guard<std::mutex> lk(mutex_);
            stats_.running = true;
            stats_.completed = false;
            stats_.progress = progress;
            stats_.current_mbps = current_mbps;
            stats_.peak_clean_mbps = peak_clean_mbps;
            stats_.avg_mbps = avg_mbps;
            stats_.offered_mbps = offered_mbps;
            stats_.loss_pct = loss_pct;
            stats_.jitter_ms = float(jitter_ms);
            stats_.packets_received = total_pkts;
            stats_.packets_lost = lost;
        }
    }

    const bool aborted = worker_stop_.load(std::memory_order_acquire) ||
                         engine_stop_requested.load(std::memory_order_acquire);
    if (aborted) {
        send_stop();
        send_stop();
        close_transport();
        return;
    }

    close_transport();
    const double final_ms = have_first ? std::max(1.0, SteadyNowMs() - first_rx_ms) : 1.0;
    const uint64_t expected = have_first && (highest_seq >= first_seq)
        ? uint64_t(highest_seq - first_seq + 1)
        : 0;
    const uint64_t lost = expected > total_pkts ? (expected - total_pkts) : 0;
    const float loss_pct = expected > 0 ? float(100.0 * double(lost) / double(expected)) : 0.0f;
    const float avg_mbps = have_first ? float((double(total_bytes) * 8.0) / (final_ms * 1000.0)) : 0.0f;
    const float final_headline = peak_clean_mbps > 0.0f ? peak_clean_mbps : (current_mbps > 0.0f ? current_mbps : avg_mbps);

    std::lock_guard<std::mutex> lk(mutex_);
    stats_.running = false;
    stats_.completed = true;
    stats_.progress = 1.0f;
    stats_.current_mbps = final_headline;
    stats_.peak_clean_mbps = peak_clean_mbps;
    stats_.avg_mbps = avg_mbps;
    stats_.offered_mbps = offered_mbps;
    stats_.loss_pct = loss_pct;
    stats_.jitter_ms = float(jitter_ms);
    stats_.packets_received = total_pkts;
    stats_.packets_lost = lost;
    CLOG("SpeedTest finished: headline=%.1f Mbps clean_peak=%.1f avg=%.1f loss=%.2f%% jitter=%.2fms pkts=%llu",
         final_headline, peak_clean_mbps, avg_mbps, loss_pct, jitter_ms, (unsigned long long)total_pkts);
}

} // namespace pyrolinkvr
