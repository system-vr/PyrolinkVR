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
#include "net/log_uploader.h"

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
std::string JStringToStdString(JNIEnv* env, jstring js) {
    if (!env || !js) return {};
    const char* raw = env->GetStringUTFChars(js, nullptr);
    if (!raw) {
        if (env->ExceptionCheck()) env->ExceptionClear();
        return {};
    }
    std::string out(raw);
    env->ReleaseStringUTFChars(js, raw);
    return out;
}

void ReportSystemSession(JNIEnv* env, jobject activity) {
    if (!env || !activity) return;
    jclass activity_class = env->GetObjectClass(activity);
    if (env->ExceptionCheck() || !activity_class) {
        if (env->ExceptionCheck()) env->ExceptionClear();
        return;
    }
    jmethodID get_package = env->GetMethodID(activity_class, "getPackageName",
                                             "()Ljava/lang/String;");
    if (env->ExceptionCheck()) {
        env->ExceptionClear();
        get_package = nullptr;
    }
    if (get_package) {
        auto package = (jstring)env->CallObjectMethod(activity, get_package);
        if (env->ExceptionCheck()) {
            env->ExceptionClear();
            package = nullptr;
        }
        const std::string pkg = JStringToStdString(env, package);
        if (package) env->DeleteLocalRef(package);
        CLOG("process package: %s", !pkg.empty() ? pkg.c_str() : "(unknown)");
    }
    env->DeleteLocalRef(activity_class);

    jclass context_class = env->FindClass("android/content/Context");
    if (env->ExceptionCheck() || !context_class) {
        if (env->ExceptionCheck()) env->ExceptionClear();
        return;
    }
    jmethodID check = env->GetMethodID(context_class, "checkSelfPermission",
                                       "(Ljava/lang/String;)I");
    if (env->ExceptionCheck()) {
        env->ExceptionClear();
        check = nullptr;
    }
    const char* perms[] = {
        "org.khronos.openxr.permission.OPENXR",
        "org.khronos.openxr.permission.OPENXR_SYSTEM",
    };
    for (const char* name : perms) {
        jstring perm = env->NewStringUTF(name);
        if (env->ExceptionCheck() || !perm) {
            if (env->ExceptionCheck()) env->ExceptionClear();
            continue;
        }
        jint granted = check ? env->CallIntMethod(activity, check, perm) : -1;
        if (env->ExceptionCheck()) {
            env->ExceptionClear();
            granted = -1;
        }
        env->DeleteLocalRef(perm);
        CLOG("permission %s: %s (%d)", name, granted == 0 ? "GRANTED" : "DENIED", (int)granted);
    }
    env->DeleteLocalRef(context_class);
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
    const std::string p = JStringToStdString(env, path);
    if (!p.empty()) {
        pyrolinkvr::SetLogPath(p.c_str());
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
    const std::string path = JStringToStdString(env, jpath);
    if (path.empty()) return;
    if (!g_engine) g_engine = std::make_unique<pyrolinkvr::ClientEngine>();
    g_engine->SetIdentityKeyPath(path);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeSetStatusPath(JNIEnv* env, jobject, jstring jpath) {
    const std::string path = JStringToStdString(env, jpath);
    if (path.empty()) return;
    if (!g_engine) g_engine = std::make_unique<pyrolinkvr::ClientEngine>();
    g_engine->SetStatusPath(path);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeSetStatusHeartbeatMs(JNIEnv*, jobject, jint intervalMs) {
    if (!g_engine) g_engine = std::make_unique<pyrolinkvr::ClientEngine>();
    g_engine->SetStatusHeartbeatIntervalMs(static_cast<int>(intervalMs));
}

extern "C" JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeSetTurnOffAnimation(JNIEnv*, jobject, jboolean off) {
    if (!g_engine) g_engine = std::make_unique<pyrolinkvr::ClientEngine>();
    g_engine->SetTurnOffAnimation(off == JNI_TRUE);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeSetEthernetHint(JNIEnv*, jobject, jboolean active) {
    if (!g_engine) g_engine = std::make_unique<pyrolinkvr::ClientEngine>();
    g_engine->SetEthernetHint(active != JNI_FALSE);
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

    const std::string ip = JStringToStdString(env, hostIp);
    g_engine->Start(ip, port, g_vm, g_activity, reqHeight, reqRefreshHz);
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

    const std::string ip = JStringToStdString(env, hostIp);
    g_engine->StartLobby(ip, port, g_vm, g_activity, reqHeight, reqRefreshHz, autoConnect != JNI_FALSE);
}

JNIEXPORT void JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeConnectFromLobby(JNIEnv* env, jobject, jstring hostIp,
                                                               jint port, jint reqHeight,
                                                               jint reqRefreshHz, jint floorTargetCm) {
    if (!g_engine) return;
    const std::string ip = JStringToStdString(env, hostIp);
    g_engine->ConnectFromLobby(ip, port, reqHeight, reqRefreshHz, floorTargetCm);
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
    const std::string ip = JStringToStdString(env, hostIp);
    g_engine->StartSpeedTest(ip, port, durationMs, maxMbps);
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

JNIEXPORT jstring JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeGetVersionMismatchWarning(JNIEnv* env, jobject) {
    if (!g_engine) return env->NewStringUTF("");
    const std::string warn = g_engine->GetVersionMismatchWarning();
    return env->NewStringUTF(warn.c_str());
}

JNIEXPORT jfloat JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeGetEyeAspect(JNIEnv*, jobject) {
    if (!g_engine) return 1.0f;
    return static_cast<jfloat>(g_engine->GetEyeAspect());
}

JNIEXPORT jint JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeGetAutoResolutionHeight(JNIEnv*, jobject) {
    if (!g_engine) return 0;
    return static_cast<jint>(g_engine->GetAutoResolutionHeight());
}

JNIEXPORT jfloat JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeGetLiveEyeHeightMeters(JNIEnv*, jobject) {
    if (!g_engine) return 0.0f;
    return static_cast<jfloat>(g_engine->GetLiveEyeHeightMeters());
}

JNIEXPORT jint JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeGetAutoRefreshHz(JNIEnv*, jobject) {
    if (!g_engine) return 0;
    return static_cast<jint>(g_engine->GetAutoRefreshHz());
}

JNIEXPORT jintArray JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeGetSupportedRefreshRates(JNIEnv* env, jobject) {
    const std::vector<int> rates = g_engine ? g_engine->GetSupportedRefreshRates() : std::vector<int>{};
    jintArray arr = env->NewIntArray(static_cast<jsize>(rates.size()));
    if (arr && !rates.empty()) {
        std::vector<jint> tmp(rates.begin(), rates.end());
        env->SetIntArrayRegion(arr, 0, static_cast<jsize>(tmp.size()), tmp.data());
    }
    return arr;
}

JNIEXPORT jboolean JNICALL
Java_com_pyrolinkvr_client_NativeBridge_nativeUploadLogToHost(
    JNIEnv* env, jobject, jstring j_host_ip, jint port, jstring j_log_path) {
    if (!j_host_ip || !j_log_path) return JNI_FALSE;
    const std::string host_ip = JStringToStdString(env, j_host_ip);
    const std::string log_path = JStringToStdString(env, j_log_path);
    if (host_ip.empty() || log_path.empty()) return JNI_FALSE;
    const bool ok = pyrolinkvr::UploadLogFileToHost(host_ip, static_cast<int>(port), log_path);
    return ok ? JNI_TRUE : JNI_FALSE;
}

} // extern "C"