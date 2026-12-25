using System;
using System.IO;
using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public class SupportReportBuilderTests
{
    [Fact]
    public void AnalyzeDirectory_ExtractsVisualQualityDiagnosticsForBlurryTriage()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pyrolinkvr-visuals-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, SessionLogCollector.StreamerLogFileName), new[]
            {
                "[21:52:12.339]   headset     Play For Dream PFDM MR (PlayForDreamMR) [/interaction_profiles/oculus/touch_controller]",
                "[21:52:14.174]   eyes        5728x4400 each (stereo)",
                "[21:52:14.175]   mtu         video payload 1434 B (1500 MTU probe ok), skip-frame on, color YCoCg, bitstream LogQuant+Compact1",
                "[21:52:14.366]   gpu codec   NVIDIA GeForce RTX 5090 (AsyncCompute, priority MEDIUM)",
                "[21:52:14.366]   foveated    periph 2290x1760 (x2) + focus 1146x880 (x2) from 5728x4400/eye (4:2:0)",
                "[21:52:14.403]   streaming 11456x4400 at 80 Hz, cap 500 Mbps",
                "[21:52:20.000]   foveated    periph resized -> 2004x1540 (x2) @ 0.35x (dynamic @ 450 Mbps)",
                "[21:52:22.000]   gpu gov     headset GPU overloaded (dec=7.1ms draw=2.1ms wait=0.80x); stepping Focus 4:4:4 -> 4:2:0",
            });

            File.WriteAllLines(Path.Combine(dir, SessionLogCollector.ClientLogFileName), new[]
            {
                "12-23 21:52:18 sharpness: compositor_filter=on client_luma_sharpen=on color=YCoCg bitstream=LogQuant+Compact1",
                "12-23 21:52:22   gpu: decode 2.40  draw 1.50 ms (busy 4.50 ms) | new frames 180, repeats 2, dropped 0",
                "12-23 21:52:22   pose: matched 180, fell back 0 (of 180 presented)",
                "12-23 21:52:22   cadence: rtt mean 18.0 max 22.5 ms",
                "12-23 21:52:25 compositor: auto-governor stepped down focus filter to normal (gpu_dec=6.00 ms, reproj=15.0%)",
            });

            var report = SessionBundleHealthAnalyzer.AnalyzeDirectory(dir, durationSeconds: 60);
            Assert.NotNull(report.Summary);
            var s = report.Summary!;
            Assert.Equal("NVIDIA GeForce RTX 5090", s.HostGpu);
            Assert.Equal("5728x4400", s.EyeResolution);
            Assert.Equal("2004x1540", s.PeriphResolution);
            Assert.Equal("1146x880", s.FocusResolution);
            Assert.Equal("YCoCg", s.ColorSpace);
            Assert.Equal("LogQuant+Compact1", s.Bitstream);
            Assert.Equal("comp=on, luma=on", s.Sharpness);
            Assert.Equal(1, s.DynamicPeriphResizes);
            Assert.Equal(2, s.GpuGovernorStepdowns);

            var visuals = s.ToVisualsLine();
            Assert.Contains("NVIDIA GeForce RTX 5090", visuals);
            Assert.Contains("Eye 5728x4400", visuals);
            Assert.Contains("P:2004x1540 + F:1146x880", visuals);
            Assert.Contains("YCoCg / LogQuant+Compact1", visuals);
            Assert.Contains("Sharpen comp=on, luma=on", visuals);
            Assert.Contains("1 dyn periph resize(s)", visuals);
            Assert.Contains("2 GPU step-down(s)", visuals);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SupportReportBuilder_FormatsSummaryAndBoundedGitHubIssueUrl()
    {
        var summary = new SessionSummaryMetrics(
            HeadsetName: "Play For Dream PFDM MR",
            RefreshHz: 80,
            BitrateMbps: 500,
            DurationSeconds: 130,
            FramesPresented: 4263,
            FramesDropped: 0,
            RepeatFrames: 44,
            AbrCuts: 1,
            RttMeanMs: 17.5,
            RttMaxMs: 21.4,
            DecodeMeanMs: 1.7,
            DrawMeanMs: 1.3,
            PoseMatchPercent: 100.0,
            HostGpu: "NVIDIA GeForce RTX 5090",
            EyeResolution: "5728x4400",
            PeriphResolution: "2290x1760",
            FocusResolution: "1146x880",
            ColorSpace: "YCoCg",
            Bitstream: "LogQuant+Compact1",
            Sharpness: "comp=on, luma=on");

        var report = new SessionHealthReport(
            HealthSeverity.Warning,
            DateTimeOffset.UtcNow,
            new[]
            {
                new SessionHealthFinding(
                    "NET_JITTER_BUF_THRASH",
                    HealthSeverity.Warning,
                    HealthCategory.Network,
                    "Wi-Fi Jitter Buffer Latched (3x)",
                    "Client engaged +1 frame jitter buffering 3 times.")
            },
            summary);

        var bundle = new SessionLogBundle(
            Directory: @"C:\Logs\20261224-180000",
            SessionId: "20261224-180000",
            StartedUtc: DateTime.UtcNow.AddMinutes(-2),
            EndedUtc: DateTime.UtcNow,
            IsSnapshot: false,
            Files: Array.Empty<string>(),
            Notes: Array.Empty<string>(),
            Health: report);

        var md = SupportReportBuilder.BuildClipboardSummary(
            bundle, report, appVersion: "0.119", osDescription: "Windows 11", zipPath: @"C:\Logs\20261224-180000.zip");

        Assert.Contains("PyrolinkVR Diagnostics", md);
        Assert.Contains("0.119", md);
        Assert.Contains("Play For Dream PFDM MR @ 80 Hz", md);
        Assert.Contains("P:2290x1760 + F:1146x880", md);
        Assert.Contains("20261224-180000.zip", md);
        Assert.Contains("NET_JITTER_BUF_THRASH", md);

        var url = SupportReportBuilder.BuildGitHubIssueUrl(
            bundle, report, appVersion: "0.119", osDescription: "Windows 11", zipPath: @"C:\Logs\20261224-180000.zip");

        Assert.StartsWith("https://github.com/system-vr/PyrolinkVR/issues/new?template=bug_report.yml", url);
        Assert.Contains("version=0.119", url);
        Assert.Contains("diagnostics=", url);
        Assert.True(url.Length <= SupportReportBuilder.MaxUrlLength, $"URL length {url.Length} exceeded cap");
    }
}
