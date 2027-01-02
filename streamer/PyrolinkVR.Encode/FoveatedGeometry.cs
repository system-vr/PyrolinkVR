using System.Buffers.Binary;
using PyrolinkVR.Protocol;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode;

public enum HardwareFoveationWarpMode : byte
{
    Full = 0,     // 5:1 peripheral compression (0.42/0.20 static, 0.36/0.18 eye-tracked)
    Gentle = 1,   // 2:1 peripheral compression (0.50/0.50 static, 0.42/0.45 eye-tracked)
    Unwarped = 2, // 1:1 uniform identity pass (zero geometric warp)
}

public enum FocusCapReason
{
    None = 0,
    GameRenderResolution = 1,   // Requested > 1.00x while in-game (capped at 1.00x of L0 game eye)
    SourceNativeResolution = 2, // Requested > 1.00x in compositor-only mode (capped at 1.00x canvas)
    HeadsetGpuGovernor = 3,     // Stepped down by ClientGpuGovernor to hold target Hz
    HeadsetSwapchainMax = 4,    // Clamped by OpenXR runtime maxImageRectWidth/Height
    HardwareEncoderBudget = 5   // Single-stream H.264/HEVC/AV1 pixel budget caps center density
}

public readonly record struct FocusResolutionStatus(
    float RequestedMultiplier,
    float EffectiveMultiplier,
    int EffectiveFocusW,
    int EffectiveFocusH,
    int CanvasEyeW,
    int CanvasEyeH,
    int ActiveGameEyeW,
    int ActiveGameEyeH,
    FocusCapReason CapReason,
    int RuntimeMaxFocusW = 0,
    int RuntimeMaxFocusH = 0)
{
    /// <summary>
    /// Ratio of the active game's eye resolution to the compositor canvas (e.g. 5156 / 6312 = 0.817).
    /// Useful for drawing a soft visual cap tick on the slider track.
    /// </summary>
    public float GameCapRatio =>
        (ActiveGameEyeW > 0 && CanvasEyeW > 0)
            ? Math.Clamp((float)ActiveGameEyeW / CanvasEyeW, 0.10f, 1.0f)
            : 1.0f;

    /// <summary>
    /// True ONLY when the user's requested FocusMultiplier is actively reduced by a real limit.
    /// Normal play at &lt;= 1.00x (within GPU and swapchain limits) always returns false.
    /// </summary>
    public bool IsCapped =>
        CapReason != FocusCapReason.None &&
        EffectiveMultiplier < RequestedMultiplier - 0.01f;

    public bool HasGameCap => ActiveGameEyeW > 0 && CanvasEyeW > 0 && ActiveGameEyeW < CanvasEyeW;

    /// <summary>
    /// Resolves the true effective Focus coded dimensions, effective multiplier (capped at 1.00x
    /// of the active source eye resolution, then GPU governor, then OpenXR maxImageRect), and
    /// threshold-triggered <see cref="FocusCapReason"/>.
    /// </summary>
    public static FocusResolutionStatus Resolve(
        int canvasEyeW,
        int canvasEyeH,
        int settledGameEyeW,
        int settledGameEyeH,
        ViewSplitSettings requestedSplit,
        double gpuGovernorMultCap,
        int runtimeMaxFocusW,
        int runtimeMaxFocusH)
    {
        bool hasActiveGameLayer = settledGameEyeW > 0 && settledGameEyeH > 0 &&
                                  (settledGameEyeW < canvasEyeW || settledGameEyeH < canvasEyeH);
        int focusSrcEyeW = hasActiveGameLayer ? Math.Min(canvasEyeW, settledGameEyeW) : canvasEyeW;
        int focusSrcEyeH = hasActiveGameLayer ? Math.Min(canvasEyeH, settledGameEyeH) : canvasEyeH;

        float requestedMult = (float)requestedSplit.EffectiveFocusMultiplier;
        float sourceCappedMult = Math.Min(requestedMult, 1.00f);
        float govCap = (double.IsFinite(gpuGovernorMultCap) && gpuGovernorMultCap > 0.0)
            ? (float)gpuGovernorMultCap
            : float.PositiveInfinity;
        float governorCappedMult = Math.Min(sourceCappedMult, govCap);

        var govSplit = requestedSplit with { FocusMultiplier = governorCappedMult };
        var (unclampedW, unclampedH) = FoveatedGeometry.ComputeFocusCodedExtent(
            focusSrcEyeW, focusSrcEyeH, govSplit, maxSwapchainW: 0, maxSwapchainH: 0);
        var (activeFocusW, activeFocusH) = FoveatedGeometry.ComputeFocusCodedExtent(
            focusSrcEyeW, focusSrcEyeH, govSplit, maxSwapchainW: runtimeMaxFocusW, maxSwapchainH: runtimeMaxFocusH);

        bool swapchainClamped = (runtimeMaxFocusW > 0 && runtimeMaxFocusH > 0) &&
                                (activeFocusW < unclampedW || activeFocusH < unclampedH);
        float swapchainScale = (swapchainClamped && unclampedW > 0 && unclampedH > 0)
            ? Math.Min((float)activeFocusW / unclampedW, (float)activeFocusH / unclampedH)
            : 1.0f;
        float effectiveMult = MathF.Round(governorCappedMult * swapchainScale, 2);

        var capReason = FocusCapReason.None;
        if (effectiveMult < requestedMult - 0.01f)
        {
            if (swapchainClamped && effectiveMult < governorCappedMult - 0.01f)
            {
                capReason = FocusCapReason.HeadsetSwapchainMax;
            }
            else if (govCap < sourceCappedMult - 0.01f)
            {
                capReason = FocusCapReason.HeadsetGpuGovernor;
            }
            else if (requestedMult > 1.00f + 0.01f)
            {
                capReason = hasActiveGameLayer
                    ? FocusCapReason.GameRenderResolution
                    : FocusCapReason.SourceNativeResolution;
            }
        }

        return new FocusResolutionStatus(
            RequestedMultiplier: requestedMult,
            EffectiveMultiplier: effectiveMult,
            EffectiveFocusW: activeFocusW,
            EffectiveFocusH: activeFocusH,
            CanvasEyeW: canvasEyeW,
            CanvasEyeH: canvasEyeH,
            ActiveGameEyeW: hasActiveGameLayer ? focusSrcEyeW : 0,
            ActiveGameEyeH: hasActiveGameLayer ? focusSrcEyeH : 0,
            CapReason: capReason,
            RuntimeMaxFocusW: runtimeMaxFocusW,
            RuntimeMaxFocusH: runtimeMaxFocusH);
    }

    /// <summary>
    /// Formats the Focus Multiplier slider readout: "1.00×" normally, or "1.50× → 1.00×" when capped.
    /// </summary>
    public static string FormatFocusMultiplierReadout(FocusResolutionStatus s) =>
        s.IsCapped
            ? $"{s.RequestedMultiplier:0.00}× → {s.EffectiveMultiplier:0.00}×"
            : $"{s.RequestedMultiplier:0.00}×";

    public static string FormatFocusResolutionLabel(FocusResolutionStatus s)
    {
        var baseText = $"{s.RequestedMultiplier:0.00}× ({s.EffectiveFocusW}×{s.EffectiveFocusH})";
        if (!s.IsCapped) return baseText;

        return s.CapReason switch
        {
            FocusCapReason.GameRenderResolution =>
                $"{s.RequestedMultiplier:0.00}× → {s.EffectiveMultiplier:0.00}× ({s.EffectiveFocusW}×{s.EffectiveFocusH}) — Capped at {s.EffectiveMultiplier:0.00}× (game native {s.ActiveGameEyeW}×{s.ActiveGameEyeH})",
            FocusCapReason.SourceNativeResolution =>
                $"{s.RequestedMultiplier:0.00}× → {s.EffectiveMultiplier:0.00}× ({s.EffectiveFocusW}×{s.EffectiveFocusH}) — Capped at {s.EffectiveMultiplier:0.00}× (native resolution)",
            FocusCapReason.HeadsetGpuGovernor when s.HasGameCap =>
                $"{s.RequestedMultiplier:0.00}× → {s.EffectiveMultiplier:0.00}× ({s.EffectiveFocusW}×{s.EffectiveFocusH}) — Headset GPU limit · Game ({s.ActiveGameEyeW}×{s.ActiveGameEyeH})",
            FocusCapReason.HeadsetGpuGovernor =>
                $"{s.RequestedMultiplier:0.00}× → {s.EffectiveMultiplier:0.00}× ({s.EffectiveFocusW}×{s.EffectiveFocusH}) — Headset GPU limit",
            FocusCapReason.HeadsetSwapchainMax =>
                $"{s.RequestedMultiplier:0.00}× → {s.EffectiveMultiplier:0.00}× ({s.EffectiveFocusW}×{s.EffectiveFocusH}) — Headset max ({s.RuntimeMaxFocusW}×{s.RuntimeMaxFocusH})",
            FocusCapReason.HardwareEncoderBudget =>
                $"{s.RequestedMultiplier:0.00}× → {s.EffectiveMultiplier:0.00}× ({s.EffectiveFocusW}×{s.EffectiveFocusH}) — HW budget ({s.RuntimeMaxFocusW}×{s.RuntimeMaxFocusH})",
            _ => baseText
        };
    }

    /// <summary>
    /// Returns the amber cap badge text when actively capped, or null when uncapped so the UI
    /// hides the badge completely during normal operation.
    /// </summary>
    public static string? FormatFocusCapBadge(FocusResolutionStatus s)
    {
        if (!s.IsCapped) return null;

        return s.CapReason switch
        {
            FocusCapReason.GameRenderResolution =>
                $"Capped at {s.EffectiveMultiplier:0.00}× (game native {s.ActiveGameEyeW}×{s.ActiveGameEyeH})",
            FocusCapReason.SourceNativeResolution =>
                $"Capped at {s.EffectiveMultiplier:0.00}× (native resolution)",
            FocusCapReason.HeadsetSwapchainMax =>
                $"Capped at {s.EffectiveMultiplier:0.00}× (headset max {s.RuntimeMaxFocusW}×{s.RuntimeMaxFocusH})",
            FocusCapReason.HeadsetGpuGovernor when s.HasGameCap =>
                $"Capped at {s.EffectiveMultiplier:0.00}× (headset GPU limit · game {s.ActiveGameEyeW}×{s.ActiveGameEyeH})",
            FocusCapReason.HeadsetGpuGovernor =>
                $"Capped at {s.EffectiveMultiplier:0.00}× (headset GPU limit)",
            FocusCapReason.HardwareEncoderBudget =>
                $"Capped at {s.EffectiveMultiplier:0.00}× (HW budget {s.RuntimeMaxFocusW}×{s.RuntimeMaxFocusH})",
            _ => null
        };
    }

    public static string FormatFocusCapTooltip(FocusResolutionStatus s)
    {
        if (!s.IsCapped) return string.Empty;

        return s.CapReason switch
        {
            FocusCapReason.GameRenderResolution =>
                $"The active game is rendering at {s.ActiveGameEyeW}×{s.ActiveGameEyeH} per eye. " +
                "PyrolinkVR caps Focus encoding at 1.00× of the game's native render resolution so bitrate isn't wasted on upscaled pixels. " +
                "Your slider setting is preserved.",
            FocusCapReason.SourceNativeResolution =>
                $"Focus encoding is capped at 1.00× of the source eye resolution ({s.CanvasEyeW}×{s.CanvasEyeH}) " +
                "so bitrate isn't wasted on upscaled pixels. Your slider setting is preserved.",
            FocusCapReason.HeadsetGpuGovernor when s.HasGameCap =>
                $"Headset GPU decode/draw load stepped Focus from {s.RequestedMultiplier:0.00}× to {s.EffectiveMultiplier:0.00}× " +
                $"to hold your target refresh rate, while also capping to the game's {s.ActiveGameEyeW}×{s.ActiveGameEyeH} render resolution. " +
                "Your slider setting is preserved.",
            FocusCapReason.HeadsetGpuGovernor =>
                $"Headset GPU decode/draw load stepped Focus from {s.RequestedMultiplier:0.00}× to {s.EffectiveMultiplier:0.00}× " +
                "to hold your target refresh rate. Your slider setting is preserved.",
            FocusCapReason.HeadsetSwapchainMax =>
                $"Focus resolution reached the headset OpenXR runtime's maximum swapchain size ({s.RuntimeMaxFocusW}×{s.RuntimeMaxFocusH}). " +
                "Your slider setting is preserved.",
            FocusCapReason.HardwareEncoderBudget =>
                $"Hardware single-stream encoding is auto-calibrated to {s.RuntimeMaxFocusW}×{s.RuntimeMaxFocusH} to hold your target refresh rate. " +
                $"At your current Peripheral Scale and Focus box size, the center reaches {s.EffectiveMultiplier:0.00}× ({s.EffectiveFocusW}×{s.EffectiveFocusH}/eye). " +
                "Lower Peripheral Scale or Horiz/Vert Focus to pack more pixel density into the center. Your slider setting is preserved.",
            _ => string.Empty
        };
    }
}

