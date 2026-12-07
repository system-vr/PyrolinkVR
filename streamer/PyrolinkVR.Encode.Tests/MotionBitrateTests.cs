using PyrolinkVR.Encode;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

public class MotionBitrateTests
{
    [Fact]
    public void Target_scale_stays_unity_within_deadzone_and_hits_clean_floor_at_fast_turn()
    {
        Assert.Equal(1.0, StreamerScheduling.ComputeMotionBitrateTargetScale(0.0));
        Assert.Equal(1.0, StreamerScheduling.ComputeMotionBitrateTargetScale(0.25));
        Assert.Equal(1.0, StreamerScheduling.ComputeMotionBitrateTargetScale(StreamerScheduling.MotionDeadzoneRadPerSec));

        var mid = StreamerScheduling.ComputeMotionBitrateTargetScale(2.5);
        Assert.InRange(mid, StreamerScheduling.MotionCleanMinScale + 0.005, 0.995);

        var maxTurn = StreamerScheduling.ComputeMotionBitrateTargetScale(StreamerScheduling.MotionMaxTurnRadPerSec);
        Assert.Equal(StreamerScheduling.MotionCleanMinScale, maxTurn, 6);
        Assert.Equal(StreamerScheduling.MotionCleanMinScale, StreamerScheduling.ComputeMotionBitrateTargetScale(8.0), 6);

        var deepTurn = StreamerScheduling.ComputeMotionBitrateTargetScale(
            StreamerScheduling.MotionMaxTurnRadPerSec, StreamerScheduling.MotionMinScale);
        Assert.Equal(StreamerScheduling.MotionMinScale, deepTurn, 6);
    }

    [Fact]
    public void Asymmetric_envelope_cuts_faster_than_it_recovers()
    {
        const double dt = 1.0 / 90.0;
        var scale = 1.0;
        for (var i = 0; i < 6; i++)
            scale = StreamerScheduling.UpdateMotionBitrateScale(scale, 5.0, dt);

        // Within ~67 ms of a fast turn, scale should have shed well over half the cut.
        var halfCut = 1.0 - (1.0 - StreamerScheduling.MotionCleanMinScale) * 0.5;
        Assert.True(scale < halfCut, $"expected fast attack drop below {halfCut:F3} in 6 frames, got {scale:F3}");

        var afterTurn = scale;
        var recoveredOneFrame = StreamerScheduling.UpdateMotionBitrateScale(afterTurn, 0.0, dt);
        var droppedOneFrame = StreamerScheduling.UpdateMotionBitrateScale(1.0, 5.0, dt);

        var attackStep = 1.0 - droppedOneFrame;
        var releaseStep = recoveredOneFrame - afterTurn;
        Assert.True(attackStep > releaseStep, $"expected faster attack ({attackStep:F4}) than release ({releaseStep:F4})");

        // Sustained fixation recovers cleanly toward 1.0.
        var s = afterTurn;
        for (var i = 0; i < 30; i++)
            s = StreamerScheduling.UpdateMotionBitrateScale(s, 0.0, dt);
        Assert.True(s > 0.98, $"expected recovery near 1.0 after fixation, got {s:F3}");
    }

    [Fact]
    public void Apply_scale_respects_floor_and_scales_800mbps()
    {
        Assert.Equal(800.0 * StreamerScheduling.MotionMinScale,
            StreamerScheduling.ApplyMotionBitrateScale(800.0, StreamerScheduling.MotionMinScale), 3);
        Assert.Equal(800.0, StreamerScheduling.ApplyMotionBitrateScale(800.0, 1.00), 3);
        // Never cuts below the 120 Mbps VR quality floor when base is above it.
        Assert.Equal(120.0, StreamerScheduling.ApplyMotionBitrateScale(140.0, StreamerScheduling.MotionMinScale), 3);
        // Never raises a lower configured bitrate above itself.
        Assert.Equal(100.0, StreamerScheduling.ApplyMotionBitrateScale(100.0, StreamerScheduling.MotionMinScale), 3);
    }

