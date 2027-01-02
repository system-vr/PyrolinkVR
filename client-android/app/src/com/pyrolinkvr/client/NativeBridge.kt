package com.pyrolinkvr.client

import android.app.Activity
import android.content.ClipData
import android.content.ClipboardManager
import android.content.ContentValues
import android.content.Context
import android.graphics.Bitmap
import android.net.Uri
import android.provider.MediaStore
import android.widget.Toast
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.OutputStream
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/**
 * Single owner of the native client engine and of the log.
 *
 * The engine is process-global (one connection at a time), driven by [VrActivity]. Keeping
 * the native entry points here rather than on Activity means the JNI signature stays clean.
 */
object NativeBridge {
    external fun nativeStart(hostIp: String, port: Int, reqHeight: Int, reqRefreshHz: Int, activity: Activity)
    external fun nativeStartLobby(
        hostIp: String,
        port: Int,
        reqHeight: Int,
        reqRefreshHz: Int,
        activity: Activity,
        autoConnect: Boolean
    )
    external fun nativeConnectFromLobby(
        hostIp: String,
        port: Int,
        reqHeight: Int,
        reqRefreshHz: Int,
        floorTargetCm: Int
    )
    external fun nativeRecenterLobby()
    external fun nativeUpdateLobbyPixels(bitmap: Bitmap)
    external fun nativePollLobbyInput(outArr: FloatArray)
    external fun nativeStartSpeedTest(hostIp: String, port: Int, durationMs: Int, maxMbps: Int)
    external fun nativeStopSpeedTest(exitUiMode: Boolean)
    external fun nativePollSpeedTestStats(outArr: FloatArray): String
    external fun nativeSetFloorConfig(floorTargetCm: Int, isYvrDevice: Boolean)
    external fun nativeSetWifiStats(freqMhz: Int, linkSpeedMbps: Int)
    external fun nativeSetWifiStatsV2(
        freqMhz: Int,
        linkSpeedMbps: Int,
        rssiDbm: Int,
        rxMbps: Int,
        txMbps: Int
    )
    external fun nativeSetBatteryStats(
        headsetPercent: Int,
        headsetCharging: Boolean,
        leftPercent: Int,
        leftCharging: Boolean,
        rightPercent: Int,
        rightCharging: Boolean
    )
    external fun nativeStop()
    external fun nativeStats(): String
    external fun nativeLastError(): String
    external fun nativeGetVersionMismatchWarning(): String
    external fun nativeGetEyeAspect(): Float
    external fun nativeGetAutoResolutionHeight(): Int
    external fun nativeGetLiveEyeHeightMeters(): Float
    external fun nativeGetAutoRefreshHz(): Int
    external fun nativeGetSupportedRefreshRates(): IntArray
    external fun nativeSetLogPath(path: String)
    external fun nativeSetStatusPath(path: String)
    external fun nativeSetStatusHeartbeatMs(intervalMs: Int)
    external fun nativeSetIdentityKeyPath(path: String)
    external fun nativeSetTurnOffAnimation(off: Boolean)
    external fun nativeSetEthernetHint(active: Boolean)
    external fun nativeUploadLogToHost(hostIp: String, port: Int, logPath: String): Boolean

    fun setStatusHeartbeatMs(intervalMs: Int) {
        if (!loaded) return
        try {
            nativeSetStatusHeartbeatMs(intervalMs)
        } catch (_: UnsatisfiedLinkError) {
        }
    }

    fun setTurnOffAnimation(off: Boolean) {
        if (!loaded) return
        try {
            nativeSetTurnOffAnimation(off)
        } catch (_: UnsatisfiedLinkError) {
        }
    }

    fun setEthernetHint(active: Boolean) {
        if (!loaded) return
        try {
            nativeSetEthernetHint(active)
        } catch (_: UnsatisfiedLinkError) {
        }
    }

    fun uploadLogToHost(context: Context, hostIp: String, port: Int = DEFAULT_PORT): Boolean {
        if (!loaded) return false
        val path = logFile(context)?.absolutePath ?: return false
        return try {
            nativeUploadLogToHost(hostIp, port, path)
        } catch (_: Throwable) {
            false
        }
    }

