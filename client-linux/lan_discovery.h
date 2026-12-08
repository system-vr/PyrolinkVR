#pragma once

#include <atomic>
#include <cstdint>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace pyrolinkvr {

struct DiscoveredHost {
    std::string ip;
    std::string name;
    uint16_t port = 40221;
    int64_t last_seen_ms = 0;
};

class LanDiscovery {
public:
    ~LanDiscovery() { Stop(); }
    bool Start(uint16_t discovery_port = 40210, const std::string& saved_host_ip = "");
    void Stop();
    void SetSavedHostIp(const std::string& ip);
    std::vector<DiscoveredHost> Snapshot() const;

private:
    void RunLoop();
    int sock_ = -1;
    uint16_t port_ = 40210;
    std::atomic<bool> running_{false};
    std::thread thread_;
    mutable std::mutex mu_;
    std::string saved_host_ip_;
    std::vector<DiscoveredHost> hosts_;
};

} // namespace pyrolinkvr