    [Fact]
    public void Adaptive_motion_floor_deepens_on_turn_pressure_and_relaxes_when_clean()
    {
        var floor = StreamerScheduling.MotionCleanMinScale;
        var cleanStreak = 0;

        // Clean turns stay at the gentle floor.
        floor = StreamerScheduling.UpdateAdaptiveMotionFloor(
            floor, ref cleanStreak, turningOrRecentTurn: true, queueDelayMs: 3.0, lossCount: 0, clientRepeatsDelta: 0, holdCongestion: false);
        Assert.Equal(StreamerScheduling.MotionCleanMinScale, floor, 6);

        // Severe queue delay during a turn deepens the proactive floor immediately.
        floor = StreamerScheduling.UpdateAdaptiveMotionFloor(
            floor, ref cleanStreak, turningOrRecentTurn: true, queueDelayMs: 45.0, lossCount: 0, clientRepeatsDelta: 3, holdCongestion: false);
        Assert.True(floor < 0.75, $"expected proactive floor drop on severe turn stall, got {floor:F3}");

        // PC stall holdCongestion must not falsely penalize Wi-Fi motion floor.
        var beforeHold = floor;
        floor = StreamerScheduling.UpdateAdaptiveMotionFloor(
            floor, ref cleanStreak, turningOrRecentTurn: true, queueDelayMs: 60.0, lossCount: 0, clientRepeatsDelta: 5, holdCongestion: true);
        Assert.Equal(beforeHold, floor, 6);

        // Instantaneous pressure floor drops toward MotionMinScale immediately on live queue delay.
        var pressured = StreamerScheduling.ComputePressureMotionFloor(StreamerScheduling.MotionCleanMinScale, 35.0);
        Assert.Equal(StreamerScheduling.MotionMinScale, pressured, 6);

        // Sustained clean feedback (~20 s) relaxes floor back toward MotionCleanMinScale.
        var depressed = floor;
        for (var i = 0; i < 200; i++)
        {
            floor = StreamerScheduling.UpdateAdaptiveMotionFloor(
                floor, ref cleanStreak, turningOrRecentTurn: false, queueDelayMs: 2.0, lossCount: 0, clientRepeatsDelta: 0, holdCongestion: false);
        }
        Assert.True(floor > depressed, $"expected clean relaxation above {depressed:F3}, got {floor:F3}");
    }

    [Fact]
    public void Yaw_rf_map_learns_bad_sector_and_preempts_turning_into_it()
    {
        var map = new StreamerScheduling.YawRfMap();
        const double badYaw = 1.5;   // ~86 deg
        const double cleanYaw = -1.5; // ~-86 deg

        for (var i = 0; i < 8; i++)
            map.RecordFeedback(badYaw, queueDelayMs: 42.0, lossCount: 0, clientRepeatsDelta: 2, holdCongestion: false);

        // Clean sector stays untouched at 1.00.
        Assert.Equal(1.0, map.ComputeSectorScale(cleanYaw, 0.0), 6);

        // Facing the bad sector trims bitrate proactively.
        var badScale = map.ComputeSectorScale(badYaw, 0.0);
        Assert.InRange(badScale, StreamerScheduling.MotionSectorMinScale, 0.90);

        // Turning toward the bad sector from an adjacent sector preemptively trims before arriving.
        // Sector 5 spans [pi/4, pi/2) = [0.785, 1.571); 0.65 is in clean sector 4, and 0.65 + 4.0*0.12 = 1.13 enters sector 5.
        const double adjacentYaw = 0.65;
        Assert.Equal(1.0, map.ComputeSectorScale(adjacentYaw, 0.0), 6);
        var preemptScale = map.ComputeSectorScale(adjacentYaw, angularYawVelRadPerSec: 4.0);
        Assert.True(preemptScale < 0.95, $"expected preemptive trim turning into bad sector, got {preemptScale:F3}");
    }

    [Fact]
    public void Focus_first_higher_ceiling_preserves_more_focus_during_motion_cut()
    {
        var (periph58, focus58) = FoveatedGeometry.ComputeFoveatedCapsFocusFirst(
            frameBudgetBytes: 420_000, configuredBudgetBytes: 700_000,
            periphW: 1236, periphH: 1228, focusW: 1288, focusH: 1280, focusShareCeilingPercent: 58);
        var (periph68, focus68) = FoveatedGeometry.ComputeFoveatedCapsFocusFirst(
            frameBudgetBytes: 420_000, configuredBudgetBytes: 700_000,
            periphW: 1236, periphH: 1228, focusW: 1288, focusH: 1280, focusShareCeilingPercent: 68);

        Assert.True(focus68 > focus58, $"expected 68% ceiling focusCap ({focus68}) > 58% ceiling ({focus58})");
        Assert.True(periph68 < periph58, $"expected peripheral to absorb more of the motion cut ({periph68} < {periph58})");
        Assert.InRange((periph68 + focus68) * 2, 419_900, 420_000);
    }

