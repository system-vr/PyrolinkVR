package com.pyrolinkvr.client

import android.app.Activity
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.util.TypedValue
import android.view.Gravity
import android.view.WindowManager
import android.widget.LinearLayout
import android.widget.TextView

/**
 * The immersive VR entry point. Opens directly into an OpenXR in-VR setup lobby so
 * connecting to a PC never triggers a 2D-to-VR OS transition spinner. Also supports
 * direct [EXTRA_AUTO_CONNECT] launches for automated adb testing.
 */
class VrActivity : Activity() {

    companion object {
        const val PREFS = "pyrolinkvr"
        const val KEY_HOST = "host"
        const val KEY_RES_HEIGHT = "res_height"
        const val KEY_RES_IS_CUSTOM = "resolution_is_custom"
        const val KEY_CUSTOM_RES_HEIGHT = "custom_resolution_height"
        const val KEY_REFRESH_HZ = "refresh_hz"
        const val KEY_FLOOR_CM = "floor_cm"
        const val KEY_TURN_OFF_ANIMATION = "turn_off_animation"
        const val DEFAULT_HOST = ""

        const val EXTRA_HOST = "host"
        const val EXTRA_RES_HEIGHT = "res_height"
        const val EXTRA_REFRESH_HZ = "refresh_hz"
        const val EXTRA_FLOOR_CM = "floor_cm"
        const val EXTRA_AUTO_CONNECT = "auto_connect"
        const val EXTRA_STATUS_HEARTBEAT_MS = "status_heartbeat_ms"
        const val EXTRA_DISCONNECT = "disconnect"
        const val ACTION_DISCONNECT = "com.pyrolinkvr.client.ACTION_DISCONNECT"
    }

    private fun isDisconnectIntent(intent: Intent?): Boolean {
        if (intent == null) return false
        if (intent.action == ACTION_DISCONNECT) return true
        if (intent.getBooleanExtra(EXTRA_DISCONNECT, false)) return true
        val raw = intent.getStringExtra(EXTRA_DISCONNECT)?.trim()?.lowercase()
        return raw == "true" || raw == "1"
    }

    private fun performCleanDisconnect(source: String) {
        NativeBridge.log(this, "VrActivity $source: clean disconnect requested; stopping engine and exiting")
        handler.removeCallbacks(pollLoop)
        stopDiscovery()
        releaseWifiLock()
        if (started) {
            started = false
            try {
                NativeBridge.stop()
            } catch (t: Throwable) {
                NativeBridge.log(this, "VrActivity: stop during disconnect failed: $t")
            }
        } else {
            // Cold-start disconnect intent: NativeBridge.stop() is a no-op when g_engine is null,
            // so overwrite any stale status.json directly with "stopped".
            try {
                java.io.File(filesDir, "status.json").writeText("{\"state\":\"stopped\"}\n")
            } catch (t: Throwable) {
                NativeBridge.log(this, "VrActivity: failed to write stopped status.json: $t")
            }
            if (NativeBridge.ensureLoaded(this)) {
                NativeBridge.stop()
            }
        }
        finish()
    }

    private data class LaunchConfig(
        val host: String,
        val resHeight: Int,
        val refreshHz: Int,
        val floorCm: Int,
        val autoConnect: Boolean,
        val statusHeartbeatMs: Int
    )

    private fun readLaunchConfig(): LaunchConfig {
        val prefs = getSharedPreferences(PREFS, Context.MODE_PRIVATE)
        val host = intent?.getStringExtra(EXTRA_HOST)?.takeIf { it.isNotEmpty() }
            ?: prefs.getString(KEY_HOST, DEFAULT_HOST)
            ?: DEFAULT_HOST
        val savedResHeight = migrateLegacyResolutionPref(prefs)
        val isCustomRes = prefs.getBoolean(KEY_RES_IS_CUSTOM, false)
        val customResHeight = VrLobbyUi.alignCustomRes(
            prefs.getInt(KEY_CUSTOM_RES_HEIGHT, VrLobbyUi.CUSTOM_RES_DEFAULT)
        )
        val reqHeight = if (intent?.hasExtra(EXTRA_RES_HEIGHT) == true) {
            intent.getIntExtra(EXTRA_RES_HEIGHT, 0)
        } else if (isCustomRes) {
            customResHeight
        } else {
            savedResHeight
        }
        val reqHz = if (intent?.hasExtra(EXTRA_REFRESH_HZ) == true) {
            intent.getIntExtra(EXTRA_REFRESH_HZ, 0)
        } else {
            prefs.getInt(KEY_REFRESH_HZ, 0)
        }
        val floorCm = if (intent?.hasExtra(EXTRA_FLOOR_CM) == true) {
            intent.getIntExtra(EXTRA_FLOOR_CM, 0)
        } else {
            prefs.getInt(KEY_FLOOR_CM, 0)
        }
        val autoConnect = intent?.getBooleanExtra(EXTRA_AUTO_CONNECT, false) == true
        val statusHeartbeatMs = intent?.getIntExtra(EXTRA_STATUS_HEARTBEAT_MS, 0) ?: 0
        return LaunchConfig(host, reqHeight, reqHz, floorCm, autoConnect, statusHeartbeatMs)
    }

