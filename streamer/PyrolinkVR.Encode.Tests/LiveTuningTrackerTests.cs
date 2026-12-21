using PyrolinkVR.Encode;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

public sealed class LiveTuningTrackerTests
{
    [Fact]
    public void SliderChanges_AfterSessionConfigRefresh_EmitLiveCommands()
    {
        var tracker = new LiveTuningTracker();
        var initial = new HeadsetProfileSettings
        {
            BitrateMbps = 600,
            PeripheralMultiplier = 0.50,
            FocusMultiplier = 0.80,
            HorizontalFocusSection = 0.20,
            VerticalFocusSection = 0.20,
            AudioOutputDeviceId = "{0.0.0.00000000}.{dev-a}",
            MicTargetDeviceId = null,
        };
        tracker.Reset(initial);

        // Mirror OnSliderChanged: rebuilding StreamerOptions first must never clobber the tracker baseline.
        var edited = initial with
        {
            BitrateMbps = 950,
            PeripheralMultiplier = 0.40,
            FocusMultiplier = 1.25,
            HorizontalFocusSection = 0.35,
            VerticalFocusSection = 0.40,
            AudioOutputDeviceId = "{0.0.0.00000000}.{dev-b}",
            MicTargetDeviceId = "{0.0.0.00000000}.{mic-1}",
        };
        _ = edited.ToStreamerOptions();

        Assert.True(tracker.TryCreateBitrateCommand(edited.BitrateMbps, out var mbpsCmd));
        Assert.Equal("mbps 950", mbpsCmd);
        Assert.False(tracker.TryCreateBitrateCommand(950, out _));

        Assert.True(tracker.TryCreatePeripheralCommand(edited.PeripheralMultiplier, out var periphCmd));
        Assert.Equal("periph 0.40", periphCmd);
        Assert.False(tracker.TryCreatePeripheralCommand(0.40001, out _));

        Assert.True(tracker.TryCreateFocusMultCommand(edited.FocusMultiplier, out var fmCmd));
        Assert.Equal("focus-mult 1.25", fmCmd);
        Assert.False(tracker.TryCreateFocusMultCommand(1.25, out _));

        Assert.True(tracker.TryCreateFocusXCommand(edited.HorizontalFocusSection, out var fxCmd));
        Assert.Equal("focus-x 0.35", fxCmd);
        Assert.False(tracker.TryCreateFocusXCommand(0.35001, out _));

        Assert.True(tracker.TryCreateFocusYCommand(edited.VerticalFocusSection, out var fyCmd));
        Assert.Equal("focus-y 0.40", fyCmd);
        Assert.False(tracker.TryCreateFocusYCommand(0.40, out _));

        Assert.False(tracker.TryCreateFocusQualityCommand(46.5, out _));
        Assert.True(tracker.TryCreateFocusQualityCommand(44.5, out var fqCmd));
        Assert.Equal("focusqual 44.5", fqCmd);
        Assert.False(tracker.TryCreateFocusQualityCommand(44.5, out _));
        Assert.True(tracker.TryCreateFocusQualityCommand(60.0, out var fqMaxCmd));
        Assert.Equal("focusqual max", fqMaxCmd);

        Assert.True(tracker.TryCreateAudioOutputCommand(edited.AudioOutputDeviceId, out var outCmd));
        Assert.Equal("audio-out {0.0.0.00000000}.{dev-b}", outCmd);
        Assert.False(tracker.TryCreateAudioOutputCommand(edited.AudioOutputDeviceId, out _));
        Assert.True(tracker.TryCreateAudioOutputCommand(null, out var outDefaultCmd));
        Assert.Equal("audio-out default", outDefaultCmd);

        Assert.True(tracker.TryCreateMicTargetCommand(edited.MicTargetDeviceId, out var micCmd));
        Assert.Equal("mic-sink {0.0.0.00000000}.{mic-1}", micCmd);
        Assert.False(tracker.TryCreateMicTargetCommand(edited.MicTargetDeviceId, out _));
        Assert.True(tracker.TryCreateMicTargetCommand(null, out var micNoneCmd));
        Assert.Equal("mic-sink none", micNoneCmd);
    }

