using System;
using System.Collections.Generic;
using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public class SessionBundleHealthAnalyzerTests
{
    [Fact]
    public void AnalyzeClientLog_DetectsPoseFallbacksAndJitterLatches()
    {
        var findings = new Dictionary<string, SessionHealthFinding>(StringComparer.Ordinal);
        var lines = new[]
        {
            "pose: matched 980, fell back 20 (of 1000 presented)",
            "jitter-buf: enabled extra depth (0 -> 1)",
            "jitter-buf: enabled extra depth (0 -> 1)",
            "jitter-buf: enabled extra depth (0 -> 1)",
        };

        SessionBundleHealthAnalyzer.AnalyzeClientLog(lines, findings);

        Assert.True(findings.ContainsKey("TRK_POSE_FALLBACKS"));
        Assert.True(findings.ContainsKey("NET_JITTER_BUF_THRASH"));
    }

    [Fact]
    public void AnalyzeVrServerLog_DetectsHandAnchorIdentityFallback()
    {
        var findings = new Dictionary<string, SessionHealthFinding>(StringComparer.Ordinal);
        var lines = new[]
        {
            "hand tracker left: CONNECTED (bare hand takeover, anchor=identity)",
        };

        SessionBundleHealthAnalyzer.AnalyzeVrServerLog(lines, findings);

        Assert.True(findings.ContainsKey("TRK_HAND_MANIFEST_FALLBACK"));
    }

    [Fact]
    public void AnalyzeStreamerLog_ExtractsHeadsetRefreshBitrateAndAbrCuts()
    {
        var lines = new[]
        {
            "  headset     Meta Quest 3 (Meta) [Quest3]",
            "  video       encoding at 90 Hz, cap 600 Mbps",
            "        game 4.1  driver 0.2  wait 1.0  cap 0.3  conv 0.4  enc 2.1  send 0.2 ms   PC total 8.3 ms   abr 450/600 Mbps",
            "  abr         425 Mbps (loss 2.1%)",
            "        game 4.0  driver 0.2  wait 1.0  cap 0.3  conv 0.4  enc 2.0  send 0.2 ms   PC total 8.1 ms   abr 600/600 Mbps",
            "  abr         400 Mbps (delay 3.4 ms)",
        };

        var parsed = SessionBundleHealthAnalyzer.AnalyzeStreamerLog(lines);

        Assert.Equal("Meta Quest 3", parsed.HeadsetName);
        Assert.Equal(90, parsed.RefreshHz);
        Assert.Equal(600, parsed.BitrateMbps);
        Assert.Equal(2, parsed.AbrCuts);
    }

    [Fact]
    public void ToMetricsLine_FormatsDecimalsCorrectly_WithoutLiteralFormatDigits()
    {
        var summary = new SessionSummaryMetrics(
            DurationSeconds: 196,
            BitrateMbps: 500,
            FramesPresented: 32574,
            FramesDropped: 4,
            RepeatFrames: 324,
            AbrCuts: 4,
            RttMeanMs: 26.6,
            RttMaxMs: 31.1,
            DecodeMeanMs: 1.57,
            DrawMeanMs: 2.46,
            PoseMatchPercent: 99.99);

        var line = summary.ToMetricsLine();

        Assert.Contains("3m 16s", line);
        Assert.Contains("500 Mbps cap", line);
        Assert.Contains("0.99%", line);
        Assert.Contains("RTT 26.6 ms (max 31.1)", line);
        Assert.Contains("GPU 1.6 ms dec / 2.5 ms draw", line);
        Assert.Contains("Pose match 99.99%", line);
    }

    [Fact]
    public void AnalyzeDirectory_CountsActualAbrCutEvents_NotMotionScaleTelemetryDips()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pyrolinkvr-abr-test-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, SessionLogCollector.StreamerLogFileName), new[]
            {
                "  headset     Play For Dream MR",
                "  video       at 80 Hz, cap 500 Mbps",
                "        game 4.0  driver 0.2  wait 1.0  cap 0.3  conv 0.4  enc 2.0  send 0.2 ms   PC total 8.1 ms   abr 410/500 Mbps",
                "        game 4.0  driver 0.2  wait 1.0  cap 0.3  conv 0.4  enc 2.0  send 0.2 ms   PC total 8.1 ms   abr 410/500 Mbps",
                "        game 4.0  driver 0.2  wait 1.0  cap 0.3  conv 0.4  enc 2.0  send 0.2 ms   PC total 8.1 ms   abr 410/500 Mbps",
                "        game 4.0  driver 0.2  wait 1.0  cap 0.3  conv 0.4  enc 2.0  send 0.2 ms   PC total 8.1 ms   abr 410/500 Mbps",
                "        game 4.0  driver 0.2  wait 1.0  cap 0.3  conv 0.4  enc 2.0  send 0.2 ms   PC total 8.1 ms   abr 410/500 Mbps",
                "  abr         425 Mbps (loss 2.1%)",
                "  abr         380 Mbps (delay 4.0 ms)",
            });

            var report = SessionBundleHealthAnalyzer.AnalyzeDirectory(dir);

            Assert.NotNull(report.Summary);
            Assert.Equal(2, report.Summary!.AbrCuts);
            Assert.Equal(500, report.Summary.BitrateMbps);
            Assert.Contains(report.Findings, f => f.Code == "ENV_CLIENT_LOG_MISSING");
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AnalyzeDirectory_PopulatesSummaryMetricsFromRealClientAndStreamerLogs()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pyrolinkvr-health-test-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, SessionLogCollector.StreamerLogFileName), new[]
            {
                "  headset     Play For Dream MR",
                "  video       at 80 Hz, cap 550 Mbps",
                "  abr         450 Mbps (delay 1.2 ms)",
            });
            System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, SessionLogCollector.ClientLogFileName), new[]
            {
                "gpu: decode 1.05  draw 4.27 ms | new frames 9165, repeats 15, dropped 0",
                "cadence: rtt mean 25.7 max 38.2 ms",
                "pose: matched 18353, fell back 3 (of 18356 presented)",
            });

            var report = SessionBundleHealthAnalyzer.AnalyzeDirectory(dir);

            Assert.NotNull(report.Summary);
            Assert.Equal("Play For Dream MR", report.Summary!.HeadsetName);
            Assert.Equal(80, report.Summary.RefreshHz);
            Assert.Equal(550, report.Summary.BitrateMbps);
            Assert.Equal(1, report.Summary.AbrCuts);
            Assert.Equal(1.05, report.Summary.DecodeMeanMs!.Value, 2);
            Assert.Equal(4.27, report.Summary.DrawMeanMs!.Value, 2);
            Assert.Equal(9165, report.Summary.FramesPresented);
            Assert.Equal(15, report.Summary.RepeatFrames);
            Assert.Equal(0, report.Summary.FramesDropped);
            Assert.Equal(25.7, report.Summary.RttMeanMs!.Value, 1);
            Assert.Equal(38.2, report.Summary.RttMaxMs!.Value, 1);
            Assert.InRange(report.Summary.PoseMatchPercent!.Value, 99.9, 100.0);
            Assert.Equal(HealthSeverity.Ok, report.Overall);
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AnalyzeDirectory_DetectsAcquireSyncTimeoutsInVrServerLog()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pyrolinkvr-acquiresync-test-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, SessionLogCollector.VrServerLogFileName), new[]
            {
                "DirectMode::Present: sync_texture AcquireSync failed hr=0x00000102 (timeouts=12)",
            });

            var report = SessionBundleHealthAnalyzer.AnalyzeDirectory(dir);

            var finding = Assert.Single(report.Findings, f => f.Code == "GPU_VR_CAPTURE_STALLED");
            Assert.Equal(HealthSeverity.Warning, finding.Severity);
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AnalyzeDirectory_FlagsNonSteamVrOpenXrRuntimeWarning()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pyrolinkvr-oxr-test-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, SessionLogCollector.StreamerLogFileName), new[]
            {
                @"  openxr      ActiveRuntime is NOT SteamVR: Meta / Oculus Link (C:\Program Files\Oculus\Support\oculus-runtime\oculus_openxr_64.json).",
            });

            var report = SessionBundleHealthAnalyzer.AnalyzeDirectory(dir);

            var finding = Assert.Single(report.Findings, f => f.Code == "ENV_OPENXR_RUNTIME_MISMATCH");
            Assert.Equal(HealthSeverity.Warning, finding.Severity);
            Assert.Contains("OpenXR runtime is not SteamVR", finding.Title, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AnalyzeDirectory_ParsesHybridVisualsAndResizes()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pyrolinkvr-hybrid-vis-test-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, SessionLogCollector.StreamerLogFileName), new[]
            {
                "[11:10:47.342]   eyes        6528x5024 each (stereo)",
                "[11:10:47.784]   gpu codec   NVIDIA GeForce RTX 5090 (Hybrid, AsyncCompute, priority Direct NVENC (HLSL YUV) + MEDIUM)",
                "[11:10:47.877]   hybrid      periph 3904x1536 HEVC (View 0) + focus 1306x1004 (x2) PyroWave (Views 2,3) [NVENC P1 ULL 1pass async 10b ref=1 split]",
                "[11:11:10.000]   hybrid      periph resized -> 4288x1728 HEVC (View 0, 0.35x) [NVENC P1 ULL 1pass async 10b ref=1 split]",
                "[11:12:34.486]   foveated    hybrid focus resized -> 978x1004 (x2, 4:2:0, CDF9/7)",
            });

            var report = SessionBundleHealthAnalyzer.AnalyzeDirectory(dir);

            Assert.NotNull(report.Summary);
            Assert.Equal("NVIDIA GeForce RTX 5090", report.Summary!.HostGpu);
            Assert.Equal("6528x5024", report.Summary.EyeResolution);
            Assert.Equal("4288x1728", report.Summary.PeriphResolution);
            Assert.Equal("978x1004", report.Summary.FocusResolution);
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AnalyzeDirectory_FlagsStaleSteamVrOptics_OnlyWhenRestartSkipped()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pyrolinkvr-stale-optics-test-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, SessionLogCollector.StreamerLogFileName), new[]
            {
                "[23:24:36.030]   SteamVR is running with a stale optics/display cache (req=5024p@80Hz). Continuing with existing SteamVR session.",
            });

            var report = SessionBundleHealthAnalyzer.AnalyzeDirectory(dir);
            var finding = Assert.Single(report.Findings, f => f.Code == "ENV_STEAMVR_STALE_OPTICS");
            Assert.Equal(HealthSeverity.Warning, finding.Severity);
            Assert.Contains("req=5024p@80Hz", finding.Detail, StringComparison.OrdinalIgnoreCase);

            // Accepting the restart must NOT trigger the stale-cache warning.
            System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, SessionLogCollector.StreamerLogFileName), new[]
            {
                "[23:24:36.030]   SteamVR is running with a stale optics/display cache (req=5024p@80Hz). Restarting SteamVR...",
            });
            var restarted = SessionBundleHealthAnalyzer.AnalyzeDirectory(dir);
            Assert.DoesNotContain(restarted.Findings, f => f.Code == "ENV_STEAMVR_STALE_OPTICS");
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AnalyzeDirectory_FlagsSteamVrResolutionClamp_AndIncludesMaxRecommendedResolution()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pyrolinkvr-clamp-test-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, SessionLogCollector.StreamerLogFileName), new[]
            {
                "[23:32:31.783]   client req  height=5024 hz=80 (SteamVR 100% -> driver base 5024)",
                "[23:32:31.784]   eyes        4640x3564 each (stereo)",
                "[23:32:31.784]   resolution  WARN: SteamVR eye canvas 4640x3564 is below requested 5024p (maxRecommendedResolution=4640).",
            });

            var report = SessionBundleHealthAnalyzer.AnalyzeDirectory(dir);
            var finding = Assert.Single(report.Findings, f => f.Code == "ENV_STEAMVR_RESOLUTION_CLAMPED");
            Assert.Equal(HealthSeverity.Warning, finding.Severity);
            Assert.Contains("4640x3564", finding.Title, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("maxRecommendedResolution", finding.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("4640", finding.Recommendation ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void EvaluateSteamVrResolutionClamp_DoesNotFalseAlarm_OnWideFovGuardrailOrFull150Percent()
    {
        // PFD MR 5024p at SteamVR 100%: kMaxBaseEyeWidth (5440) caps driver target to 5440x4180 -> OK.
        Assert.Null(SessionBundleHealthAnalyzer.EvaluateSteamVrResolutionClamp(
            requestedHeight: 5024, driverBaseHeight: 5024, steamVrAreaScale: 1.0,
            actualEyeWidth: 5440, actualEyeHeight: 4180));

        // PFD MR 5024p at SteamVR 150%: driver base 4102 -> full 6528x5024 -> OK.
        Assert.Null(SessionBundleHealthAnalyzer.EvaluateSteamVrResolutionClamp(
            requestedHeight: 5024, driverBaseHeight: 4102, steamVrAreaScale: 1.5,
            actualEyeWidth: 6528, actualEyeHeight: 5024));

        // PFD MR 5024p at SteamVR 100% clamped to 4640x3564 (-15% below 4180) -> Warning.
        var clamped = SessionBundleHealthAnalyzer.EvaluateSteamVrResolutionClamp(
            requestedHeight: 5024, driverBaseHeight: 5024, steamVrAreaScale: 1.0,
            actualEyeWidth: 4640, actualEyeHeight: 3564, steamVrMaxRecommendedResolution: 4640,
            includeRestartAction: true);
        Assert.NotNull(clamped);
        Assert.Equal("ENV_STEAMVR_RESOLUTION_CLAMPED", clamped!.Code);
        Assert.Equal("restart_steamvr", clamped.ActionId);
    }

    [Fact]
    public void AnalyzeDirectory_ParsesHybridSplitColorSpaceLabel()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pyrolinkvr-health-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, SessionLogCollector.StreamerLogFileName), new[]
            {
                "[23:31:41.106]   mtu         video payload 1434 B (1500 MTU probe ok), skip-frame on, color BT.709+FocusYCoCg, bitstream LogQuant+Compact1",
            });

            var report = SessionBundleHealthAnalyzer.AnalyzeDirectory(dir);
            Assert.NotNull(report.Summary);
            Assert.Equal("BT.709+FocusYCoCg", report.Summary!.ColorSpace);
            Assert.Equal("LogQuant+Compact1", report.Summary!.Bitstream);
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
