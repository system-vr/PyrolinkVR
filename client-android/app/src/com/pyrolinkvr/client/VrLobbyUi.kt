package com.pyrolinkvr.client

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RectF
import android.graphics.Shader
import android.graphics.Typeface
import android.os.Build
import android.os.SystemClock

/**
 * Renders the floating 1280x800 logical (2560x1600 2x supersampled) in-VR Cyberpunk Setup Panel
 * onto an ARGB_8888 Bitmap and tracks normalized [0..1] controller ray hover/click hitboxes.
 * Redraws only when state/hover changes.
 */
class VrLobbyUi(
    context: Context,
    private val version: String,
    initialHost: String,
    initialResHeight: Int,
    initialRefreshHz: Int,
    initialFloorCm: Int,
    initialIsCustomRes: Boolean = false,
    initialCustomResHeight: Int = 3200,
    initialTurnOffAnimation: Boolean = false,
    private val onTurnOffAnimationChanged: (Boolean) -> Unit = {},
    private val onConnect: (host: String, resHeight: Int, refreshHz: Int, floorCm: Int) -> Unit,
    private val onOptionChanged: (resHeight: Int, refreshHz: Int, floorCm: Int) -> Unit,
    private val onCustomResChanged: (isCustom: Boolean, customHeight: Int) -> Unit = { _, _ -> },
    private val onRecenter: () -> Unit,
    private val onExportLog: () -> Unit,
    private val onSpeedTest: (host: String) -> Unit,
    private val onExit: () -> Unit
) {
    companion object {
        const val WIDTH = 1280
        const val HEIGHT = 800
        const val RENDER_SCALE = 2
        const val BITMAP_WIDTH = WIDTH * RENDER_SCALE
        const val BITMAP_HEIGHT = HEIGHT * RENDER_SCALE
        const val RES_CUSTOM_TAG = -2
        const val CUSTOM_RES_MIN = 1440
        const val CUSTOM_RES_MAX = 5888   // Raised to support up to ~34 MP/eye (5440 base @ 150%)
        const val CUSTOM_RES_STEP = 160
        const val CUSTOM_RES_DEFAULT = 3200
        // Mirrors driver's kMaxBaseEyeWidth (5440) at SteamVR 150% (5440 * sqrt(1.5) ≈ 6662 -> 6656)
        const val MAX_EYE_WIDTH_AT_150 = 6656.0

        fun alignCustomRes(height: Int): Int {
            val clamped = height.coerceIn(CUSTOM_RES_MIN, CUSTOM_RES_MAX)
            return ((clamped + 16) / 32) * 32
        }
    }

    val bitmap: Bitmap = Bitmap.createBitmap(BITMAP_WIDTH, BITMAP_HEIGHT, Bitmap.Config.ARGB_8888)
    private val canvas = Canvas(bitmap).apply { scale(RENDER_SCALE.toFloat(), RENDER_SCALE.toFloat()) }
    private val logoBitmap: Bitmap? = runCatching {
        BitmapFactory.decodeResource(context.resources, R.drawable.logo_mark)
    }.getOrNull()

    var hostIp: String = initialHost
        private set
    var resHeight: Int = initialResHeight
        private set
    var isCustomResolution: Boolean = initialIsCustomRes
        private set
    var customResHeight: Int = alignCustomRes(initialCustomResHeight)
        private set
    private var eyeAspect: Float = 1.0f
    private var customResModalOpen: Boolean = false
    private var customResDraftHeight: Int = alignCustomRes(initialCustomResHeight)

    private var autoResHeight: Int = 0
    private var autoRefreshHz: Int = 0
    private var supportedRefreshRates: List<Int> = emptyList()
    private var liveEyeHeightM: Float = 0f
    private var lastLiveEyeHeightUpdateMs: Long = 0L

    fun setEyeAspect(aspect: Float) {
        if (aspect.isFinite() && aspect in 0.5f..2.5f && kotlin.math.abs(aspect - eyeAspect) > 0.01f) {
            eyeAspect = aspect
            dirty = true
        }
    }

    fun setAutoResHeight(height: Int) {
        if (height > 0 && height != autoResHeight) {
            autoResHeight = height
            dirty = true
        }
    }

    fun setAutoRefreshHz(hz: Int) {
        if (hz in 50..240 && hz != autoRefreshHz) {
            autoRefreshHz = hz
            dirty = true
        }
    }

    fun setSupportedRefreshRates(rates: IntArray) {
        val clean = rates.filter { it in 50..240 }.distinct().sorted()
        if (clean.isEmpty() || clean == supportedRefreshRates) return
        supportedRefreshRates = clean
        if (refreshHz > 0 && refreshHz !in clean) {
            refreshHz = 0
            onOptionChanged(resHeight, refreshHz, floorCm)
        }
        dirty = true
    }

    fun setLiveEyeHeight(meters: Float) {
        if (!meters.isFinite() || meters !in 0.05f..4.0f) return
        val nowMs = SystemClock.elapsedRealtime()
        val firstSample = liveEyeHeightM <= 0.05f
        if (!firstSample) {
            if (kotlin.math.abs(meters - liveEyeHeightM) < 0.02f) return
            if (nowMs - lastLiveEyeHeightUpdateMs < 250L) return
        }
        liveEyeHeightM = meters
        lastLiveEyeHeightUpdateMs = nowMs
        dirty = true
    }

    private fun effectiveMaxResHeight(): Int {
        val asp = eyeAspect.toDouble().coerceIn(0.5, 2.5)
        val maxH = MAX_EYE_WIDTH_AT_150 / asp
        // Floor to a multiple of 32 so customResDraftHeight never exceeds the visible cap.
        val floored = (kotlin.math.floor(maxH / 32.0).toInt() * 32)
        return floored.coerceIn(CUSTOM_RES_MIN, CUSTOM_RES_MAX)
    }

    private fun clampCustomDraft(height: Int): Int {
        val aligned = alignCustomRes(height)
        return aligned.coerceIn(CUSTOM_RES_MIN, effectiveMaxResHeight())
    }

    private fun computeEyeDimensions(targetHeight: Int): Pair<Int, Int> {
        if (targetHeight <= 0) return 0 to 0
        val asp = eyeAspect.toDouble().coerceIn(0.5, 2.5)
        var h = targetHeight.toDouble()
        var w = h * asp
        // Mirror driver's safe SteamVR 150% ceiling (kMaxBaseEyeWidth 5440 * sqrt(1.5) ≈ 6656 px)
        val maxW = MAX_EYE_WIDTH_AT_150
        if (w > maxW) {
            val s = maxW / w
            w = maxW
            h *= s
        }
        val iw = ((kotlin.math.round(w).toInt() + 1) and 1.inv())
        val ih = ((kotlin.math.round(h).toInt() + 1) and 1.inv())
        return iw to ih
    }

    private fun formatPresetMpLabel(targetHeight: Int): String {
        val (w, h) = computeEyeDimensions(targetHeight)
        val mp = kotlin.math.round((w.toDouble() * h.toDouble()) / 1_000_000.0).toInt().coerceAtLeast(1)
        return "$mp MP"
    }

    private fun formatResReadout(squareHeight: Int): String {
        val effective = if (squareHeight > 0) squareHeight else autoResHeight
        if (effective <= 0) return "Auto (150%)"
        val (w, h) = computeEyeDimensions(effective)
        val mp = (w.toDouble() * h.toDouble()) / 1_000_000.0
        return if (squareHeight <= 0) {
            String.format(java.util.Locale.US, "Auto · %dx%d/eye (%.1f MP)", w, h, mp)
        } else {
            String.format(java.util.Locale.US, "%dx%d/eye (%.1f MP)", w, h, mp)
        }
    }
    var refreshHz: Int = initialRefreshHz
        private set
    var floorCm: Int = initialFloorCm
        private set

    private val discoveredHosts = LinkedHashMap<String, String>() // ip -> name
    private var usbAvailable: Boolean = false
    private var preferUsb: Boolean = true
    private var statusText: String = "SYSTEM READY // Point controller and pull Trigger to connect"
    private var statusIsError: Boolean = false
    private var versionWarning: String? = null
    private var turnOffAnimation: Boolean = initialTurnOffAnimation
    private var pairingPendingHost: String? = null
    private var editingIp: Boolean = false
    private var ipDraft: String = initialHost
    private var dirty: Boolean = true
    private var hoveredId: String? = null

    private data class HitBox(val id: String, val rect: RectF, val action: () -> Unit)
    private val hitBoxes = ArrayList<HitBox>()

    private val bgPaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val cardPaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val borderPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = 2.5f
    }
    private val btnFillPaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val btnStrokePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeWidth = 2f
    }
    private val textPaint = Paint(Paint.ANTI_ALIAS_FLAG or Paint.SUBPIXEL_TEXT_FLAG)
    private val logoPaint = Paint(Paint.ANTI_ALIAS_FLAG or Paint.FILTER_BITMAP_FLAG)
    private val monoBold = Typeface.create(Typeface.MONOSPACE, Typeface.BOLD)
    private val mono = Typeface.MONOSPACE
    private val sansBold = Typeface.create(Typeface.DEFAULT, Typeface.BOLD)

    fun setStatus(msg: String, isError: Boolean = false) {
        if (statusText == msg && statusIsError == isError) return
        statusText = msg
        statusIsError = isError
        dirty = true
    }

    fun setVersionWarning(msg: String?) {
        val normalized = msg?.trim()?.ifEmpty { null }
        if (versionWarning == normalized) return
        versionWarning = normalized
        dirty = true
    }

    fun setPairingPending(host: String?) {
        if (pairingPendingHost == host) return
        pairingPendingHost = host
        dirty = true
    }

    fun addDiscoveredHost(ip: String, name: String): Boolean {
        val prev = discoveredHosts.put(ip, name)
        if (prev == name) return false
        if (hostIp.isEmpty() || hostIp == VrActivity.DEFAULT_HOST || !discoveredHosts.containsKey(hostIp)) {
            hostIp = ip
            if (!editingIp) ipDraft = ip
        }
        dirty = true
        return true
    }

    fun removeDiscoveredHost(ip: String): Boolean {
        if (discoveredHosts.remove(ip) == null) return false
        dirty = true
        return true
    }

    fun setUsbAvailable(available: Boolean): Boolean {
        if (usbAvailable == available) return false
        usbAvailable = available
        if (available) preferUsb = true
        dirty = true
        return true
    }

    fun updateHover(u: Float, v: Float): Boolean {
        val hit = if (u in 0f..1f && v in 0f..1f) {
            val px = u * WIDTH
            val py = v * HEIGHT
            hitBoxes.lastOrNull { it.rect.contains(px, py) }?.id
        } else {
            null
        }
        if (hit != hoveredId) {
            hoveredId = hit
            dirty = true
            return true
        }
        return false
    }

    fun handleClick(u: Float, v: Float) {
        if (u !in 0f..1f || v !in 0f..1f) return
        val px = u * WIDTH
        val py = v * HEIGHT
        val target = hitBoxes.lastOrNull { it.rect.contains(px, py) } ?: return
        target.action.invoke()
    }

    fun renderIfDirty(): Boolean {
        if (!dirty) return false
        dirty = false
        val pairHost = pairingPendingHost
        if (pairHost != null) {
            drawPairingPending(pairHost)
        } else {
            draw()
        }
        return true
    }

    private fun drawPairingPending(host: String) {
        hitBoxes.clear()
        canvas.drawColor(Color.TRANSPARENT, android.graphics.PorterDuff.Mode.CLEAR)

        val card = RectF(150f, 140f, WIDTH - 150f, HEIGHT - 140f)
        drawChamferPanel(
            card, 28f,
            Color.parseColor("#F20C1628"),
            Color.parseColor("#F5070E1A"),
            Color.parseColor("#FBBF24")
        )

        // Top warning badge
        val badge = RectF(WIDTH * 0.5f - 175f, 188f, WIDTH * 0.5f + 175f, 236f)
        btnFillPaint.color = Color.parseColor("#332206")
        btnStrokePaint.color = Color.parseColor("#FBBF24")
        btnStrokePaint.strokeWidth = 2.5f
        canvas.drawRoundRect(badge, 12f, 12f, btnFillPaint)
        canvas.drawRoundRect(badge, 12f, 12f, btnStrokePaint)
        textPaint.textAlign = Paint.Align.CENTER
        textPaint.typeface = monoBold
        textPaint.textSize = 22f
        textPaint.color = Color.parseColor("#FDE68A")
        canvas.drawText("PAIRING REQUIRED", badge.centerX(), 220f, textPaint)

        // Headline
        textPaint.typeface = sansBold
        textPaint.textSize = 44f
        textPaint.color = Color.parseColor("#F8FAFC")
        canvas.drawText("Accept Pairing on Your PC", WIDTH * 0.5f, 326f, textPaint)

        // Instructions
        textPaint.typeface = mono
        textPaint.textSize = 24f
        textPaint.color = Color.parseColor("#BAE6FD")
        canvas.drawText("Your PC streamer is waiting for you to approve this headset.", WIDTH * 0.5f, 396f, textPaint)
        canvas.drawText("Look at your PC screen and click Accept in PyrolinkVR Streamer.", WIDTH * 0.5f, 438f, textPaint)

        if (host.isNotBlank()) {
            textPaint.typeface = monoBold
            textPaint.textSize = 22f
            textPaint.color = Color.parseColor("#67E8F9")
            canvas.drawText("PC HOST // $host", WIDTH * 0.5f, 502f, textPaint)
        }

        // Bottom waiting pill
        val pill = RectF(WIDTH * 0.5f - 230f, 554f, WIDTH * 0.5f + 230f, 610f)
        btnFillPaint.color = Color.parseColor("#0A2133")
        btnStrokePaint.color = Color.parseColor("#00E5FF")
        btnStrokePaint.strokeWidth = 2f
        canvas.drawRoundRect(pill, 28f, 28f, btnFillPaint)
        canvas.drawRoundRect(pill, 28f, 28f, btnStrokePaint)
        textPaint.typeface = monoBold
        textPaint.textSize = 21f
        textPaint.color = Color.parseColor("#22D3EE")
        canvas.drawText("● WAITING FOR PC APPROVAL...", pill.centerX(), 589f, textPaint)
    }

    private fun drawChamferPanel(r: RectF, cut: Float, topCol: Int, botCol: Int, borderCol: Int) {
        val path = Path().apply {
            moveTo(r.left + cut, r.top)
            lineTo(r.right, r.top)
            lineTo(r.right, r.bottom - cut)
            lineTo(r.right - cut, r.bottom)
            lineTo(r.left, r.bottom)
            lineTo(r.left, r.top + cut)
            close()
        }
        bgPaint.shader = LinearGradient(r.left, r.top, r.left, r.bottom, topCol, botCol, Shader.TileMode.CLAMP)
        canvas.drawPath(path, bgPaint)
        bgPaint.shader = null
        borderPaint.color = borderCol
        canvas.drawPath(path, borderPaint)
    }

    private fun drawButton(
        id: String,
        r: RectF,
        label: String,
        subLabel: String? = null,
        selected: Boolean = false,
        accentHex: String = "#00E5FF",
        textSize: Float = 20f,
        enabled: Boolean = true,
        onClick: () -> Unit
    ) {
        if (enabled) {
            hitBoxes.add(HitBox(id, RectF(r), onClick))
        }
        val hovered = enabled && (hoveredId == id)
        val fill = when {
            !enabled -> Color.parseColor("#060E18")
            hovered && selected -> Color.parseColor("#185474")
            hovered -> Color.parseColor("#123952")
            selected -> Color.parseColor("#0E3A54")
            else -> Color.parseColor("#0A1626")
        }
        val stroke = when {
            !enabled -> Color.parseColor("#1E293B")
            hovered -> Color.parseColor("#67E8F9")
            selected -> Color.parseColor(accentHex)
            else -> Color.parseColor("#1D4769")
        }
        btnFillPaint.color = fill
        btnStrokePaint.color = stroke
        btnStrokePaint.strokeWidth = if (hovered || selected) 3f else 2f
        canvas.drawRoundRect(r, 12f, 12f, btnFillPaint)
        canvas.drawRoundRect(r, 12f, 12f, btnStrokePaint)

        textPaint.typeface = monoBold
        textPaint.textAlign = Paint.Align.CENTER
        textPaint.color = when {
            !enabled -> Color.parseColor("#475569")
            hovered || selected -> Color.parseColor("#F0FDFF")
            else -> Color.parseColor("#B8CFE4")
        }
        if (subLabel == null) {
            textPaint.textSize = textSize
            val fm = textPaint.fontMetrics
            val ty = r.centerY() - (fm.ascent + fm.descent) * 0.5f
            canvas.drawText(label, r.centerX(), ty, textPaint)
        } else {
            val compact = r.height() < 56f
            textPaint.textSize = textSize
            canvas.drawText(label, r.centerX(), r.centerY() - (if (compact) 2f else 3f), textPaint)
            textPaint.typeface = mono
            textPaint.textSize = (textSize - 4f).coerceAtLeast(10f)
            textPaint.color = if (!enabled) Color.parseColor("#334155") else Color.parseColor("#7EA8C8")
            canvas.drawText(subLabel, r.centerX(), r.centerY() + (if (compact) 13f else 19f), textPaint)
        }
    }

    private fun draw() {
        hitBoxes.clear()
        canvas.drawColor(Color.TRANSPARENT, android.graphics.PorterDuff.Mode.CLEAR)

        // Main outer chamfered frame
        val outer = RectF(6f, 6f, WIDTH - 6f, HEIGHT - 6f)
        drawChamferPanel(
            outer, 24f,
            Color.parseColor("#F2070D19"),
            Color.parseColor("#F5050811"),
            Color.parseColor("#00E5FF")
        )

        // Corner accent brackets
        borderPaint.color = Color.parseColor("#D946EF")
        borderPaint.strokeWidth = 3.5f
        canvas.drawLine(30f, 8f, 88f, 8f, borderPaint)
        canvas.drawLine(WIDTH - 88f, HEIGHT - 8f, WIDTH - 30f, HEIGHT - 8f, borderPaint)

        // Header bar
        val hdr = RectF(26f, 22f, WIDTH - 26f, 114f)
        drawChamferPanel(
            hdr, 14f,
            Color.parseColor("#E60D1A2E"),
            Color.parseColor("#EB091221"),
            Color.parseColor("#1D4E73")
        )

        logoBitmap?.let {
            val dst = RectF(42f, 34f, 110f, 102f)
            val corner = 14f
            val clipPath = Path().apply { addRoundRect(dst, corner, corner, Path.Direction.CW) }
            canvas.save()
            canvas.clipPath(clipPath)
            canvas.drawBitmap(it, null, dst, logoPaint)
            canvas.restore()

            borderPaint.shader = LinearGradient(
                dst.left, dst.top, dst.right, dst.bottom,
                Color.parseColor("#00E5FF"),
                Color.parseColor("#D946EF"),
                Shader.TileMode.CLAMP
            )
            borderPaint.strokeWidth = 2.5f
            canvas.drawRoundRect(dst, corner, corner, borderPaint)
            borderPaint.shader = null
        }

        textPaint.textAlign = Paint.Align.LEFT
        textPaint.typeface = sansBold
        textPaint.textSize = 34f
        textPaint.color = Color.parseColor("#F0F6FA")
        canvas.drawText("PYROLINKVR", 126f, 64f, textPaint)

        // LINK vXX badge
        val badgeRect = RectF(346f, 36f, 470f, 70f)
        btnFillPaint.color = Color.parseColor("#0B2A3E")
        btnStrokePaint.color = Color.parseColor("#00E5FF")
        btnStrokePaint.strokeWidth = 2f
        canvas.drawRoundRect(badgeRect, 8f, 8f, btnFillPaint)
        canvas.drawRoundRect(badgeRect, 8f, 8f, btnStrokePaint)
        textPaint.typeface = monoBold
        textPaint.textSize = 18f
        textPaint.textAlign = Paint.Align.CENTER
        textPaint.color = Color.parseColor("#22D3EE")
        canvas.drawText("LINK v$version", badgeRect.centerX(), 59f, textPaint)

        textPaint.textAlign = Paint.Align.LEFT
        textPaint.typeface = mono
        textPaint.textSize = 17f
        textPaint.color = Color.parseColor("#7EA2C0")
        canvas.drawText("${Build.MODEL}  //  IN-VR LAUNCHER", 126f, 94f, textPaint)

        // LAN Discovery pill
        val lanOnline = discoveredHosts.isNotEmpty()
        val lanRect = RectF(690f, 42f, 926f, 92f)
        btnFillPaint.color = if (lanOnline) Color.parseColor("#092233") else Color.parseColor("#141926")
        btnStrokePaint.color = if (lanOnline) Color.parseColor("#00E5FF") else Color.parseColor("#334155")
        canvas.drawRoundRect(lanRect, 24f, 24f, btnFillPaint)
        canvas.drawRoundRect(lanRect, 24f, 24f, btnStrokePaint)
        textPaint.textAlign = Paint.Align.CENTER
        textPaint.typeface = monoBold
        textPaint.textSize = 17f
        textPaint.color = if (lanOnline) Color.parseColor("#22D3EE") else Color.parseColor("#FBBF24")
        val lanTxt = if (lanOnline) "● ${discoveredHosts.size} PC ONLINE" else "● SCANNING LAN"
        canvas.drawText(lanTxt, lanRect.centerX(), 73f, textPaint)

        drawButton("recenter", RectF(942f, 42f, 1094f, 92f), "RECENTER", accentHex = "#00E5FF", textSize = 18f) {
            onRecenter()
        }
        drawButton("exit", RectF(1108f, 42f, 1236f, 92f), "EXIT", accentHex = "#FB7185", textSize = 18f) {
            onExit()
        }

        // Status banner (amber non-blocking version mismatch warning takes precedence over idle ready text)
        val statusRect = RectF(26f, 126f, WIDTH - 26f, 170f)
        val activeWarning = versionWarning
        val showWarning = !statusIsError && !activeWarning.isNullOrBlank()
        btnFillPaint.color = when {
            statusIsError -> Color.parseColor("#2A0E1C")
            showWarning -> Color.parseColor("#2A1B05")
            else -> Color.parseColor("#081524")
        }
        btnStrokePaint.color = when {
            statusIsError -> Color.parseColor("#FB7185")
            showWarning -> Color.parseColor("#F59E0B")
            else -> Color.parseColor("#163954")
        }
        btnStrokePaint.strokeWidth = 2f
        canvas.drawRoundRect(statusRect, 10f, 10f, btnFillPaint)
        canvas.drawRoundRect(statusRect, 10f, 10f, btnStrokePaint)
        textPaint.textAlign = Paint.Align.LEFT
        textPaint.typeface = if (showWarning) monoBold else mono
        textPaint.textSize = 18f
        textPaint.color = when {
            statusIsError -> Color.parseColor("#FDA4AF")
            showWarning -> Color.parseColor("#FDE68A")
            else -> Color.parseColor("#67E8F9")
        }
        val bannerText = if (showWarning) "⚠ $activeWarning" else statusText
        val clippedStatus = if (bannerText.length > 94) bannerText.take(91) + "..." else bannerText
        canvas.drawText(clippedStatus, 44f, 155f, textPaint)

        // Left Card: PC Streamer Host
        val hostCard = RectF(26f, 184f, 594f, 704f)
        drawChamferPanel(
            hostCard, 16f,
            Color.parseColor("#E60D1729"),
            Color.parseColor("#EB09101C"),
            Color.parseColor("#00E5FF")
        )
        textPaint.textAlign = Paint.Align.LEFT
        textPaint.typeface = monoBold
        textPaint.textSize = 19f
        textPaint.color = Color.parseColor("#22D3EE")
        canvas.drawText("// PC STREAMER HOST", 48f, 222f, textPaint)

        var rowY = 242f
        if (!usbAvailable && discoveredHosts.isEmpty()) {
            val emptyBox = RectF(46f, rowY, 574f, rowY + 130f)
            btnFillPaint.color = Color.parseColor("#07101D")
            btnStrokePaint.color = Color.parseColor("#16324B")
            canvas.drawRoundRect(emptyBox, 12f, 12f, btnFillPaint)
            canvas.drawRoundRect(emptyBox, 12f, 12f, btnStrokePaint)
            textPaint.textAlign = Paint.Align.CENTER
            textPaint.typeface = mono
            textPaint.textSize = 18f
            textPaint.color = Color.parseColor("#7EA2C0")
            canvas.drawText("Waiting for PC Streamer broadcast...", emptyBox.centerX(), rowY + 55f, textPaint)
            textPaint.textSize = 16f
            textPaint.color = Color.parseColor("#4F708F")
            canvas.drawText("Or connect via Direct USB / Manual IP below", emptyBox.centerX(), rowY + 88f, textPaint)
        } else {
            var idx = 0
            if (usbAvailable) {
                val r = RectF(46f, rowY, 574f, rowY + 78f)
                drawButton(
                    "host_usb", r,
                    "▶  PC Connected via USB",
                    "DIRECT USB 3 // ZERO JITTER (127.0.0.1)",
                    selected = true,
                    accentHex = "#10B981",
                    textSize = 21f
                ) {
                    onConnect("127.0.0.1", resHeight, refreshHz, floorCm)
                }
                rowY += 90f
                idx++
            }
            for ((hip, hname) in discoveredHosts) {
                if (idx >= 3) break
                val r = RectF(46f, rowY, 574f, rowY + 78f)
                drawButton(
                    "host_$idx", r,
                    "▶  $hname  ($hip)",
                    "PULL TRIGGER TO JACK IN",
                    selected = (hostIp == hip),
                    accentHex = "#00E5FF",
                    textSize = 21f
                ) {
                    hostIp = hip
                    ipDraft = hip
                    onConnect(hip, resHeight, refreshHz, floorCm)
                }
                rowY += 90f
                idx++
            }
        }

        // Manual IP controls at bottom of Host Card
        textPaint.textAlign = Paint.Align.LEFT
        textPaint.typeface = mono
        textPaint.textSize = 17f
        textPaint.color = Color.parseColor("#7EA2C0")
        canvas.drawText("Saved / Manual IP", 48f, 540f, textPaint)

        val ipBox = RectF(46f, 554f, 412f, 614f)
        btnFillPaint.color = Color.parseColor("#050A12")
        btnStrokePaint.color = Color.parseColor("#1A496B")
        canvas.drawRoundRect(ipBox, 10f, 10f, btnFillPaint)
        canvas.drawRoundRect(ipBox, 10f, 10f, btnStrokePaint)
        textPaint.typeface = monoBold
        textPaint.textSize = 23f
        textPaint.color = Color.parseColor("#F0F6FA")
        canvas.drawText(hostIp.ifEmpty { "0.0.0.0" }, 64f, 592f, textPaint)

        drawButton("edit_ip", RectF(424f, 554f, 574f, 614f), "EDIT IP", accentHex = "#D946EF", textSize = 19f) {
            ipDraft = hostIp
            editingIp = true
            dirty = true
        }

        val manualLabel = if (hostIp.isNotBlank()) "▶  CONNECT $hostIp" else "▶  CONNECT WI-FI"
        drawButton(
            "connect_manual",
            RectF(46f, 628f, 386f, 688f),
            manualLabel,
            selected = !usbAvailable,
            accentHex = "#00E5FF",
            textSize = 19f
        ) {
            if (hostIp.isNotBlank()) {
                onConnect(hostIp, resHeight, refreshHz, floorCm)
            } else {
                setStatus("Enter a valid streamer IP first.", isError = true)
            }
        }

        drawButton(
            "connect_usb",
            RectF(398f, 628f, 574f, 688f),
            if (usbAvailable) "⚡ DIRECT USB" else "DIRECT USB",
            selected = usbAvailable,
            accentHex = if (usbAvailable) "#10B981" else "#64748B",
            textSize = 18f
        ) {
            if (usbAvailable) {
                onConnect("127.0.0.1", resHeight, refreshHz, floorCm)
            } else {
                setStatus("Plug in USB 3 cable & enable USB debugging", isError = true)
            }
        }

        // Right Card: SteamVR Launch Options
        val optsCard = RectF(612f, 184f, WIDTH - 26f, 704f)
        drawChamferPanel(
            optsCard, 16f,
            Color.parseColor("#E60D1729"),
            Color.parseColor("#EB09101C"),
            Color.parseColor("#D946EF")
        )
        textPaint.textAlign = Paint.Align.LEFT
        textPaint.typeface = monoBold
        textPaint.textSize = 19f
        textPaint.color = Color.parseColor("#E879F9")
        canvas.drawText("// STEAMVR LAUNCH OPTIONS", 634f, 222f, textPaint)

        // 1) Render Resolution (Pure Megapixels + live exact WxH readout)
        textPaint.textAlign = Paint.Align.LEFT
        textPaint.typeface = mono
        textPaint.textSize = 17f
        textPaint.color = Color.parseColor("#D4E4F4")
        val activeReadout = formatResReadout(resHeight)
        canvas.drawText("Render Resolution · $activeReadout", 634f, 258f, textPaint)

        // Right-aligned CUSTOM pill on the header row (opens centered modal)
        drawButton(
            "res_custom_open",
            RectF(1126f, 234f, 1232f, 266f),
            "CUSTOM",
            null,
            selected = isCustomResolution,
            accentHex = "#00E5FF",
            textSize = 14f
        ) {
            customResDraftHeight = clampCustomDraft(
                if (isCustomResolution) customResHeight
                else if (resHeight > 0) resHeight
                else if (autoResHeight > 0) autoResHeight
                else CUSTOM_RES_DEFAULT
            )
            customResModalOpen = true
            dirty = true
        }

        // 5 symmetrical buttons matching the Refresh Rate & Floor rows below
        val resChoices = listOf(
            0 to ("Auto" to null),
            2160 to (formatPresetMpLabel(2160) to null),
            2880 to (formatPresetMpLabel(2880) to null),
            3600 to (formatPresetMpLabel(3600) to null),
            5024 to (formatPresetMpLabel(5024) to null)
        )
        val activeResSelection = if (isCustomResolution) Int.MIN_VALUE else resHeight
        drawOptionRow("res", 634f, 276f, 598f, 80f, resChoices, activeResSelection) { chosen ->
            isCustomResolution = false
            resHeight = chosen
            onCustomResChanged(false, customResHeight)
            onOptionChanged(resHeight, refreshHz, floorCm)
            dirty = true
        }

        // 2) Refresh Rate
        textPaint.textAlign = Paint.Align.LEFT
        textPaint.typeface = mono
        textPaint.textSize = 18f
        textPaint.color = Color.parseColor("#D4E4F4")
        canvas.drawText("Refresh Rate Target", 634f, 404f, textPaint)
        val autoHzSub = if (autoRefreshHz in 50..240) "$autoRefreshHz Hz" else null
        val rateList = if (supportedRefreshRates.isNotEmpty()) supportedRefreshRates else listOf(72, 80, 90, 120)
        val hzChoices = buildList<Pair<Int, Pair<String, String?>>> {
            add(0 to ("Auto" to autoHzSub))
            for (hz in rateList) {
                add(hz to ("$hz Hz" to null))
            }
        }
        if (hzChoices.size <= 5) {
            drawOptionRow("hz", 634f, 420f, 598f, 76f, hzChoices, refreshHz) { chosen ->
                refreshHz = chosen
                onOptionChanged(resHeight, refreshHz, floorCm)
                dirty = true
            }
        } else {
            drawOptionGrid("hz", 634f, 414f, 598f, 94f, hzChoices, refreshHz) { chosen ->
                refreshHz = chosen
                onOptionChanged(resHeight, refreshHz, floorCm)
                dirty = true
            }
        }

        // 3) Floor / Eye Height
        textPaint.textAlign = Paint.Align.LEFT
        textPaint.typeface = mono
        textPaint.textSize = 18f
        textPaint.color = Color.parseColor("#D4E4F4")
        canvas.drawText("Floor / Eye Height Calibration", 634f, 542f, textPaint)
        val autoFloorSub = if (liveEyeHeightM > 0.05f) {
            String.format(java.util.Locale.US, "%.2fm", liveEyeHeightM)
        } else {
            null
        }
        val floorChoices = listOf(
            0 to ("Auto" to autoFloorSub),
            165 to ("Stand" to "1.65m"),
            175 to ("Tall" to "1.75m"),
            120 to ("Seated" to "1.20m"),
            -1 to ("Headset" to "Raw")
        )
        drawOptionRow("floor", 634f, 558f, 598f, 84f, floorChoices, floorCm) { chosen ->
            floorCm = chosen
            onOptionChanged(resHeight, refreshHz, floorCm)
            dirty = true
        }

        // Footer bar
        drawButton("export_log", RectF(26f, 720f, 206f, 774f), "EXPORT LOG", accentHex = "#D946EF", textSize = 18f) {
            onExportLog()
        }
        val useUsbForSpeedTest = usbAvailable && (preferUsb || hostIp.isBlank())
        drawButton(
            "speed_test",
            RectF(220f, 720f, 400f, 774f),
            if (useUsbForSpeedTest) "USB SPEED TEST" else "SPEED TEST",
            accentHex = if (useUsbForSpeedTest) "#10B981" else "#00E5FF",
            textSize = if (useUsbForSpeedTest) 16f else 18f
        ) {
            onSpeedTest(if (useUsbForSpeedTest) "127.0.0.1" else hostIp.trim())
        }
        drawButton(
            "turn_off_animation",
            RectF(414f, 720f, 654f, 774f),
            if (turnOffAnimation) "ANIMATION: OFF" else "ANIMATION: ON",
            selected = turnOffAnimation,
            accentHex = "#D946EF",
            textSize = 18f
        ) {
            turnOffAnimation = !turnOffAnimation
            onTurnOffAnimationChanged(turnOffAnimation)
            dirty = true
        }
        textPaint.textAlign = Paint.Align.RIGHT
        textPaint.typeface = mono
        textPaint.textSize = 16f
        textPaint.color = Color.parseColor("#7EA2C0")
        canvas.drawText("Trigger / A: Select  |  B / Y / Stick: Recenter", WIDTH - 28f, 753f, textPaint)

        // Optional in-VR IP Keypad modal overlay
        if (editingIp) {
            drawIpKeypadModal()
        } else if (customResModalOpen) {
            drawCustomResModal()
        }
    }

    private fun drawOptionRow(
        prefix: String,
        left: Float,
        top: Float,
        totalWidth: Float,
        height: Float,
        items: List<Pair<Int, Pair<String, String?>>>,
        current: Int,
        textSize: Float = 19f,
        onSelect: (Int) -> Unit
    ) {
        if (items.isEmpty()) return
        val gap = 10f
        val btnW = (totalWidth - gap * (items.size - 1)) / items.size
        items.forEachIndexed { idx, (valInt, labels) ->
            val x0 = left + idx * (btnW + gap)
            drawButton(
                "${prefix}_$valInt",
                RectF(x0, top, x0 + btnW, top + height),
                labels.first,
                labels.second,
                selected = (current == valInt),
                accentHex = "#00E5FF",
                textSize = textSize
            ) {
                onSelect(valInt)
            }
        }
    }

    private fun drawOptionGrid(
        prefix: String,
        left: Float,
        top: Float,
        totalWidth: Float,
        totalHeight: Float,
        items: List<Pair<Int, Pair<String, String?>>>,
        current: Int,
        onSelect: (Int) -> Unit
    ) {
        if (items.isEmpty()) return
        val firstRowCount = (items.size + 1) / 2
        val rowGap = 8f
        val rowH = (totalHeight - rowGap) / 2f
        drawOptionRow(prefix, left, top, totalWidth, rowH, items.subList(0, firstRowCount), current, textSize = 15f, onSelect = onSelect)
        drawOptionRow(prefix, left, top + rowH + rowGap, totalWidth, rowH, items.subList(firstRowCount, items.size), current, textSize = 15f, onSelect = onSelect)
    }

    private fun drawIpKeypadModal() {
        btnFillPaint.color = Color.parseColor("#CC020611")
        canvas.drawRect(0f, 0f, WIDTH.toFloat(), HEIGHT.toFloat(), btnFillPaint)
        hitBoxes.clear() // modal captures all pointer interaction

        val modal = RectF(340f, 110f, 940f, 690f)
        drawChamferPanel(
            modal, 20f,
            Color.parseColor("#F50D1729"),
            Color.parseColor("#FA070C17"),
            Color.parseColor("#00E5FF")
        )

        textPaint.textAlign = Paint.Align.LEFT
        textPaint.typeface = monoBold
        textPaint.textSize = 22f
        textPaint.color = Color.parseColor("#22D3EE")
        canvas.drawText("// EDIT STREAMER IP", 374f, 158f, textPaint)

        val field = RectF(374f, 180f, 906f, 244f)
        btnFillPaint.color = Color.parseColor("#050A12")
        btnStrokePaint.color = Color.parseColor("#00E5FF")
        canvas.drawRoundRect(field, 10f, 10f, btnFillPaint)
        canvas.drawRoundRect(field, 10f, 10f, btnStrokePaint)
        textPaint.typeface = monoBold
        textPaint.textSize = 30f
        textPaint.color = Color.parseColor("#F8FAFC")
        canvas.drawText(if (ipDraft.isEmpty()) "_" else ipDraft, 396f, 223f, textPaint)

        val keys = listOf(
            listOf("1", "2", "3"),
            listOf("4", "5", "6"),
            listOf("7", "8", "9"),
            listOf(".", "0", "⌫")
        )
        val kx0 = 374f
        val ky0 = 266f
        val kw = 166f
        val kh = 72f
        val kg = 16f
        keys.forEachIndexed { r, row ->
            row.forEachIndexed { c, k ->
                val x = kx0 + c * (kw + kg)
                val y = ky0 + r * (kh + 12f)
                drawButton("kp_$k", RectF(x, y, x + kw, y + kh), k, textSize = 26f) {
                    when (k) {
                        "⌫" -> if (ipDraft.isNotEmpty()) ipDraft = ipDraft.dropLast(1)
                        else -> if (ipDraft.length < 32) ipDraft += k
                    }
                    dirty = true
                }
            }
        }

        drawButton("kp_clear", RectF(374f, 608f, 526f, 666f), "CLEAR", accentHex = "#FB7185", textSize = 19f) {
            ipDraft = ""
            dirty = true
        }
        drawButton("kp_cancel", RectF(542f, 608f, 704f, 666f), "CANCEL", accentHex = "#64748B", textSize = 19f) {
            editingIp = false
            dirty = true
        }
        drawButton("kp_ok", RectF(720f, 608f, 906f, 666f), "SAVE IP", selected = true, accentHex = "#00E5FF", textSize = 20f) {
            val cleaned = ipDraft.trim()
            if (cleaned.isNotEmpty()) {
                hostIp = cleaned
            }
            editingIp = false
            dirty = true
        }
    }

    private fun drawCustomResModal() {
        btnFillPaint.color = Color.parseColor("#CC020611")
        canvas.drawRect(0f, 0f, WIDTH.toFloat(), HEIGHT.toFloat(), btnFillPaint)
        hitBoxes.clear() // modal captures all pointer interaction

        val modal = RectF(310f, 190f, 970f, 610f)
        drawChamferPanel(
            modal, 20f,
            Color.parseColor("#F50D1729"),
            Color.parseColor("#FA070C17"),
            Color.parseColor("#00E5FF")
        )

        textPaint.textAlign = Paint.Align.LEFT
        textPaint.typeface = monoBold
        textPaint.textSize = 22f
        textPaint.color = Color.parseColor("#22D3EE")
        canvas.drawText("// CUSTOM RENDER RESOLUTION", 344f, 238f, textPaint)

        val (w, h) = computeEyeDimensions(customResDraftHeight)
        val mp = (w.toDouble() * h.toDouble()) / 1_000_000.0
        textPaint.textAlign = Paint.Align.CENTER
        textPaint.typeface = monoBold
        textPaint.textSize = 32f
        textPaint.color = Color.parseColor("#22D3EE")
        canvas.drawText("$w × $h / eye", 640f, 308f, textPaint)
        textPaint.typeface = mono
        textPaint.textSize = 18f
        textPaint.color = Color.parseColor("#94A3B8")
        canvas.drawText(String.format(java.util.Locale.US, "%.1f MP per eye", mp), 640f, 342f, textPaint)
        if (mp > 25.5) {
            textPaint.textSize = 14f
            textPaint.color = Color.parseColor("#F59E0B")
            canvas.drawText("High VRAM · Some games may struggle or fail to launch", 640f, 366f, textPaint)
        }

        val deltas = listOf(-320, -64, 64, 320)
        val bx0 = 344f
        val bw = 136f
        val bg = 16f
        val atMin = customResDraftHeight <= CUSTOM_RES_MIN
        val atMax = customResDraftHeight >= effectiveMaxResHeight()
        deltas.forEachIndexed { idx, delta ->
            val x = bx0 + idx * (bw + bg)
            val label = if (delta > 0) "+$delta" else "$delta"
            val dimmed = (delta < 0 && atMin) || (delta > 0 && atMax)
            drawButton("cr_$delta", RectF(x, 386f, x + bw, 450f), label, accentHex = "#00E5FF", textSize = 22f, enabled = !dimmed) {
                customResDraftHeight = clampCustomDraft(customResDraftHeight + delta)
                dirty = true
            }
        }

        drawButton("cr_reset", RectF(344f, 514f, 506f, 572f), "RESET", accentHex = "#FB7185", textSize = 19f) {
            customResDraftHeight = clampCustomDraft(CUSTOM_RES_DEFAULT)
            dirty = true
        }
        drawButton("cr_cancel", RectF(526f, 514f, 706f, 572f), "CANCEL", accentHex = "#64748B", textSize = 19f) {
            customResModalOpen = false
            dirty = true
        }
        drawButton("cr_apply", RectF(726f, 514f, 936f, 572f), "APPLY", selected = true, accentHex = "#00E5FF", textSize = 20f) {
            isCustomResolution = true
            customResHeight = clampCustomDraft(customResDraftHeight)
            resHeight = customResHeight
            onCustomResChanged(true, customResHeight)
            onOptionChanged(resHeight, refreshHz, floorCm)
            customResModalOpen = false
            dirty = true
        }
    }
}