/// <summary>Live status of whether Focus bitrate is sufficient to meet the user's target quality ceiling.</summary>
public enum FocusQualityMeetState : byte
{
    Unknown = 0,
    TargetMetReclaiming = 1,
    TargetMet = 2,
    BitrateLimited = 3,
    Uncapped = 4,
}

/// <summary>
/// Live Focus quantization quality vs. user ceiling target for non-intrusive Streamer GUI feedback.
/// </summary>
public readonly record struct FocusQualityStatus(
    double EstimatedPsnrDb,
    double TargetCeilingDb,
    float FocusCapUtil,
    FocusQualityMeetState State)
{
    public static FocusQualityStatus Evaluate(double estPsnrDb, double targetCeilingDb, float focusCapUtil)
    {
        var cleanTarget = FoveatedGeometry.SanitizeFocusQualityCeilingDb(targetCeilingDb);
        var util = float.IsFinite(focusCapUtil) ? Math.Clamp(focusCapUtil, 0.0f, 1.05f) : 1.0f;
        if (!double.IsFinite(estPsnrDb) || estPsnrDb <= 0.0)
            return new FocusQualityStatus(0.0, cleanTarget, util, FocusQualityMeetState.Unknown);

        if (FoveatedGeometry.IsUncappedFocusQuality(cleanTarget))
            return new FocusQualityStatus(estPsnrDb, cleanTarget, util, FocusQualityMeetState.Uncapped);

        // Focus is bitrate-limited when its byte cap is saturated (>= 94%) yet measured quality
        // stays noticeably below the requested ceiling (> 0.8 dB shortfall).
        if (estPsnrDb < cleanTarget - 0.8 && util >= 0.94f)
            return new FocusQualityStatus(estPsnrDb, cleanTarget, util, FocusQualityMeetState.BitrateLimited);

        if (util < 0.94f && estPsnrDb >= cleanTarget - 0.8)
            return new FocusQualityStatus(estPsnrDb, cleanTarget, util, FocusQualityMeetState.TargetMetReclaiming);

        return new FocusQualityStatus(estPsnrDb, cleanTarget, util, FocusQualityMeetState.TargetMet);
    }

    public static string? FormatBadgeText(FocusQualityStatus s) => s.State switch
    {
        FocusQualityMeetState.TargetMetReclaiming =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Live {s.EstimatedPsnrDb:0.0} dB · Target met (sharing surplus)"),
        FocusQualityMeetState.TargetMet =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Live {s.EstimatedPsnrDb:0.0} dB · Target met"),
        FocusQualityMeetState.BitrateLimited =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Live {s.EstimatedPsnrDb:0.0} dB · Below {s.TargetCeilingDb:0.0} dB target (bitrate limited)"),
        FocusQualityMeetState.Uncapped =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Live {s.EstimatedPsnrDb:0.0} dB · Uncapped"),
        _ => null,
    };

    public static string FormatTooltip(FocusQualityStatus s) => s.State switch
    {
        FocusQualityMeetState.TargetMetReclaiming =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"Focus is meeting your {s.TargetCeilingDb:0.0} dB target using {s.FocusCapUtil * 100.0f:0}% of its cap; spare bitrate is flowing to the Periphery."),
        FocusQualityMeetState.TargetMet =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"Focus is meeting your {s.TargetCeilingDb:0.0} dB target ({s.FocusCapUtil * 100.0f:0}% of cap used)."),
        FocusQualityMeetState.BitrateLimited =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"Focus is at {s.FocusCapUtil * 100.0f:0}% of its bitrate cap ({s.EstimatedPsnrDb:0.0} dB) and cannot reach your {s.TargetCeilingDb:0.0} dB target. Raise Bitrate Cap, narrow Horiz/Vert Focus, or lower the target dB."),
        FocusQualityMeetState.Uncapped =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"Focus quality ceiling is Uncapped (currently {s.EstimatedPsnrDb:0.0} dB at {s.FocusCapUtil * 100.0f:0}% cap utilization)."),
        _ => string.Empty,
    };
}

/// <summary>Live quantization quality tier for the Peripheral view.</summary>
public enum PeripheralQualityState : byte
{
    Unknown = 0,
    High = 1,
    Balanced = 2,
    Compressed = 3,
}

/// <summary>
/// Live Peripheral quantization quality and cap utilization for non-intrusive Streamer GUI feedback.
/// </summary>
public readonly record struct PeripheralQualityStatus(
    double EstimatedPsnrDb,
    float PeriphCapUtil,
    PeripheralQualityState State)
{
    public static PeripheralQualityStatus Evaluate(double estPsnrDb, float periphCapUtil)
    {
        var util = float.IsFinite(periphCapUtil) ? Math.Clamp(periphCapUtil, 0.0f, 1.05f) : 1.0f;
        if (!double.IsFinite(estPsnrDb) || estPsnrDb <= 0.0)
            return new PeripheralQualityStatus(0.0, util, PeripheralQualityState.Unknown);

        var state = estPsnrDb >= 43.0
            ? PeripheralQualityState.High
            : estPsnrDb >= 39.0
                ? PeripheralQualityState.Balanced
                : PeripheralQualityState.Compressed;
        return new PeripheralQualityStatus(estPsnrDb, util, state);
    }

    public static string? FormatBadgeText(PeripheralQualityStatus s) => s.State switch
    {
        PeripheralQualityState.High =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Live {s.EstimatedPsnrDb:0.0} dB · High"),
        PeripheralQualityState.Balanced =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Live {s.EstimatedPsnrDb:0.0} dB · Balanced"),
        PeripheralQualityState.Compressed =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Live {s.EstimatedPsnrDb:0.0} dB · Compressed"),
        _ => null,
    };

    public static string FormatTooltip(PeripheralQualityStatus s) => s.State switch
    {
        PeripheralQualityState.High =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"Peripheral luma HF quality is {s.EstimatedPsnrDb:0.0} dB ({s.PeriphCapUtil * 100.0f:0}% of peripheral cap used)."),
        PeripheralQualityState.Balanced =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"Peripheral luma HF quality is {s.EstimatedPsnrDb:0.0} dB ({s.PeriphCapUtil * 100.0f:0}% of peripheral cap used)."),
        PeripheralQualityState.Compressed =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"Peripheral luma HF quality is {s.EstimatedPsnrDb:0.0} dB ({s.PeriphCapUtil * 100.0f:0}% of peripheral cap used). Raise Bitrate Cap, lower Peripheral Scale, or lower Focus Quality Ceiling to share more surplus."),
        _ => string.Empty,
    };
}

/// <summary>
/// Foveated streaming coded-extent sizing, bit-budget splitting, and 12-byte payload framing.
/// </summary>
public static class FoveatedGeometry
{
    public const int FoveatedViewHeaderSize = 12;

