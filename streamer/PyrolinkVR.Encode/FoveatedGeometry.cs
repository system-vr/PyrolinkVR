using System.Buffers.Binary;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode;

public enum FocusCapReason
{
    None = 0,
    GameRenderResolution = 1,   // Requested > 1.00x while in-game (capped at 1.00x of L0 game eye)
    SourceNativeResolution = 2, // Requested > 1.00x in compositor-only mode (capped at 1.00x canvas)
    HeadsetGpuGovernor = 3,     // Stepped down by ClientGpuGovernor to hold target Hz
    HeadsetSwapchainMax = 4     // Clamped by OpenXR runtime maxImageRectWidth/Height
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
            _ => string.Empty
        };
    }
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
        // Focus-priority allocation and the active Focus-priority split, capped at 78% per eye
        // so periphery keeps >= 22% budget and never falls into wavelet shimmering.
        var (_, nomFocusCap) = ComputeFoveatedCapsFocusPriority(
            Math.Max(8192, configuredBudgetBytes / 2), periphW, periphH, focusW, focusH);
        var (priorityPeriph, priorityFocus) = ComputeFoveatedCapsFocusPriority(
            perEyeBudget, periphW, periphH, focusW, focusH);
        long abrPeriphPx = (long)Math.Max(1, periphW) * Math.Max(1, periphH);
        int abrPeriphFloor = ComputePeriphFloorBytes(perEyeBudget, abrPeriphPx, 0.29);
        var maxFocusBytes = Math.Max(4096, ComputeMaxFocusBytes(
            perEyeBudget, abrPeriphFloor, 4096, focusW, focusH, periphW, periphH));
        var maxFocusLeavingPeriphFloor = Math.Max(4096, (perEyeBudget - 4096) & ~3);
        var targetFocus = Math.Max(priorityFocus, Math.Min(nomFocusCap, maxFocusBytes));
        var focusCap = Math.Clamp(targetFocus, 4096, Math.Min(maxFocusBytes, maxFocusLeavingPeriphFloor)) & ~3;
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
        float baseEdge = liveGaze ? 0.50f : 0.55f;
        float radius = Math.Clamp(0.68f / MathF.Sqrt(sectionRatio), 0.62f, 0.80f);
        float edgeWeight = Math.Clamp(baseEdge / sectionRatio, 0.55f, 1.00f);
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
    public static float UpdatePeripheralCapUtilEma(float currentEma, int actualLeftBytes, int actualRightBytes, int periphCapBytes)
    {
        if (periphCapBytes <= 0)
            return currentEma;
        var util = Math.Clamp((actualLeftBytes + actualRightBytes) / (2.0f * periphCapBytes), 0.50f, 1.05f);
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

    public const ushort CodedHeightChroma444Flag = 0x8000;
    public const ushort CodedHeightSkipFlag = 0x4000;
    public const ushort CodedHeightMask = 0x3FFF;

    public static ushort DecodeCodedHeight(ushort rawCodedHeight, out bool chroma444) =>
        DecodeCodedHeight(rawCodedHeight, out chroma444, out _);

    public static ushort DecodeCodedHeight(ushort rawCodedHeight, out bool chroma444, out bool skip)
    {
        chroma444 = (rawCodedHeight & CodedHeightChroma444Flag) != 0;
        skip = (rawCodedHeight & CodedHeightSkipFlag) != 0;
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
        bool skip = false)
    {
        var effCodedH = (ushort)(((codedHeight == 0 ? height : codedHeight) & CodedHeightMask)
            | (chroma444 ? CodedHeightChroma444Flag : 0)
            | (skip ? CodedHeightSkipFlag : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(0, 2), offsetX);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(2, 2), offsetY);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(4, 2), width);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(6, 2), height);
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(8, 2), codedWidth == 0 ? width : codedWidth);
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
        bool skip = false)
    {
        if (buffer is null || buffer.Length < minBytes)
            buffer = new byte[minBytes];
        WriteFoveatedHeader(buffer.AsSpan(0, FoveatedViewHeaderSize), offsetX, offsetY, width, height, codedWidth, codedHeight, chroma444, skip);
    }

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