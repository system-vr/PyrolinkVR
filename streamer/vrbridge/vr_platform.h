#pragma once

#include <chrono>
#include <cstdint>
#include <cstring>
#include <string>
#include <thread>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#else
#include <cerrno>
#include <dlfcn.h>
#include <fcntl.h>
#include <semaphore.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#endif

namespace pyrolinkvr::bridge {

inline void memory_barrier() {
#ifdef _WIN32
    MemoryBarrier();
#else
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
#endif
}

inline void cpu_yield() {
#ifdef _WIN32
    YieldProcessor();
#elif defined(__x86_64__) || defined(__i386__)
    __builtin_ia32_pause();
#else
    std::this_thread::yield();
#endif
}

inline uint64_t now_us() {
    return static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::microseconds>(
            std::chrono::steady_clock::now().time_since_epoch())
            .count());
}

inline char path_sep() {
#ifdef _WIN32
    return '\\';
#else
    return '/';
#endif
}

inline std::string join_path(const std::string& a, const std::string& b) {
    if (a.empty()) return b;
    if (a.back() == '/' || a.back() == '\\') return a + b;
    return a + path_sep() + b;
}

inline bool file_exists(const std::string& path) {
#ifdef _WIN32
    return GetFileAttributesA(path.c_str()) != INVALID_FILE_ATTRIBUTES;
#else
    struct stat st {};
    return ::stat(path.c_str(), &st) == 0;
#endif
}

inline void ensure_dir_exists(const std::string& dir) {
    if (dir.empty()) return;
#ifdef _WIN32
    CreateDirectoryA(dir.c_str(), nullptr);
#else
    std::string cur;
    for (size_t i = 0; i < dir.size(); ++i) {
        cur.push_back(dir[i]);
        if (dir[i] == '/' || i + 1 == dir.size()) {
            if (!cur.empty() && cur != "/") {
                ::mkdir(cur.c_str(), 0755);
            }
        }
    }
#endif
}

inline std::string module_directory_for(const void* fn_addr) {
#ifdef _WIN32
    HMODULE module = nullptr;
    char path[MAX_PATH] = {};
    if (GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                               GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                           reinterpret_cast<LPCSTR>(fn_addr), &module) &&
        GetModuleFileNameA(module, path, MAX_PATH) > 0) {
        const std::string full(path);
        const auto slash = full.find_last_of("\\/");
        if (slash != std::string::npos) return full.substr(0, slash);
    }
    return ".";
#else
    Dl_info info{};
    if (::dladdr(fn_addr, &info) != 0 && info.dli_fname != nullptr) {
        const std::string full(info.dli_fname);
        const auto slash = full.find_last_of('/');
        if (slash != std::string::npos) return full.substr(0, slash);
    }
    return ".";
#endif
}

inline std::string state_directory_path() {
#ifdef _WIN32
    char local[MAX_PATH] = {};
    if (GetEnvironmentVariableA("LOCALAPPDATA", local, MAX_PATH) != 0) {
        return std::string(local) + "\\PyrolinkVR";
    }
    return "";
#else
    // Matches .NET SpecialFolder.LocalApplicationData on Linux ($XDG_DATA_HOME or ~/.local/share).
    if (const char* xdg = std::getenv("XDG_DATA_HOME"); xdg != nullptr && xdg[0] != '\0') {
        return join_path(xdg, "PyrolinkVR");
    }
    if (const char* home = std::getenv("HOME"); home != nullptr && home[0] != '\0') {
        return join_path(join_path(home, ".local/share"), "PyrolinkVR");
    }
    return "";
#endif
}

