// JNI bridge between the Kotlin shell and the native client engine. One engine instance
// per process; the shell starts it with a host IP and polls stats for the UI.
#include <jni.h>
#include <android/bitmap.h>
#include <android/log.h>
#include <arpa/inet.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <memory>
#include <string>
#include <vector>

#include "client_engine.h"
#include "log.h"

#define LOG_TAG "PyrolinkJNI"
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, LOG_TAG, __VA_ARGS__)

namespace {
std::unique_ptr<pyrolinkvr::ClientEngine> g_engine;
JavaVM* g_vm = nullptr;
jobject g_activity = nullptr;  // global ref to the Activity, for the OpenXR Android binding

// Reports which package the process runs as and whether that package holds the OpenXR
// runtime permissions. The loader can find the runtime through the broker and still be
// refused by it, and the refusal reason is not surfaced through the OpenXR API, so this is
// the cheapest place to see a permission problem.
void ReportSystemSession(JNIEnv* env, jobject activity) {
    jclass activity_class = env->GetObjectClass(activity);
    jmethodID get_package = env->GetMethodID(activity_class, "getPackageName",
                                             "()Ljava/lang/String;");
    if (!get_package) return;
    auto package = (jstring)env->CallObjectMethod(activity, get_package);
    const char* pkg = package ? env->GetStringUTFChars(package, nullptr) : nullptr;
    CLOG("process package: %s", pkg ? pkg : "(unknown)");
    if (pkg) env->ReleaseStringUTFChars(package, pkg);

    jclass context_class = env->FindClass("android/content/Context");
    jmethodID check = env->GetMethodID(context_class, "checkSelfPermission",
                                       "(Ljava/lang/String;)I");
    const char* perms[] = {
        "org.khronos.openxr.permission.OPENXR",
        "org.khronos.openxr.permission.OPENXR_SYSTEM",
    };
    for (const char* name : perms) {
        jstring perm = env->NewStringUTF(name);
        const jint granted = check ? env->CallIntMethod(activity, check, perm) : -1;
        env->DeleteLocalRef(perm);
        CLOG("permission %s: %s (%d)", name, granted == 0 ? "GRANTED" : "DENIED", (int)granted);
    }
}
}

