using System;
using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

public class LiveSessionHealthMonitorTests
{
    private static LiveHealthSample HealthySample(bool isIdle = false, bool sceneChanged = false) =>
        new(
            FramePeriodMs: 11.1,
            ConfiguredMbps: 300,
            ActiveAbrMbps: 300,
            GameMs: 5.0,
            EncodeMs: 1.5,
            RejectedFragmentsDelta: 0,
            FecGroupSize: 0,
            IsIdle: isIdle,
            SceneChanged: sceneChanged);

    [Fact]
    public void GpuBottleneck_RequiresFiveTicks_AndAutoClearsAfterTenCleanTicks()
    {
        var mon = new LiveSessionHealthMonitor();
        mon.ResetForNewSession();

        // Burn 5-tick startup grace
        for (int i = 0; i < 5; i++)
            mon.OnTelemetryTick(HealthySample());

        var hot = HealthySample() with { GameMs = 12.0 };
        for (int i = 0; i < 4; i++)
            mon.OnTelemetryTick(hot);

        Assert.Equal(HealthSeverity.Ok, mon.Current.Overall);

        mon.OnTelemetryTick(hot);
        Assert.Equal(HealthSeverity.Warning, mon.Current.Overall);
        Assert.Contains(mon.Current.Findings, f => f.Code == "GPU_HOST_BOTTLENECK");

        for (int i = 0; i < 10; i++)
            mon.OnTelemetryTick(HealthySample());

        Assert.Equal(HealthSeverity.Ok, mon.Current.Overall);
        Assert.Contains(mon.GetSessionHistoryFindings(), f => f.Code == "GPU_HOST_BOTTLENECK");
    }

    [Fact]
    public void EnvironmentFindings_AndDismiss_WorkAsExpected()
    {
        var mon = new LiveSessionHealthMonitor();
        mon.ResetForNewSession();
        mon.ReportLegacyHandPacket(1176);
        mon.ReportNegotiatedMtu(1400);

        Assert.Equal(HealthSeverity.Info, mon.Current.Overall);
        Assert.Equal(2, mon.Current.Findings.Count);

        mon.DismissFinding("ENV_LEGACY_APK_PLHT");
        Assert.Single(mon.Current.Findings);
        Assert.Equal("ENV_MTU_DEGRADED", mon.Current.Findings[0].Code);
    }

    [Fact]
    public void CaptureStall_WhilePosesFlowing_RaisesCriticalWithDetectedLimiter()
    {
        var mon = new LiveSessionHealthMonitor(() => ["vibepollo"]);
        mon.ResetForNewSession();

        var stalled = HealthySample(isIdle: true) with { TotalFrames = 1200, PosesPerSec = 380.0 };
        mon.OnTelemetryTick(stalled);
        mon.OnTelemetryTick(stalled);
        Assert.DoesNotContain(mon.Current.Findings, f => f.Code == "GPU_VR_CAPTURE_STALLED");

        mon.OnTelemetryTick(stalled);
        var finding = Assert.Single(mon.Current.Findings, f => f.Code == "GPU_VR_CAPTURE_STALLED");
        Assert.Equal(HealthSeverity.Critical, finding.Severity);
        Assert.Contains("Vibepollo", finding.Recommendation ?? string.Empty);

        mon.OnTelemetryTick(HealthySample(isIdle: false) with { ActiveFps = 80.0, TargetFps = 80.0 });
        Assert.DoesNotContain(mon.Current.Findings, f => f.Code == "GPU_VR_CAPTURE_STALLED");
        Assert.Contains(mon.GetSessionHistoryFindings(), f => f.Code == "GPU_VR_CAPTURE_STALLED");
    }

