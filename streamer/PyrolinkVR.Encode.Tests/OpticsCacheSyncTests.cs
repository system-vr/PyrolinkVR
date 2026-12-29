using System;
using System.IO;
using PyrolinkVR.Encode;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

public sealed class OpticsCacheSyncTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _stateDir;
    private readonly string _steamConfigDir;

    public OpticsCacheSyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PyrolinkVR_OpticsTests_" + Guid.NewGuid().ToString("N"));
        _stateDir = Path.Combine(_tempDir, "state");
        _steamConfigDir = Path.Combine(_tempDir, "steam");
        Directory.CreateDirectory(_stateDir);
        Directory.CreateDirectory(_steamConfigDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private void WriteSteamVrSettings(string json) =>
        File.WriteAllText(Path.Combine(_steamConfigDir, "steamvr.vrsettings"), json);

    [Fact]
    public void SyncFiles_At100PercentSlider_WritesExactTargetHeight()
    {
        WriteSteamVrSettings("""
        {
            "steamvr": {
                "supersampleManualOverride": true,
                "supersampleScale": 1.0
            }
        }
        """);

        var res = OpticsCacheSync.SyncFiles(_stateDir, null, 5120, 90, null, _steamConfigDir);

        Assert.True(res.RequestWritten);
        Assert.Equal("5120 90 5120\n", File.ReadAllText(Path.Combine(_stateDir, OpticsCacheSync.RequestFileName)));
    }

    [Fact]
    public void SyncFiles_At225PercentSlider_DividesBySqrtScale()
    {
        WriteSteamVrSettings("""
        {
            "steamvr": {
                "supersampleManualOverride": true,
                "supersampleScale": 2.25
            }
        }
        """);

        var res = OpticsCacheSync.SyncFiles(_stateDir, null, 5120, 0, null, _steamConfigDir);

        Assert.True(res.RequestWritten);
        // 5120 / sqrt(2.25) = 5120 / 1.5 = 3413.33 -> 3413
        Assert.Equal("3413 0 5120\n", File.ReadAllText(Path.Combine(_stateDir, OpticsCacheSync.RequestFileName)));
    }

    [Fact]
    public void SyncFiles_At250PercentSlider_DividesBySqrtScale()
    {
        WriteSteamVrSettings("""
        {
            "steamvr": {
                "supersampleManualOverride": true,
                "supersampleScale": 2.5
            }
        }
        """);

        var res = OpticsCacheSync.SyncFiles(_stateDir, null, 5120, 90, null, _steamConfigDir);

        Assert.True(res.RequestWritten);
        // 5120 / sqrt(2.5) = 3238.17 -> 3238
        Assert.Equal("3238 90 5120\n", File.ReadAllText(Path.Combine(_stateDir, OpticsCacheSync.RequestFileName)));
    }

    [Fact]
    public void SyncFiles_AutoReset_ClearsPriorOverride()
    {
        WriteSteamVrSettings("""
        {
            "steamvr": {
                "supersampleManualOverride": true,
                "supersampleScale": 1.0
            }
        }
        """);

        OpticsCacheSync.SyncFiles(_stateDir, null, 5120, 90, null, _steamConfigDir);
        var reset = OpticsCacheSync.SyncFiles(_stateDir, null, 0, 0, null, _steamConfigDir);

        Assert.True(reset.RequestWritten);
        Assert.Equal("0 0 0\n", File.ReadAllText(Path.Combine(_stateDir, OpticsCacheSync.RequestFileName)));

        // Second Auto call is idempotent
        var resetAgain = OpticsCacheSync.SyncFiles(_stateDir, null, 0, 0, null, _steamConfigDir);
        Assert.False(resetAgain.RequestWritten);
    }

    [Fact]
    public void ReadSteamVrAreaSupersampleScale_AutoMode_UsesGpuSpeedScale()
    {
        WriteSteamVrSettings("""
        {
            "steamvr": {
                "supersampleManualOverride": false,
                "supersampleScale": 2.5,
                "gpuSpeedRenderTargetScale": 1.5
            }
        }
        """);

        // gpuSpeedRenderTargetScale is a linear per-axis multiplier (1.5 -> 2.25x area).
        Assert.Equal(2.25, OpticsCacheSync.ReadSteamVrAreaSupersampleScale(_steamConfigDir), precision: 4);

        var res = OpticsCacheSync.SyncFiles(_stateDir, null, 5120, 0, null, _steamConfigDir);
        Assert.True(res.RequestWritten);
        // 5120 / 1.5 = 3413.33 -> 3413
        Assert.Equal("3413 0 5120\n", File.ReadAllText(Path.Combine(_stateDir, OpticsCacheSync.RequestFileName)));
    }

    [Fact]
    public void ReadSteamVrAreaSupersampleScale_MissingOrCorruptOrOutOfRange_Returns1()
    {
        var missingDir = Path.Combine(_tempDir, "missing");
        Assert.Equal(1.0, OpticsCacheSync.ReadSteamVrAreaSupersampleScale(missingDir));

        WriteSteamVrSettings("{ not valid json");
        Assert.Equal(1.0, OpticsCacheSync.ReadSteamVrAreaSupersampleScale(_steamConfigDir));

        WriteSteamVrSettings("""
        { "steamvr": { "supersampleManualOverride": true, "supersampleScale": 0.0 } }
        """);
        Assert.Equal(1.0, OpticsCacheSync.ReadSteamVrAreaSupersampleScale(_steamConfigDir));
    }

    [Fact]
    public void SyncFiles_ResetsHzToAuto_WhileKeepingManualHeight()
    {
        WriteSteamVrSettings("""
        { "steamvr": { "supersampleManualOverride": true, "supersampleScale": 2.5 } }
        """);

        var r1 = OpticsCacheSync.SyncFiles(_stateDir, null, 5120, 90, null, _steamConfigDir);
        Assert.True(r1.RequestWritten);
        Assert.Equal("3238 90 5120\n", File.ReadAllText(Path.Combine(_stateDir, OpticsCacheSync.RequestFileName)));

        var r2 = OpticsCacheSync.SyncFiles(_stateDir, null, 5120, 0, null, _steamConfigDir);
        Assert.True(r2.RequestWritten);
        Assert.Equal("3238 0 5120\n", File.ReadAllText(Path.Combine(_stateDir, OpticsCacheSync.RequestFileName)));
    }

    [Fact]
    public void SyncFiles_At100PercentSlider_AllowsCustomHeightUpTo5888WithoutClampingAt5600()
    {
        WriteSteamVrSettings("""
        {
            "steamvr": {
                "supersampleManualOverride": true,
                "supersampleScale": 1.0
            }
        }
        """);

        var res = OpticsCacheSync.SyncFiles(_stateDir, null, 5888, 90, null, _steamConfigDir);

        Assert.True(res.RequestWritten);
        Assert.Equal("5888 90 5888\n", File.ReadAllText(Path.Combine(_stateDir, OpticsCacheSync.RequestFileName)));
    }

    [Fact]
    public void ReadSteamVrMaxRecommendedResolution_ParsesValidCapAndIgnoresMissingOrZero()
    {
        Assert.Null(OpticsCacheSync.ReadSteamVrMaxRecommendedResolution(_steamConfigDir));

        WriteSteamVrSettings("""
        { "steamvr": { "maxRecommendedResolution": 4640 } }
        """);
        Assert.Equal(4640, OpticsCacheSync.ReadSteamVrMaxRecommendedResolution(_steamConfigDir));

        WriteSteamVrSettings("""
        { "steamvr": { "maxRecommendedResolution": 0 } }
        """);
        Assert.Null(OpticsCacheSync.ReadSteamVrMaxRecommendedResolution(_steamConfigDir));
    }
}
