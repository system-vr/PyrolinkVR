#include "net/log_uploader.h"
#include "log.h"
#include "transport/transport.h"

#include <arpa/inet.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>

#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <vector>

namespace pyrolinkvr {

bool UploadLogFileToHost(const std::string& host_ip, int port, const std::string& log_path) {
    if (host_ip.empty() || log_path.empty() || port <= 0 || port > 65535) return false;
    LogFlush();

    std::string data;
    if (FILE* f = std::fopen(log_path.c_str(), "rb")) {
        if (std::fseek(f, 0, SEEK_END) == 0) {
            const long sz = std::ftell(f);
            if (sz > 0) {
                const long max_bytes = 48 * 1024;
                const long start = (sz > max_bytes) ? (sz - max_bytes) : 0;
                if (std::fseek(f, start, SEEK_SET) == 0) {
                    data.resize(static_cast<size_t>(sz - start));
                    const size_t nread = std::fread(&data[0], 1, data.size(), f);
                    data.resize(nread);
                }
            }
        }
        std::fclose(f);
    }
    if (data.empty()) return false;

    const uint32_t upload_id =
        static_cast<uint32_t>(std::time(nullptr)) ^ static_cast<uint32_t>(::getpid());
    const size_t kChunk = 1100;
    const uint16_t total = static_cast<uint16_t>((data.size() + kChunk - 1) / kChunk);
    bool acked = false;

    const bool use_tcp = (host_ip == "127.0.0.1" || host_ip == "localhost");
    if (use_tcp) {
        FramedTcpSocket tcp;
        if (!tcp.Connect(host_ip.c_str(), static_cast<uint16_t>(port), 2000)) {
            return false;
        }
        for (uint16_t idx = 0; idx < total; ++idx) {
            const size_t off = static_cast<size_t>(idx) * kChunk;
            const size_t len = std::min(kChunk, data.size() - off);
            std::vector<uint8_t> pkt(12 + len);
            std::memcpy(pkt.data(), "PLOG", 4);
            std::memcpy(pkt.data() + 4, &upload_id, 4);
            std::memcpy(pkt.data() + 8, &idx, 2);
            std::memcpy(pkt.data() + 10, &total, 2);
            std::memcpy(pkt.data() + 12, data.data() + off, len);
            if (!tcp.SendDatagram(pkt.data(), pkt.size())) {
                tcp.Close();
                return false;
            }
        }
        uint8_t resp[64]{};
        const int n = tcp.RecvDatagram(resp, sizeof(resp), 2000);
        if (n == 8 && std::memcmp(resp, "PLOK", 4) == 0) {
            uint32_t resp_id = 0;
            std::memcpy(&resp_id, resp + 4, 4);
            acked = (resp_id == upload_id);
        }
        tcp.Close();
        return acked;
    }

    const int sock = ::socket(AF_INET, SOCK_DGRAM, 0);
    if (sock < 0) return false;

    struct timeval tv{};
    tv.tv_sec = 0;
    tv.tv_usec = 800000;  // 800 ms ACK wait per attempt
    ::setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));

    sockaddr_in dst{};
    dst.sin_family = AF_INET;
    dst.sin_port = htons(static_cast<uint16_t>(port));
    if (::inet_pton(AF_INET, host_ip.c_str(), &dst.sin_addr) == 1) {
        for (int attempt = 0; attempt < 2 && !acked; ++attempt) {
            for (uint16_t idx = 0; idx < total; ++idx) {
                const size_t off = static_cast<size_t>(idx) * kChunk;
                const size_t len = std::min(kChunk, data.size() - off);
                std::vector<uint8_t> pkt(12 + len);
                std::memcpy(pkt.data(), "PLOG", 4);
                std::memcpy(pkt.data() + 4, &upload_id, 4);
                std::memcpy(pkt.data() + 8, &idx, 2);
                std::memcpy(pkt.data() + 10, &total, 2);
                std::memcpy(pkt.data() + 12, data.data() + off, len);
                ::sendto(sock, pkt.data(), pkt.size(), 0,
                         reinterpret_cast<const sockaddr*>(&dst), sizeof(dst));
            }
            uint8_t resp[8]{};
            const ssize_t n = ::recv(sock, resp, sizeof(resp), 0);
            if (n == 8 && std::memcmp(resp, "PLOK", 4) == 0) {
                uint32_t resp_id = 0;
                std::memcpy(&resp_id, resp + 4, 4);
                if (resp_id == upload_id) {
                    acked = true;
                }
            }
        }
    }
    ::close(sock);
    return acked;
}

} // namespace pyrolinkvr