    private static int ScaleEven(double pixels) => Math.Max(2, (int)Math.Round(pixels) & ~1);

    /// <summary>
    /// Computes the even-aligned coded pixel dimensions for a foveated peripheral view from the
    /// eye extent and PeripheralScale.
    /// </summary>
    public static (int PeriphW, int PeriphH) ComputePeriphCodedExtent(int eyeWidth, int eyeHeight, ViewSplitSettings split)
    {
        var clamped = split.Clamped();
        return (ScaleEven(eyeWidth * clamped.PeripheralScale), ScaleEven(eyeHeight * clamped.PeripheralScale));
    }

    /// <summary>
    /// Computes the even-aligned coded pixel dimensions for a foveated focus view from the eye
    /// extent, active focus section fractions, and FocusMultiplier so pixel density stays constant
    /// when the focus box size changes, optionally clamping to the OpenXR runtime's max swapchain
    /// dimensions while preserving aspect ratio.
    /// </summary>
    public static (int FocusW, int FocusH) ComputeFocusCodedExtent(
        int eyeWidth, int eyeHeight, ViewSplitSettings split,
        int maxSwapchainW = 0, int maxSwapchainH = 0)
    {
        var clamped = split.Clamped();
        int focusW = ScaleEven(eyeWidth * clamped.FocusSectionX * clamped.EffectiveFocusMultiplier);
        int focusH = ScaleEven(eyeHeight * clamped.FocusSectionY * clamped.EffectiveFocusMultiplier);
        if (maxSwapchainW > 0 && maxSwapchainH > 0 &&
            (focusW > maxSwapchainW || focusH > maxSwapchainH))
        {
            double scale = Math.Min(
                (double)maxSwapchainW / focusW,
                (double)maxSwapchainH / focusH);
            focusW = ScaleEven(focusW * scale);
            focusH = ScaleEven(focusH * scale);
        }
        return (focusW, focusH);
    }

    /// <summary>
    /// Focus-first byte split for both steady-state and ABR-trimmed bitrates:
    /// 1. Reserves a shimmer-free nominal comfort floor for the peripheral view (0.29 bpp, capped at 42% per eye).
    /// 2. Funds Focus up to a pre-surplus priority density (default 0.75 bpp, capped at 78% per eye).
    /// 3. Splits any surplus above both targets proportionally so both Focus (climbing to 1.0+ bpp)
    ///    and Periphery (0.30-0.38+ bpp) stay crisp without edge shimmering.
    /// </summary>
    public static (int PeriphCap, int FocusCap) ComputeFoveatedCapsFocusPriority(
        int perEyeBudgetBytes,
        int periphW, int periphH,
        int focusW, int focusH,
        double periphNominalBpp = 0.29,
        double focusHighAcuityBpp = 0.75,
        double maxFocusShare = 0.78)
    {
        const int MinViewCapBytes = 4096;
        if (perEyeBudgetBytes <= MinViewCapBytes * 2)
            return (MinViewCapBytes, MinViewCapBytes);

        long periphPx = (long)Math.Max(1, periphW) * Math.Max(1, periphH);
        long focusPx = (long)Math.Max(1, focusW) * Math.Max(1, focusH);

        // 1. Peripheral shimmer-free comfort floor (capped at 42% of per-eye budget):
        int periphFloorBytes = ComputePeriphFloorBytes(perEyeBudgetBytes, periphPx, periphNominalBpp);

        // 2. Pixel-aware Focus ceiling (shared with the ABR-trim path in ComputeFoveatedCapsFocusFirst).
        double effMaxShare = Math.Clamp(maxFocusShare, 0.50, 0.78);
        long focusTargetBytes = (long)Math.Ceiling((focusPx * focusHighAcuityBpp) / 8.0);
        int maxFocusBytes = ComputeMaxFocusBytes(
            perEyeBudgetBytes, periphFloorBytes, MinViewCapBytes, focusW, focusH, periphW, periphH, effMaxShare);

        int availableForFocus = Math.Min(maxFocusBytes, Math.Max(MinViewCapBytes, (perEyeBudgetBytes - periphFloorBytes) & ~3));
        int focusCapBytes;
        int periphCapBytes;

        if (focusTargetBytes >= availableForFocus)
        {
            // Bitrate-bound regime (typical for wide 0.30-0.40 Focus sections):
            // Give Focus everything above the peripheral comfort floor.
            focusCapBytes = Math.Max(MinViewCapBytes, availableForFocus & ~3);
            periphCapBytes = Math.Max(MinViewCapBytes, (perEyeBudgetBytes - focusCapBytes) & ~3);
        }
        else
        {
            // Surplus regime: fund both targets, then split leftover headroom proportionally
            // by pixel-weighted demand so both Focus and Periphery benefit cleanly.
            int focusTargetInt = Math.Max(MinViewCapBytes, ((int)focusTargetBytes) & ~3);
            int surplus = Math.Max(0, perEyeBudgetBytes - periphFloorBytes - focusTargetInt);
            double fWeight = focusPx * focusHighAcuityBpp;
            double pWeight = periphPx * periphNominalBpp;
            double focusSurplusShare = (fWeight + pWeight) > 0.0 ? (fWeight / (fWeight + pWeight)) : 0.5;

            int extraFocus = ((int)(surplus * focusSurplusShare)) & ~3;
            focusCapBytes = Math.Min(maxFocusBytes, Math.Max(MinViewCapBytes, (focusTargetInt + extraFocus) & ~3));
            periphCapBytes = Math.Max(MinViewCapBytes, (perEyeBudgetBytes - focusCapBytes) & ~3);
        }

        return (periphCapBytes, focusCapBytes);
    }

    private static int ComputePeriphFloorBytes(int perEyeBudgetBytes, long periphPx, double periphNominalBpp)
    {
        const int MinViewCapBytes = 4096;
        int floorBytes = ((int)Math.Clamp(
            Math.Ceiling((periphPx * periphNominalBpp) / 8.0),
            MinViewCapBytes,
            perEyeBudgetBytes * 0.42)) & ~3;
        return Math.Max(MinViewCapBytes, floorBytes);
    }

    /// <summary>
    /// Pixel-aware Focus byte ceiling. Focus may claim up to 92% of the per-eye budget when the
    /// legacy share (default 78%) would leave it under 2.50 bpp, while the periphery keeps at least
    /// 0.42 bpp (or its comfort floor). Shared by the steady-state and ABR-trim allocation paths.
    /// </summary>
    private static int ComputeMaxFocusBytes(
        int perEyeBudgetBytes,
        int periphFloorBytes,
        int minFocusBytes,
        int focusWidth,
        int focusHeight,
        int periphWidth,
        int periphHeight,
        double legacyShare = 0.78)
    {
        const double PeriphGenerousBpp = 0.42;
        const double MaxFocusShareHardCeiling = 0.92;

        long periphPixels = (long)Math.Max(1, periphWidth) * Math.Max(1, periphHeight);
        long focusPixels = (long)Math.Max(1, focusWidth) * Math.Max(1, focusHeight);

        int periphGenerousBytes = ((int)Math.Ceiling(periphPixels * PeriphGenerousBpp / 8.0)) & ~3;
        int minPeriphShareBytes = Math.Max(
            periphFloorBytes,
            ((int)Math.Ceiling(perEyeBudgetBytes * (1.0 - MaxFocusShareHardCeiling))) & ~3);
        int targetPeriphBytes = Math.Clamp(
            periphGenerousBytes,
            minPeriphShareBytes,
            Math.Max(minPeriphShareBytes, perEyeBudgetBytes - minFocusBytes));

        int legacyFocusBytes = Math.Max(minFocusBytes, ((int)Math.Floor(perEyeBudgetBytes * legacyShare)) & ~3);
        double legacyFocusBpp = (legacyFocusBytes * 8.0) / focusPixels;

        return legacyFocusBpp >= 2.50
            ? legacyFocusBytes
            : Math.Min(
                ((int)Math.Floor(perEyeBudgetBytes * MaxFocusShareHardCeiling)) & ~3,
                Math.Max(legacyFocusBytes, (perEyeBudgetBytes - targetPeriphBytes) & ~3));
    }

    /// <summary>
    /// Computes per-eye peripheral and focus byte caps from their actual coded pixel counts
    /// while strictly respecting the total frame budget <paramref name="frameBudgetBytes"/>.
    /// Uses Focus-first allocation with a healthy peripheral comfort floor at all bitrates.
    /// </summary>
    public static (int PeriphCap, int FocusCap) ComputeFoveatedCaps(
        int frameBudgetBytes, int periphW, int periphH, int focusW, int focusH)
    {
        var perEyeBudget = Math.Max(8192, frameBudgetBytes / 2);
        return ComputeFoveatedCapsFocusPriority(perEyeBudget, periphW, periphH, focusW, focusH);
    }