    [Fact]
    public void Reset_UpdatesBaselineAfterProfileSwitch()
    {
        var tracker = new LiveTuningTracker();
        tracker.Reset(new HeadsetProfileSettings { BitrateMbps = 1500, HorizontalFocusSection = 0.35, VerticalFocusSection = 0.35 });

        var playForDream = new HeadsetProfileSettings { BitrateMbps = 600, HorizontalFocusSection = 0.20, VerticalFocusSection = 0.20 };
        tracker.Reset(playForDream);

        // Moving back up to 1500 Mbps after loading the 600 Mbps profile must still send a command.
        Assert.True(tracker.TryCreateBitrateCommand(1500, out var cmd));
        Assert.Equal("mbps 1500", cmd);
    }

    [Fact]
    public void ApplyLiveCommand_AcceptsAllTrackerFormats_WithoutThrowingWhenIdle()
    {
        using var service = new HostSessionService();
        // When idle there is no active streamer; ApplyLiveCommand returns false cleanly.
        var tracker = new LiveTuningTracker();
        tracker.Reset(new HeadsetProfileSettings { BitrateMbps = 600, HorizontalFocusSection = 0.20, VerticalFocusSection = 0.20 });

        Assert.True(tracker.TryCreateBitrateCommand(800, out var mbpsCmd));
        Assert.False(service.ApplyLiveCommand(mbpsCmd, out _));
        Assert.True(tracker.TryCreatePeripheralCommand(0.35, out var periphCmd));
        Assert.False(service.ApplyLiveCommand(periphCmd, out _));
        Assert.True(tracker.TryCreateFocusMultCommand(1.10, out var fmCmd));
        Assert.False(service.ApplyLiveCommand(fmCmd, out _));
        Assert.True(tracker.TryCreateFocusXCommand(0.45, out var fxCmd));
        Assert.False(service.ApplyLiveCommand(fxCmd, out _));
        Assert.True(tracker.TryCreateFocusYCommand(0.50, out var fyCmd));
        Assert.False(service.ApplyLiveCommand(fyCmd, out _));
        Assert.True(tracker.TryCreateAudioOutputCommand("{0.0.0.00000000}.{dev-x}", out var outCmd));
        Assert.False(service.ApplyLiveCommand(outCmd, out _));
        Assert.True(tracker.TryCreateMicTargetCommand("{0.0.0.00000000}.{mic-x}", out var micCmd));
        Assert.False(service.ApplyLiveCommand(micCmd, out _));
    }

    [Fact]
    public void HostStatusAndTelemetry_CarryDynamicFoveatedResolutions()
    {
        var status = new HostSessionStatus(
            HostSessionState.Streaming,
            "Streaming",
            CodedWidth: 10312,
            CodedHeight: 5120,
            TargetFps: 80,
            FoveatedPeriphWidth: 1546,
            FoveatedPeriphHeight: 1536,
            FoveatedFocusWidth: 1030,
            FoveatedFocusHeight: 1024);

        Assert.Equal(1546, status.FoveatedPeriphWidth);
        Assert.Equal(1536, status.FoveatedPeriphHeight);
        Assert.Equal(1030, status.FoveatedFocusWidth);
        Assert.Equal(1024, status.FoveatedFocusHeight);

        var snap = new HostTelemetrySnapshot(
            80.0, 600.0, 600.0, 600, 9.0, 0.1, 2.2, 0.5, 4.0, 0.1, 0.0,
            100, 0, 0.1, 0.2, 120.0, 0, true, 1, 0f, 1.5f, 0f, 100, 0,
            false, 1.25, true, true, 1546, 1536, 2578, 2048);

        Assert.Equal(2578, snap.FoveatedFocusWidth);
        Assert.Equal(2048, snap.FoveatedFocusHeight);
    }