    [Fact]
    public void Dynamic_peripheral_scale_protects_bpp_with_hysteresis_and_cooldown()
    {
        // Play For Dream MR geometry: 5156x5120/eye, 80 Hz, focus 1030x1024, user max 0.50x.
        var at500 = StreamerScheduling.ComputeTargetDynamicPeripheralScale(500.0, 1.0, 80, 5156, 5120, 1030, 1024, 0.50);
        var at320 = StreamerScheduling.ComputeTargetDynamicPeripheralScale(320.0, 1.0, 80, 5156, 5120, 1030, 1024, 0.50);
        var at220 = StreamerScheduling.ComputeTargetDynamicPeripheralScale(220.0, 1.0, 80, 5156, 5120, 1030, 1024, 0.50);

        Assert.Equal(0.50, at500, 3);
        Assert.InRange(at320, 0.35, 0.45);
        Assert.InRange(at220, 0.25, 0.35);
        Assert.True(at220 < at320 && at320 < at500);

        // Hysteresis: brief 1 s dip does NOT resize; sustained 2+ s dip steps down by 0.05 and starts cooldown.
        var cur = 0.50;
        double hold = 0.0, cooldown = 0.0;
        for (var i = 0; i < 80; i++) // 1.0 s @ 80 Hz
            cur = StreamerScheduling.UpdateDynamicPeripheralScale(cur, 0.35, 0.50, 1.0 / 80.0, ref hold, ref cooldown);
        Assert.Equal(0.50, cur, 3);

        for (var i = 0; i < 90; i++) // +1.125 s => > 2.0 s
            cur = StreamerScheduling.UpdateDynamicPeripheralScale(cur, 0.35, 0.50, 1.0 / 80.0, ref hold, ref cooldown);
        Assert.Equal(0.45, cur, 3);
        Assert.True(cooldown > 3.0);

        // Step-up requires cooldown (4 s) + 12 s clean hold (16 s total).
        for (var i = 0; i < 80 * 14; i++) // 14 s total (< 4 + 12)
            cur = StreamerScheduling.UpdateDynamicPeripheralScale(cur, 0.50, 0.50, 1.0 / 80.0, ref hold, ref cooldown);
        Assert.Equal(0.45, cur, 3);

        for (var i = 0; i < 80 * 3; i++) // +3 s => 17 s total (> 4 + 12)
            cur = StreamerScheduling.UpdateDynamicPeripheralScale(cur, 0.50, 0.50, 1.0 / 80.0, ref hold, ref cooldown);
        Assert.Equal(0.50, cur, 3);

        // Decode-time loop: high headset GPU decode with decode repeats steps peripheral down even at 500 Mbps.
        var decodeCapped = StreamerScheduling.ComputeTargetDynamicPeripheralScale(
            500.0, 1.0, 80, 5156, 5120, 1030, 1024, 0.50, gpuDecodeMs: 8.5, decodeRepeats: 2);
        Assert.Equal(0.45, decodeCapped, 3);
    }