    private const val TAG = "pyrolinkvr"
    private const val DEFAULT_PORT = 40221

    @Volatile
    private var loaded = false

    @Volatile
    var loadError: String? = null
        private set

    /** Loads the native library once; a failure is reported instead of killing the process. */
    fun ensureLoaded(context: Context): Boolean {
        if (loaded) return true
        return synchronized(this) {
            if (loaded) return@synchronized true
            try {
                System.loadLibrary("pyrolinkvr-client")
                loaded = true
                logFile(context)?.let { nativeSetLogPath(it.absolutePath) }
                statusFile(context)?.let { nativeSetStatusPath(it.absolutePath) }
                nativeSetIdentityKeyPath(java.io.File(context.filesDir, "identity.ed25519").absolutePath)
                true
            } catch (t: Throwable) {
                loadError = "Library failed to load:\n$t"
                log(context, "library load FAILED: $t")
                false
            }
        }
    }

    fun start(
        context: Context,
        hostIp: String,
        activity: Activity,
        reqHeight: Int = 0,
        reqRefreshHz: Int = 0,
        floorTargetCm: Int = 0
    ): Boolean = startLobby(context, hostIp, activity, reqHeight, reqRefreshHz, floorTargetCm, autoConnect = true)

    fun startLobby(
        context: Context,
        hostIp: String,
        activity: Activity,
        reqHeight: Int = 0,
        reqRefreshHz: Int = 0,
        floorTargetCm: Int = 0,
        autoConnect: Boolean = false
    ): Boolean {
        if (!ensureLoaded(context)) return false
        return try {
            val id = "${android.os.Build.MANUFACTURER} ${android.os.Build.MODEL}".lowercase(Locale.US)
            val isYvr = id.contains("yvr") || id.contains("pfd") || id.contains("dream")
            nativeSetFloorConfig(floorTargetCm, isYvr)
            nativeStartLobby(hostIp, DEFAULT_PORT, reqHeight, reqRefreshHz, activity, autoConnect)
            true
        } catch (t: Throwable) {
            log(context, "nativeStartLobby threw: $t")
            false
        }
    }

    fun connectFromLobby(hostIp: String, reqHeight: Int, reqRefreshHz: Int, floorTargetCm: Int) {
        if (!loaded) return
        try {
            nativeConnectFromLobby(hostIp, DEFAULT_PORT, reqHeight, reqRefreshHz, floorTargetCm)
        } catch (_: Throwable) {
        }
    }

    fun recenterLobby() {
        if (!loaded) return
        try {
            nativeRecenterLobby()
        } catch (_: Throwable) {
        }
    }

    fun updateLobbyPixels(bitmap: Bitmap) {
        if (!loaded) return
        try {
            nativeUpdateLobbyPixels(bitmap)
        } catch (_: Throwable) {
        }
    }

    fun pollLobbyInput(outArr: FloatArray) {
        if (!loaded) return
        try {
            nativePollLobbyInput(outArr)
        } catch (_: Throwable) {
        }
    }

    fun startSpeedTest(hostIp: String, port: Int = DEFAULT_PORT, durationMs: Int = 12000, maxMbps: Int = 2000) {
        if (!loaded) return
        try {
            nativeStartSpeedTest(hostIp, port, durationMs, maxMbps)
        } catch (_: Throwable) {
        }
    }

    fun stopSpeedTest(exitUiMode: Boolean = true) {
        if (!loaded) return
        try {
            nativeStopSpeedTest(exitUiMode)
        } catch (_: Throwable) {
        }
    }

    fun pollSpeedTestStats(outArr: FloatArray): String {
        if (!loaded) return ""
        return try {
            nativePollSpeedTestStats(outArr)
        } catch (_: Throwable) {
            ""
        }
    }

    fun versionMismatchWarning(): String {
        if (!loaded) return ""
        return try {
            nativeGetVersionMismatchWarning()
        } catch (_: Throwable) {
            ""
        }
    }