inline std::string openvrpaths_vrpath_file() {
#ifdef _WIN32
    char local[MAX_PATH] = {};
    if (GetEnvironmentVariableA("LOCALAPPDATA", local, MAX_PATH) != 0) {
        return std::string(local) + "\\openvr\\openvrpaths.vrpath";
    }
    return "";
#else
    if (const char* cfg = std::getenv("XDG_CONFIG_HOME"); cfg != nullptr && cfg[0] != '\0') {
        return join_path(cfg, "openvr/openvrpaths.vrpath");
    }
    if (const char* home = std::getenv("HOME"); home != nullptr && home[0] != '\0') {
        return join_path(home, ".config/openvr/openvrpaths.vrpath");
    }
    return "";
#endif
}

#ifndef _WIN32
// Maps Windows object names such as "Local\\PyrolinkVR.Frame" to POSIX "/PyrolinkVR.Frame".
inline std::string posix_ipc_name(const char* name) {
    if (name == nullptr) return "/";
    const char* s = name;
    if (std::strncmp(s, "Local\\", 6) == 0 || std::strncmp(s, "Global\\", 7) == 0) {
        const char* slash = std::strchr(s, '\\');
        s = (slash != nullptr) ? slash + 1 : s;
    }
    std::string out = "/";
    for (; *s != '\0'; ++s) {
        out.push_back((*s == '\\' || *s == '/') ? '.' : *s);
    }
    return out;
}
#endif

class SharedMemoryRegion {
public:
    ~SharedMemoryRegion() { close(); }

    bool create_or_open(const char* name, size_t size, bool unlink_on_close = true) {
        close();
        unlink_on_close_ = unlink_on_close;
#ifdef _WIN32
        mapping_ = CreateFileMappingA(
            INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE,
            static_cast<DWORD>(static_cast<uint64_t>(size) >> 32),
            static_cast<DWORD>(static_cast<uint64_t>(size) & 0xFFFFFFFFu),
            name);
        if (mapping_ == nullptr) return false;
        base_ = static_cast<uint8_t*>(MapViewOfFile(mapping_, FILE_MAP_ALL_ACCESS, 0, 0, size));
        if (base_ == nullptr) {
            CloseHandle(mapping_);
            mapping_ = nullptr;
            return false;
        }
        size_ = size;
        return true;
#else
        posix_name_ = posix_ipc_name(name);
        fd_ = ::shm_open(posix_name_.c_str(), O_CREAT | O_RDWR, 0600);
        if (fd_ < 0) return false;
        if (::ftruncate(fd_, static_cast<off_t>(size)) != 0) {
            ::close(fd_);
            fd_ = -1;
            return false;
        }
        void* p = ::mmap(nullptr, size, PROT_READ | PROT_WRITE, MAP_SHARED, fd_, 0);
        if (p == MAP_FAILED) {
            ::close(fd_);
            fd_ = -1;
            return false;
        }
        base_ = static_cast<uint8_t*>(p);
        size_ = size;
        return true;
#endif
    }

    bool open_read_only(const char* name, size_t size) {
        close();
        unlink_on_close_ = false;
#ifdef _WIN32
        mapping_ = OpenFileMappingA(FILE_MAP_READ, FALSE, name);
        if (mapping_ == nullptr) return false;
        base_ = static_cast<uint8_t*>(MapViewOfFile(mapping_, FILE_MAP_READ, 0, 0, size));
        if (base_ == nullptr) {
            CloseHandle(mapping_);
            mapping_ = nullptr;
            return false;
        }
        size_ = size;
        return true;
#else
        if (size == 0) return false;
        posix_name_ = posix_ipc_name(name);
        fd_ = ::shm_open(posix_name_.c_str(), O_RDONLY, 0);
        if (fd_ < 0) {
            posix_name_.clear();
            return false;
        }
        // Verify backing length before mmap(): mapping a 0-byte or truncated POSIX shm
        // object succeeds on Linux and triggers SIGBUS on the first memory read.
        struct stat st {};
        if (::fstat(fd_, &st) != 0 || st.st_size < static_cast<off_t>(size)) {
            ::close(fd_);
            fd_ = -1;
            posix_name_.clear();
            return false;
        }
        void* p = ::mmap(nullptr, size, PROT_READ, MAP_SHARED, fd_, 0);
        if (p == MAP_FAILED) {
            ::close(fd_);
            fd_ = -1;
            posix_name_.clear();
            return false;
        }
        base_ = static_cast<uint8_t*>(p);
        size_ = size;
        return true;
#endif
    }