    [Fact]
    public void ExternalFrameLimiter_30FpsOn80HzWithLowEncode_RaisesWarning()
    {
        var mon = new LiveSessionHealthMonitor(() => ["RTSS"]);
        mon.ResetForNewSession();

        for (int i = 0; i < 5; i++)
            mon.OnTelemetryTick(HealthySample());

        // Half-rate SpaceWarp (40 fps on 80 Hz with HalfRateActive=true) must NOT trigger external limiter.
        var halfRate = HealthySample() with { ActiveFps = 40.0, TargetFps = 80.0, EncodeMs = 1.2, HalfRateActive = true };
        for (int i = 0; i < 6; i++)
            mon.OnTelemetryTick(halfRate);
        Assert.DoesNotContain(mon.Current.Findings, f => f.Code == "GPU_EXTERNAL_FRAME_LIMITER");

        var capped = HealthySample() with { ActiveFps = 30.0, TargetFps = 80.0, EncodeMs = 1.2, HalfRateActive = false };
        for (int i = 0; i < 5; i++)
            mon.OnTelemetryTick(capped);

        var finding = Assert.Single(mon.Current.Findings, f => f.Code == "GPU_EXTERNAL_FRAME_LIMITER");
        Assert.Equal(HealthSeverity.Warning, finding.Severity);
        Assert.Contains("RivaTuner (RTSS)", finding.Title);
        Assert.Contains("RTSS", finding.Recommendation ?? string.Empty);
    }

    [Fact]
    public void ExternalFrameLimiter_30FpsWithIsIdleTrueAndSunshineProcess_RaisesLimiterNotStall()
    {
        var mon = new LiveSessionHealthMonitor(() => ["sunshine"]);
        mon.ResetForNewSession();

        // At 30 fps on 80 Hz, HostSessionService sets IsIdle=true (noFrame=60 > frames=30).
        // Must raise GPU_EXTERNAL_FRAME_LIMITER (not GPU_VR_CAPTURE_STALLED) and advise setting to "None".
        var cappedIdle = HealthySample(isIdle: true) with
        {
            ActiveFps = 30.0,
            TargetFps = 80.0,
            EncodeMs = 1.2,
            PosesPerSec = 380.0,
            TotalFrames = 1200,
            HalfRateActive = false,
        };
        for (int i = 0; i < 5; i++)
            mon.OnTelemetryTick(cappedIdle);

        Assert.DoesNotContain(mon.Current.Findings, f => f.Code == "GPU_VR_CAPTURE_STALLED");
        var finding = Assert.Single(mon.Current.Findings, f => f.Code == "GPU_EXTERNAL_FRAME_LIMITER");
        Assert.Equal(HealthSeverity.Warning, finding.Severity);
        Assert.Contains("Sunshine / Vibepollo / Apollo", finding.Title);
        Assert.Contains("None", finding.Recommendation ?? string.Empty);
    }

    [Fact]
    public void ExternalFrameLimiter_30FpsWhenHalfRateActiveOn80Hz_RaisesWarning_While40FpsDoesNot()
    {
        var mon = new LiveSessionHealthMonitor(() => ["sunshine"]);
        mon.ResetForNewSession();

        for (int i = 0; i < 5; i++)
            mon.OnTelemetryTick(HealthySample());

        var halfRate40 = HealthySample() with { ActiveFps = 40.0, TargetFps = 80.0, HalfRateActive = true, EncodeMs = 1.2 };
        for (int i = 0; i < 5; i++)
            mon.OnTelemetryTick(halfRate40);
        Assert.DoesNotContain(mon.Current.Findings, f => f.Code == "GPU_EXTERNAL_FRAME_LIMITER");

        var cappedHalfRate30 = HealthySample(isIdle: true) with
        {
            ActiveFps = 30.0,
            TargetFps = 80.0,
            HalfRateActive = true,
            EncodeMs = 1.2,
            TotalFrames = 1200,
            PosesPerSec = 380.0,
        };
        for (int i = 0; i < 5; i++)
            mon.OnTelemetryTick(cappedHalfRate30);

        Assert.Contains(mon.Current.Findings, f => f.Code == "GPU_EXTERNAL_FRAME_LIMITER");
    }

