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
}