    [Fact]
    public void View_aware_fec_protects_focus_and_optics_and_chroma_policies_behave_cleanly()
    {
        Assert.Equal(0, StreamerScheduling.ComputeViewFecGroupSize(0, isFocusView: true));
        Assert.Equal(0, StreamerScheduling.ComputeViewFecGroupSize(0, isFocusView: false));
        Assert.Equal(PyrolinkVR.Transport.DatagramCodec.BurstFecGroupSize,
            StreamerScheduling.ComputeViewFecGroupSize(PyrolinkVR.Transport.DatagramCodec.DefaultFecGroupSize, isFocusView: true));
        Assert.Equal(0,
            StreamerScheduling.ComputeViewFecGroupSize(PyrolinkVR.Transport.DatagramCodec.DefaultFecGroupSize, isFocusView: false));
        Assert.Equal(PyrolinkVR.Transport.DatagramCodec.BurstFecGroupSize,
            StreamerScheduling.ComputeViewFecGroupSize(PyrolinkVR.Transport.DatagramCodec.BurstFecGroupSize, isFocusView: true));
        Assert.Equal(PyrolinkVR.Transport.DatagramCodec.DefaultFecGroupSize,
            StreamerScheduling.ComputeViewFecGroupSize(PyrolinkVR.Transport.DatagramCodec.BurstFecGroupSize, isFocusView: false));

        var (fx, fy) = StreamerScheduling.ComputeOpticsDerivedFocusSection(-0.85f, 0.85f, 0.80f, -0.80f);
        Assert.InRange(fx, 0.20, 0.45);
        Assert.InRange(fy, 0.20, 0.45);

        Assert.True(StreamerScheduling.ShouldEnableFocusChroma444(true, 450.0));
        Assert.False(StreamerScheduling.ShouldEnableFocusChroma444(true, 280.0));
        Assert.False(StreamerScheduling.ShouldEnableFocusChroma444(false, 500.0));

        // Honest FEC headroom scales with ULP focus-only/burst parity + 64B header factor.
        Assert.InRange(StreamerScheduling.ComputeFecWireHeadroom(0), 0.94, 0.97);
        Assert.InRange(StreamerScheduling.ComputeFecWireHeadroom(10), 0.90, 0.94);
        Assert.InRange(StreamerScheduling.ComputeFecWireHeadroom(5), 0.84, 0.88);

        // Decode-saturation latch escalates up to 3 steps and clears only after sustained clean hold.
        int steps = 0;
        double cleanHold = 0.0;
        for (int i = 0; i < 4; i++)
            StreamerScheduling.UpdateDecodeSaturationLatch(ref steps, ref cleanHold, 9.5, 1, 12.5, 0.1);
        Assert.Equal(3, steps);
        for (int i = 0; i < 125; i++) // 12.5 s clean
            StreamerScheduling.UpdateDecodeSaturationLatch(ref steps, ref cleanHold, 4.0, 0, 12.5, 0.1);
        Assert.Equal(2, steps);
    }

    [Fact]
    public void FoveatedHeader_EncodesAndDecodesChroma444Flag()
    {
        Span<byte> hdr = stackalloc byte[FoveatedGeometry.FoveatedViewHeaderSize];

        FoveatedGeometry.WriteFoveatedHeader(hdr, 100, 200, 960, 960, 1024, 1024, chroma444: true);
        var raw444 = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(10, 2));
        var h444 = FoveatedGeometry.DecodeCodedHeight(raw444, out var is444);
        Assert.Equal((ushort)1024, h444);
        Assert.True(is444);