    [Fact]
    public void ReportOpenXrRuntimeMismatch_EmitsLiveWarningFinding()
    {
        var mon = new LiveSessionHealthMonitor();
        mon.ResetForNewSession();
        mon.ReportOpenXrRuntimeMismatch(
            "Meta / Oculus Link",
            @"C:\Program Files\Oculus\Support\oculus-runtime\oculus_openxr_64.json");

        Assert.Equal(HealthSeverity.Warning, mon.Current.Overall);
        var finding = Assert.Single(mon.Current.Findings, f => f.Code == "ENV_OPENXR_RUNTIME_MISMATCH");
        Assert.Equal(HealthSeverity.Warning, finding.Severity);
        Assert.Contains("OpenXR runtime is not SteamVR", finding.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Meta / Oculus Link", finding.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AbrThrottled_OnUsbTransport_GivesUsbCableAdvice()
    {
        var mon = new LiveSessionHealthMonitor();
        mon.ResetForNewSession();

        var sample = HealthySample() with
        {
            ConfiguredMbps = 1000,
            ActiveAbrMbps = 700,
            IsUsbTransport = true,
        };
        for (int i = 0; i < 5; i++)
            mon.OnTelemetryTick(HealthySample() with { IsUsbTransport = true });
        for (int i = 0; i < 10; i++)
            mon.OnTelemetryTick(sample);

        var finding = Assert.Single(mon.Current.Findings, f => f.Code == "NET_ABR_THROTTLED");
        Assert.Contains("USB 3.0+", finding.Recommendation ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Wi-Fi", finding.Recommendation ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReportStaleSteamVrOptics_EmitsRestartActionWarningAndPersistsHistory()
    {
        var mon = new LiveSessionHealthMonitor();
        mon.ResetForNewSession();
        mon.ReportStaleSteamVrOptics("req=5024p@80Hz");

        Assert.Equal(HealthSeverity.Warning, mon.Current.Overall);
        var finding = Assert.Single(mon.Current.Findings, f => f.Code == "ENV_STEAMVR_STALE_OPTICS");
        Assert.Equal("restart_steamvr", finding.ActionId);
        Assert.Equal("Restart SteamVR", finding.ActionLabel);
        Assert.Contains("req=5024p@80Hz", finding.Detail, StringComparison.OrdinalIgnoreCase);

        mon.DismissFinding("ENV_STEAMVR_STALE_OPTICS");
        Assert.Empty(mon.Current.Findings);
        Assert.Contains(mon.GetSessionHistoryFindings(), f => f.Code == "ENV_STEAMVR_STALE_OPTICS");
    }

    [Fact]
    public void ReportSteamVrEyeResolution_FlagsClampedCanvasAndClearsWhenResolved()
    {
        var mon = new LiveSessionHealthMonitor();
        mon.ResetForNewSession();

        mon.ReportSteamVrEyeResolution(
            requestedHeight: 5024, driverBaseHeight: 5024, steamVrAreaScale: 1.0,
            actualEyeWidth: 4640, actualEyeHeight: 3564, steamVrMaxRecommendedResolution: 4640);

        Assert.Equal(HealthSeverity.Warning, mon.Current.Overall);
        var finding = Assert.Single(mon.Current.Findings, f => f.Code == "ENV_STEAMVR_RESOLUTION_CLAMPED");
        Assert.Equal("restart_steamvr", finding.ActionId);
        Assert.Contains("4640x3564", finding.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("maxRecommendedResolution", finding.Detail, StringComparison.OrdinalIgnoreCase);

        // Once SteamVR restarts and delivers full 6528x5024 at 150%, live finding clears while history retains it.
        mon.ReportSteamVrEyeResolution(
            requestedHeight: 5024, driverBaseHeight: 4102, steamVrAreaScale: 1.5,
            actualEyeWidth: 6528, actualEyeHeight: 5024, steamVrMaxRecommendedResolution: 8192);

        Assert.Equal(HealthSeverity.Ok, mon.Current.Overall);
        Assert.DoesNotContain(mon.Current.Findings, f => f.Code == "ENV_STEAMVR_RESOLUTION_CLAMPED");
        Assert.Contains(mon.GetSessionHistoryFindings(), f => f.Code == "ENV_STEAMVR_RESOLUTION_CLAMPED");
    }
}