    /**
     * One-time migration from pre-1:1 resolution presets (which stored targetHeight / 1.5)
     * to 1:1 target heights. Leaves custom/unknown values and Auto (0) untouched.
     */
    private fun migrateLegacyResolutionPref(prefs: android.content.SharedPreferences): Int {
        val rawHeight = prefs.getInt(KEY_RES_HEIGHT, 0)
        if (prefs.getBoolean("res_preset_1to1_migrated", false)) {
            return migrateTopPresetTo5024(prefs, rawHeight)
        }
        val migratedHeight = when (rawHeight) {
            1920 -> 2880
            2400 -> 3600
            2880 -> 4320
            3414 -> 5120
            else -> rawHeight
        }
        prefs.edit()
            .putInt(KEY_RES_HEIGHT, migratedHeight)
            .putBoolean("res_preset_1to1_migrated", true)
            .apply()
        if (migratedHeight != rawHeight) {
            android.util.Log.i("pyrolinkvr", "Migrated saved resolution preset $rawHeight -> $migratedHeight (1:1)")
        }
        return migrateTopPresetTo5024(prefs, migratedHeight)
    }

    /**
     * One-time migration of prior top presets (5120 / 5280) to the HL:Alyx-safe 25.2 MP top preset
     * (5024) so the button highlights cleanly. Custom resolutions are never touched.
     */
    private fun migrateTopPresetTo5024(
        prefs: android.content.SharedPreferences,
        height: Int
    ): Int {
        if ((height != 5120 && height != 5280) || prefs.getBoolean(KEY_RES_IS_CUSTOM, false) ||
            prefs.getBoolean("res_preset_to_5024_migrated", false)
        ) {
            return height
        }
        prefs.edit()
            .putInt(KEY_RES_HEIGHT, 5024)
            .putBoolean("res_preset_to_5024_migrated", true)
            .apply()
        android.util.Log.i("pyrolinkvr", "Migrated saved top resolution preset $height -> 5024 (25.2 MP)")
        return 5024
    }

    private lateinit var status: TextView
    private var lobbyUi: VrLobbyUi? = null
    private var speedTestUi: VrSpeedTestUi? = null
    private var inSpeedTestUi = false
    private val speedTestStatsArr = FloatArray(12)
    private val handler = Handler(Looper.getMainLooper())
    private var started = false
    private var autoConnectMode = false
    private var wifiLock: WifiManager.WifiLock? = null

    private var discoveryScanner: DiscoveryScanner? = null
    @Volatile private var usbProbeRunning = false
    @Volatile private var lastUsbAvailable = false
    private val usbProbePauseCount = java.util.concurrent.atomic.AtomicInteger(0)
    private var usbProbeThread: Thread? = null
    private val lobbyInput = FloatArray(8)
    private var lastClickSeq = 0
    private var pollTick = 0
    private var wasInLobby = false
    private var lastWifiTelemetryMs = 0L
    private var lastWiredStreamingLockState: Boolean? = null
    private var activeConnectHost = ""
    private var showingPairingPrompt = false