    fun eyeAspect(): Float {
        if (!loaded) return 1.0f
        return try {
            nativeGetEyeAspect()
        } catch (_: Throwable) {
            1.0f
        }
    }

    fun autoResolutionHeight(): Int {
        if (!loaded) return 0
        return try {
            nativeGetAutoResolutionHeight()
        } catch (_: Throwable) {
            0
        }
    }

    fun liveEyeHeightMeters(): Float {
        if (!loaded) return 0f
        return try {
            nativeGetLiveEyeHeightMeters()
        } catch (_: Throwable) {
            0f
        }
    }

    fun autoRefreshHz(): Int {
        if (!loaded) return 0
        return try {
            nativeGetAutoRefreshHz()
        } catch (_: Throwable) {
            0
        }
    }

    fun supportedRefreshRates(): IntArray {
        if (!loaded) return IntArray(0)
        return try {
            nativeGetSupportedRefreshRates()
        } catch (_: Throwable) {
            IntArray(0)
        }
    }

    fun stop() {
        if (!loaded) return
        try {
            nativeStop()
        } catch (ignored: Throwable) {
        }
    }

    fun stats(): String = if (!loaded) "idle" else runCatching { nativeStats() }.getOrDefault("idle")

    fun lastError(): String = if (!loaded) "" else runCatching { nativeLastError() }.getOrDefault("")

    private fun logFile(context: Context): File? =
        context.getExternalFilesDir(null)?.let { File(it, "client.log") }

    private fun statusFile(context: Context): File? =
        context.getExternalFilesDir(null)?.let { File(it, "status.json") }

    fun log(context: Context, text: String) {
        android.util.Log.i(TAG, text)
        val file = logFile(context) ?: return
        try {
            FileOutputStream(file, true).use { fos ->
                val line = SimpleDateFormat("MM-dd HH:mm:ss ", Locale.US).format(Date()) + text + "\n"
                fos.write(line.toByteArray(Charsets.UTF_8))
            }
        } catch (ignored: Throwable) {
        }
    }

    private const val MAX_CLIPBOARD_CHARS = 180_000 // Safely under Android's 1 MB Binder parcel limit

    /** Reads the log and writes it to MediaStore.Downloads (safe to call off the UI thread). */
    fun saveLogToDownloads(context: Context): Pair<String, Boolean> {
        val text = readLog(context) ?: "(log file empty or unreadable)"
        val saved = try {
            val values = ContentValues().apply {
                put(MediaStore.MediaColumns.DISPLAY_NAME, "pyrolinkvr-client.log")
                put(MediaStore.MediaColumns.MIME_TYPE, "text/plain")
            }
            val uri: Uri = context.contentResolver
                .insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)!!
            context.contentResolver.openOutputStream(uri).use { os: OutputStream? ->
                os?.write(text.toByteArray(Charsets.UTF_8))
            }
            true
        } catch (t: Throwable) {
            log(context, "Downloads export failed: $t")
            false
        }
        return text to saved
    }

    /** Copies the log text (truncated safely under Android's Binder limit) to the clipboard. */
    fun copyLogToClipboard(context: Context, text: String) {
        try {
            val clipText = if (text.length > MAX_CLIPBOARD_CHARS) {
                "[...truncated to last $MAX_CLIPBOARD_CHARS chars...]\n" +
                    text.takeLast(MAX_CLIPBOARD_CHARS)
            } else {
                text
            }
            val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            cm.setPrimaryClip(ClipData.newPlainText("PyrolinkVR client log", clipText))
        } catch (t: Throwable) {
            log(context, "clipboard failed: $t")
        }
    }

    /** Copies the log to Downloads and the clipboard; returns true if Downloads export succeeded. */
    fun exportLog(context: Context): Boolean {
        val (text, saved) = saveLogToDownloads(context)
        copyLogToClipboard(context, text)
        return saved
    }

    fun readLog(context: Context): String? = try {
        val file = logFile(context) ?: return null
        FileInputStream(file).use { it.readBytes().toString(Charsets.UTF_8) }
    } catch (t: Throwable) {
        null
    }
}