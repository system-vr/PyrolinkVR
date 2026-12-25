using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace PyrolinkVR.Platform;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HealthSeverity
{
    Ok = 0,
    Info = 1,
    Warning = 2,
    Critical = 3,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HealthCategory
{
    Environment = 0,
    Network = 1,
    HostGpu = 2,
    Tracking = 3,
}

public sealed record SessionHealthFinding(
    string Code,
    HealthSeverity Severity,
    HealthCategory Category,
    string Title,
    string Detail,
    string? Recommendation = null,
    string? ActionId = null,
    string? ActionLabel = null);

public sealed record SessionSummaryMetrics(
    string? HeadsetName = null,
    int? RefreshHz = null,
    int? BitrateMbps = null,
    int? DurationSeconds = null,
    long? FramesPresented = null,
    long? FramesDropped = null,
    long? RepeatFrames = null,
    int? AbrCuts = null,
    double? RttMeanMs = null,
    double? RttMaxMs = null,
    double? DecodeMeanMs = null,
    double? DrawMeanMs = null,
    double? PoseMatchPercent = null,
    string? HostGpu = null,
    string? EyeResolution = null,
    string? PeriphResolution = null,
    string? FocusResolution = null,
    string? ColorSpace = null,
    string? Bitstream = null,
    string? Sharpness = null,
    int? DynamicPeriphResizes = null,
    int? GpuGovernorStepdowns = null)
{
    public string ToCompactDigest(HealthSeverity overall, int findingCount)
    {
        var parts = new List<string>(5);
        if (!string.IsNullOrWhiteSpace(HeadsetName))
            parts.Add(HeadsetName);
        if (RefreshHz is > 0)
            parts.Add($"{RefreshHz} Hz");
        if (FramesDropped is >= 0)
            parts.Add(FramesDropped == 0 ? "0 drops" : $"{FramesDropped} drops");

        string status = overall switch
        {
            HealthSeverity.Critical => $"{findingCount} critical",
            HealthSeverity.Warning => findingCount == 1 ? "1 warning" : $"{findingCount} warnings",
            HealthSeverity.Info => findingCount == 1 ? "1 note" : $"{findingCount} notes",
            _ => "Smooth",
        };
        parts.Add(status);
        return string.Join(" · ", parts);
    }

    public string ToMetricsLine()
    {
        var parts = new List<string>(10);
        if (DurationSeconds is > 0)
        {
            var ts = TimeSpan.FromSeconds(DurationSeconds.Value);
            parts.Add(ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}h {ts.Minutes}m"
                : ts.Minutes > 0 ? $"{ts.Minutes}m {ts.Seconds:D2}s" : $"{ts.Seconds}s");
        }
        if (BitrateMbps is > 0)
            parts.Add($"{BitrateMbps} Mbps cap");
        if (FramesPresented is > 0)
            parts.Add($"{FramesPresented:N0} frames");
        if (FramesDropped is >= 0)
            parts.Add($"{FramesDropped:N0} dropped");
        if (RepeatFrames is >= 0 && FramesPresented is > 0)
            parts.Add($"{RepeatFrames:N0} repeats ({100.0 * RepeatFrames.Value / FramesPresented.Value:F2}%)");
        if (AbrCuts is >= 0)
            parts.Add($"{AbrCuts} ABR cuts");
        if (RttMeanMs is > 0)
            parts.Add(RttMaxMs is > 0
                ? $"RTT {RttMeanMs.Value:F1} ms (max {RttMaxMs.Value:F1})"
                : $"RTT {RttMeanMs.Value:F1} ms");
        if (DecodeMeanMs is > 0 && DrawMeanMs is > 0)
            parts.Add($"GPU {DecodeMeanMs.Value:F1} ms dec / {DrawMeanMs.Value:F1} ms draw");
        if (PoseMatchPercent is > 0)
            parts.Add($"Pose match {PoseMatchPercent.Value:F2}%");
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Compact visual-quality summary line (host GPU, rendered eye resolution, coded foveated
    /// dimensions, color/bitstream, sharpening, and any dynamic/governor step-downs) so "it looks
    /// blurry" reports can be diagnosed immediately from the manifest or clipboard summary.
    /// </summary>
    public string ToVisualsLine()
    {
        var parts = new List<string>(8);
        if (!string.IsNullOrWhiteSpace(HostGpu))
            parts.Add($"Host {HostGpu}");
        if (!string.IsNullOrWhiteSpace(EyeResolution))
            parts.Add($"Eye {EyeResolution}");
        if (!string.IsNullOrWhiteSpace(PeriphResolution) && !string.IsNullOrWhiteSpace(FocusResolution))
            parts.Add($"Coded P:{PeriphResolution} + F:{FocusResolution}");
        else if (!string.IsNullOrWhiteSpace(PeriphResolution))
            parts.Add($"Periph {PeriphResolution}");
        else if (!string.IsNullOrWhiteSpace(FocusResolution))
            parts.Add($"Focus {FocusResolution}");
        if (!string.IsNullOrWhiteSpace(ColorSpace) && !string.IsNullOrWhiteSpace(Bitstream))
            parts.Add($"{ColorSpace} / {Bitstream}");
        else if (!string.IsNullOrWhiteSpace(Bitstream))
            parts.Add(Bitstream);
        if (!string.IsNullOrWhiteSpace(Sharpness))
            parts.Add($"Sharpen {Sharpness}");
        if (DynamicPeriphResizes is > 0)
            parts.Add($"{DynamicPeriphResizes} dyn periph resize(s)");
        if (GpuGovernorStepdowns is > 0)
            parts.Add($"{GpuGovernorStepdowns} GPU step-down(s)");
        return string.Join(" · ", parts);
    }
}

public sealed record SessionHealthReport(
    HealthSeverity Overall,
    DateTimeOffset EvaluatedUtc,
    IReadOnlyList<SessionHealthFinding> Findings,
    SessionSummaryMetrics? Summary = null)
{
    public static SessionHealthReport Empty(DateTimeOffset? now = null) =>
        new(HealthSeverity.Ok, now ?? DateTimeOffset.UtcNow, Array.Empty<SessionHealthFinding>(), null);

    public static HealthSeverity ComputeOverall(IReadOnlyList<SessionHealthFinding> findings)
    {
        var max = HealthSeverity.Ok;
        for (int i = 0; i < findings.Count; i++)
        {
            if (findings[i].Severity > max)
                max = findings[i].Severity;
        }
        return max;
    }

    public string ToManifestSummary()
    {
        if (Findings.Count == 0)
            return "Health: OK (no issues detected)";

        var lines = new List<string>(Findings.Count + 1)
        {
            $"Health: {Overall} ({Findings.Count} finding(s))"
        };
        foreach (var f in Findings)
        {
            lines.Add($"  - [{f.Severity}/{f.Category}] {f.Code}: {f.Title} — {f.Detail}");
        }
        return string.Join(Environment.NewLine, lines);
    }
}