    private val pollLoop = object : Runnable {
        @Suppress("DEPRECATION")
        override fun run() {
            NativeBridge.pollLobbyInput(lobbyInput)
            val hoverU = lobbyInput[0]
            val hoverV = lobbyInput[1]
            val clickSeq = lobbyInput[2].toInt()
            val clickU = lobbyInput[3]
            val clickV = lobbyInput[4]
            val inLobby = lobbyInput[7] > 0.5f

            val ui = lobbyUi
            if (inLobby && ui != null) {
                val enteredLobby = !wasInLobby
                if (enteredLobby) {
                    wasInLobby = true
                    if (showingPairingPrompt) {
                        showingPairingPrompt = false
                        ui.setPairingPending(null)
                    }
                    if (!inSpeedTestUi) startDiscovery()
                    val lastErr = NativeBridge.lastError()
                    val summary = NativeBridge.stats()
                    val verWarn = NativeBridge.versionMismatchWarning()
                    ui.setVersionWarning(verWarn.ifBlank { null })
                    when {
                        lastErr.isNotEmpty() -> ui.setStatus(lastErr, isError = true)
                        summary.startsWith("ERROR", ignoreCase = true) ->
                            ui.setStatus(summary.removePrefix("ERROR: ").trim(), isError = true)
                        else -> ui.setStatus(
                            "SYSTEM READY // Point controller and pull Trigger to connect",
                            isError = false
                        )
                    }
                }
                if (inSpeedTestUi) {
                    val stUi = speedTestUi
                    if (stUi != null) {
                        val spdErr = NativeBridge.pollSpeedTestStats(speedTestStatsArr)
                        stUi.updateStats(speedTestStatsArr, spdErr)
                        stUi.updateHover(hoverU, hoverV)
                        if (clickSeq != lastClickSeq) {
                            lastClickSeq = clickSeq
                            stUi.handleClick(clickU, clickV)
                        }
                        if (inSpeedTestUi && stUi.renderIfDirty()) {
                            NativeBridge.updateLobbyPixels(stUi.bitmap)
                        }
                    }
                } else {
                    ui.updateHover(hoverU, hoverV)
                    if (clickSeq != lastClickSeq) {
                        lastClickSeq = clickSeq
                        ui.handleClick(clickU, clickV)
                    }
                    if (!inSpeedTestUi) {
                        val liveAspect = NativeBridge.eyeAspect()
                        if (liveAspect > 0.5f) {
                            ui.setEyeAspect(liveAspect)
                        }
                        val liveAutoH = NativeBridge.autoResolutionHeight()
                        if (liveAutoH > 0) {
                            ui.setAutoResHeight(liveAutoH)
                        }
                        val liveEyeH = NativeBridge.liveEyeHeightMeters()
                        if (liveEyeH > 0.05f) {
                            ui.setLiveEyeHeight(liveEyeH)
                        }
                        val liveAutoHz = NativeBridge.autoRefreshHz()
                        if (liveAutoHz > 0) {
                            ui.setAutoRefreshHz(liveAutoHz)
                        }
                        val supportedRates = NativeBridge.supportedRefreshRates()
                        if (supportedRates.isNotEmpty()) {
                            ui.setSupportedRefreshRates(supportedRates)
                        }
                    }
                    if (!inSpeedTestUi && (ui.renderIfDirty() || enteredLobby)) {
                        NativeBridge.updateLobbyPixels(ui.bitmap)
                    }
                }
            } else if (wasInLobby) {
                wasInLobby = false
                if (inSpeedTestUi) {
                    inSpeedTestUi = false
                    NativeBridge.stopSpeedTest(exitUiMode = true)
                }
                stopDiscovery()
            }

            if (!inLobby && ui != null && (pollTick % 10) == 0) {
                val curSummary = NativeBridge.stats()
                if (curSummary.contains("awaiting pairing", ignoreCase = true)) {
                    if (!showingPairingPrompt) {
                        showingPairingPrompt = true
                        ui.setPairingPending(ui.hostIp)
                        if (ui.renderIfDirty()) {
                            NativeBridge.updateLobbyPixels(ui.bitmap)
                        }
                    }
                } else if (showingPairingPrompt) {
                    showingPairingPrompt = false
                    ui.setPairingPending(null)
                }
            }

            val nowElapsedMs = android.os.SystemClock.elapsedRealtime()
            val shouldPollTelemetry = (nowElapsedMs - lastWifiTelemetryMs >= 2000L) ||
                (!inLobby && lastWiredStreamingLockState == null)

            if (inLobby) {
                updateWifiLockForTransport(isWiredStreaming = false)
                if (shouldPollTelemetry) {
                    NativeBridge.setEthernetHint(isEthernetActive())
                    lastWifiTelemetryMs = nowElapsedMs
                    runCatching {
                        val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
                        val info = wm?.connectionInfo
                        if (info != null) {
                            val rxMbps = if (Build.VERSION.SDK_INT >= 29) info.rxLinkSpeedMbps else -1
                            val txMbps = if (Build.VERSION.SDK_INT >= 29) info.txLinkSpeedMbps else -1
                            NativeBridge.nativeSetWifiStatsV2(
                                info.frequency,
                                info.linkSpeed,
                                info.rssi,
                                rxMbps,
                                txMbps
                            )
                        }
                    }
                }
            } else if (shouldPollTelemetry) {
                lastWifiTelemetryMs = nowElapsedMs
                val isLoopbackUsb = activeConnectHost == "127.0.0.1" || activeConnectHost == "localhost"
                val ethActive = isEthernetActive()
                NativeBridge.setEthernetHint(ethActive)
                val isWiredStreaming = isLoopbackUsb || ethActive
                updateWifiLockForTransport(isWiredStreaming)
                if (!isWiredStreaming) {
                    runCatching {
                        val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
                        val info = wm?.connectionInfo
                        if (info != null) {
                            val rxMbps = if (Build.VERSION.SDK_INT >= 29) info.rxLinkSpeedMbps else -1
                            val txMbps = if (Build.VERSION.SDK_INT >= 29) info.txLinkSpeedMbps else -1
                            NativeBridge.nativeSetWifiStatsV2(
                                info.frequency,
                                info.linkSpeed,
                                info.rssi,
                                rxMbps,
                                txMbps
                            )
                        }
                    }
                }
            }
            if ((pollTick++ % 30) == 0 || !inLobby) {
                val statsSummary = NativeBridge.stats()
                status.text = statsSummary
                val returningToLobby = !autoConnectMode && statsSummary.startsWith("returning", ignoreCase = true)
                val terminalState = !returningToLobby && (
                    statsSummary.startsWith("ERROR", ignoreCase = true) ||
                    statsSummary == "idle" ||
                    (autoConnectMode && statsSummary.startsWith("disconnected", ignoreCase = true))
                )
                if (terminalState && (autoConnectMode || !inLobby)) {
                    if (statsSummary.startsWith("ERROR", ignoreCase = true)) {
                        val errMsg = NativeBridge.lastError().ifBlank { statsSummary.removePrefix("ERROR:").trim() }
                        android.util.Log.e("pyrolinkvr", "Fatal startup/session error: $errMsg")
                        android.widget.Toast.makeText(
                            applicationContext,
                            "PyrolinkVR failed to start: $errMsg",
                            android.widget.Toast.LENGTH_LONG
                        ).show()
                    }
                    handler.removeCallbacks(this)
                    if (started) {
                        started = false
                        NativeBridge.stop()
                    }
                    finish()
                    return
                }
            }

            val delayMs = if (inLobby) 16L else 250L
            handler.postDelayed(this, delayMs)
        }
    }