    void close() {
#ifdef _WIN32
        if (base_ != nullptr) { UnmapViewOfFile(base_); base_ = nullptr; }
        if (mapping_ != nullptr) { CloseHandle(mapping_); mapping_ = nullptr; }
#else
        if (base_ != nullptr) { ::munmap(base_, size_); base_ = nullptr; }
        if (fd_ >= 0) { ::close(fd_); fd_ = -1; }
        if (unlink_on_close_ && !posix_name_.empty()) {
            ::shm_unlink(posix_name_.c_str());
        }
        posix_name_.clear();
#endif
        size_ = 0;
        unlink_on_close_ = false;
    }

    uint8_t* data() { return base_; }
    const uint8_t* data() const { return base_; }
    size_t size() const { return size_; }
    bool is_open() const { return base_ != nullptr; }

private:
#ifdef _WIN32
    HANDLE mapping_ = nullptr;
#else
    int fd_ = -1;
    std::string posix_name_;
#endif
    uint8_t* base_ = nullptr;
    size_t size_ = 0;
    bool unlink_on_close_ = false;
};

class NamedWakeEvent {
public:
    ~NamedWakeEvent() { close(); }

    bool open(const char* name, bool owner = false) {
        close();
        owner_ = owner;
#ifdef _WIN32
        event_ = CreateEventA(nullptr, FALSE, FALSE, name);
        return event_ != nullptr;
#else
        posix_name_ = posix_ipc_name(name);
        sem_ = ::sem_open(posix_name_.c_str(), O_CREAT, 0600, 0);
        if (sem_ == SEM_FAILED) {
            sem_ = nullptr;
            posix_name_.clear();
            return false;
        }
        return true;
#endif
    }

    void signal() {
#ifdef _WIN32
        if (event_ != nullptr) SetEvent(event_);
#else
        if (sem_ != nullptr) {
            int val = 0;
            if (::sem_getvalue(sem_, &val) == 0 && val == 0) {
                ::sem_post(sem_);
            }
        }
#endif
    }

    bool wait_ms(uint32_t timeout_ms) {
#ifdef _WIN32
        if (event_ == nullptr) return false;
        return WaitForSingleObject(event_, timeout_ms) == WAIT_OBJECT_0;
#else
        if (sem_ == nullptr) return false;
        struct timespec ts {};
        ::clock_gettime(CLOCK_REALTIME, &ts);
        ts.tv_sec += static_cast<time_t>(timeout_ms / 1000u);
        ts.tv_nsec += static_cast<long>(timeout_ms % 1000u) * 1000000L;
        if (ts.tv_nsec >= 1000000000L) {
            ts.tv_sec += 1;
            ts.tv_nsec -= 1000000000L;
        }
        while (::sem_timedwait(sem_, &ts) != 0) {
            if (errno != EINTR) return false;
        }
        return true;
#endif
    }

    void close() {
#ifdef _WIN32
        if (event_ != nullptr) { CloseHandle(event_); event_ = nullptr; }
#else
        if (sem_ != nullptr) {
            ::sem_close(sem_);
            sem_ = nullptr;
            if (owner_ && !posix_name_.empty()) {
                ::sem_unlink(posix_name_.c_str());
            }
        }
        posix_name_.clear();
#endif
        owner_ = false;
    }

    bool is_open() const {
#ifdef _WIN32
        return event_ != nullptr;
#else
        return sem_ != nullptr;
#endif
    }

private:
    bool owner_ = false;
#ifdef _WIN32
    HANDLE event_ = nullptr;
#else
    sem_t* sem_ = nullptr;
    std::string posix_name_;
#endif
};

} // namespace pyrolinkvr::bridge
