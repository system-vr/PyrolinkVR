using System;
using System.Collections.Generic;
using System.Linq;
using PyrolinkVR.Platform;

namespace PyrolinkVR.Encode;

public sealed record LiveHealthSample(
    double FramePeriodMs,
    double ConfiguredMbps,
    double ActiveAbrMbps,
    double GameMs,
    double EncodeMs,
    long RejectedFragmentsDelta,
    int FecGroupSize,
    bool IsIdle,
    bool SceneChanged);

public sealed class LiveSessionHealthMonitor
{
    private readonly object _gate = new();
    private readonly Dictionary<string, SessionHealthFinding> _envFindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionHealthFinding> _liveFindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionHealthFinding> _sessionHistory = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dismissedCodes = new(StringComparer.Ordinal);

    private int _graceTicksRemaining;
    private int _abrThrottleStreak;
    private int _abrCleanStreak;
    private int _gpuBottleneckStreak;
    private int _gpuCleanStreak;
    private int _lossBurstStreak;
    private int _lossCleanStreak;

    private string _lastSignature = string.Empty;
    private SessionHealthReport _current = SessionHealthReport.Empty();

    public event Action<SessionHealthReport>? HealthChanged;

    public SessionHealthReport Current
    {
        get { lock (_gate) return _current; }
    }