    /// <summary>
    /// Fovea-first byte allocation for both steady-state and ABR-trimmed bitrates:
    /// preserves the high-acuity focus view budget first (up to at least 85% of per-eye budget)
    /// while peripheral views keep a healthy nominal comfort floor.
    /// </summary>
    public static (int PeriphCap, int FocusCap) ComputeFoveatedCapsFocusFirst(
        int frameBudgetBytes, int configuredBudgetBytes, int periphW, int periphH, int focusW, int focusH,
        int focusShareCeilingPercent = 58)
    {
        var perEyeBudget = Math.Max(8192, frameBudgetBytes / 2);
        if (configuredBudgetBytes <= 0 || frameBudgetBytes >= configuredBudgetBytes)
            return ComputeFoveatedCapsFocusPriority(perEyeBudget, periphW, periphH, focusW, focusH);

        // During ABR trims or fast head turns, fund Focus up to the higher of the configured
        // Focus-priority allocation and the active Focus-priority split, bounded by
        // focusShareCeilingPercent (unless the active Focus-priority split for a wide focus
        // section already requires more) and capped by ComputeMaxFocusBytes so periphery
        // always retains its comfort floor.
        var (_, nomFocusCap) = ComputeFoveatedCapsFocusPriority(
            Math.Max(8192, configuredBudgetBytes / 2), periphW, periphH, focusW, focusH);
        var (priorityPeriph, priorityFocus) = ComputeFoveatedCapsFocusPriority(
            perEyeBudget, periphW, periphH, focusW, focusH);
        long abrPeriphPx = (long)Math.Max(1, periphW) * Math.Max(1, periphH);
        int abrPeriphFloor = ComputePeriphFloorBytes(perEyeBudget, abrPeriphPx, 0.29);
        var maxFocusBytes = Math.Max(4096, ComputeMaxFocusBytes(
            perEyeBudget, abrPeriphFloor, 4096, focusW, focusH, periphW, periphH));
        var ceilingFrac = Math.Clamp(focusShareCeilingPercent, 50, 92) / 100.0;
        var policyCeilingBytes = Math.Max(priorityFocus, (int)Math.Round(perEyeBudget * ceilingFrac));
        var effectiveMaxFocus = Math.Min(maxFocusBytes, policyCeilingBytes);
        var maxFocusLeavingPeriphFloor = Math.Max(4096, (perEyeBudget - 4096) & ~3);
        var targetFocus = Math.Max(priorityFocus, Math.Min(nomFocusCap, effectiveMaxFocus));
        var focusCap = Math.Clamp(targetFocus, 4096, Math.Min(effectiveMaxFocus, maxFocusLeavingPeriphFloor)) & ~3;
        var periphCap = Math.Max(4096, (perEyeBudget - focusCap) & ~3);
        return (periphCap, focusCap);
    }

    /// <summary>
    /// Scales Focus ROI radius and edgeWeight dynamically with FocusSection area so the
    /// high-bitrate foveal peak maintains a consistent angular footprint as Focus widens.
    /// </summary>
    public static (float Radius, float EdgeWeight) ComputeDynamicFocusRoi(
        double focusSectionX, double focusSectionY, bool liveGaze)
    {
        if (!liveGaze)
        {
            // Without live eye tracking the user looks across the whole focus box;
            // keep RDO weighting uniform so the outer half of wide focus tiles stays crisp.
            return (1.0f, 1.0f);
        }

        float meanSection = (float)(0.5 * (focusSectionX + focusSectionY));
        float sectionRatio = Math.Clamp(meanSection / 0.22f, 1.0f, 2.2f);
        float radius = Math.Clamp(0.68f / MathF.Sqrt(sectionRatio), 0.62f, 0.80f);
        float edgeWeight = Math.Clamp(0.72f / MathF.Sqrt(sectionRatio), 0.55f, 1.00f);
        return (radius, edgeWeight);
    }

    /// <summary>
    /// Hysteresis + continuous candidate-stability filter for active Layer-0 game eye resolution
    /// so dynamic-resolution games (e.g. Half-Life: Alyx) never trigger encoder/decoder resize
    /// storms on 1-frame overlay-close blips or minor UV steps.
    /// </summary>
    public struct GameEyeResolutionFilter
    {
        private int _settledW;
        private int _settledH;
        private double _lastSwitchSec;
        private int _candidateW;
        private int _candidateH;
        private double _candidateSinceSec;

        public const double CandidateHoldSeconds = 1.5;
        public const double HysteresisSeconds = 3.0;
        public const double MinLinearDelta = 0.08;
        public const int MinValidGameEyePx = 256;

        public void Reset()
        {
            _settledW = 0;
            _settledH = 0;
            _lastSwitchSec = 0.0;
            ResetCandidate();
        }

        private void ResetCandidate()
        {
            _candidateW = 0;
            _candidateH = 0;
            _candidateSinceSec = 0.0;
        }

        private static bool ExceedsDelta(int w, int h, int refW, int refH)
        {
            double relW = Math.Abs(w - refW) / (double)Math.Max(1, refW);
            double relH = Math.Abs(h - refH) / (double)Math.Max(1, refH);
            return relW >= MinLinearDelta || relH >= MinLinearDelta;
        }

        public (int EyeW, int EyeH) Resolve(
            int canvasEyeW, int canvasEyeH, int reportedGameEyeW, int reportedGameEyeH, double nowSec)
        {
            if (reportedGameEyeW <= 0 || reportedGameEyeH <= 0)
            {
                _settledW = 0;
                _settledH = 0;
                ResetCandidate();
                return (canvasEyeW, canvasEyeH);
            }

            // Ignore dummy/placeholder swapchain textures (e.g. 16x16 during game startup)
            // so Focus never resizes down to 12x12 before the real eye buffers arrive.
            if (reportedGameEyeW < MinValidGameEyePx || reportedGameEyeH < MinValidGameEyePx)
            {
                return (_settledW > 0 && _settledH > 0)
                    ? (Math.Min(canvasEyeW, _settledW), Math.Min(canvasEyeH, _settledH))
                    : (canvasEyeW, canvasEyeH);
            }

            int targetW = Math.Clamp(reportedGameEyeW, 64, Math.Max(64, canvasEyeW));
            int targetH = Math.Clamp(reportedGameEyeH, 64, Math.Max(64, canvasEyeH));

            if (_settledW <= 0 || _settledH <= 0)
            {
                _settledW = targetW;
                _settledH = targetH;
                _lastSwitchSec = nowSec;
                ResetCandidate();
                return (_settledW, _settledH);
            }

            // If target returned within MinLinearDelta of settled, cancel any pending candidate.
            if (!ExceedsDelta(targetW, targetH, _settledW, _settledH))
            {
                ResetCandidate();
                return (Math.Min(canvasEyeW, _settledW), Math.Min(canvasEyeH, _settledH));
            }

            // Start or refresh the pending candidate if it differs significantly from previous candidate.
            if (_candidateW <= 0 || ExceedsDelta(targetW, targetH, _candidateW, _candidateH))
            {
                _candidateW = targetW;
                _candidateH = targetH;
                _candidateSinceSec = nowSec;
                return (Math.Min(canvasEyeW, _settledW), Math.Min(canvasEyeH, _settledH));
            }

            // Adopt only after candidate stayed continuously steady for >= 1.5 s AND >= 3.0 s since last switch.
            if ((nowSec - _candidateSinceSec) >= CandidateHoldSeconds &&
                (nowSec - _lastSwitchSec) >= HysteresisSeconds)
            {
                _settledW = targetW;
                _settledH = targetH;
                _lastSwitchSec = nowSec;
                ResetCandidate();
            }

            return (Math.Min(canvasEyeW, _settledW), Math.Min(canvasEyeH, _settledH));
        }
    }

    /// <summary>
    /// Updates the asymmetric EMA of peripheral cap utilization (<c>actualBytes / capBytes</c>).
    /// Reacts quickly when peripheral bytes expand (<c>0.35</c>) and smoothly when under-cap (<c>0.12</c>).
    /// </summary>
    public static float UpdatePeripheralCapUtilEma(
        float currentEma, int actualLeftBytes, int actualRightBytes, int periphCapBytes, int nominalPeriphCapBytes = 0)
    {
        var denom = nominalPeriphCapBytes > 0 ? nominalPeriphCapBytes : periphCapBytes;
        if (denom <= 0)
            return currentEma;
        var avgBytes = 0.5f * (actualLeftBytes + actualRightBytes);
        var util = (periphCapBytes > 0 && avgBytes >= periphCapBytes * 0.985f)
            ? 1.00f
            : Math.Clamp(avgBytes / denom, 0.50f, 1.05f);
        var alpha = util > currentEma ? 0.35f : 0.12f;
        return currentEma + alpha * (util - currentEma);
    }

    /// <summary>
    /// Reclaims up to 80% of consistently unused peripheral VBR headroom (after a 2% safety margin,
    /// capped at 12% of <paramref name="periphCapBytes"/>) and shifts it into <paramref name="focusCapBytes"/>
    /// while keeping total per-eye budget identical and both caps 4-byte aligned above 4096 B.
    /// </summary>
    public static (int PeriphCap, int FocusCap) ApplyPeripheralHeadroomReclaim(
        int periphCapBytes, int focusCapBytes, float periphCapUtilEma)
    {
        if (periphCapBytes <= 4096 || !float.IsFinite(periphCapUtilEma))
            return (periphCapBytes, focusCapBytes);
        var unusedFrac = Math.Clamp(1.0f - periphCapUtilEma - 0.02f, 0.0f, 0.12f);
        var maxReclaim = Math.Max(0, periphCapBytes - 4096);
        var reclaimBytes = Math.Min((int)(periphCapBytes * unusedFrac * 0.80f), maxReclaim) & ~3;
        if (reclaimBytes <= 1024)
            return (periphCapBytes, focusCapBytes);
        return (periphCapBytes - reclaimBytes, focusCapBytes + reclaimBytes);
    }

    /// <summary>
    /// Updates the asymmetric EMA of focus cap utilization (<c>actualBytes / capBytes</c>).
    /// Reacts very quickly when focus bytes expand (<c>0.45</c>) to protect center detail,
    /// and smoothly when focus finishes under cap (<c>0.10</c>, e.g. under CDF 9/7).
    /// </summary>
    public static float UpdateFocusCapUtilEma(
        float currentEma, int actualLeftBytes, int actualRightBytes, int focusCapBytes, int nominalFocusCapBytes = 0)
    {
        var denom = nominalFocusCapBytes > 0 ? nominalFocusCapBytes : focusCapBytes;
        if (denom <= 0)
            return currentEma;
        var avgBytes = 0.5f * (actualLeftBytes + actualRightBytes);
        // If Focus hit its active (post-reclaim) cap, treat as 100% saturated so budget returns immediately.
        // Otherwise measure against nominalFocusCapBytes to prevent proportional feedback droop/oscillation.
        var util = (focusCapBytes > 0 && avgBytes >= focusCapBytes * 0.985f)
            ? 1.00f
            : Math.Clamp(avgBytes / denom, 0.25f, 1.05f);
        var alpha = util > currentEma ? 0.45f : 0.10f;
        return currentEma + alpha * (util - currentEma);
    }