    private fun requestHeadsetRuntimePermissions() {
        val needed = mutableListOf<String>()
        fun addIfGrantedNeeded(perm: String, requireDangerousOnOs: Boolean = false) {
            if (checkSelfPermission(perm) == android.content.pm.PackageManager.PERMISSION_GRANTED) return
            if (requireDangerousOnOs) {
                val info = try {
                    packageManager.getPermissionInfo(perm, 0)
                } catch (_: android.content.pm.PackageManager.NameNotFoundException) {
                    return
                }
                val baseLevel = info.protection
                if (baseLevel != android.content.pm.PermissionInfo.PROTECTION_DANGEROUS) return
            }
            needed.add(perm)
        }
        addIfGrantedNeeded(android.Manifest.permission.RECORD_AUDIO)

        val mfgModel = "${android.os.Build.MANUFACTURER} ${android.os.Build.MODEL}".lowercase()
        val isMeta = mfgModel.contains("oculus") || mfgModel.contains("meta")
        val isPico = mfgModel.contains("pico") || mfgModel.contains("bytedance")
        val isQuestPro = android.os.Build.DEVICE.equals("seacliff", ignoreCase = true) ||
            mfgModel.contains("quest pro")
        if (isMeta) {
            if (isQuestPro || packageManager.hasSystemFeature("oculus.software.eye_tracking")) {
                addIfGrantedNeeded("com.oculus.permission.EYE_TRACKING", requireDangerousOnOs = true)
            }
            if (isQuestPro || packageManager.hasSystemFeature("oculus.software.face_tracking")) {
                addIfGrantedNeeded("com.oculus.permission.FACE_TRACKING", requireDangerousOnOs = true)
            }
        } else if (isPico) {
            addIfGrantedNeeded("com.picovr.permission.EYE_TRACKING", requireDangerousOnOs = true)
            addIfGrantedNeeded("com.picovr.permission.FACE_TRACKING", requireDangerousOnOs = true)
        } else {
            addIfGrantedNeeded("android.permission.EYE_TRACKING_FINE", requireDangerousOnOs = true)
            addIfGrantedNeeded("android.permission.EYE_TRACKING_COARSE", requireDangerousOnOs = true)
            addIfGrantedNeeded("android.permission.FACE_TRACKING", requireDangerousOnOs = true)
        }
        if (needed.isNotEmpty()) {
            NativeBridge.log(this, "requesting runtime permissions: ${needed.joinToString(", ")}")
            requestPermissions(needed.toTypedArray(), 101)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (isDisconnectIntent(intent)) {
            performCleanDisconnect("onCreate")
            return
        }
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)

        requestHeadsetRuntimePermissions()

        val version = try {
            packageManager.getPackageInfo(packageName, 0).versionName ?: "0.0"
        } catch (_: android.content.pm.PackageManager.NameNotFoundException) {
            "0.0"
        }

        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundColor(Color.rgb(0x20, 0x00, 0x40))
            gravity = Gravity.CENTER
            val pad = (16 * resources.displayMetrics.density).toInt()
            setPadding(pad, pad, pad, pad)
        }
        status = TextView(this).apply {
            setTextColor(Color.parseColor("#d0ffd0"))
            typeface = android.graphics.Typeface.MONOSPACE
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 12f)
            text = "starting immersive VR session..."
        }
        root.addView(status)
        setContentView(root)

        val cfg = readLaunchConfig()
        activeConnectHost = cfg.host
        autoConnectMode = cfg.autoConnect
        val prefs = getSharedPreferences(PREFS, Context.MODE_PRIVATE)
        val turnOffAnimation = prefs.getBoolean(KEY_TURN_OFF_ANIMATION, false)
        if (NativeBridge.ensureLoaded(this)) {
            NativeBridge.setTurnOffAnimation(turnOffAnimation)
            NativeBridge.setEthernetHint(isEthernetActive())
            NativeBridge.setStatusHeartbeatMs(cfg.statusHeartbeatMs)
        }
        val isYvr = "${android.os.Build.MANUFACTURER} ${android.os.Build.MODEL}".lowercase().let {
            it.contains("yvr") || it.contains("pfd") || it.contains("dream")
        }

        val savedIsCustomRes = prefs.getBoolean(KEY_RES_IS_CUSTOM, false)
        val savedCustomResHeight = VrLobbyUi.alignCustomRes(
            prefs.getInt(KEY_CUSTOM_RES_HEIGHT, VrLobbyUi.CUSTOM_RES_DEFAULT)
        )
        lobbyUi = VrLobbyUi(
            context = this,
            version = version,
            initialHost = cfg.host,
            initialResHeight = cfg.resHeight,
            initialRefreshHz = cfg.refreshHz,
            initialFloorCm = cfg.floorCm,
            initialIsCustomRes = savedIsCustomRes,
            initialCustomResHeight = savedCustomResHeight,
            initialTurnOffAnimation = turnOffAnimation,
            onCustomResChanged = { isCustom, customHeight ->
                prefs.edit()
                    .putBoolean(KEY_RES_IS_CUSTOM, isCustom)
                    .putInt(KEY_CUSTOM_RES_HEIGHT, VrLobbyUi.alignCustomRes(customHeight))
                    .apply()
            },
            onTurnOffAnimationChanged = { off ->
                prefs.edit().putBoolean(KEY_TURN_OFF_ANIMATION, off).apply()
                NativeBridge.setTurnOffAnimation(off)
            },
            onConnect = { host, resH, hz, floorCm ->
                activeConnectHost = host
                prefs.edit()
                    .putString(KEY_HOST, host)
                    .putInt(KEY_RES_HEIGHT, resH)
                    .putInt(KEY_REFRESH_HZ, hz)
                    .putInt(KEY_FLOOR_CM, floorCm)
                    .commit()
                NativeBridge.setEthernetHint(isEthernetActive())
                NativeBridge.log(this, "in-VR connecting to $host (res=$resH hz=$hz floorCm=$floorCm)")
                lobbyUi?.setStatus("CONNECTING TO $host...", isError = false)
                lobbyUi?.renderIfDirty()?.let { if (it) NativeBridge.updateLobbyPixels(lobbyUi!!.bitmap) }
                // Stop the 127.0.0.1:40221 USB reachability probe before starting the handshake so a
                // probe connect/close cannot displace the pending Direct-USB ClientHello on the PC.
                stopUsbProbe()
                NativeBridge.connectFromLobby(host, resH, hz, floorCm)
            },
            onOptionChanged = { resH, hz, floorCm ->
                prefs.edit()
                    .putInt(KEY_RES_HEIGHT, resH)
                    .putInt(KEY_REFRESH_HZ, hz)
                    .putInt(KEY_FLOOR_CM, floorCm)
                    .apply()
                NativeBridge.nativeSetFloorConfig(floorCm, isYvr)
            },
            onRecenter = {
                NativeBridge.recenterLobby()
            },
            onExportLog = {
                val primaryHost = lobbyUi?.hostIp?.trim().orEmpty()
                    .ifEmpty { prefs.getString(KEY_HOST, "")?.trim().orEmpty() }
                val usbReady = lastUsbAvailable
                val initialHost = primaryHost.ifEmpty { if (usbReady) "127.0.0.1" else "" }
                lobbyUi?.setStatus(
                    if (initialHost.isNotEmpty()) "Exporting & uploading log to $initialHost..."
                    else "Exporting log...",
                    isError = false
                )
                lobbyUi?.renderIfDirty()?.let { if (it) NativeBridge.updateLobbyPixels(lobbyUi!!.bitmap) }
                usbProbePauseCount.incrementAndGet()
                Thread {
                    var logText = ""
                    var savedLocal = false
                    var targetHost = initialHost
                    var uploaded = false
                    try {
                        val saved = NativeBridge.saveLogToDownloads(this)
                        logText = saved.first
                        savedLocal = saved.second
                        if (initialHost.isNotEmpty()) {
                            uploaded = NativeBridge.uploadLogToHost(this, targetHost)
                            if (!uploaded && usbReady && targetHost != "127.0.0.1") {
                                targetHost = "127.0.0.1"
                                uploaded = NativeBridge.uploadLogToHost(this, targetHost)
                            }
                        }
                    } finally {
                        usbProbePauseCount.decrementAndGet()
                    }
                    handler.post {
                        NativeBridge.copyLogToClipboard(this, logText)
                        val msg = if (initialHost.isNotEmpty()) {
                            when {
                                uploaded -> "Log uploaded to PC ($targetHost)!"
                                savedLocal -> "Saved locally (PC unreachable)."
                                else -> "Log export failed (PC unreachable)."
                            }
                        } else {
                            if (savedLocal) "Log copied to Downloads and clipboard."
                            else "Select a PC first to upload the log."
                        }
                        lobbyUi?.setStatus(msg, isError = !uploaded && !savedLocal)
                        lobbyUi?.renderIfDirty()?.let { if (it) NativeBridge.updateLobbyPixels(lobbyUi!!.bitmap) }
                    }
                }.start()
            },
            onSpeedTest = { host ->
                startSpeedTestInVortex(host)
            },
            onExit = {
                finish()
            }
        ).also { ui ->
            ui.renderIfDirty()
        }

        NativeBridge.log(
            this,
            "VrActivity: starting OpenXR ${if (autoConnectMode) "auto-connect" else "in-VR lobby"} " +
                "for ${cfg.host} (reqHeight=${cfg.resHeight}, reqHz=${cfg.refreshHz}, floorCm=${cfg.floorCm})"
        )
        acquireLowLatencyWifiLock()
        started = NativeBridge.startLobby(
            this,
            cfg.host,
            this,
            cfg.resHeight,
            cfg.refreshHz,
            cfg.floorCm,
            autoConnect = autoConnectMode
        )
        if (!started) {
            NativeBridge.log(this, "VrActivity: engine failed to start")
            finish()
            return
        }
        registerBatteryReceiver()
        lobbyUi?.let { NativeBridge.updateLobbyPixels(it.bitmap) }
        handler.post(pollLoop)
    }

    override fun onResume() {
        super.onResume()
        if (!autoConnectMode && !inSpeedTestUi && (!started || wasInLobby)) {
            startDiscovery()
        }
    }

    override fun onPause() {
        super.onPause()
        stopDiscovery()
    }

    override fun onDestroy() {
        super.onDestroy()
        unregisterBatteryReceiver()
        handler.removeCallbacks(pollLoop)
        stopDiscovery()
        releaseWifiLock()
        if (isFinishing && started) {
            NativeBridge.log(this, "VrActivity destroyed; stopping engine")
            NativeBridge.stop()
        }
        if (isFinishing) {
            android.os.Process.killProcess(android.os.Process.myPid())
        }
    }

    override fun onNewIntent(intent: Intent?) {
        super.onNewIntent(intent)
        if (intent != null) setIntent(intent)
        if (isDisconnectIntent(intent)) {
            performCleanDisconnect("onNewIntent")
            return
        }
        val cfg = readLaunchConfig()
        activeConnectHost = cfg.host
        autoConnectMode = cfg.autoConnect
        NativeBridge.log(this, "VrActivity onNewIntent (autoConnect=${cfg.autoConnect}); restarting session")
        restartSession(cfg)
    }

    private fun restartSession(cfg: LaunchConfig) {
        activeConnectHost = cfg.host
        NativeBridge.setStatusHeartbeatMs(cfg.statusHeartbeatMs)
        try {
            NativeBridge.stop()
        } catch (t: Throwable) {
            NativeBridge.log(this, "VrActivity: stop before restart failed: $t")
        }
        lastClickSeq = 0
        wasInLobby = false
        inSpeedTestUi = false
        started = NativeBridge.startLobby(
            this,
            cfg.host,
            this,
            cfg.resHeight,
            cfg.refreshHz,
            cfg.floorCm,
            autoConnect = cfg.autoConnect
        )
        if (!started) {
            NativeBridge.log(this, "VrActivity: engine failed to restart")
            return
        }
        lobbyUi?.let {
            it.renderIfDirty()
            NativeBridge.updateLobbyPixels(it.bitmap)
        }
        handler.removeCallbacks(pollLoop)
        handler.post(pollLoop)
    }

    private fun startSpeedTestInVortex(host: String) {
        val target = host.trim().ifEmpty { lobbyUi?.hostIp ?: DEFAULT_HOST }
        if (target.isEmpty()) {
            lobbyUi?.let { ui ->
                ui.setStatus("SPEED TEST // Enter or discover a host first", isError = true)
                if (ui.renderIfDirty()) {
                    NativeBridge.updateLobbyPixels(ui.bitmap)
                }
            }
            return
        }
        if (target != "127.0.0.1") {
            getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit().putString(KEY_HOST, target).apply()
        }
        val stUi = speedTestUi ?: VrSpeedTestUi(
            hostIp = target,
            onRunAgain = { againHost -> startSpeedTestInVortex(againHost) },
            onBack = { exitSpeedTestToLobby() }
        ).also { speedTestUi = it }
        stUi.setHost(target)
        speedTestStatsArr.fill(0f)
        speedTestStatsArr[1] = 1f // immediately display measuring state
        stUi.updateStats(speedTestStatsArr, "")
        stUi.markDirty()
        inSpeedTestUi = true
        stopDiscovery()
        if (stUi.renderIfDirty()) {
            NativeBridge.updateLobbyPixels(stUi.bitmap)
        }
        NativeBridge.log(this, "starting in-Vortex download speed test against $target")
        NativeBridge.startSpeedTest(target)
    }

    private fun exitSpeedTestToLobby() {
        inSpeedTestUi = false
        NativeBridge.stopSpeedTest(exitUiMode = true)
        lobbyUi?.let { ui ->
            ui.setStatus("SYSTEM READY // Point controller and pull Trigger to connect", isError = false)
            ui.renderIfDirty()
            NativeBridge.updateLobbyPixels(ui.bitmap)
        }
        startDiscovery()
    }

    private fun startDiscovery() {
        startUsbProbe()
        if (discoveryScanner != null) return
        val scanner = DiscoveryScanner(
            context = this,
            savedHostProvider = { lobbyUi?.hostIp ?: intent?.getStringExtra(EXTRA_HOST) },
            onHostDiscovered = { ip, name ->
                runOnUiThread {
                    if (lobbyUi?.addDiscoveredHost(ip, name) == true) {
                        NativeBridge.log(this@VrActivity, "discovered host in VR: $name ($ip)")
                    }
                }
            },
            onHostExpired = { ip ->
                runOnUiThread {
                    lobbyUi?.removeDiscoveredHost(ip)
                }
            }
        )
        discoveryScanner = scanner
        scanner.start()
        startUsbProbe()
    }

    private fun stopDiscovery() {
        stopUsbProbe()
        discoveryScanner?.stop()
        discoveryScanner = null
    }

    private fun startUsbProbe() {
        if (usbProbeRunning) return
        usbProbeRunning = true
        val t = Thread({
            while (usbProbeRunning) {
                if (usbProbePauseCount.get() == 0) {
                    val reachable = try {
                        java.net.Socket().use { s ->
                            s.connect(java.net.InetSocketAddress("127.0.0.1", 40221), 150)
                        }
                        true
                    } catch (_: Throwable) {
                        false
                    }
                    runOnUiThread {
                        lastUsbAvailable = reachable
                        if (lobbyUi?.setUsbAvailable(reachable) == true) {
                            NativeBridge.log(
                                this@VrActivity,
                                if (reachable) "Direct USB tunnel detected on 127.0.0.1:40221"
                                else "Direct USB tunnel no longer reachable"
                            )
                        }
                    }
                }
                try {
                    Thread.sleep(2000)
                } catch (_: InterruptedException) {
                    break
                }
            }
        }, "PyrolinkVR-UsbProbe").apply {
            isDaemon = true
        }
        usbProbeThread = t
        t.start()
    }

    private fun stopUsbProbe() {
        usbProbeRunning = false
        val prev = usbProbeThread
        usbProbeThread = null
        prev?.interrupt()
        if (prev != null && prev !== Thread.currentThread()) {
            try { prev.join(200) } catch (_: InterruptedException) {}
        }
    }

    private fun acquireLowLatencyWifiLock() {
        try {
            if (wifiLock == null) {
                val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
                wifiLock = wm?.createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY, "PyrolinkVR:LowLatency")
                    ?.apply { setReferenceCounted(false) }
            }
            if (wifiLock?.isHeld == false) {
                wifiLock?.acquire()
                NativeBridge.log(this, "VrActivity: acquired WIFI_MODE_FULL_LOW_LATENCY lock")
            }
        } catch (t: Throwable) {
            NativeBridge.log(this, "VrActivity: failed to acquire WifiLock: $t")
        }
    }

    private var batteryReceiver: android.content.BroadcastReceiver? = null

    private fun pushBatteryFromIntent(intent: Intent?) {
        if (intent == null) return
        val level = intent.getIntExtra(android.os.BatteryManager.EXTRA_LEVEL, -1)
        val scale = intent.getIntExtra(android.os.BatteryManager.EXTRA_SCALE, -1)
        val status = intent.getIntExtra(android.os.BatteryManager.EXTRA_STATUS, -1)
        val pct = if (level >= 0 && scale > 0) ((level * 100) / scale).coerceIn(0, 100) else -1
        val charging = status == android.os.BatteryManager.BATTERY_STATUS_CHARGING ||
            status == android.os.BatteryManager.BATTERY_STATUS_FULL
        try {
            NativeBridge.nativeSetBatteryStats(pct, charging, -1, false, -1, false)
        } catch (_: Throwable) {
        }
    }

    private fun registerBatteryReceiver() {
        if (batteryReceiver != null) return
        val receiver = object : android.content.BroadcastReceiver() {
            override fun onReceive(context: Context?, intent: Intent?) {
                pushBatteryFromIntent(intent)
            }
        }
        try {
            val sticky = registerReceiver(receiver, android.content.IntentFilter(Intent.ACTION_BATTERY_CHANGED))
            batteryReceiver = receiver
            pushBatteryFromIntent(sticky)
        } catch (t: Throwable) {
            NativeBridge.log(this, "VrActivity: failed to register battery receiver: $t")
        }
    }

    private fun unregisterBatteryReceiver() {
        batteryReceiver?.let { r ->
            try {
                unregisterReceiver(r)
            } catch (_: Throwable) {
            }
        }
        batteryReceiver = null
    }

    private fun isEthernetActive(): Boolean {
        return runCatching {
            val cm = applicationContext.getSystemService(Context.CONNECTIVITY_SERVICE) as? android.net.ConnectivityManager
                ?: return false
            val network = cm.activeNetwork ?: return false
            val caps = cm.getNetworkCapabilities(network) ?: return false
            caps.hasTransport(android.net.NetworkCapabilities.TRANSPORT_ETHERNET)
        }.getOrDefault(false)
    }

    private fun updateWifiLockForTransport(isWiredStreaming: Boolean) {
        if (lastWiredStreamingLockState == isWiredStreaming) return
        lastWiredStreamingLockState = isWiredStreaming
        if (isWiredStreaming) {
            releaseWifiLock()
        } else {
            acquireLowLatencyWifiLock()
        }
    }

    private fun releaseWifiLock() {
        try {
            if (wifiLock?.isHeld == true) {
                wifiLock?.release()
            }
        } catch (_: Throwable) {
        }
    }
}
