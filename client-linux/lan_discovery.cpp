#include "lan_discovery.h"

#include <arpa/inet.h>
#include <ifaddrs.h>
#include <net/if.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>

#include <algorithm>
#include <chrono>
#include <cstring>

namespace pyrolinkvr {
namespace {

int64_t SteadyMs() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
}

std::vector<in_addr> CollectBroadcastTargets(const std::string& saved_host) {
    std::vector<in_addr> out;
    auto push_unique = [&](in_addr addr) {
        for (const auto& a : out) {
            if (a.s_addr == addr.s_addr) return;
        }
        out.push_back(addr);
    };

    in_addr global_bcast{};
    global_bcast.s_addr = INADDR_BROADCAST;
    push_unique(global_bcast);

    struct ifaddrs* ifa = nullptr;
    if (::getifaddrs(&ifa) == 0 && ifa) {
        for (auto* p = ifa; p != nullptr; p = p->ifa_next) {
            if (!p->ifa_addr || p->ifa_addr->sa_family != AF_INET) continue;
            if ((p->ifa_flags & IFF_UP) == 0 || (p->ifa_flags & IFF_LOOPBACK) != 0) continue;
            if ((p->ifa_flags & IFF_BROADCAST) != 0 && p->ifa_broadaddr &&
                p->ifa_broadaddr->sa_family == AF_INET) {
                push_unique(reinterpret_cast<sockaddr_in*>(p->ifa_broadaddr)->sin_addr);
            }
        }
        ::freeifaddrs(ifa);
    }

    if (!saved_host.empty()) {
        in_addr saved{};
        if (::inet_pton(AF_INET, saved_host.c_str(), &saved) == 1) {
            push_unique(saved);
        }
    }
    return out;
}

} // namespace

bool LanDiscovery::Start(uint16_t discovery_port, const std::string& saved_host_ip) {
    if (running_.load(std::memory_order_acquire)) return true;
    port_ = discovery_port;
    {
        std::lock_guard<std::mutex> lk(mu_);
        saved_host_ip_ = saved_host_ip;
    }

    sock_ = ::socket(AF_INET, SOCK_DGRAM, 0);
    if (sock_ < 0) return false;

    int yes = 1;
    ::setsockopt(sock_, SOL_SOCKET, SO_BROADCAST, &yes, sizeof(yes));
    struct timeval tv{};
    tv.tv_sec = 0;
    tv.tv_usec = 250000;
    ::setsockopt(sock_, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));

    running_.store(true, std::memory_order_release);
    thread_ = std::thread([this]() { RunLoop(); });
    return true;
}

void LanDiscovery::Stop() {
    running_.store(false, std::memory_order_release);
    if (sock_ >= 0) {
        ::shutdown(sock_, SHUT_RDWR);
    }
    if (thread_.joinable()) thread_.join();
    if (sock_ >= 0) {
        ::close(sock_);
        sock_ = -1;
    }
}

void LanDiscovery::SetSavedHostIp(const std::string& ip) {
    std::lock_guard<std::mutex> lk(mu_);
    saved_host_ip_ = ip;
}

std::vector<DiscoveredHost> LanDiscovery::Snapshot() const {
    std::lock_guard<std::mutex> lk(mu_);
    return hosts_;
}

void LanDiscovery::RunLoop() {
    uint8_t probe[37]{};
    probe[0] = 0xA6;
    probe[1] = 1;
    probe[2] = 1; // Probe
    probe[3] = 1;
    probe[4] = 0;

    constexpr int64_t kProbeIntervalMs = 850;
    constexpr int64_t kHostTtlMs = 5500;
    int64_t next_probe_ms = 0;

    uint8_t buf[256]{};
    while (running_.load(std::memory_order_acquire)) {
        const int64_t now = SteadyMs();
        if (now >= next_probe_ms) {
            std::string saved;
            {
                std::lock_guard<std::mutex> lk(mu_);
                saved = saved_host_ip_;
            }
            for (const in_addr& addr : CollectBroadcastTargets(saved)) {
                sockaddr_in dst{};
                dst.sin_family = AF_INET;
                dst.sin_port = htons(port_);
                dst.sin_addr = addr;
                ::sendto(sock_, probe, sizeof(probe), 0,
                         reinterpret_cast<const sockaddr*>(&dst), sizeof(dst));
            }
            next_probe_ms = now + kProbeIntervalMs;
        }

        sockaddr_in src{};
        socklen_t slen = sizeof(src);
        const ssize_t n = ::recvfrom(sock_, buf, sizeof(buf), 0,
                                     reinterpret_cast<sockaddr*>(&src), &slen);
        const int64_t rx_now = SteadyMs();
        if (n >= 37 && buf[0] == 0xA6 && buf[1] == 1 && buf[2] == 2) {
            char ip_str[INET_ADDRSTRLEN]{};
            if (::inet_ntop(AF_INET, &src.sin_addr, ip_str, sizeof(ip_str))) {
                const size_t name_len = std::min<size_t>(buf[4], static_cast<size_t>(n - 37));
                std::string name(reinterpret_cast<const char*>(buf + 37), name_len);
                std::lock_guard<std::mutex> lk(mu_);
                bool updated = false;
                for (auto& h : hosts_) {
                    if (h.ip == ip_str) {
                        h.name = name;
                        h.last_seen_ms = rx_now;
                        updated = true;
                        break;
                    }
                }
                if (!updated) {
                    hosts_.push_back({ip_str, name, 40221, rx_now});
                }
            }
        }

        {
            std::lock_guard<std::mutex> lk(mu_);
            hosts_.erase(
                std::remove_if(hosts_.begin(), hosts_.end(),
                               [&](const DiscoveredHost& h) { return rx_now - h.last_seen_ms > kHostTtlMs; }),
                hosts_.end());
        }
    }
}

} // namespace pyrolinkvr