extern "C" {

JNIEXPORT jint JNICALL JNI_OnLoad(JavaVM* vm, void*) {
    g_vm = vm;
    return JNI_VERSION_1_6;
}

// Called from Kotlin right after load, with the app's external files dir + "/client.log".
JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeSetLogPath(JNIEnv* env, jobject, jstring path) {
    const char* p = env->GetStringUTFChars(path, nullptr);
    if (p) {
        pyrolinkvr::SetLogPath(p);
        env->ReleaseStringUTFChars(path, p);
    }
    CLOG("nativeSetLogPath done");
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeSetFloorConfig(JNIEnv*, jobject,
                                                             jint floorTargetCm, jboolean isYvrDevice) {
    if (!g_engine) g_engine = std::make_unique<pyrolinkvr::ClientEngine>();
    g_engine->SetFloorTargetCm((int)floorTargetCm);
    g_engine->SetYvrDeviceHint(isYvrDevice != JNI_FALSE);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeSetIdentityKeyPath(JNIEnv* env, jobject, jstring jpath) {
    if (!jpath) return;
    const char* raw = env->GetStringUTFChars(jpath, nullptr);
    if (!raw) return;
    std::string path(raw);
    env->ReleaseStringUTFChars(jpath, raw);
    if (!g_engine) g_engine = std::make_unique<pyrolinkvr::ClientEngine>();
    g_engine->SetIdentityKeyPath(path);
}

extern "C" JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeSetTurnOffAnimation(JNIEnv*, jobject, jboolean off) {
    if (!g_engine) g_engine = std::make_unique<pyrolinkvr::ClientEngine>();
    g_engine->SetTurnOffAnimation(off == JNI_TRUE);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeSetWifiStats(JNIEnv*, jobject,
                                                           jint freqMhz, jint linkSpeedMbps) {
    if (g_engine) g_engine->SetWifiStats((int)freqMhz, (int)linkSpeedMbps);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeSetWifiStatsV2(JNIEnv*, jobject,
                                                             jint freqMhz, jint linkSpeedMbps,
                                                             jint rssiDbm, jint rxMbps, jint txMbps) {
    if (g_engine) {
        g_engine->SetWifiStatsV2((int)freqMhz, (int)linkSpeedMbps, (int)rssiDbm, (int)rxMbps, (int)txMbps);
    }
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeSetBatteryStats(JNIEnv*, jobject,
                                                              jint headsetPercent, jboolean headsetCharging,
                                                              jint leftPercent, jboolean leftCharging,
                                                              jint rightPercent, jboolean rightCharging) {
    if (!g_engine) g_engine = std::make_unique<pyrolinkvr::ClientEngine>();
    g_engine->SetBatteryStats(
        (int)headsetPercent, headsetCharging != JNI_FALSE,
        (int)leftPercent, leftCharging != JNI_FALSE,
        (int)rightPercent, rightCharging != JNI_FALSE);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeStart(JNIEnv* env, jobject thiz, jstring hostIp,
                                                    jint port, jint reqHeight, jint reqRefreshHz,
                                                    jobject activity) {
    if (!g_engine) g_engine = std::make_unique<pyrolinkvr::ClientEngine>();
    if (g_engine->IsRunning()) return;

    if (g_activity) env->DeleteGlobalRef(g_activity);
    g_activity = activity ? env->NewGlobalRef(activity) : nullptr;
    if (activity) ReportSystemSession(env, activity);

    const char* ip = env->GetStringUTFChars(hostIp, nullptr);
    g_engine->Start(ip ? ip : "", port, g_vm, g_activity, reqHeight, reqRefreshHz);
    if (ip) env->ReleaseStringUTFChars(hostIp, ip);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeStartLobby(JNIEnv* env, jobject, jstring hostIp,
                                                         jint port, jint reqHeight, jint reqRefreshHz,
                                                         jobject activity, jboolean autoConnect) {
    if (!g_engine) g_engine = std::make_unique<pyrolinkvr::ClientEngine>();
    if (g_engine->IsRunning()) return;

    if (g_activity) env->DeleteGlobalRef(g_activity);
    g_activity = activity ? env->NewGlobalRef(activity) : nullptr;
    if (activity) ReportSystemSession(env, activity);

    const char* ip = env->GetStringUTFChars(hostIp, nullptr);
    g_engine->StartLobby(ip ? ip : "", port, g_vm, g_activity, reqHeight, reqRefreshHz, autoConnect != JNI_FALSE);
    if (ip) env->ReleaseStringUTFChars(hostIp, ip);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeConnectFromLobby(JNIEnv* env, jobject, jstring hostIp,
                                                               jint port, jint reqHeight,
                                                               jint reqRefreshHz, jint floorTargetCm) {
    if (!g_engine) return;
    const char* ip = env->GetStringUTFChars(hostIp, nullptr);
    g_engine->ConnectFromLobby(ip ? ip : "", port, reqHeight, reqRefreshHz, floorTargetCm);
    if (ip) env->ReleaseStringUTFChars(hostIp, ip);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeRecenterLobby(JNIEnv*, jobject) {
    if (g_engine) g_engine->RecenterLobby();
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeUpdateLobbyPixels(JNIEnv* env, jobject, jobject bitmap) {
    if (!g_engine || !bitmap) return;
    AndroidBitmapInfo info{};
    if (AndroidBitmap_getInfo(env, bitmap, &info) != ANDROID_BITMAP_RESULT_SUCCESS) return;
    if (info.format != ANDROID_BITMAP_FORMAT_RGBA_8888) return;
    void* pixels = nullptr;
    if (AndroidBitmap_lockPixels(env, bitmap, &pixels) != ANDROID_BITMAP_RESULT_SUCCESS || !pixels) return;
    g_engine->UpdateLobbyPixels(static_cast<const uint8_t*>(pixels),
                                size_t(info.stride) * size_t(info.height));
    AndroidBitmap_unlockPixels(env, bitmap);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativePollLobbyInput(JNIEnv* env, jobject, jfloatArray outArr) {
    if (!outArr || env->GetArrayLength(outArr) < 8) return;
    jfloat buf[8]{-1.0f, -1.0f, 0.0f, -1.0f, -1.0f, 0.0f, 0.0f, 0.0f};
    if (g_engine) {
        const auto s = g_engine->GetLobbyInput();
        buf[0] = s.hover_u;
        buf[1] = s.hover_v;
        buf[2] = float(s.click_seq);
        buf[3] = s.click_u;
        buf[4] = s.click_v;
        buf[5] = float(s.recenter_seq);
        buf[6] = float(s.active_hands);
        buf[7] = s.in_lobby ? 1.0f : 0.0f;
    }
    env->SetFloatArrayRegion(outArr, 0, 8, buf);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeStartSpeedTest(JNIEnv* env, jobject, jstring hostIp,
                                                              jint port, jint durationMs, jint maxMbps) {
    if (!g_engine || !hostIp) return;
    const char* ip = env->GetStringUTFChars(hostIp, nullptr);
    g_engine->StartSpeedTest(ip ? ip : "", port, durationMs, maxMbps);
    if (ip) env->ReleaseStringUTFChars(hostIp, ip);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeStopSpeedTest(JNIEnv*, jobject, jboolean exitUiMode) {
    if (g_engine) g_engine->StopSpeedTest(exitUiMode != JNI_FALSE);
}

JNIEXPORT jstring JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativePollSpeedTestStats(JNIEnv* env, jobject, jfloatArray outArr) {
    jfloat buf[12]{};
    std::string err;
    if (g_engine) {
        const auto s = g_engine->GetSpeedTestStats();
        buf[0] = s.ui_active ? 1.0f : 0.0f;
        buf[1] = s.running ? 1.0f : 0.0f;
        buf[2] = s.completed ? 1.0f : 0.0f;
        buf[3] = s.progress;
        buf[4] = s.current_mbps;
        buf[5] = s.peak_clean_mbps;
        buf[6] = s.avg_mbps;
        buf[7] = s.offered_mbps;
        buf[8] = s.loss_pct;
        buf[9] = s.jitter_ms;
        buf[10] = float(s.packets_received);
        buf[11] = float(s.packets_lost);
        err = s.error;
    }
    if (outArr) {
        const jsize len = std::min<jsize>(env->GetArrayLength(outArr), 12);
        if (len > 0) env->SetFloatArrayRegion(outArr, 0, len, buf);
    }
    return env->NewStringUTF(err.c_str());
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeStop(JNIEnv* env, jobject) {
    if (g_engine) g_engine->Stop();
    if (g_activity) { env->DeleteGlobalRef(g_activity); g_activity = nullptr; }
}

// Returns a human-readable stats line for the UI. Cheap; the shell polls it a few Hz.
JNIEXPORT jstring JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeStats(JNIEnv* env, jobject) {
    if (!g_engine) return env->NewStringUTF("idle");
    auto s = g_engine->GetStats();
    char buf[512];
    if (s.state == "error") {
        snprintf(buf, sizeof(buf), "ERROR: %s", s.last_error.c_str());
    } else {
        // Two rates that must not be conflated: "stream" is how fast NEW frames arrive from
        // the PC, "present" is the display-rate loop. A static desktop legitimately shows a
        // low stream rate and a full present rate, because duplication only delivers on change.
        snprintf(buf, sizeof(buf),
                 "%s | stream %.1f fps | present %.1f fps | cost %.1f ms (decode %.1f, present %.1f) | "
                 "decoded %llu | repeated %llu | dropped %llu | datagrams %llu | rejected %llu",
                 s.state.c_str(), s.fps, s.present_fps, s.frame_cost_ms, s.decode_ms, s.present_ms,
                 (unsigned long long)s.frames_decoded,
                 (unsigned long long)s.frames_repeated,
                 (unsigned long long)s.frames_dropped,
                 (unsigned long long)s.datagrams, (unsigned long long)s.rejected);
    }
    return env->NewStringUTF(buf);
}

JNIEXPORT jstring JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeLastError(JNIEnv* env, jobject) {
    if (!g_engine) return env->NewStringUTF("");
    auto s = g_engine->GetStats();
    return env->NewStringUTF(s.last_error.c_str());
}

JNIEXPORT jboolean JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeUploadLogToHost(
    JNIEnv* env, jobject, jstring j_host_ip, jint port, jstring j_log_path) {
    if (!j_host_ip || !j_log_path) return JNI_FALSE;
    pyrolinkvr::LogFlush();

    const char* host_ip = env->GetStringUTFChars(j_host_ip, nullptr);
    const char* log_path = env->GetStringUTFChars(j_log_path, nullptr);

    std::string data;
    if (log_path) {
        if (FILE* f = std::fopen(log_path, "rb")) {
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
    }

    bool acked = false;
    if (!data.empty() && host_ip && port > 0 && port <= 65535) {
        const int sock = ::socket(AF_INET, SOCK_DGRAM, 0);
        if (sock >= 0) {
            struct timeval tv{};
            tv.tv_sec = 0;
            tv.tv_usec = 800000;  // 800 ms ACK wait per attempt
            ::setsockopt(sock, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv));

            sockaddr_in dst{};
            dst.sin_family = AF_INET;
            dst.sin_port = htons(static_cast<uint16_t>(port));
            if (::inet_pton(AF_INET, host_ip, &dst.sin_addr) == 1) {
                const uint32_t upload_id =
                    static_cast<uint32_t>(std::time(nullptr)) ^ static_cast<uint32_t>(::getpid());
                const size_t kChunk = 1100;
                const uint16_t total =
                    static_cast<uint16_t>((data.size() + kChunk - 1) / kChunk);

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
        }
    }

    if (host_ip) env->ReleaseStringUTFChars(j_host_ip, host_ip);
    if (log_path) env->ReleaseStringUTFChars(j_log_path, log_path);
    return acked ? JNI_TRUE : JNI_FALSE;
}

} // extern "C"