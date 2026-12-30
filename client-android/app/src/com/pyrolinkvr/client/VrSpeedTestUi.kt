package com.pyrolinkvr.client

import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.PorterDuff
import android.graphics.RectF
import android.graphics.Shader
import android.graphics.Typeface
import kotlin.math.roundToInt

/**
 * Renders an open, centered HUD overlay (transparent background) so the live network download
 * Mbps speedometer sits right in the middle of the full 3D Cyber Vortex.
 */
class VrSpeedTestUi(
    private var hostIp: String,
    private val onRunAgain: (host: String) -> Unit,
    private val onBack: () -> Unit
) {
    companion object {
        const val WIDTH = 1280
        const val HEIGHT = 800
        const val RENDER_SCALE = 2
        const val BITMAP_WIDTH = WIDTH * RENDER_SCALE
        const val BITMAP_HEIGHT = HEIGHT * RENDER_SCALE
    }

    val bitmap: Bitmap = Bitmap.createBitmap(BITMAP_WIDTH, BITMAP_HEIGHT, Bitmap.Config.ARGB_8888)
    private val canvas = Canvas(bitmap).apply { scale(RENDER_SCALE.toFloat(), RENDER_SCALE.toFloat()) }

    private var running = false
    private var completed = false
    private var progress = 0f
    private var currentMbps = 0f
    private var peakCleanMbps = 0f
    private var avgMbps = 0f
    private var offeredMbps = 0f
    private var lossPct = 0f
    private var jitterMs = 0f
    private var errorText = ""
    private var hoveredId: String? = null
    private var dirty = true

    private data class HitBox(val id: String, val rect: RectF, val action: () -> Unit)
    private val hitBoxes = ArrayList<HitBox>()

    private val fillPaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val strokePaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.STROKE }
    private val arcPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeCap = Paint.Cap.ROUND
    }
    private val textPaint = Paint(Paint.ANTI_ALIAS_FLAG or Paint.SUBPIXEL_TEXT_FLAG)
    private val mono = Typeface.MONOSPACE
    private val monoBold = Typeface.create(Typeface.MONOSPACE, Typeface.BOLD)

    fun setHost(host: String) {
        if (hostIp != host) {
            hostIp = host
            dirty = true
        }
    }

    fun markDirty() {
        dirty = true
    }

    fun updateStats(arr: FloatArray, error: String) {
        if (arr.size < 10) return
        val newRunning = arr[1] > 0.5f
        val newCompleted = arr[2] > 0.5f
        val newProgress = arr[3].coerceIn(0f, 1f)
        val newCurrent = arr[4].coerceAtLeast(0f)
        val newPeak = arr[5].coerceAtLeast(0f)
        val newAvg = arr[6].coerceAtLeast(0f)
        val newOffered = arr[7].coerceAtLeast(0f)
        val newLoss = arr[8].coerceAtLeast(0f)
        val newJitter = arr[9].coerceAtLeast(0f)

        val changed =
            running != newRunning ||
            completed != newCompleted ||
            errorText != error ||
            kotlin.math.abs(progress - newProgress) >= 0.01f ||
            currentMbps.roundToInt() != newCurrent.roundToInt() ||
            peakCleanMbps.roundToInt() != newPeak.roundToInt() ||
            avgMbps.roundToInt() != newAvg.roundToInt() ||
            offeredMbps.roundToInt() != newOffered.roundToInt() ||
            (lossPct * 10f).roundToInt() != (newLoss * 10f).roundToInt() ||
            (jitterMs * 10f).roundToInt() != (newJitter * 10f).roundToInt()

        if (!changed) return

        running = newRunning
        completed = newCompleted
        progress = newProgress
        currentMbps = newCurrent
        peakCleanMbps = newPeak
        avgMbps = newAvg
        offeredMbps = newOffered
        lossPct = newLoss
        jitterMs = newJitter
        errorText = error
        dirty = true
    }

    fun updateHover(u: Float, v: Float) {
        val next = hitTest(u, v)?.id
        if (next != hoveredId) {
            hoveredId = next
            dirty = true
        }
    }

    fun handleClick(u: Float, v: Float) {
        hitTest(u, v)?.action?.invoke()
    }

    fun renderIfDirty(): Boolean {
        if (!dirty) return false
        dirty = false
        draw()
        return true
    }

    private fun hitTest(u: Float, v: Float): HitBox? {
        if (u < 0f || u > 1f || v < 0f || v > 1f) return null
        val x = u * WIDTH
        val y = v * HEIGHT
        return hitBoxes.lastOrNull { it.rect.contains(x, y) }
    }

    private fun draw() {
        hitBoxes.clear()
        // Keep everything outside the centered gauge 100% transparent so the swirling Cyber Vortex fills FOV.
        canvas.drawColor(Color.TRANSPARENT, PorterDuff.Mode.CLEAR)

        val cx = WIDTH * 0.5f
        val cy = 344f
        val ringR = 194f

        // Soft translucent dark core inside the vortex center so Mbps stays razor-sharp against plasma swirls.
        fillPaint.shader = null
        fillPaint.color = Color.parseColor("#CC050A17")
        canvas.drawCircle(cx, cy, ringR + 18f, fillPaint)

        // Subtle outer glow border
        strokePaint.shader = null
        strokePaint.strokeWidth = 2.5f
        strokePaint.color = Color.parseColor("#6600E5FF")
        canvas.drawCircle(cx, cy, ringR + 18f, strokePaint)

        // Background track ring
        val arcRect = RectF(cx - ringR, cy - ringR, cx + ringR, cy + ringR)
        arcPaint.shader = null
        arcPaint.strokeWidth = 18f
        arcPaint.color = Color.parseColor("#281D3656")
        canvas.drawArc(arcRect, -90f, 360f, false, arcPaint)

        // Live progress sweep arc
        val sweepDeg = when {
            errorText.isNotEmpty() -> 0f
            completed -> 360f
            running -> (progress * 360f).coerceIn(6f, 360f)
            else -> 0f
        }
        if (sweepDeg > 0f) {
            arcPaint.shader = LinearGradient(
                cx - ringR, cy - ringR, cx + ringR, cy + ringR,
                intArrayOf(
                    Color.parseColor("#00E5FF"),
                    Color.parseColor("#38BDF8"),
                    Color.parseColor("#C026D3")
                ),
                null,
                Shader.TileMode.CLAMP
            )
            arcPaint.strokeWidth = 18f
            canvas.drawArc(arcRect, -90f, sweepDeg, false, arcPaint)
            arcPaint.shader = null
        }

        // Top ring label
        textPaint.textAlign = Paint.Align.CENTER
        textPaint.typeface = monoBold
        textPaint.textSize = 18f
        textPaint.color = when {
            errorText.isNotEmpty() -> Color.parseColor("#FB7185")
            completed -> Color.parseColor("#34D399")
            running -> Color.parseColor("#22D3EE")
            else -> Color.parseColor("#94A3B8")
        }
        val stateLabel = when {
            errorText.isNotEmpty() -> "LINK CHECK FAILED"
            completed -> "TEST COMPLETE"
            running -> "MEASURING DOWNLINK  ${(progress * 100f).roundToInt()}%"
            else -> "LAN DOWNLOAD TEST"
        }
        canvas.drawText(stateLabel, cx, cy - 92f, textPaint)

        // Center live Mbps readout right in the middle of the Vortex
        if (errorText.isNotEmpty()) {
            textPaint.typeface = monoBold
            textPaint.textSize = 36f
            textPaint.color = Color.parseColor("#FDA4AF")
            canvas.drawText("-- Mbps", cx, cy + 4f, textPaint)

            textPaint.typeface = mono
            textPaint.textSize = 16f
            textPaint.color = Color.parseColor("#FECDD3")
            val trimmed = if (errorText.length > 38) errorText.take(35) + "..." else errorText
            canvas.drawText(trimmed, cx, cy + 48f, textPaint)
        } else {
            val headlineValue = when {
                completed && peakCleanMbps > 0f -> peakCleanMbps
                else -> currentMbps
            }
            val mbpsText = if (running && currentMbps < 1f && offeredMbps < 1f) {
                "..."
            } else {
                headlineValue.roundToInt().toString()
            }
            textPaint.typeface = monoBold
            textPaint.textSize = 104f
            textPaint.color = Color.parseColor("#F8FAFC")
            canvas.drawText(mbpsText, cx, cy + 28f, textPaint)

            textPaint.typeface = monoBold
            textPaint.textSize = 28f
            textPaint.color = Color.parseColor("#22D3EE")
            canvas.drawText("Mbps", cx, cy + 68f, textPaint)

            textPaint.typeface = mono
            textPaint.textSize = 16f
            textPaint.color = Color.parseColor("#94A3B8")
            val sub = if (running && offeredMbps > 0f) {
                "LOAD ${offeredMbps.roundToInt()} Mbps // $hostIp"
            } else {
                "PC -> HEADSET // $hostIp"
            }
            canvas.drawText(sub, cx, cy + 106f, textPaint)
        }

        // Translucent metric pill bar beneath the vortex center gauge
        val barRect = RectF(270f, 578f, 1010f, 650f)
        fillPaint.color = Color.parseColor("#C8080F20")
        canvas.drawRoundRect(barRect, 14f, 14f, fillPaint)
        strokePaint.strokeWidth = 2f
        strokePaint.color = Color.parseColor("#4438BDF8")
        canvas.drawRoundRect(barRect, 14f, 14f, strokePaint)

        val cols = listOf(
            Triple("CLEAN PEAK", "${peakCleanMbps.roundToInt()} Mbps", if (peakCleanMbps >= 400f) "#34D399" else "#F8FAFC"),
            Triple("AVG RATE", "${avgMbps.roundToInt()} Mbps", "#38BDF8"),
            Triple("PACKET LOSS", String.format("%.2f%%", lossPct), if (lossPct <= 1.0f) "#34D399" else "#FB7185"),
            Triple("JITTER", String.format("%.2f ms", jitterMs), "#E2E8F0")
        )
        val colW = barRect.width() / cols.size
        cols.forEachIndexed { idx, (label, value, colorHex) ->
            val x = barRect.left + colW * (idx + 0.5f)
            textPaint.textAlign = Paint.Align.CENTER
            textPaint.typeface = mono
            textPaint.textSize = 14f
            textPaint.color = Color.parseColor("#7EA2C0")
            canvas.drawText(label, x, barRect.top + 24f, textPaint)

            textPaint.typeface = monoBold
            textPaint.textSize = 21f
            textPaint.color = Color.parseColor(colorHex)
            canvas.drawText(value, x, barRect.top + 54f, textPaint)
        }

        // Action buttons (hover + controller click)
        drawButton(
            id = "spd_run_again",
            rect = RectF(406f, 672f, 628f, 734f),
            label = if (running) "RESTART TEST" else "RUN AGAIN",
            accentHex = "#00E5FF"
        ) {
            onRunAgain(hostIp)
        }
        drawButton(
            id = "spd_back",
            rect = RectF(652f, 672f, 874f, 734f),
            label = "BACK TO LOBBY",
            accentHex = "#D946EF"
        ) {
            onBack()
        }
    }

    private fun drawButton(
        id: String,
        rect: RectF,
        label: String,
        accentHex: String,
        action: () -> Unit
    ) {
        hitBoxes.add(HitBox(id, rect, action))
        val hovered = hoveredId == id
        val accent = Color.parseColor(accentHex)

        fillPaint.color = if (hovered) Color.parseColor("#E6162642") else Color.parseColor("#CC0A1120")
        canvas.drawRoundRect(rect, 12f, 12f, fillPaint)

        strokePaint.strokeWidth = if (hovered) 3.5f else 2f
        strokePaint.color = if (hovered) accent else Color.argb(170, Color.red(accent), Color.green(accent), Color.blue(accent))
        canvas.drawRoundRect(rect, 12f, 12f, strokePaint)

        textPaint.textAlign = Paint.Align.CENTER
        textPaint.typeface = monoBold
        textPaint.textSize = 20f
        textPaint.color = if (hovered) Color.parseColor("#FFFFFF") else Color.parseColor("#E2E8F0")
        canvas.drawText(label, rect.centerX(), rect.centerY() + 7f, textPaint)
    }
}