    /// <summary>
    /// Bidirectional VBR headroom reclaim between Periphery and Focus:
    /// - When Focus is near cap (&gt;= 95%) and Periphery has unused headroom, shifts surplus Periphery -&gt; Focus.
    /// - When Periphery is near cap (&gt;= 94%) and Focus finishes consistently under cap (e.g. hitting its
    ///   quality ceiling early), shifts up to 85% of Focus's surplus (after a 4% safety cushion, capped at
    ///   65% * 85% = 55.25% of <paramref name="focusCapBytes"/>) from Focus -&gt; Periphery.
    /// - When both views are under cap, makes no transfer to prevent oscillation and preserve Wi-Fi headroom.
    /// </summary>
    public static (int PeriphCap, int FocusCap) ApplyBidirectionalHeadroomReclaim(
        int periphCapBytes, int focusCapBytes, float periphCapUtilEma, float focusCapUtilEma)
    {
        if (!float.IsFinite(periphCapUtilEma) || !float.IsFinite(focusCapUtilEma))
            return (periphCapBytes, focusCapBytes);

        if (focusCapUtilEma >= 0.95f)
            return ApplyPeripheralHeadroomReclaim(periphCapBytes, focusCapBytes, periphCapUtilEma);

        if (periphCapUtilEma >= 0.94f && focusCapBytes > 4096)
        {
            var focusUnusedFrac = Math.Clamp(1.0f - focusCapUtilEma - 0.04f, 0.0f, 0.65f);
            var maxReclaim = Math.Max(0, focusCapBytes - 4096);
            var reclaimBytes = Math.Min((int)(focusCapBytes * focusUnusedFrac * 0.85f), maxReclaim) & ~3;
            if (reclaimBytes > 1024)
                return (periphCapBytes + reclaimBytes, focusCapBytes - reclaimBytes);
        }

        return (periphCapBytes, focusCapBytes);
    }

    public const double MinFocusQualityCeilingDb = 41.0;
    public const double DefaultFocusQualityCeilingDb = 46.5;
    public const double DefaultEyeTrackedFocusQualityCeilingDb = 52.0;
    public const double MaxCappedFocusQualityCeilingDb = 59.5;
    public const double UncappedFocusQualityCeilingDb = 60.0;

    /// <summary>
    /// Sanitizes the user's Focus quality ceiling target into 0.5 dB steps across
    /// [41.0, 59.5] dB, or <see cref="UncappedFocusQualityCeilingDb"/> (60.0 = Max / Uncapped).
    /// </summary>
    public static double SanitizeFocusQualityCeilingDb(double db)
    {
        if (!double.IsFinite(db) || db <= 0.0 || db >= UncappedFocusQualityCeilingDb - 1e-4)
            return UncappedFocusQualityCeilingDb;
        var snapped = Math.Round(db * 2.0) / 2.0;
        return Math.Clamp(snapped, MinFocusQualityCeilingDb, MaxCappedFocusQualityCeilingDb);
    }

    public static bool IsUncappedFocusQuality(double db) =>
        SanitizeFocusQualityCeilingDb(db) >= UncappedFocusQualityCeilingDb - 1e-4;

    /// <summary>
    /// Maps a Focus quality ceiling (dB) to its open-loop baseline <c>minRdoBucket</c> in the
    /// active PyroWave L0/L1 RDO bucket band (<c>60 + 2*log2(dD/dWords)</c>):
    /// 20 = Max/Uncapped (60.0 dB), 34 = 59.5 dB Near-Lossless, 44 = 52.0 dB High,
    /// 51 = 46.5 dB Balanced, 58 = 41.0 dB Periph Boost.
    /// </summary>
    public static uint ComputeBaseFocusMinRdoBucket(double ceilingDb)
    {
        var clean = SanitizeFocusQualityCeilingDb(ceilingDb);
        if (clean >= UncappedFocusQualityCeilingDb - 1e-4)
            return 20u;
        var span = MaxCappedFocusQualityCeilingDb - MinFocusQualityCeilingDb;
        var bucket = (int)Math.Round(34.0 + (MaxCappedFocusQualityCeilingDb - clean) * (24.0 / span));
        return (uint)Math.Clamp(bucket, 30, 62);
    }

    /// <summary>
    /// Computes one closed-loop step of the Focus <c>minRdoBucket</c> trim (clamped to [-8, +10])
    /// from the measured Focus luma HF PSNR EMA. Nudges up when Focus exceeds its ceiling so
    /// surplus budget flows to Periphery, and backs off immediately when scenes get busier.
    /// </summary>
    public static int UpdateFocusQualityBucketTrim(int currentTrim, double estPsnrEmaDb, double ceilingDb)
    {
        var clean = SanitizeFocusQualityCeilingDb(ceilingDb);
        if (clean >= UncappedFocusQualityCeilingDb - 1e-4 || !double.IsFinite(estPsnrEmaDb) || estPsnrEmaDb <= 0.0)
            return 0;
        if (estPsnrEmaDb > clean + 0.6)
            return Math.Clamp(currentTrim + 1, -8, 10);
        if (estPsnrEmaDb < clean - 0.5)
            return Math.Clamp(currentTrim - 1, -8, 10);
        return Math.Clamp(currentTrim, -8, 10);
    }

    /// <summary>Returns a transient Focus <c>minRdoBucket</c> offset during active saccade flight or
    /// closed-eyelid blinks (physiological saccadic suppression), snapping immediately back to 0 on landing.</summary>
    public static int ComputeSaccadeSuppressionBucketOffset(
        bool isInSaccadeFlight,
        bool isHoldingBlink,
        bool isHoldingPostBlinkSettle,
        bool isUncapped)
    {
        if (isHoldingBlink && !isHoldingPostBlinkSettle)
            return isUncapped ? 10 : 14;
        if (isInSaccadeFlight)
            return isUncapped ? 8 : 12;
        return 0;
    }

    public const ushort CodedWidthColorFlagPresent = 0x8000;
    public const ushort CodedWidthYCoCgFlag = 0x4000;
    public const ushort CodedWidthMask = 0x3FFF;

    public static ushort DecodeCodedWidth(ushort rawCodedWidth, out bool hasColorFlag, out bool ycocg)
    {
        hasColorFlag = (rawCodedWidth & CodedWidthColorFlagPresent) != 0;
        ycocg = hasColorFlag && (rawCodedWidth & CodedWidthYCoCgFlag) != 0;
        return (ushort)(rawCodedWidth & CodedWidthMask);
    }

    public const ushort CodedHeightChroma444Flag = 0x8000;
    public const ushort CodedHeightSkipFlag = 0x4000;
    public const ushort CodedHeightCdf97Flag = 0x2000;
    public const ushort CodedHeightMask = 0x1FFF;

    public static ushort DecodeCodedHeight(ushort rawCodedHeight, out bool chroma444) =>
        DecodeCodedHeight(rawCodedHeight, out chroma444, out _, out _);

    public static ushort DecodeCodedHeight(ushort rawCodedHeight, out bool chroma444, out bool skip) =>
        DecodeCodedHeight(rawCodedHeight, out chroma444, out skip, out _);

    public static ushort DecodeCodedHeight(ushort rawCodedHeight, out bool chroma444, out bool skip, out bool cdf97)
    {
        chroma444 = (rawCodedHeight & CodedHeightChroma444Flag) != 0;
        skip = (rawCodedHeight & CodedHeightSkipFlag) != 0;
        cdf97 = (rawCodedHeight & CodedHeightCdf97Flag) != 0;
        return (ushort)(rawCodedHeight & CodedHeightMask);
    }

