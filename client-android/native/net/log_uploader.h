#pragma once

#include <string>

namespace pyrolinkvr {

/// Uploads the tail (up to 48 KB) of log_path to host_ip:port using the PLOG/PLOK
/// chunked UDP protocol. Returns true if the host acknowledged receipt with PLOK.
bool UploadLogFileToHost(const std::string& host_ip, int port, const std::string& log_path);

} // namespace pyrolinkvr
