using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace PyrolinkVR.Platform;

public static partial class SessionBundleHealthAnalyzer
{
    [GeneratedRegex(@"pose:\s+matched\s+(?<matched>\d+),\s*fell\s+back\s+(?<fallback>\d+)\s*\(of\s+(?<total>\d+)\s+presented\)", RegexOptions.IgnoreCase)]
    private static partial Regex PoseMatchRegex();

    [GeneratedRegex(@"jitter-buf:.*?(?:enabled\s+extra\s+depth\s*\(\s*0\s*->\s*1|depth\s*0\s*->\s*1)", RegexOptions.IgnoreCase)]
    private static partial Regex JitterBufLatchRegex();

    [GeneratedRegex(@"hand\s+tracker\s+(?:left|right):.*anchor=identity", RegexOptions.IgnoreCase)]
    private static partial Regex HandAnchorIdentityRegex();

    [GeneratedRegex(@"new\s+frames\s+(?<presented>\d+),\s*repeats\s+(?<repeats>\d+),\s*dropped\s+(?<dropped>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ClientFramesRegex();

    [GeneratedRegex(@"rtt\s+mean\s+(?<mean>\d+(?:\.\d+)?)\s*(?:ms\s*)?max\s+(?<max>\d+(?:\.\d+)?)\s*ms", RegexOptions.IgnoreCase)]
    private static partial Regex ClientRttRegex();

    [GeneratedRegex(@"decode\s+(?<dec>\d+(?:\.\d+)?)\s*(?:ms)?[,/\s]+draw\s+(?<draw>\d+(?:\.\d+)?)\s*ms", RegexOptions.IgnoreCase)]
    private static partial Regex ClientGpuRegex();

    [GeneratedRegex(@"DirectMode::Present:\s+.*AcquireSync\s+failed", RegexOptions.IgnoreCase)]
    private static partial Regex DirectModeAcquireSyncFailedRegex();

    [GeneratedRegex(@"headset(?::|\s{2,})\s*(?<name>[^(\[\r\n,]+)", RegexOptions.IgnoreCase)]
    private static partial Regex StreamerHeadsetRegex();

    [GeneratedRegex(@"(?<hz>\d+)\s*Hz", RegexOptions.IgnoreCase)]
    private static partial Regex StreamerHzRegex();

    [GeneratedRegex(@"cap\s+(?<cap>\d+)\s*Mbps", RegexOptions.IgnoreCase)]
    private static partial Regex StreamerCapRegex();

    [GeneratedRegex(@"abr\s+(?<active>\d+)\s*(?:/\s*(?<cap>\d+)\s*)?Mbps", RegexOptions.IgnoreCase)]
    private static partial Regex StreamerAbrRegex();

    [GeneratedRegex(@"\babr\s+\d+\s+Mbps\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex StreamerAbrCutEventRegex();

    [GeneratedRegex(@"gpu\s+codec\s{2,}(?<gpu>[^(\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex StreamerGpuCodecRegex();

    [GeneratedRegex(@"\beyes\s{2,}(?<res>\d+x\d+)\s+each", RegexOptions.IgnoreCase)]
    private static partial Regex StreamerEyesRegex();

    [GeneratedRegex(@"(?:foveated|hybrid)\s{2,}periph\s+(?<periph>\d+x\d+)[^\r\n]*?\+\s*focus\s+(?<focus>\d+x\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex StreamerFoveatedInitRegex();

    [GeneratedRegex(@"(?:foveated|hybrid)\s{2,}periph\s+resized\s*->\s*(?<periph>\d+x\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex StreamerPeriphResizedRegex();

    [GeneratedRegex(@"foveated\s{2,}(?:hybrid\s+)?focus\s+resized\s*->\s*(?<focus>\d+x\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex StreamerFocusResizedRegex();

    [GeneratedRegex(@"\bcolor\s+(?<color>[A-Za-z0-9._-]+),\s*bitstream\s+(?<bitstream>[A-Za-z0-9+._-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex StreamerColorBitstreamRegex();

    [GeneratedRegex(@"sharpness:\s*compositor_filter=(?<comp>on|off)\s+client_luma_sharpen=(?<luma>on|off)", RegexOptions.IgnoreCase)]
    private static partial Regex ClientSharpnessRegex();

    [GeneratedRegex(@"gpu\s+gov\s{2,}.*?stepping\s+", RegexOptions.IgnoreCase)]
    private static partial Regex StreamerGpuGovStepDownRegex();

    [GeneratedRegex(@"compositor:\s*auto-governor\s+stepped\s+down", RegexOptions.IgnoreCase)]
    private static partial Regex ClientCompositorStepDownRegex();

    public static SessionHealthReport AnalyzeDirectory(
        string bundleDir,
        IReadOnlyList<SessionHealthFinding>? liveSessionHistory = null,
        DateTimeOffset? now = null,
        string? headsetName = null,
        int? refreshHz = null,
        int? bitrateMbps = null,
        int? durationSeconds = null)
    {
        var byCode = new Dictionary<string, SessionHealthFinding>(StringComparer.Ordinal);

        if (liveSessionHistory != null)
        {
            foreach (var f in liveSessionHistory)
                byCode[f.Code] = f;
        }

        SessionSummaryMetrics? summary = null;
        string clientLog = Path.Combine(bundleDir, "pyrolinkvr-client.log.txt");
        if (File.Exists(clientLog))
        {
            summary = AnalyzeClientLog(File.ReadLines(clientLog), byCode);
        }
        else
        {
            byCode["ENV_CLIENT_LOG_MISSING"] = new SessionHealthFinding(
                Code: "ENV_CLIENT_LOG_MISSING",
                Severity: HealthSeverity.Info,
                Category: HealthCategory.Environment,
                Title: "Headset Log Not Captured",
                Detail: "The headset disconnected before uploading its client log; only host-side metrics are shown.");
        }

        string vrServerLog = Path.Combine(bundleDir, "vrserver.txt");
        if (File.Exists(vrServerLog))
            AnalyzeVrServerLog(File.ReadLines(vrServerLog), byCode);

        string streamerLog = Path.Combine(bundleDir, "streamer.log");
        int? abrCuts = null;
        string? hostGpu = null;
        string? eyeRes = null;
        string? periphRes = null;
        string? focusRes = null;
        string? colorSpace = null;
        string? bitstream = null;
        int dynPeriphResizes = 0;
        int hostGpuStepdowns = 0;
        if (File.Exists(streamerLog))
        {
            var streamerLines = File.ReadAllLines(streamerLog);
            var (logHeadset, logHz, logCap, logAbrCuts) = AnalyzeStreamerLog(streamerLines, byCode);
            headsetName ??= logHeadset;
            refreshHz ??= logHz;
            bitrateMbps ??= logCap;
            abrCuts = logAbrCuts;
            (hostGpu, eyeRes, periphRes, focusRes, colorSpace, bitstream, dynPeriphResizes, hostGpuStepdowns) =
                AnalyzeStreamerVisuals(streamerLines);
        }

        int totalStepdowns = hostGpuStepdowns + (summary?.GpuGovernorStepdowns ?? 0);
        bool hasVisuals = hostGpu is not null || eyeRes is not null || periphRes is not null ||
                          focusRes is not null || colorSpace is not null || bitstream is not null ||
                          dynPeriphResizes > 0 || totalStepdowns > 0;

        if (summary is not null || headsetName is not null || refreshHz is not null || bitrateMbps is not null || abrCuts is not null || durationSeconds is not null || hasVisuals)
        {
            summary = (summary ?? new SessionSummaryMetrics()) with
            {
                HeadsetName = headsetName ?? summary?.HeadsetName,
                RefreshHz = refreshHz ?? summary?.RefreshHz,
                BitrateMbps = bitrateMbps ?? summary?.BitrateMbps,
                DurationSeconds = durationSeconds ?? summary?.DurationSeconds,
                AbrCuts = abrCuts ?? summary?.AbrCuts,
                HostGpu = hostGpu ?? summary?.HostGpu,
                EyeResolution = eyeRes ?? summary?.EyeResolution,
                PeriphResolution = periphRes ?? summary?.PeriphResolution,
                FocusResolution = focusRes ?? summary?.FocusResolution,
                ColorSpace = colorSpace ?? summary?.ColorSpace,
                Bitstream = bitstream ?? summary?.Bitstream,
                DynamicPeriphResizes = dynPeriphResizes > 0 ? dynPeriphResizes : summary?.DynamicPeriphResizes,
                GpuGovernorStepdowns = totalStepdowns > 0 ? totalStepdowns : summary?.GpuGovernorStepdowns,
            };
        }

        var ordered = byCode.Values
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.Category)
            .ThenBy(f => f.Code, StringComparer.Ordinal)
            .ToArray();

        return new SessionHealthReport(
            SessionHealthReport.ComputeOverall(ordered),
            now ?? DateTimeOffset.UtcNow,
            ordered,
            summary);
    }

    public static (string? HeadsetName, int? RefreshHz, int? BitrateMbps, int? AbrCuts) AnalyzeStreamerLog(
        IEnumerable<string> lines,
        Dictionary<string, SessionHealthFinding>? findings = null)
    {
        string? headset = null;
        int? hz = null;
        int? capMbps = null;
        int abrCuts = 0;
        bool sawAbr = false;
        bool nonSteamVrOpenXr = false;

        foreach (var line in lines)
        {
            if (line.Contains("ActiveRuntime is NOT SteamVR:", StringComparison.OrdinalIgnoreCase))
                nonSteamVrOpenXr = true;
            if (headset is null)
            {
                var hm = StreamerHeadsetRegex().Match(line);
                if (hm.Success)
                {
                    var name = hm.Groups["name"].Value.Trim();
                    if (!string.IsNullOrEmpty(name))
                        headset = name;
                }
            }

            if (hz is null)
            {
                var hzm = StreamerHzRegex().Match(line);
                if (hzm.Success && int.TryParse(hzm.Groups["hz"].Value, out var parsedHz) && parsedHz >= 45 && parsedHz <= 240)
                    hz = parsedHz;
            }

            var cm = StreamerCapRegex().Match(line);
            if (cm.Success && int.TryParse(cm.Groups["cap"].Value, out var parsedCap) && parsedCap > 0)
                capMbps = parsedCap;

            var am = StreamerAbrRegex().Match(line);
            if (am.Success)
            {
                sawAbr = true;
                if (am.Groups["cap"].Success && int.TryParse(am.Groups["cap"].Value, out var inlineCap) && inlineCap > 0)
                    capMbps = inlineCap;
            }

            if (StreamerAbrCutEventRegex().IsMatch(line))
            {
                sawAbr = true;
                abrCuts++;
            }
        }

        if (nonSteamVrOpenXr && findings is not null)
        {
            findings["ENV_OPENXR_RUNTIME_MISMATCH"] = new SessionHealthFinding(
                Code: "ENV_OPENXR_RUNTIME_MISMATCH",
                Severity: HealthSeverity.Warning,
                Category: HealthCategory.Environment,
                Title: "OpenXR runtime is not SteamVR",
                Detail: "Windows ActiveRuntime is not set to SteamVR (e.g. Meta Link or VDXR is active). OpenXR titles such as MSFS 2024 will render a black screen or non-tracking mirror.",
                Recommendation: "Set SteamVR as the active OpenXR runtime in SteamVR Settings -> OpenXR.");
        }

        return (headset, hz, capMbps, sawAbr || capMbps is not null ? abrCuts : (int?)null);
    }

    public static (
        string? HostGpu,
        string? EyeResolution,
        string? PeriphResolution,
        string? FocusResolution,
        string? ColorSpace,
        string? Bitstream,
        int DynamicPeriphResizes,
        int GpuGovernorStepdowns) AnalyzeStreamerVisuals(IEnumerable<string> lines)
    {
        string? hostGpu = null;
        string? eyeRes = null;
        string? periphRes = null;
        string? focusRes = null;
        string? colorSpace = null;
        string? bitstream = null;
        int dynPeriphResizes = 0;
        int gpuStepdowns = 0;

        foreach (var line in lines)
        {
            if (hostGpu is null)
            {
                var gm = StreamerGpuCodecRegex().Match(line);
                if (gm.Success)
                {
                    var val = gm.Groups["gpu"].Value.Trim();
                    if (!string.IsNullOrEmpty(val))
                        hostGpu = val;
                }
            }

            if (eyeRes is null)
            {
                var em = StreamerEyesRegex().Match(line);
                if (em.Success)
                    eyeRes = em.Groups["res"].Value.Trim();
            }

            if (colorSpace is null || bitstream is null)
            {
                var cbm = StreamerColorBitstreamRegex().Match(line);
                if (cbm.Success)
                {
                    colorSpace ??= cbm.Groups["color"].Value.Trim();
                    bitstream ??= cbm.Groups["bitstream"].Value.Trim();
                }
            }

            var fm = StreamerFoveatedInitRegex().Match(line);
            if (fm.Success)
            {
                periphRes = fm.Groups["periph"].Value.Trim();
                focusRes = fm.Groups["focus"].Value.Trim();
            }

            var prm = StreamerPeriphResizedRegex().Match(line);
            if (prm.Success)
            {
                periphRes = prm.Groups["periph"].Value.Trim();
                if (line.Contains("(dynamic", StringComparison.OrdinalIgnoreCase))
                    dynPeriphResizes++;
            }

            var frm = StreamerFocusResizedRegex().Match(line);
            if (frm.Success)
                focusRes = frm.Groups["focus"].Value.Trim();

            if (StreamerGpuGovStepDownRegex().IsMatch(line))
                gpuStepdowns++;
        }

        return (hostGpu, eyeRes, periphRes, focusRes, colorSpace, bitstream, dynPeriphResizes, gpuStepdowns);
    }

    public static SessionSummaryMetrics? AnalyzeClientLog(IEnumerable<string> lines, Dictionary<string, SessionHealthFinding> findings)
    {
        long totalPoses = 0;
        long totalFallbacks = 0;
        int jitterLatches = 0;
        long? framesPresented = null, framesDropped = null, repeatFrames = null;
        double? rttMeanMs = null, rttMaxMs = null, decMeanMs = null, drawMeanMs = null;
        string? sharpness = null;
        int clientStepdowns = 0;

        foreach (var line in lines)
        {
            var sm = ClientSharpnessRegex().Match(line);
            if (sm.Success)
                sharpness = $"comp={sm.Groups["comp"].Value.ToLowerInvariant()}, luma={sm.Groups["luma"].Value.ToLowerInvariant()}";

            if (ClientCompositorStepDownRegex().IsMatch(line))
                clientStepdowns++;
            var m = PoseMatchRegex().Match(line);
            if (m.Success
                && long.TryParse(m.Groups["total"].Value, out long total)
                && long.TryParse(m.Groups["matched"].Value, out long matched))
            {
                long fb = m.Groups["fallback"].Success && long.TryParse(m.Groups["fallback"].Value, out long parsedFb)
                    ? parsedFb
                    : Math.Max(0, total - matched);
                // Client logs cumulative session totals every ~2s; overwrite rather than summing.
                totalPoses = total;
                totalFallbacks = fb;
            }

            if (JitterBufLatchRegex().IsMatch(line))
                jitterLatches++;

            var fm = ClientFramesRegex().Match(line);
            if (fm.Success && long.TryParse(fm.Groups["presented"].Value, out var fp) && long.TryParse(fm.Groups["dropped"].Value, out var fd))
            {
                framesPresented = fp;
                framesDropped = fd;
                if (fm.Groups["repeats"].Success && long.TryParse(fm.Groups["repeats"].Value, out var rep))
                    repeatFrames = rep;
            }

            var rm = ClientRttRegex().Match(line);
            if (rm.Success && double.TryParse(rm.Groups["mean"].Value, System.Globalization.CultureInfo.InvariantCulture, out var rmean))
            {
                rttMeanMs = rmean;
                if (rm.Groups["max"].Success && double.TryParse(rm.Groups["max"].Value, System.Globalization.CultureInfo.InvariantCulture, out var rmax))
                    rttMaxMs = rmax;
            }

            var gm = ClientGpuRegex().Match(line);
            if (gm.Success
                && double.TryParse(gm.Groups["dec"].Value, System.Globalization.CultureInfo.InvariantCulture, out var dm)
                && double.TryParse(gm.Groups["draw"].Value, System.Globalization.CultureInfo.InvariantCulture, out var drm))
            {
                decMeanMs = dm;
                drawMeanMs = drm;
            }
        }

        if (totalPoses >= 200 && totalFallbacks > 0)
        {
            double pct = (100.0 * totalFallbacks) / totalPoses;
            if (pct > 0.5)
            {
                findings["TRK_POSE_FALLBACKS"] = new SessionHealthFinding(
                    Code: "TRK_POSE_FALLBACKS",
                    Severity: pct > 2.0 ? HealthSeverity.Critical : HealthSeverity.Warning,
                    Category: HealthCategory.Tracking,
                    Title: $"Pose Fallbacks Detected ({pct:F1}%)",
                    Detail: $"{totalFallbacks:N0} of {totalPoses:N0} frames fell back to unpredicted/stale poses.",
                    Recommendation: "Check Wi-Fi uplink jitter or USB stability; pose fallbacks cause doubled head motion.");
            }
        }

        if (jitterLatches >= 3)
        {
            findings["NET_JITTER_BUF_THRASH"] = new SessionHealthFinding(
                Code: "NET_JITTER_BUF_THRASH",
                Severity: HealthSeverity.Warning,
                Category: HealthCategory.Network,
                Title: $"Wi-Fi Jitter Buffer Latched ({jitterLatches}x)",
                Detail: $"Client engaged +1 frame jitter buffering {jitterLatches} times (+11–12.5 ms latency per latch).",
                Recommendation: "Check 5/6 GHz channel congestion or lower bitrate cap to keep jitter buffer at depth 0.");
        }

        double? poseMatchPct = totalPoses > 0 ? (100.0 * (totalPoses - totalFallbacks)) / totalPoses : null;
        if (framesPresented is null && rttMeanMs is null && decMeanMs is null && poseMatchPct is null && sharpness is null && clientStepdowns == 0)
            return null;

        return new SessionSummaryMetrics(
            FramesPresented: framesPresented,
            FramesDropped: framesDropped,
            RepeatFrames: repeatFrames,
            RttMeanMs: rttMeanMs,
            RttMaxMs: rttMaxMs,
            DecodeMeanMs: decMeanMs,
            DrawMeanMs: drawMeanMs,
            PoseMatchPercent: poseMatchPct,
            Sharpness: sharpness,
            GpuGovernorStepdowns: clientStepdowns > 0 ? clientStepdowns : null);
    }

    public static void AnalyzeVrServerLog(IEnumerable<string> lines, Dictionary<string, SessionHealthFinding> findings)
    {
        bool sawHandFallback = false;
        int acquireSyncTimeouts = 0;

        foreach (var line in lines)
        {
            if (!sawHandFallback && HandAnchorIdentityRegex().IsMatch(line))
            {
                sawHandFallback = true;
                findings["TRK_HAND_MANIFEST_FALLBACK"] = new SessionHealthFinding(
                    Code: "TRK_HAND_MANIFEST_FALLBACK",
                    Severity: HealthSeverity.Warning,
                    Category: HealthCategory.Tracking,
                    Title: "Hand Tracker Manifest Fallback",
                    Detail: "Bare-hand tracking fell back to anchor=identity because no controller render-model manifest was found.",
                    Recommendation: "Ensure SteamVR controller render models are installed for your headset.");
            }

            if (DirectModeAcquireSyncFailedRegex().IsMatch(line))
                acquireSyncTimeouts++;
        }

        if (acquireSyncTimeouts > 0)
        {
            findings["GPU_VR_CAPTURE_STALLED"] = new SessionHealthFinding(
                Code: "GPU_VR_CAPTURE_STALLED",
                Severity: acquireSyncTimeouts >= 3 ? HealthSeverity.Critical : HealthSeverity.Warning,
                Category: HealthCategory.HostGpu,
                Title: "VR Frame Capture Timed Out (AcquireSync)",
                Detail: "SteamVR DirectMode timed out waiting for the game GPU frame — commonly caused by an external frame limiter (e.g. Vibepollo/Moonlight, Apollo, RTSS) or heavy GPU contention.",
                Recommendation: "Disable external frame limiters (e.g. set Frame Limiter to \"None\" in Vibepollo/Apollo/Sunshine, disable RTSS/driver FPS caps) or pause concurrent desktop streaming while in VR.");
        }
    }
}