    [Fact]
    public void Haptics_command_emits_only_on_change_and_clamps_bounds()
    {
        var tracker = new LiveTuningTracker();
        tracker.Reset(new HeadsetProfileSettings { HapticsStrengthPercent = 100 });

        Assert.False(tracker.TryCreateHapticsCommand(100, out _));

        Assert.True(tracker.TryCreateHapticsCommand(150, out var cmd));
        Assert.Equal("haptics 150", cmd);
        Assert.False(tracker.TryCreateHapticsCommand(150, out _));

        Assert.True(tracker.TryCreateHapticsCommand(0, out cmd));
        Assert.Equal("haptics 0", cmd);

        Assert.True(tracker.TryCreateHapticsCommand(250, out cmd));
        Assert.Equal("haptics 200", cmd);

        Assert.True(tracker.TryCreateHapticsCommand(-10, out cmd));
        Assert.Equal("haptics 0", cmd);
    }

    [Fact]
    public void TryScaleHapticAmplitude_ScalesClampsAndMutesSafely()
    {
        Assert.False(BringUpStreamer.TryScaleHapticAmplitude(0.5f, 0, out _));
        Assert.False(BringUpStreamer.TryScaleHapticAmplitude(float.NaN, 100, out _));
        Assert.False(BringUpStreamer.TryScaleHapticAmplitude(-0.2f, 100, out _));
        Assert.False(BringUpStreamer.TryScaleHapticAmplitude(0f, 150, out _));

        Assert.True(BringUpStreamer.TryScaleHapticAmplitude(0.5f, 100, out var a1));
        Assert.Equal(0.5f, a1, precision: 5);

        Assert.True(BringUpStreamer.TryScaleHapticAmplitude(0.5f, 50, out var a2));
        Assert.Equal(0.25f, a2, precision: 5);

        Assert.True(BringUpStreamer.TryScaleHapticAmplitude(0.8f, 200, out var a3));
        Assert.Equal(1.0f, a3, precision: 5);
    }

    [Fact]
    public void Resetting_bitrate_after_live_change_emits_default_command()
    {
        var tracker = new LiveTuningTracker();
        tracker.Reset(new HeadsetProfileSettings
        {
            BitrateMbps = 400,
            PeripheralMultiplier = 0.45,
            FocusMultiplier = 1.0,
            HorizontalFocusSection = 0.50,
            VerticalFocusSection = 0.50,
            AudioOutputDeviceId = string.Empty,
            MicTargetDeviceId = string.Empty,
            HapticsStrengthPercent = 100,
        });

        // User raises bitrate to 800 Mbps while streaming
        Assert.True(tracker.TryCreateBitrateCommand(800, out var raisedCmd));
        Assert.Equal("mbps 800", raisedCmd);

        // User clicks "Reset Default" (back to 400 Mbps) — must emit a live command
        Assert.True(tracker.TryCreateBitrateCommand(400, out var resetCmd));
        Assert.Equal("mbps 400", resetCmd);

        // Clicking "Reset Default" a second time is a no-op
        Assert.False(tracker.TryCreateBitrateCommand(400, out _));
    }

    [Fact]
    public void HandTracking_command_emits_only_on_change_and_sanitizes_unknown_values()
    {
        var tracker = new LiveTuningTracker();
        tracker.Reset(new HeadsetProfileSettings { HandTrackingMode = HandTrackingMode.Off });

        Assert.False(tracker.TryCreateHandTrackingCommand(HandTrackingMode.Off, out _));

        Assert.True(tracker.TryCreateHandTrackingCommand(HandTrackingMode.ControllerFingers, out var cmd));
        Assert.Equal("handtracking fingers", cmd);
        Assert.False(tracker.TryCreateHandTrackingCommand(HandTrackingMode.ControllerFingers, out _));

        Assert.True(tracker.TryCreateHandTrackingCommand(HandTrackingMode.HandsAndControllers, out cmd));
        Assert.Equal("handtracking hands", cmd);
        Assert.False(tracker.TryCreateHandTrackingCommand(HandTrackingMode.HandsAndControllers, out _));

        Assert.True(tracker.TryCreateHandTrackingCommand((HandTrackingMode)99, out cmd));
        Assert.Equal("handtracking off", cmd);
        Assert.False(tracker.TryCreateHandTrackingCommand(HandTrackingMode.Off, out _));
    }
}