        FoveatedGeometry.WriteFoveatedHeader(hdr, 100, 200, 960, 960, 1024, 1024, chroma444: false);
        var raw420 = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(10, 2));
        var h420 = FoveatedGeometry.DecodeCodedHeight(raw420, out var is444Off);
        Assert.Equal((ushort)1024, h420);
        Assert.False(is444Off);
    }

    [Fact]
    public void PcGpuLoadGovernor_StepsPeripheralAndDisablesChroma444UnderSustainedLoad()
    {
        // High PC GPU encode time reduces target peripheral scale even when bandwidth is plentiful.
        var encCapped1 = StreamerScheduling.ComputeTargetDynamicPeripheralScale(
            500.0, 1.0, 80, 5156, 5120, 1030, 1024, 0.50, gpuEncodeMs: 7.5);
        Assert.Equal(0.45, encCapped1, 3);
        var encCapped2 = StreamerScheduling.ComputeTargetDynamicPeripheralScale(
            500.0, 1.0, 80, 5156, 5120, 1030, 1024, 0.50, gpuEncodeMs: 10.5);
        Assert.Equal(0.40, encCapped2, 3);

        // Hysteresis: sustained overload latches pcGpuOverloaded after 2s and disables 4:4:4 focus.
        double ema = 0.0, overHold = 0.0, recHold = 0.0;
        bool overloaded = false;
        bool fastLinear = false;
        for (int i = 0; i < 80 * 3; i++) // 3s at 80 Hz with 8 ms encode + 11 ms game GPU
            fastLinear = StreamerScheduling.UpdatePcGpuLoadState(8.0, 11.0, 80, 1.0 / 80.0, ref ema, ref overHold, ref recHold, ref overloaded);
        Assert.True(fastLinear);
        Assert.True(overloaded);
        Assert.False(StreamerScheduling.ShouldEnableFocusChroma444(true, 450.0, pcGpuOverloaded: overloaded));

        // Sustained clean load for 12s clears overload and restores 4:4:4 eligibility.
        for (int i = 0; i < 80 * 12; i++)
            fastLinear = StreamerScheduling.UpdatePcGpuLoadState(2.0, 5.0, 80, 1.0 / 80.0, ref ema, ref overHold, ref recHold, ref overloaded);
        Assert.False(overloaded);
        Assert.False(fastLinear);
        Assert.True(StreamerScheduling.ShouldEnableFocusChroma444(true, 450.0, pcGpuOverloaded: overloaded));
    }

    [Fact]
    public void UpdatePcGpuLoadState_DoesNotDegradeSolelyOnHighGameMs()
    {
        double ema = 0.0, overHold = 0.0, recHold = 0.0;
        bool overloaded = false;
        bool fastLinear = false;

        // DCS-like 60 FPS on 90 Hz (16.5 ms gameMs) with healthy 1.8 ms encoder must NOT degrade.
        for (int i = 0; i < 90 * 3; i++)
            fastLinear = StreamerScheduling.UpdatePcGpuLoadState(1.8, 16.5, 90, 1.0 / 90.0, ref ema, ref overHold, ref recHold, ref overloaded);

        Assert.False(fastLinear);
        Assert.False(overloaded);

        // Actual encoder pressure (5.5 ms on 90 Hz = 49.5% of 11.1 ms) engages fast-linear.
        for (int i = 0; i < 90; i++)
            fastLinear = StreamerScheduling.UpdatePcGpuLoadState(5.5, 16.5, 90, 1.0 / 90.0, ref ema, ref overHold, ref recHold, ref overloaded);

        Assert.True(fastLinear);
    }

    [Fact]
    public void ComputeSaccadeLeadSec_AdaptsToGameCadenceAndClamps()
    {
        // Full 90 Hz cadence: ~15-16 ms
        var leadFull = StreamerScheduling.ComputeSaccadeLeadSec(90, effectiveGameMs: 8.0, smoothedEncodeMs: 1.5, smoothedNetworkRttMs: 4.0);
        Assert.InRange(leadFull, 0.014, 0.017);

        // DCS @ 60 FPS on 90 Hz (16.6 ms): rises to ~23-24 ms
        var leadDcs = StreamerScheduling.ComputeSaccadeLeadSec(90, effectiveGameMs: 16.6, smoothedEncodeMs: 2.0, smoothedNetworkRttMs: 6.0);
        Assert.InRange(leadDcs, 0.022, 0.025);

        // Extreme stall clamps at 32 ms
        var leadClamped = StreamerScheduling.ComputeSaccadeLeadSec(90, effectiveGameMs: 50.0, smoothedEncodeMs: 5.0, smoothedNetworkRttMs: 10.0);
        Assert.Equal(0.032, leadClamped, 6);
    }

    [Fact]
    public void HalfRateCadenceController_RespectsModesAndAutoHysteresis()
    {
        var ctrl = new StreamerScheduling.HalfRateCadenceController();

        // Off never locks
        for (int i = 0; i < 180; i++)
            Assert.False(ctrl.Update(MotionReprojectionMode.Off, 90, 16.5, 1.0 / 90.0));

        // On locks immediately
        Assert.True(ctrl.Update(MotionReprojectionMode.On, 90, 5.0, 1.0 / 90.0));
        ctrl.Reset();

        // Auto engages after ~1.5s of DCS-like 16.5 ms frames on 90 Hz (11.1 ms period)
        bool locked = false;
        for (int i = 0; i < 90; i++) // 1.0s -> not yet locked
            locked = ctrl.Update(MotionReprojectionMode.Auto, 90, 16.5, 1.0 / 90.0);
        Assert.False(locked);

        for (int i = 0; i < 60; i++) // +0.67s -> past 1.5s threshold
            locked = ctrl.Update(MotionReprojectionMode.Auto, 90, 16.5, 1.0 / 90.0);
        Assert.True(locked);

        // Auto stays locked for 2s of clean frames, then disengages after 4s
        for (int i = 0; i < 180; i++)
            locked = ctrl.Update(MotionReprojectionMode.Auto, 90, 6.0, 1.0 / 90.0);
        Assert.True(locked);

        for (int i = 0; i < 200; i++)
            locked = ctrl.Update(MotionReprojectionMode.Auto, 90, 6.0, 1.0 / 90.0);
        Assert.False(locked);
    }
}