    public IReadOnlyList<SessionHealthFinding> GetSessionHistoryFindings()
    {
        lock (_gate)
        {
            return _sessionHistory.Values
                .OrderByDescending(f => f.Severity)
                .ThenBy(f => f.Code, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public void ResetForNewSession(DateTimeOffset? now = null)
    {
        lock (_gate)
        {
            _envFindings.Clear();
            _liveFindings.Clear();
            _sessionHistory.Clear();
            _dismissedCodes.Clear();
            _graceTicksRemaining = 5;
            _abrThrottleStreak = _abrCleanStreak = 0;
            _gpuBottleneckStreak = _gpuCleanStreak = 0;
            _lossBurstStreak = _lossCleanStreak = 0;
            RebuildAndNotifyLocked(now ?? DateTimeOffset.UtcNow);
        }
    }

    public void DismissFinding(string code, DateTimeOffset? now = null)
    {
        lock (_gate)
        {
            if (_dismissedCodes.Add(code))
                RebuildAndNotifyLocked(now ?? DateTimeOffset.UtcNow);
        }
    }

    public void ReportConflictingOpenXrLayers(IReadOnlyList<string> layerNames, DateTimeOffset? now = null)
    {
        lock (_gate)
        {
            if (layerNames.Count == 0)
            {
                _envFindings.Remove("ENV_OPENXR_LAYER_CONFLICT");
            }
            else
            {
                string joined = string.Join(", ", layerNames.Take(3));
                SetEnvFindingLocked(new SessionHealthFinding(
                    Code: "ENV_OPENXR_LAYER_CONFLICT",
                    Severity: HealthSeverity.Warning,
                    Category: HealthCategory.Environment,
                    Title: "Conflicting OpenXR Layer Active",
                    Detail: $"Enabled implicit layer(s) may interfere with VR rendering: {joined}.",
                    Recommendation: "Disable unused third-party OpenXR layers (e.g. OpenXR Toolkit / RivaTuner) if games crash or fail to hook.",
                    ActionId: "open_logs_tab",
                    ActionLabel: "View Logs"));
            }
            RebuildAndNotifyLocked(now ?? DateTimeOffset.UtcNow);
        }
    }

    public void ReportLegacyHandPacket(int packetBytes, DateTimeOffset? now = null)
    {
        lock (_gate)
        {
            SetEnvFindingLocked(new SessionHealthFinding(
                Code: "ENV_LEGACY_APK_PLHT",
                Severity: HealthSeverity.Info,
                Category: HealthCategory.Environment,
                Title: "Older Headset APK Detected",
                Detail: $"Headset is sending legacy {packetBytes}-byte hand packets (current format is 1224 bytes).",
                Recommendation: "Sideload the latest PyrolinkVR APK to enable stabilized XR_FB_hand_tracking_aim pinch input."));
            RebuildAndNotifyLocked(now ?? DateTimeOffset.UtcNow);
        }
    }

    public void ReportNegotiatedMtu(int payloadBytes, DateTimeOffset? now = null)
    {
        lock (_gate)
        {
            if (payloadBytes >= 1434)
            {
                _envFindings.Remove("ENV_MTU_DEGRADED");
            }
            else
            {
                SetEnvFindingLocked(new SessionHealthFinding(
                    Code: "ENV_MTU_DEGRADED",
                    Severity: HealthSeverity.Info,
                    Category: HealthCategory.Environment,
                    Title: $"Reduced Link MTU ({payloadBytes} B payload)",
                    Detail: "1500-byte MTU probe did not succeed; streaming fell back to safe 1400 B payloads (~2.4% extra header overhead).",
                    Recommendation: "Check VPN adapters or router MTU settings if you expect a standard 1500-MTU LAN."));
            }
            RebuildAndNotifyLocked(now ?? DateTimeOffset.UtcNow);
        }
    }

    public void OnTelemetryTick(LiveHealthSample sample, DateTimeOffset? now = null)
    {
        lock (_gate)
        {
            if (sample.SceneChanged)
                _graceTicksRemaining = Math.Max(_graceTicksRemaining, 5);

            if (sample.IsIdle)
            {
                _graceTicksRemaining = Math.Max(_graceTicksRemaining, 2);
                return;
            }

            if (_graceTicksRemaining > 0)
            {
                _graceTicksRemaining--;
                return;
            }

            bool gpuOverloaded = (sample.FramePeriodMs > 0 && sample.GameMs > sample.FramePeriodMs * 0.95)
                                 || sample.EncodeMs > 4.0;
            UpdateHysteresis(
                condition: gpuOverloaded,
                triggerTicks: 5,
                clearTicks: 10,
                ref _gpuBottleneckStreak,
                ref _gpuCleanStreak,
                code: "GPU_HOST_BOTTLENECK",
                factory: () => new SessionHealthFinding(
                    Code: "GPU_HOST_BOTTLENECK",
                    Severity: HealthSeverity.Warning,
                    Category: HealthCategory.HostGpu,
                    Title: "Host GPU / Encode Over Budget",
                    Detail: $"Game render {sample.GameMs:F1} ms, encode {sample.EncodeMs:F1} ms (frame budget {sample.FramePeriodMs:F1} ms).",
                    Recommendation: "Lower in-game resolution/graphics or SteamVR render scale so frame time stays under budget."));

            bool abrThrottled = sample.ConfiguredMbps >= 50.0
                                && sample.ActiveAbrMbps > 0.0
                                && sample.ActiveAbrMbps < sample.ConfiguredMbps * 0.85;
            UpdateHysteresis(
                condition: abrThrottled,
                triggerTicks: 10,
                clearTicks: 10,
                ref _abrThrottleStreak,
                ref _abrCleanStreak,
                code: "NET_ABR_THROTTLED",
                factory: () => new SessionHealthFinding(
                    Code: "NET_ABR_THROTTLED",
                    Severity: HealthSeverity.Warning,
                    Category: HealthCategory.Network,
                    Title: $"Bitrate Throttled ({sample.ActiveAbrMbps:0} / {sample.ConfiguredMbps:0} Mbps)",
                    Detail: "ABR has held bitrate below 85% of your cap for over 10 seconds due to link congestion.",
                    Recommendation: "Lower Bitrate Cap slightly or check 6 GHz Wi-Fi channel interference.",
                    ActionId: "lower_bitrate_15pct",
                    ActionLabel: "Lower Bitrate 15%"));

            bool lossBurst = sample.RejectedFragmentsDelta > 0 || (sample.FecGroupSize > 0 && sample.FecGroupSize <= 5);
            UpdateHysteresis(
                condition: lossBurst,
                triggerTicks: 5,
                clearTicks: 10,
                ref _lossBurstStreak,
                ref _lossCleanStreak,
                code: "NET_PACKET_LOSS_BURST",
                factory: () => new SessionHealthFinding(
                    Code: "NET_PACKET_LOSS_BURST",
                    Severity: sample.RejectedFragmentsDelta > 0 ? HealthSeverity.Critical : HealthSeverity.Warning,
                    Category: HealthCategory.Network,
                    Title: "Sustained Packet Loss / Burst FEC",
                    Detail: sample.RejectedFragmentsDelta > 0
                        ? $"Host socket rejected {sample.RejectedFragmentsDelta} fragment(s) in the last second."
                        : "Link is holding 5:1 burst FEC protection due to ongoing Wi-Fi packet loss.",
                    Recommendation: "Check PC Ethernet link, router airtime congestion, or reduce bitrate."));

            RebuildAndNotifyLocked(now ?? DateTimeOffset.UtcNow);
        }
    }

    private void UpdateHysteresis(
        bool condition,
        int triggerTicks,
        int clearTicks,
        ref int triggerStreak,
        ref int clearStreak,
        string code,
        Func<SessionHealthFinding> factory)
    {
        if (condition)
        {
            triggerStreak++;
            clearStreak = 0;
            if (triggerStreak >= triggerTicks)
            {
                var finding = factory();
                _liveFindings[code] = finding;
                _sessionHistory[code] = finding;
            }
        }
        else
        {
            triggerStreak = 0;
            if (_liveFindings.ContainsKey(code))
            {
                clearStreak++;
                if (clearStreak >= clearTicks)
                {
                    _liveFindings.Remove(code);
                    clearStreak = 0;
                }
            }
        }
    }

    private void SetEnvFindingLocked(SessionHealthFinding finding)
    {
        _envFindings[finding.Code] = finding;
        _sessionHistory[finding.Code] = finding;
    }

    private void RebuildAndNotifyLocked(DateTimeOffset now)
    {
        var merged = new List<SessionHealthFinding>(_envFindings.Count + _liveFindings.Count);
        merged.AddRange(_envFindings.Values);
        merged.AddRange(_liveFindings.Values);

        bool hasGpuBottleneck = merged.Any(f => f.Code == "GPU_HOST_BOTTLENECK");
        var filtered = merged
            .Where(f => !_dismissedCodes.Contains(f.Code))
            .Where(f => !(hasGpuBottleneck && f.Code == "NET_LOW_STREAM_FPS"))
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.Category)
            .ThenBy(f => f.Code, StringComparer.Ordinal)
            .Take(4)
            .ToArray();

        string sig = string.Join("|", filtered.Select(f => $"{f.Code}:{(int)f.Severity}:{f.Title}"));
        if (string.Equals(sig, _lastSignature, StringComparison.Ordinal))
            return;

        _lastSignature = sig;
        var report = new SessionHealthReport(SessionHealthReport.ComputeOverall(filtered), now, filtered);
        _current = report;

        var handler = HealthChanged;
        if (handler != null)
            handler(report);
    }
}