    public static void WriteFoveatedHeader(
        Span<byte> destination,
        ushort offsetX,
        ushort offsetY,
        ushort width,
        ushort height,
        ushort codedWidth,
        ushort codedHeight,
        bool chroma444 = false,
        bool skip = false,
        bool cdf97 = false,
        bool? ycocg = null)
    {
        var rawW = codedWidth == 0 ? width : codedWidth;
        var effCodedW = ycocg.HasValue
            ? (ushort)((rawW & CodedWidthMask)
                | CodedWidthColorFlagPresent
                | (ycocg.Value ? CodedWidthYCoCgFlag : 0))
            : rawW;
        var effCodedH = (ushort)(((codedHeight == 0 ? height : codedHeight) & CodedHeightMask)
            | (chroma444 ? CodedHeightChroma444Flag : 0)
            | (skip ? CodedHeightSkipFlag : 0)
            | (cdf97 ? CodedHeightCdf97Flag : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(0, 2), offsetX);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(2, 2), offsetY);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(4, 2), width);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(6, 2), height);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(8, 2), effCodedW);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(10, 2), effCodedH);
    }

    public static void EnsureFoveatedPayloadCapacity(
        ref byte[]? buffer,
        int minBytes,
        ushort offsetX,
        ushort offsetY,
        ushort width,
        ushort height,
        ushort codedWidth = 0,
        ushort codedHeight = 0,
        bool chroma444 = false,
        bool skip = false,
        bool cdf97 = false,
        bool? ycocg = null)
    {
        if (buffer is null || buffer.Length < minBytes)
            buffer = new byte[minBytes];
        WriteFoveatedHeader(buffer.AsSpan(0, FoveatedViewHeaderSize), offsetX, offsetY, width, height, codedWidth, codedHeight, chroma444, skip, cdf97, ycocg);
    }

    /// <summary>
    /// Advances a 1-based monotonic HEVC picture sequence counter for Hybrid View 0,
    /// skipping 0 on 32-bit wrap so 0 remains reserved for skip frames and legacy hosts.
    /// </summary>
    public static uint NextHybridPeriphPicSeq(ref uint picSeq)
    {
        if (++picSeq == 0u) picSeq = 1u;
        return picSeq;
    }

    /// <summary>
    /// Stamps the 32-bit monotonic HEVC picture sequence into bytes 0..3 (unused off_x/off_y)
    /// of Hybrid View 0's 12-byte foveated header for exact loss and reorder detection.
    /// </summary>
    public static void WriteHybridPeriphPicSeq(Span<byte> header, uint picSeq)
    {
        if (header.Length >= 4)
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(0, 4), picSeq);
    }

    /// <summary>Reads the 32-bit Hybrid View 0 picture sequence stamped by <see cref="WriteHybridPeriphPicSeq"/>.</summary>
    public static uint ReadHybridPeriphPicSeq(ReadOnlySpan<byte> header) =>
        header.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(0, 4)) : 0u;

    public static void EnsureFoveatedPayloadBuffer(
        ref byte[]? buffer,
        ushort offsetX,
        ushort offsetY,
        ushort width,
        ushort height,
        ReadOnlySpan<byte> encodedBytes,
        out int length,
        ushort codedWidth = 0,
        ushort codedHeight = 0,
        bool chroma444 = false)
    {
        length = FoveatedViewHeaderSize + encodedBytes.Length;
        if (buffer is null || buffer.Length < length)
            buffer = new byte[length];
        WriteFoveatedHeader(buffer.AsSpan(0, FoveatedViewHeaderSize), offsetX, offsetY, width, height, codedWidth, codedHeight, chroma444);
        encodedBytes.CopyTo(buffer.AsSpan(FoveatedViewHeaderSize));
    }

    public const byte SingleStreamWarpViewIndex = 4;
    public const ushort SingleStreamWarpMagic = 0x5746; // 'F', 'W'
    public const int SingleStreamWarpHeaderSize = 20;
    public const ushort SingleStreamWarpHeightPcCasFlag = 0x8000;
    public const ushort SingleStreamWarpHeightRectFoveaFlag = 0x4000;

    /// <summary>
    /// Computes 64-pixel CTU/superblock-aligned side-by-side stereo coded dimensions
    /// capped to <paramref name="maxStereoPixels"/> and 4K hardware limits.
    /// </summary>
    public static (int StereoW, int StereoH) ComputeSingleStreamWarpedStereoExtent(
        int eyeW, int eyeH, int maxStereoPixels = 8_000_000, int maxWidth = 3840, int maxHeight = 2160)
    {
        double srcW = Math.Max(64, eyeW) * 2.0;
        double srcH = Math.Max(64, eyeH);
        double scale = 1.0;
        if (srcW > maxWidth) scale = Math.Min(scale, maxWidth / srcW);
        if (srcH > maxHeight) scale = Math.Min(scale, maxHeight / srcH);
        double curPx = (srcW * scale) * (srcH * scale);
        if (curPx > maxStereoPixels) scale *= Math.Sqrt(maxStereoPixels / curPx);
        int sw = Math.Max(128, ((int)Math.Floor(srcW * scale)) & ~63);
        int sh = Math.Max(64, ((int)Math.Floor(srcH * scale)) & ~63);
        return (sw, sh);
    }

    /// <summary>
    /// Splits total link bitrate between View 0 packed stereo HEVC periphery (25%, clamped to 25-50 Mbps)
    /// and Views 2 &amp; 3 PyroWave focus tiles (remaining 75%+, min 15 Mbps).
    /// </summary>
    public static (int PeriphHevcBps, long FocusPyroWaveBps) SplitHybridBitrateBps(long totalBitrateBps)
    {
        long clampedTotal = Math.Clamp(totalBitrateBps, 40_000_000L, 4_000_000_000L);
        int periphBps = Math.Clamp((int)Math.Round(clampedTotal * 0.25), 25_000_000, 50_000_000);
        long focusBps = Math.Max(15_000_000L, clampedTotal - periphBps);
        return (periphBps, focusBps);
    }

    /// <summary>
    /// Dynamically allocates View 0 HEVC periphery bitrate from its active coded pixel rate
    /// (<paramref name="periphStereoW"/> × <paramref name="periphStereoH"/> × <paramref name="targetFps"/>)
    /// and Focus bitrate headroom so small peripheral scales never waste bitrate (down to 12 Mbps)
    /// while high-res 90 Hz / 4K+ peripheries unlock up to 90 Mbps (capped at 25–28% of link).
    /// </summary>
    public static (int PeriphHevcBps, long FocusPyroWaveBps) SplitHybridBitrateBps(
        long totalBitrateBps,
        int periphStereoW,
        int periphStereoH,
        int targetFps,
        int focusEyeW = 0,
        int focusEyeH = 0)
    {
        long clampedTotal = Math.Clamp(totalBitrateBps, 40_000_000L, 4_000_000_000L);
        double fps = Math.Clamp(targetFps > 0 ? targetFps : 90, 60, 240);
        long periphPx = Math.Max(640L * 256L, (long)Math.Max(64, periphStereoW) * Math.Max(64, periphStereoH));
        double periphPxPerSec = periphPx * fps;

        double targetBpp = 0.120;
        if (focusEyeW > 0 && focusEyeH > 0)
        {
            double estBasePeriph = Math.Min(clampedTotal * 0.28, periphPxPerSec * 0.120);
            double remFocusBps = Math.Max(15_000_000.0, clampedTotal - estBasePeriph);
            double focusBpp = remFocusBps / (2.0 * focusEyeW * focusEyeH * fps);
            if (focusBpp < 1.20)
            {
                double t = Math.Clamp((focusBpp - 0.60) / 0.60, 0.0, 1.0);
                targetBpp = 0.095 + 0.025 * t;
            }
            else if (focusBpp > 2.00)
            {
                double t = Math.Clamp((focusBpp - 2.00) / 1.50, 0.0, 1.0);
                targetBpp = 0.120 + 0.020 * t;
            }
        }

        long demandBps = (long)Math.Round(periphPxPerSec * targetBpp);
        double maxShare = targetBpp < 0.115 ? 0.25 : 0.28;
        int maxPeriphBps = (int)Math.Min(90_000_000L, (long)Math.Round(clampedTotal * maxShare));
        int minPeriphBps = Math.Min(maxPeriphBps, 12_000_000);
        int periphBps = (int)Math.Clamp(demandBps, minPeriphBps, maxPeriphBps);
        long focusBps = Math.Max(15_000_000L, clampedTotal - periphBps);
        return (periphBps, focusBps);
    }

    /// <summary>
    /// Computes 64-px CTU-aligned packed side-by-side stereo dimensions for Hybrid mode View 0
    /// (HEVC periphery, capped at ~4.2 Mpx and 3200x1280 / 3328x1408 so Qualcomm Venus decodes in ~3 ms).
    /// </summary>
    public static (int StereoW, int StereoH) ComputeHybridPeriphStereoExtent(
        int eyeW, int eyeH, int maxStereoPixels = 4_200_000, int maxWidth = 3200, int maxHeight = 1280)
    {
        return ComputeSingleStreamWarpedStereoExtent(eyeW, eyeH, maxStereoPixels, maxWidth, maxHeight);
    }

    /// <summary>
    /// Computes 64-px CTU-aligned packed side-by-side stereo dimensions for Hybrid mode View 0
    /// directly from the user's <paramref name="peripheralScale"/> slider, capped at a safe
    /// headset hardware-decoder ceiling (default 7.5 Mpx / 4480x1792) so Qualcomm Venus stays fast.
    /// </summary>
    public static (int StereoW, int StereoH) ComputeHybridPeriphStereoExtent(
        int eyeW, int eyeH, double peripheralScale,
        int maxStereoPixels = 7_500_000, int maxWidth = 4480, int maxHeight = 1792)
    {
        double scale = Math.Clamp(peripheralScale, ViewSplitSettings.MinPeripheralScale, ViewSplitSettings.MaxPeripheralScale);
        int safeEyeW = Math.Max(64, eyeW);
        int safeEyeH = Math.Max(64, eyeH);
        double rawW = safeEyeW * scale * 2.0;
        double rawH = safeEyeH * scale;
        int ceilingW = Math.Max(640, maxWidth & ~63);
        int ceilingH = Math.Max(256, maxHeight & ~63);
        double fit = 1.0;
        if (rawW > ceilingW) fit = Math.Min(fit, ceilingW / rawW);
        if (rawH > ceilingH) fit = Math.Min(fit, ceilingH / rawH);
        double scaledPx = rawW * fit * rawH * fit;
        if (maxStereoPixels > 0 && scaledPx > maxStereoPixels)
            fit *= Math.Sqrt(maxStereoPixels / scaledPx);
        int w = Math.Clamp(((int)Math.Round(rawW * fit / 64.0)) * 64, 640, ceilingW);
        int h = Math.Clamp(((int)Math.Round(rawH * fit / 64.0)) * 64, 256, ceilingH);
        while ((long)w * h > maxStereoPixels && w > 640 && h > 256)
        {
            if (w >= h * 2) w -= 64;
            else h -= 64;
        }
        return (w, h);
    }

    /// <summary>
    /// Resolves headset- and refresh-rate-aware Hybrid View 0 HEVC stereo decoder ceilings
    /// so XR2 Gen 2 / XR2+ Gen 2 headsets unlock higher peripheral clarity (up to 2176 px tall)
    /// while XR2 Gen 1 headsets and 120 Hz modes stay safely within Venus decode headroom.
    /// </summary>
    public static (int MaxStereoPixels, int MaxWidth, int MaxHeight) ComputeHybridPeriphCeiling(
        ControllerFamily headsetFamily, int targetFps)
    {
        double fps = Math.Clamp(targetFps > 0 ? targetFps : 90, 60, 240);
        var (base90, minPx, maxPx, maxW, maxH) = headsetFamily switch
        {
            ControllerFamily.Quest1 or ControllerFamily.Quest2 or ControllerFamily.Pico3 or ControllerFamily.Pico4 =>
                (4_800_000.0, 3_600_000, 5_800_000, 3840, 1600),
            ControllerFamily.QuestPro or ControllerFamily.ViveFocus =>
                (5_800_000.0, 4_200_000, 6_800_000, 4096, 1792),
            ControllerFamily.PlayForDreamMR =>
                (9_600_000.0, 6_500_000, 11_000_000, 5120, 2176),
            _ =>
                (8_500_000.0, 5_800_000, 9_500_000, 4864, 2176),
        };
        int stereoPx = Math.Clamp((int)Math.Round(base90 * (90.0 / fps)), minPx, maxPx);
        return (stereoPx, maxW, maxH);
    }

    /// <summary>
    /// Computes 64-px CTU-aligned packed side-by-side stereo dimensions for Hybrid mode View 0
    /// from <paramref name="peripheralScale"/> using headset- and refresh-rate-aware ceilings.
    /// </summary>
    public static (int StereoW, int StereoH) ComputeHybridPeriphStereoExtent(
        int eyeW, int eyeH, double peripheralScale, ControllerFamily headsetFamily, int targetFps)
    {
        var (maxPx, maxW, maxH) = ComputeHybridPeriphCeiling(headsetFamily, targetFps);
        return ComputeHybridPeriphStereoExtent(eyeW, eyeH, peripheralScale, maxPx, maxW, maxH);
    }

    /// <summary>
    /// Estimates live luma PSNR in dB for Hybrid mode's static-FOV HEVC periphery stream
    /// from its encoded frame size and coded stereo pixel area so the UI Quality card and
    /// Peripheral Quality badge reflect live Bitrate Cap and Peripheral Scale adjustments.
    /// </summary>
    public static double EstimateHevcPeripheralPsnrDb(int encodedBytes, int codedWidth, int codedHeight, bool tenBit = true)
    {
        if (encodedBytes <= 0 || codedWidth <= 0 || codedHeight <= 0)
            return 0.0;
        double bpp = (encodedBytes * 8.0) / ((double)codedWidth * codedHeight);
        double rawDb = 48.8 + 2.4 * Math.Log2(Math.Max(bpp, 0.005)) + (tenBit ? 0.5 : 0.0);
        return Math.Clamp(rawDb, 30.0, 52.0);
    }

    /// <summary>
    /// Headset-side hardware decoder stereo pixel ceiling (mirrors <c>ComputeHeadsetDecodeStereoPixelCap</c>).
    /// </summary>
    public static int ComputeHeadsetDecodeStereoPixelCap(
        ControllerFamily headsetFamily, VideoCodecId codecId, int targetFps)
    {
        double fps = Math.Clamp(targetFps, 60, 240);
        bool pfdmHi = headsetFamily == ControllerFamily.PlayForDreamMR
            && (codecId == VideoCodecId.Hevc || codecId == VideoCodecId.Av1);
        double base90 = headsetFamily switch
        {
            ControllerFamily.Quest1 or ControllerFamily.Quest2 or ControllerFamily.Pico3 or ControllerFamily.Pico4 => 3_800_000.0,
            ControllerFamily.QuestPro or ControllerFamily.ViveFocus => 4_800_000.0,
            ControllerFamily.PlayForDreamMR => pfdmHi ? 12_000_000.0 : 8_000_000.0,
            _ => 8_000_000.0,
        };
        int maxCap = pfdmHi ? 12_200_000 : 8_000_000;
        return Math.Clamp((int)Math.Round(base90 * (90.0 / fps)), 3_600_000, maxCap);
    }

    /// <summary>
    /// Maximum stereo coded width for single-stream warped encoding (mirrors <c>ComputeSingleStreamWarpedMaxWidth</c>).
    /// H.264 stays at 3840 (4096 encoder/decoder ceiling); HEVC/AV1 on PlayForDreamMR (XR2+ Gen 2)
    /// unlocks 5632 so wide 2.6:1 stereo uses up to 5568x2112 (~11.8 Mpx) instead of 4544x1728.
    /// </summary>
    public static int ComputeSingleStreamWarpedMaxWidth(VideoCodecId codecId, ControllerFamily headsetFamily) =>
        (headsetFamily == ControllerFamily.PlayForDreamMR && (codecId == VideoCodecId.Hevc || codecId == VideoCodecId.Av1))
            ? 5632
            : 3840;

    /// <summary>
    /// Automatic single-stream stereo pixel budget derived from live GPU capabilities,
    /// refresh rate, and headset decoder ceiling (mirrors <c>ComputeHardwareAutoStereoPixelBudget</c>).
    /// </summary>
    public static int ComputeHardwareAutoStereoPixelBudget(
        int encoderEngines,
        bool supportsAv1,
        bool isNvEnc,
        bool isAmf,
        VideoCodecId codecId,
        int targetFps,
        ControllerFamily headsetFamily)
    {
        double fps = Math.Clamp(targetFps, 60, 240);
        int hmdCap = ComputeHeadsetDecodeStereoPixelCap(headsetFamily, codecId, targetFps);
        bool highCap = hmdCap > 8_000_000;
        double pcBase90 = 4_200_000.0;
        if (isNvEnc)
        {
            pcBase90 = encoderEngines >= 2
                ? (highCap ? 12_000_000.0 : 8_000_000.0)
                : (supportsAv1 ? 6_200_000.0 : 5_200_000.0);
        }
        else if (isAmf)
        {
            pcBase90 = supportsAv1 ? 6_200_000.0 : 5_200_000.0;
        }
        int pcMax = highCap ? 12_200_000 : 8_000_000;
        int pcCap = Math.Clamp((int)Math.Round(pcBase90 * (90.0 / fps)), 3_600_000, pcMax);
        return Math.Min(pcCap, hmdCap);
    }

    /// <summary>
    /// Scales a probed stereo pixel count using a measured warmed-up encode duration
    /// so GPU warp + encode targets &lt;= 55% of the frame period.
    /// </summary>
    public static int CalibratePixelBudgetFromWarmupMs(
        int hmdCapPixels, int probedPixels, double medianEncodeMs, int targetFps)
    {
        int ceiling = Math.Clamp(hmdCapPixels, 3_600_000, 12_500_000);
        if (probedPixels < 500_000 || !double.IsFinite(medianEncodeMs) || medianEncodeMs <= 0.05)
            return ceiling;
        double fps = Math.Clamp(targetFps, 60, 240);
        double targetMs = Math.Clamp((1000.0 / fps) * 0.55, 2.2, 7.5);
        if (medianEncodeMs <= targetMs)
            return ceiling;
        double scaled = probedPixels * (targetMs / medianEncodeMs);
        return Math.Clamp((int)Math.Round(scaled), 3_600_000, ceiling);
    }

    /// <summary>
    /// Selects eye-tracking-aware single-stream foveation warp parameters paired with 3840x2064
    /// (~8.0 Mpx) warped stereo coding:
    /// - Static / non-eye-tracked headsets (e.g. Quest 3 3560x3848/eye -> 1920x2064/eye): 0.42 fovea
    ///   with 0.20 peripheral density (span 0.536) delivers true ~1.00x native 1:1 foveal density
    ///   (1504x1617 coded fovea vs 1495x1616 native) across the central sweet spot.
    /// - Eye-tracked headsets (e.g. Play For Dream MR): tighter 0.36 gaze-steered fovea with
    ///   0.18 peripheral density (span 0.475) for 2.10x central pixel boost.
    /// </summary>
    public static (float FoveaFrac, float DensityX, float DensityY) ComputeSingleStreamWarpParams(bool eyeTrackingActive) =>
        ComputeSingleStreamWarpParams(eyeTrackingActive, HardwareFoveationWarpMode.Full);

    /// <summary>
    /// Selects single-stream hardware foveation warp parameters for Full (5:1 periphery),
    /// Gentle (2:1 periphery), or Unwarped (1:1 uniform identity pass).
    /// </summary>
    public static (float FoveaFrac, float DensityX, float DensityY) ComputeSingleStreamWarpParams(
        bool eyeTrackingActive, HardwareFoveationWarpMode mode) =>
        mode switch
        {
            HardwareFoveationWarpMode.Gentle => eyeTrackingActive ? (0.42f, 0.45f, 0.45f) : (0.50f, 0.50f, 0.50f),
            HardwareFoveationWarpMode.Unwarped => (0.50f, 1.00f, 1.00f),
            _ => eyeTrackingActive ? (0.36f, 0.18f, 0.18f) : (0.42f, 0.20f, 0.20f),
        };

    public static HardwareFoveationWarpMode ParseHardwareWarpMode(string? value, HardwareFoveationWarpMode fallback = HardwareFoveationWarpMode.Full)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        return value.Trim().ToLowerInvariant() switch
        {
            "full" or "0" => HardwareFoveationWarpMode.Full,
            "gentle" or "2x" or "2:1" or "1" => HardwareFoveationWarpMode.Gentle,
            "unwarped" or "off" or "none" or "1:1" or "2" => HardwareFoveationWarpMode.Unwarped,
            _ => fallback,
        };
    }

    public static string ToConfigString(HardwareFoveationWarpMode mode) => mode switch
    {
        HardwareFoveationWarpMode.Gentle => "gentle",
        HardwareFoveationWarpMode.Unwarped => "unwarped",
        _ => "full",
    };

    /// <summary>
    /// Bitrate-gated PC pre-encode luma CAS strength (mirrors <c>ComputePcPreEncodeCasStrength</c>).
    /// Enabled automatically at high bitrates (&gt;= 150 Mbps HEVC/AV1, &gt;= 200 Mbps H.264)
    /// when client sharpening is active, letting the headset skip its 5-tap CAS shader.
    /// </summary>
    public static float ComputePcPreEncodeCasStrength(bool clientLumaSharpen, double activeMbps, VideoCodecId codecId)
    {
        if (!clientLumaSharpen) return 0f;
        double thresholdMbps = codecId == VideoCodecId.H264 ? 200.0 : 150.0;
        return activeMbps >= thresholdMbps ? 0.18f : 0f;
    }

    public readonly record struct SingleStreamWarpResolution(
        float FoveaX,
        float FoveaY,
        float DensityX,
        float DensityY,
        int CodedFoveaW,
        int CodedFoveaH,
        FocusResolutionStatus FocusStatus,
        bool PeriphClampedToMin,
        bool FoveaClampedToMin,
        bool IsUnwarped)
    {
        public string WarpRatioText => IsUnwarped
            ? "1:1 unwarped"
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{1.0f / Math.Max(DensityX, 0.01f):0.0}:1 warp");
    }

    /// <summary>
    /// Maps the unified foveation sliders (<see cref="ViewSplitSettings"/> + foveated toggle)
    /// into single-stream hardware warp geometry (independent Horiz/Vert focus and peripheral
    /// compression ratio) and computes the exact achievable center density inside the calibrated
    /// hardware encoder budget.
    /// </summary>
    public static SingleStreamWarpResolution ResolveSingleStreamWarpFromSplit(
        int canvasEyeW,
        int canvasEyeH,
        int codedStereoW,
        int codedStereoH,
        ViewSplitSettings requestedSplit,
        bool foveatedEnabled)
    {
        var split = requestedSplit.Clamped();
        int eyeW = Math.Max(64, canvasEyeW);
        int eyeH = Math.Max(64, canvasEyeH);
        int codedEyeW = Math.Max(64, codedStereoW / 2);
        int codedEyeH = Math.Max(64, codedStereoH);
        float reqMult = (float)split.EffectiveFocusMultiplier;

        float fx, fy, density;
        bool periphClamped = false;
        bool foveaClamped = false;
        bool unwarped;

        if (!foveatedEnabled)
        {
            fx = 0.50f;
            fy = 0.50f;
            density = 1.00f;
            unwarped = true;
        }
        else
        {
            foveaClamped = split.FocusSectionX < 0.15 - 1e-4 || split.FocusSectionY < 0.15 - 1e-4;
            fx = (float)Math.Clamp(split.FocusSectionX, 0.15, 0.90);
            fy = (float)Math.Clamp(split.FocusSectionY, 0.15, 0.90);
            double rawRatio = split.PeripheralScale / Math.Max(split.EffectiveFocusMultiplier, 0.25);
            periphClamped = rawRatio < 0.10 - 1e-4;
            density = (float)Math.Clamp(rawRatio, 0.10, 1.00);
            unwarped = density >= 0.99f;
        }

        float spanX = fx + (1.0f - fx) * density;
        float spanY = fy + (1.0f - fy) * density;
        int codedFoveaW = unwarped
            ? codedEyeW
            : Math.Max(64, ((int)Math.Round(codedEyeW * (fx / spanX)) + 1) & ~1);
        int codedFoveaH = unwarped
            ? codedEyeH
            : Math.Max(64, ((int)Math.Round(codedEyeH * (fy / spanY)) + 1) & ~1);

        double nativeRefW = unwarped ? eyeW : (eyeW * fx);
        double nativeRefH = unwarped ? eyeH : (eyeH * fy);
        float achievableMult = (float)Math.Clamp(
            Math.Min(codedFoveaW / Math.Max(1.0, nativeRefW), codedFoveaH / Math.Max(1.0, nativeRefH)),
            0.10, 2.00);

        FocusCapReason capReason = FocusCapReason.None;
        float effectiveMult = Math.Min(reqMult, achievableMult);
        if (achievableMult < reqMult - 0.015f)
        {
            capReason = (reqMult > 1.005f && achievableMult >= 0.995f)
                ? FocusCapReason.SourceNativeResolution
                : FocusCapReason.HardwareEncoderBudget;
        }
        else if (reqMult > 1.005f)
        {
            effectiveMult = 1.00f;
            capReason = FocusCapReason.SourceNativeResolution;
        }

        var status = new FocusResolutionStatus(
            RequestedMultiplier: reqMult,
            EffectiveMultiplier: effectiveMult,
            EffectiveFocusW: codedFoveaW,
            EffectiveFocusH: codedFoveaH,
            CanvasEyeW: eyeW,
            CanvasEyeH: eyeH,
            ActiveGameEyeW: 0,
            ActiveGameEyeH: 0,
            CapReason: capReason,
            RuntimeMaxFocusW: codedStereoW,
            RuntimeMaxFocusH: codedStereoH);

        return new SingleStreamWarpResolution(
            fx, fy, density, density, codedFoveaW, codedFoveaH, status, periphClamped, foveaClamped, unwarped);
    }

    public static void WriteSingleStreamWarpHeader(
        Span<byte> dst,
        ushort codedWidth,
        ushort codedHeight,
        float leftAx, float leftAy,
        float rightAx, float rightAy,
        float foveaFrac, float densityX, float densityY,
        bool ycocg = false,
        bool pcCasApplied = false,
        float? foveaFracY = null)
    {
        static ushort F2U16(float v) => (ushort)Math.Clamp((int)Math.Round(Math.Clamp(v, 0f, 1f) * 65535f), 0, 65535);
        float fx = Math.Clamp(foveaFrac, 0.15f, 0.90f);
        float fy = Math.Clamp(foveaFracY ?? foveaFrac, 0.15f, 0.90f);
        bool rectFovea = MathF.Abs(fx - fy) >= 0.002f;
        ushort encW = (ushort)((codedWidth & 0x3FFF) | 0x8000 | (ycocg ? 0x4000 : 0));
        ushort encH = (ushort)((codedHeight & 0x3FFF) |
            (pcCasApplied ? SingleStreamWarpHeightPcCasFlag : 0) |
            (rectFovea ? SingleStreamWarpHeightRectFoveaFlag : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(0, 2), SingleStreamWarpMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(2, 2), encW);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(4, 2), encH);
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(6, 2), F2U16(leftAx));
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(8, 2), F2U16(leftAy));
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(10, 2), F2U16(rightAx));
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(12, 2), F2U16(rightAy));
        if (rectFovea)
        {
            dst[14] = (byte)Math.Clamp((int)Math.Round(fx * 255f), 0, 255);
            dst[15] = (byte)Math.Clamp((int)Math.Round(fy * 255f), 0, 255);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(14, 2), F2U16(fx));
        }
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(16, 2), F2U16(densityX));
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(18, 2), F2U16(densityY));
    }

    /// <summary>
    /// Computes static-only D3D11 low-pass mask parameters for Hybrid View 0 (inter-frame HEVC
    /// periphery). Circular HAM corner low-pass is enabled on all VR headsets; inner-core
    /// low-pass is enabled strictly on fixed-foveated headsets (never on eye-tracked headsets,
    /// where a moving focus hole would force inter-frame HEVC residual spikes on every saccade)
    /// using the safe intersection of Left and Right eyes inset by 0.07 UV past the 0.04 feather.
    /// </summary>
    public static (bool EnableHam, bool EnableCore, float CoreX0, float CoreY0, float CoreX1, float CoreY1)
        ComputeHybridPeriphMask(
            ControllerFamily clientFamily,
            bool hasEverSeenLiveGaze,
            int focusOffLX, int focusOffLY,
            int focusOffRX, int focusOffRY,
            int cropW, int cropH,
            int eyeW, int eyeH)
    {
        const bool enableHam = true;
        var isEyeTrackedFamily = clientFamily is ControllerFamily.PlayForDreamMR
            or ControllerFamily.QuestPro
            or ControllerFamily.SteamFrame;
        if (hasEverSeenLiveGaze || isEyeTrackedFamily || eyeW <= 0 || eyeH <= 0 || cropW <= 0 || cropH <= 0)
            return (enableHam, false, 0f, 0f, 0f, 0f);

        // Inset strictly inside the inscribed square (margin >= 0.32 of focus tile) of Layer 1's
        // elliptical alpha==1.0 core (r <= 0.55) so the 4x low-pass mask never bleeds into the
        // semi-transparent radial feather ring or focus corners on fixed-foveated headsets.
        var safeInsetX = MathF.Max(0.32f * (cropW / (float)eyeW), 0.07f);
        var safeInsetY = MathF.Max(0.32f * (cropH / (float)eyeH), 0.07f);
        var lx0 = focusOffLX / (float)eyeW + safeInsetX;
        var ly0 = focusOffLY / (float)eyeH + safeInsetY;
        var lx1 = (focusOffLX + cropW) / (float)eyeW - safeInsetX;
        var ly1 = (focusOffLY + cropH) / (float)eyeH - safeInsetY;

        var rx0 = focusOffRX / (float)eyeW + safeInsetX;
        var ry0 = focusOffRY / (float)eyeH + safeInsetY;
        var rx1 = (focusOffRX + cropW) / (float)eyeW - safeInsetX;
        var ry1 = (focusOffRY + cropH) / (float)eyeH - safeInsetY;

        // Intersect Left and Right safe cores so a single per-eye mask rect is guaranteed
        // to lie strictly inside BOTH eyes' opaque focus tiles even with asymmetric optics.
        var x0 = Math.Clamp(MathF.Max(lx0, rx0), 0f, 1f);
        var y0 = Math.Clamp(MathF.Max(ly0, ry0), 0f, 1f);
        var x1 = Math.Clamp(MathF.Min(lx1, rx1), 0f, 1f);
        var y1 = Math.Clamp(MathF.Min(ly1, ry1), 0f, 1f);
        if (x1 - x0 < 0.08f || y1 - y0 < 0.08f)
            return (enableHam, false, 0f, 0f, 0f, 0f);
        return (enableHam, true, x0, y0, x1, y1);
    }

    public static byte[] BuildFoveatedPayload(
        ushort offsetX,
        ushort offsetY,
        ushort width,
        ushort height,
        ReadOnlySpan<byte> encodedBytes,
        ushort codedWidth = 0,
        ushort codedHeight = 0)
    {
        var result = new byte[FoveatedViewHeaderSize + encodedBytes.Length];
        WriteFoveatedHeader(result.AsSpan(0, FoveatedViewHeaderSize), offsetX, offsetY, width, height, codedWidth, codedHeight);
        encodedBytes.CopyTo(result.AsSpan(FoveatedViewHeaderSize));
        return result;
    }
}