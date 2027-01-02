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
        Assert.Equal(StreamerScheduling.MotionCleanMinScale - 0.08, floor, 6);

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

        // Focus-first allocation protects high-acuity Focus up to 78% per eye during motion/ABR cuts
        // while keeping a >= 22% shimmer-free peripheral floor and respecting total frame budget.
        Assert.True(focus68 >= focus58, $"expected 68% ceiling focusCap ({focus68}) >= 58% ceiling ({focus58})");
        Assert.True(focus68 >= 150_000, $"expected Focus-first allocation to protect Focus ({focus68})");
        Assert.True(periph68 >= 46_000, $"expected peripheral to retain >= 22% floor ({periph68})");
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

        // Measured gaze age increases saccade lead by 0.5 * clamped(gazeAgeMs, 0..15ms)
        var leadWithAge = StreamerScheduling.ComputeSaccadeLeadSec(90, effectiveGameMs: 8.0, smoothedEncodeMs: 1.5, smoothedNetworkRttMs: 4.0, gazeAgeMs: 8.0);
        Assert.Equal(leadFull + 0.004, leadWithAge, 6);
        var leadAgeClamped = StreamerScheduling.ComputeSaccadeLeadSec(90, effectiveGameMs: 8.0, smoothedEncodeMs: 1.5, smoothedNetworkRttMs: 4.0, gazeAgeMs: 40.0);
        Assert.Equal(leadFull + 0.0075, leadAgeClamped, 6);
        var leadAgeNan = StreamerScheduling.ComputeSaccadeLeadSec(90, effectiveGameMs: 8.0, smoothedEncodeMs: 1.5, smoothedNetworkRttMs: 4.0, gazeAgeMs: double.NaN);
        Assert.Equal(leadFull, leadAgeNan, 6);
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

    [Fact]
    public void GlobalSettings_MapsRemovedReprojectionBackendToAuto()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"pyrolinkvr-reproj-{Guid.NewGuid():N}.json");
        try
        {
            var store = new GlobalStreamerSettingsStore(tmp);
            var saved = GlobalStreamerSettings.Default with
            {
                MotionReprojectionMode = MotionReprojectionMode.On,
                ReprojectionBackend = ReprojectionBackend.HalfRateLock,
            };
            store.Save(saved);
            var loaded = store.Load();
            Assert.Equal(MotionReprojectionMode.On, loaded.MotionReprojectionMode);
            Assert.Equal(ReprojectionBackend.HalfRateLock, loaded.ReprojectionBackend);

            // Legacy JSON containing a removed backend name gracefully falls back to Auto.
            File.WriteAllText(tmp, "{\"ReprojectionBackend\":\"RemovedLegacyBackend\"}");
            var migrated = store.Load();
            Assert.Equal(ReprojectionBackend.Auto, migrated.ReprojectionBackend);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void PeripheralHeadroomReclaim_ShiftsUnusedVbrHeadroomToFocusAndReactsFastToExpansion()
    {
        float ema = 1.0f;
        const int periphCap = 120_000;
        const int focusCap = 160_000;

        // No reclaim before under-cap utilization is observed.
        var (p0, f0) = FoveatedGeometry.ApplyPeripheralHeadroomReclaim(periphCap, focusCap, ema);
        Assert.Equal(periphCap, p0);
        Assert.Equal(focusCap, f0);

        // Peripheral finishes 8% under cap (92% utilization) for 20 frames -> EMA converges near 0.92.
        for (int i = 0; i < 20; i++)
            ema = FoveatedGeometry.UpdatePeripheralCapUtilEma(ema, 110_400, 110_400, periphCap);
        Assert.InRange(ema, 0.91f, 0.935f);

        var (p1, f1) = FoveatedGeometry.ApplyPeripheralHeadroomReclaim(periphCap, focusCap, ema);
        Assert.Equal(periphCap + focusCap, p1 + f1); // Total per-eye budget strictly preserved
        Assert.True(f1 > focusCap + 4000, $"Expected >4 KB shifted to focus, got {f1 - focusCap}");
        Assert.Equal(0, p1 & 3);
        Assert.Equal(0, f1 & 3);

        // Extreme under-cap (50% util) is clamped so at most 12% * 0.80 = 9.6% of periphCap is reclaimed.
        var (pMin, fMax) = FoveatedGeometry.ApplyPeripheralHeadroomReclaim(periphCap, focusCap, 0.50f);
        Assert.Equal(periphCap + focusCap, pMin + fMax);
        Assert.InRange(fMax - focusCap, 10_000, (int)(periphCap * 0.12 * 0.80) + 4);

        // Asymmetric smoothing: expansion back to 100% reacts faster (0.35) than shrinking (0.12).
        float afterExpand = FoveatedGeometry.UpdatePeripheralCapUtilEma(0.92f, periphCap, periphCap, periphCap);
        Assert.True(afterExpand - 0.92f > 0.025f);
    }

    [Fact]
    public void BidirectionalHeadroomReclaim_ShiftsUnusedFocusHeadroomToPeriphWithoutOscillation()
    {
        const int periphCap = 120_000;
        const int focusCap = 180_000;

        // Focus finishes 16% under cap (84% utilization, e.g. CDF 9/7 hitting minRdoBucket) while Periphery is saturated.
        float focusEma = 1.0f;
        for (int i = 0; i < 30; i++)
            focusEma = FoveatedGeometry.UpdateFocusCapUtilEma(focusEma, 151_200, 151_200, focusCap);
        Assert.InRange(focusEma, 0.835f, 0.86f);

        var (p1, f1) = FoveatedGeometry.ApplyBidirectionalHeadroomReclaim(periphCap, focusCap, periphCapUtilEma: 0.99f, focusCapUtilEma: focusEma);
        Assert.Equal(periphCap + focusCap, p1 + f1);
        Assert.True(p1 > periphCap + 10_000, $"Expected >10 KB shifted from Focus to Periphery, got {p1 - periphCap}");
        Assert.Equal(0, p1 & 3);
        Assert.Equal(0, f1 & 3);

        // Extreme Focus under-cap (25%) is clamped at 65% * 0.85 = 55.25% of focusCap.
        var (pMax, fMin) = FoveatedGeometry.ApplyBidirectionalHeadroomReclaim(periphCap, focusCap, periphCapUtilEma: 0.99f, focusCapUtilEma: 0.25f);
        Assert.Equal(periphCap + focusCap, pMax + fMin);
        Assert.InRange(pMax - periphCap, 95_000, (int)(focusCap * 0.65 * 0.85) + 4);

        // When Focus is saturated and Periphery is under cap, shifts Periphery -> Focus as before.
        var (p2, f2) = FoveatedGeometry.ApplyBidirectionalHeadroomReclaim(periphCap, focusCap, periphCapUtilEma: 0.90f, focusCapUtilEma: 0.99f);
        Assert.Equal(periphCap + focusCap, p2 + f2);
        Assert.True(f2 > focusCap + 5_000);

        // When BOTH views are under cap, make no transfer (prevents oscillation & saves Wi-Fi airtime).
        var (pBoth, fBoth) = FoveatedGeometry.ApplyBidirectionalHeadroomReclaim(periphCap, focusCap, periphCapUtilEma: 0.88f, focusCapUtilEma: 0.85f);
        Assert.Equal(periphCap, pBoth);
        Assert.Equal(focusCap, fBoth);

        // Fast asymmetric expansion on Focus (alpha = 0.45) immediately protects center detail on busy frames,
        // including when Focus saturates a lower post-reclaim active cap.
        float expanded = FoveatedGeometry.UpdateFocusCapUtilEma(0.84f, 150_000, 150_000, focusCapBytes: 150_000, nominalFocusCapBytes: focusCap);
        Assert.True(expanded - 0.84f > 0.065f);
        // When Focus finishes cleanly under its active cap, utilization tracks nominalFocusCapBytes without oscillation.
        float steady = FoveatedGeometry.UpdateFocusCapUtilEma(0.75f, 135_000, 135_000, focusCapBytes: 150_000, nominalFocusCapBytes: focusCap);
        Assert.InRange(steady, 0.745f, 0.755f);
    }

    [Fact]
    public void FocusQualityCeiling_MapsDbToMinRdoBucketAndTrimsClosedLoop()
    {
        Assert.Equal(44.5, FoveatedGeometry.SanitizeFocusQualityCeilingDb(44.4));
        Assert.Equal(41.0, FoveatedGeometry.SanitizeFocusQualityCeilingDb(38.0));
        Assert.True(FoveatedGeometry.IsUncappedFocusQuality(60.0));
        Assert.False(FoveatedGeometry.IsUncappedFocusQuality(48.5));
        Assert.True(FoveatedGeometry.IsUncappedFocusQuality(0.0));

        Assert.Equal(20u, FoveatedGeometry.ComputeBaseFocusMinRdoBucket(60.0));
        Assert.Equal(34u, FoveatedGeometry.ComputeBaseFocusMinRdoBucket(59.5));
        Assert.Equal(44u, FoveatedGeometry.ComputeBaseFocusMinRdoBucket(52.0));
        Assert.Equal(51u, FoveatedGeometry.ComputeBaseFocusMinRdoBucket(46.5));
        Assert.Equal(58u, FoveatedGeometry.ComputeBaseFocusMinRdoBucket(41.0));

        // Above ceiling (+0.6 dB deadband) nudges bucket trim up (capped at +10); below ceiling (-0.5 dB) backs off (min -8).
        Assert.Equal(1, FoveatedGeometry.UpdateFocusQualityBucketTrim(0, estPsnrEmaDb: 46.0, ceilingDb: 44.5));
        Assert.Equal(10, FoveatedGeometry.UpdateFocusQualityBucketTrim(10, estPsnrEmaDb: 48.0, ceilingDb: 44.5));
        Assert.Equal(-1, FoveatedGeometry.UpdateFocusQualityBucketTrim(0, estPsnrEmaDb: 43.2, ceilingDb: 44.5));
        Assert.Equal(-8, FoveatedGeometry.UpdateFocusQualityBucketTrim(-8, estPsnrEmaDb: 40.0, ceilingDb: 44.5));
        Assert.Equal(0, FoveatedGeometry.UpdateFocusQualityBucketTrim(0, estPsnrEmaDb: 44.6, ceilingDb: 44.5));
        Assert.Equal(0, FoveatedGeometry.UpdateFocusQualityBucketTrim(3, estPsnrEmaDb: 60.5, ceilingDb: 60.0));

        // Default Focus target is 46.5 dB and live FocusQualityStatus classifies target-met vs. bitrate-limited.
        Assert.Equal(46.5, FoveatedGeometry.DefaultFocusQualityCeilingDb);
        var reclaiming = FocusQualityStatus.Evaluate(estPsnrDb: 46.6, targetCeilingDb: 46.5, focusCapUtil: 0.70f);
        Assert.Equal(FocusQualityMeetState.TargetMetReclaiming, reclaiming.State);
        Assert.Contains("Target met (sharing surplus)", FocusQualityStatus.FormatBadgeText(reclaiming));

        var met = FocusQualityStatus.Evaluate(estPsnrDb: 46.2, targetCeilingDb: 46.5, focusCapUtil: 0.98f);
        Assert.Equal(FocusQualityMeetState.TargetMet, met.State);
        Assert.Contains("Target met", FocusQualityStatus.FormatBadgeText(met));

        var limited = FocusQualityStatus.Evaluate(estPsnrDb: 41.2, targetCeilingDb: 46.5, focusCapUtil: 1.00f);
        Assert.Equal(FocusQualityMeetState.BitrateLimited, limited.State);
        Assert.Contains("bitrate limited", FocusQualityStatus.FormatBadgeText(limited));

        var uncapped = FocusQualityStatus.Evaluate(estPsnrDb: 58.5, targetCeilingDb: 60.0, focusCapUtil: 1.00f);
        Assert.Equal(FocusQualityMeetState.Uncapped, uncapped.State);
        Assert.Contains("Uncapped", FocusQualityStatus.FormatBadgeText(uncapped));

        // Live PeripheralQualityStatus classifies High / Balanced / Compressed tiers cleanly.
        var pUnknown = PeripheralQualityStatus.Evaluate(estPsnrDb: 0.0, periphCapUtil: 1.00f);
        Assert.Equal(PeripheralQualityState.Unknown, pUnknown.State);
        Assert.Null(PeripheralQualityStatus.FormatBadgeText(pUnknown));

        var pHigh = PeripheralQualityStatus.Evaluate(estPsnrDb: 44.9, periphCapUtil: 1.00f);
        Assert.Equal(PeripheralQualityState.High, pHigh.State);
        Assert.Equal("Live 44.9 dB · High", PeripheralQualityStatus.FormatBadgeText(pHigh));

        var pBal = PeripheralQualityStatus.Evaluate(estPsnrDb: 40.5, periphCapUtil: 1.00f);
        Assert.Equal(PeripheralQualityState.Balanced, pBal.State);
        Assert.Equal("Live 40.5 dB · Balanced", PeripheralQualityStatus.FormatBadgeText(pBal));

        var pComp = PeripheralQualityStatus.Evaluate(estPsnrDb: 36.2, periphCapUtil: 1.00f);
        Assert.Equal(PeripheralQualityState.Compressed, pComp.State);
        Assert.Equal("Live 36.2 dB · Compressed", PeripheralQualityStatus.FormatBadgeText(pComp));
        Assert.Contains("36.2 dB", PeripheralQualityStatus.FormatTooltip(pComp));
    }

    [Fact]
    public void UnifiedFramePacing_CapsTotalPaceAt30PctAndPreventsRunaway()
    {
        // Clean link (excessSpan=0, qDelay=0) at 80 Hz (12.5 ms): stays near minimum floor (~1.2 ms).
        var (focLow, perLow, totLow) = StreamerScheduling.ComputeUnifiedFramePaceTicks(
            focusTailBytes: 200_000, periphBytes: 200_000, framePeriodMs: 12.5,
            adaptivePaceScale: 1.0, emaExcessSpanMs: 0.0, qDelayMs: 0.0);
        Assert.InRange(totLow, 1.0, 1.3);
        Assert.True(focLow > 0 && perLow > 0);

        // Heavy congestion (excessSpan=8 ms, qDelay=6 ms): strictly capped at 30% of period (3.75 ms).
        var (focHi, perHi, totHi) = StreamerScheduling.ComputeUnifiedFramePaceTicks(
            focusTailBytes: 300_000, periphBytes: 150_000, framePeriodMs: 12.5,
            adaptivePaceScale: 1.25, emaExcessSpanMs: 8.0, qDelayMs: 6.0);
        Assert.InRange(totHi, 3.5, 3.751);
        Assert.True(focHi > perHi, "Focus tail with 2x bytes must receive proportionally larger share");

        // Severe AP queue spike (qDelay=35 ms): widens cap up to 46% of period (5.75 ms) to stop tail-drops.
        var (_, _, totSevere) = StreamerScheduling.ComputeUnifiedFramePaceTicks(
            focusTailBytes: 300_000, periphBytes: 150_000, framePeriodMs: 12.5,
            adaptivePaceScale: 1.25, emaExcessSpanMs: 8.0, qDelayMs: 35.0);
        Assert.InRange(totSevere, 5.5, 5.751);
    }

    [Fact]
    public void DecodeSaturationLatch_AccountsForTotalClientGpuLoad()
    {
        int esc = 0;
        double cleanHold = 0.0;
        // gpu_dec = 5.0 ms (40% of 12.5 ms) alone would NOT trip, but + gpu_draw = 5.0 ms -> 80% > 78% trips!
        StreamerScheduling.UpdateDecodeSaturationLatch(ref esc, ref cleanHold, 5.0, 0, 12.5, 0.10, emaGpuDrawMs: 5.0);
        Assert.Equal(1, esc);

        // Recovers only when total GPU drops <= 62% with zero decode repeats.
        for (int i = 0; i < 130; i++)
            StreamerScheduling.UpdateDecodeSaturationLatch(ref esc, ref cleanHold, 3.5, 0, 12.5, 0.10, emaGpuDrawMs: 3.0);
        Assert.Equal(0, esc);
    }

    [Fact]
    public void ClientGpuGovernor_StepsDownAfterSustainedOverloadAndLatchesFailed444Pixels()
    {
        var gov = new StreamerScheduling.ClientGpuGovernor();
        gov.Reset(nowSec: 0.0);
        const long hiFocusPx = 1920L * 1920L;
        const long loFocusPx = 1280L * 1280L;

        // 1.4 s of overload (past 8.0 s startup grace) does not trigger yet.
        Assert.False(gov.Step(nowSec: 10.0, emaGpuDecodeMs: 8.0, emaGpuDrawMs: 4.0, waitPeriodRatio: 1.0, framePeriodMs: 12.5, focusPixels: hiFocusPx));
        Assert.False(gov.Step(nowSec: 11.4, emaGpuDecodeMs: 8.0, emaGpuDrawMs: 4.0, waitPeriodRatio: 1.0, framePeriodMs: 12.5, focusPixels: hiFocusPx));
        // Crossing 2.5 s triggers overload and latches hiFocusPx.
        Assert.True(gov.Step(nowSec: 12.6, emaGpuDecodeMs: 8.0, emaGpuDrawMs: 4.0, waitPeriodRatio: 1.0, framePeriodMs: 12.5, focusPixels: hiFocusPx));
        Assert.Equal(hiFocusPx, gov.Failed444FocusPixels);

        // Even after 10 s of clean headroom at the SAME hiFocusPx, governor stays latched (no 13s stutter loop).
        Assert.True(gov.Step(nowSec: 12.0, emaGpuDecodeMs: 2.5, emaGpuDrawMs: 2.0, waitPeriodRatio: 1.0, framePeriodMs: 12.5, focusPixels: hiFocusPx));
        Assert.True(gov.Step(nowSec: 25.0, emaGpuDecodeMs: 2.5, emaGpuDrawMs: 2.0, waitPeriodRatio: 1.0, framePeriodMs: 12.5, focusPixels: hiFocusPx));

        // Lowering Focus resolution below failed pixel count allows recovery after 8.0 s clean.
        Assert.True(gov.Step(nowSec: 26.0, emaGpuDecodeMs: 2.5, emaGpuDrawMs: 2.0, waitPeriodRatio: 1.0, framePeriodMs: 12.5, focusPixels: loFocusPx));
        Assert.False(gov.Step(nowSec: 34.1, emaGpuDecodeMs: 2.5, emaGpuDrawMs: 2.0, waitPeriodRatio: 1.0, framePeriodMs: 12.5, focusPixels: loFocusPx));
    }

    [Fact]
    public void ClientGpuGovernor_StepsDownFocusCdf97FirstAndLatchesFailedPixels()
    {
        var gov = new StreamerScheduling.ClientGpuGovernor();
        gov.Reset(nowSec: 0.0);
        const long wideFocusPx = 2290L * 1760L;
        const long compactFocusPx = 1146L * 880L;

        // Sustained GPU decode overload on wide 4:2:0 CDF 9/7 focus drops CDF 9/7 -> CDF 5/3 first
        // without touching FocusMultiplier and latches the failed pixel count.
        gov.Step(nowSec: 10.0, emaGpuDecodeMs: 8.8, emaGpuDrawMs: 3.1, waitPeriodRatio: 1.25, framePeriodMs: 12.5,
            focusPixels: wideFocusPx, focusCurrently444: false, currentFocusMultiplier: 1.0, requestedFocusMultiplier: 1.0, focusCurrentlyCdf97: true);
        Assert.False(gov.Cdf97Overloaded);
        gov.Step(nowSec: 12.6, emaGpuDecodeMs: 8.8, emaGpuDrawMs: 3.1, waitPeriodRatio: 1.25, framePeriodMs: 12.5,
            focusPixels: wideFocusPx, focusCurrently444: false, currentFocusMultiplier: 1.0, requestedFocusMultiplier: 1.0, focusCurrentlyCdf97: true);
        Assert.True(gov.Cdf97Overloaded);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.StepDownCdf97, gov.LastAction);
        Assert.Equal(wideFocusPx, gov.FailedCdf97FocusPixels);
        Assert.True(double.IsPositiveInfinity(gov.FocusMultiplierCap));

        // Staying at wideFocusPx with clean CDF 5/3 decode must NOT oscillate back to CDF 9/7.
        gov.Step(nowSec: 16.0, emaGpuDecodeMs: 1.6, emaGpuDrawMs: 2.5, waitPeriodRatio: 1.0, framePeriodMs: 12.5,
            focusPixels: wideFocusPx, focusCurrently444: false, currentFocusMultiplier: 1.0, requestedFocusMultiplier: 1.0, focusCurrentlyCdf97: false);
        gov.Step(nowSec: 26.0, emaGpuDecodeMs: 1.6, emaGpuDrawMs: 2.5, waitPeriodRatio: 1.0, framePeriodMs: 12.5,
            focusPixels: wideFocusPx, focusCurrently444: false, currentFocusMultiplier: 1.0, requestedFocusMultiplier: 1.0, focusCurrentlyCdf97: false);
        Assert.True(gov.Cdf97Overloaded);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.None, gov.LastAction);

        // Shrinking Focus below wideFocusPx with >= 8.0 s of clean headroom restores CDF 9/7.
        gov.Step(nowSec: 27.0, emaGpuDecodeMs: 1.6, emaGpuDrawMs: 1.0, waitPeriodRatio: 1.0, framePeriodMs: 12.5,
            focusPixels: compactFocusPx, focusCurrently444: false, currentFocusMultiplier: 1.0, requestedFocusMultiplier: 1.0, focusCurrentlyCdf97: false);
        gov.Step(nowSec: 35.1, emaGpuDecodeMs: 1.6, emaGpuDrawMs: 1.0, waitPeriodRatio: 1.0, framePeriodMs: 12.5,
            focusPixels: compactFocusPx, focusCurrently444: false, currentFocusMultiplier: 1.0, requestedFocusMultiplier: 1.0, focusCurrentlyCdf97: false);
        Assert.False(gov.Cdf97Overloaded);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.RestoreCdf97, gov.LastAction);

        // Explicit ResetCdf97Fallback clears the pixel latch cleanly.
        gov.ResetCdf97Fallback();
        Assert.Equal(long.MaxValue, gov.FailedCdf97FocusPixels);
    }

    [Fact]
    public void ClientGpuGovernor_DoesNotDropCdf97OnPureWifiStallWithLowGpuLoad()
    {
        var gov = new StreamerScheduling.ClientGpuGovernor();
        gov.Reset(nowSec: 0.0);
        const long compactFocusPx = 1146L * 880L;

        // Pure Wi-Fi stall (waitPeriodRatio = 1.25x) while GPU decode + draw are light (2.6 + 1.4 ms @ 80 Hz)
        // must NOT step down CDF 9/7 or cascade into FocusMultiplier.
        gov.Step(nowSec: 10.0, emaGpuDecodeMs: 2.6, emaGpuDrawMs: 1.4, waitPeriodRatio: 1.25, framePeriodMs: 12.5,
            focusPixels: compactFocusPx, focusCurrently444: false, currentFocusMultiplier: 1.0, requestedFocusMultiplier: 1.0, focusCurrentlyCdf97: true);
        gov.Step(nowSec: 13.0, emaGpuDecodeMs: 2.6, emaGpuDrawMs: 1.4, waitPeriodRatio: 1.25, framePeriodMs: 12.5,
            focusPixels: compactFocusPx, focusCurrently444: false, currentFocusMultiplier: 1.0, requestedFocusMultiplier: 1.0, focusCurrentlyCdf97: true);
        Assert.False(gov.Cdf97Overloaded);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.None, gov.LastAction);
        Assert.True(double.IsPositiveInfinity(gov.FocusMultiplierCap));
    }

    [Fact]
    public void ClientGpuGovernor_DoesNotClampLocked90HzHeadsetOnFullFrameBusyDecode()
    {
        var gov = new StreamerScheduling.ClientGpuGovernor();
        gov.Reset(nowSec: 0.0);
        const long q3FocusPx = 1774L * 2688L;

        // Quest 3 @ 90 Hz (11.11 ms): full-frame gpu_decode_busy_ms=5.5 ms + draw=4.5 ms (totalFrac=0.90)
        // while holding locked 90 FPS (wait=1.00x) must NOT falsely clamp FocusMultiplier.
        gov.Step(nowSec: 10.0, emaGpuDecodeMs: 5.5, emaGpuDrawMs: 4.5, waitPeriodRatio: 1.00, framePeriodMs: 11.11,
            focusPixels: q3FocusPx, focusCurrently444: false, currentFocusMultiplier: 0.95, requestedFocusMultiplier: 0.95);
        gov.Step(nowSec: 15.0, emaGpuDecodeMs: 5.5, emaGpuDrawMs: 4.5, waitPeriodRatio: 1.00, framePeriodMs: 11.11,
            focusPixels: q3FocusPx, focusCurrently444: false, currentFocusMultiplier: 0.95, requestedFocusMultiplier: 0.95);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.None, gov.LastAction);
        Assert.True(double.IsPositiveInfinity(gov.FocusMultiplierCap));
    }

    [Fact]
    public void ReanchorMinFeedbackRtt_NeverDragsDownToBareIdlePing()
    {
        // Idle 100-byte ping = 2.5 ms at 80 Hz (12.5 ms period) -> expected frame floor = 2.5 + 3.125 = 5.625 ms.
        // Healthy minRtt of 6.0 ms must NOT be dragged down to 2.5 ms.
        double healthy = StreamerScheduling.ReanchorMinFeedbackRttMs(minFeedbackRttMs: 6.0, pingMinRttMs: 2.5, framePeriodMs: 12.5, lossCount: 0);
        Assert.Equal(6.0, healthy);

        // Early-session queue-biased minRtt of 14.0 ms (> 5.625 + 3.0) IS nudged gently downward.
        double biased = StreamerScheduling.ReanchorMinFeedbackRttMs(minFeedbackRttMs: 14.0, pingMinRttMs: 2.5, framePeriodMs: 12.5, lossCount: 0);
        Assert.True(biased < 14.0 && biased > 13.0);
    }

    [Fact]
    public void SerializationAdjustedRtt_CapsCreditAt20PctAndRespectsAirtimeSaturation()
    {
        // Credit is capped strictly at 20% of period (2.5 ms at 80 Hz) so multi-frame AP queues aren't masked.
        double adj = StreamerScheduling.ComputeSerializationAdjustedRttMs(
            effFbRttMs: 10.0, minFeedbackRttMs: 4.0, lossCount: 0, fecRepairedDelta: 0, airtimeSaturated: false,
            meanWireBytes: 937_500.0, emaDrainBytesPerMs: 200_000.0, framePeriodMs: 12.5);
        Assert.InRange(adj, 7.49, 7.51);

        // Non-zero loss or airtime saturation must NOT subtract serialization time.
        double withSat = StreamerScheduling.ComputeSerializationAdjustedRttMs(
            effFbRttMs: 10.0, minFeedbackRttMs: 4.0, lossCount: 0, fecRepairedDelta: 0, airtimeSaturated: true,
            meanWireBytes: 937_500.0, emaDrainBytesPerMs: 200_000.0, framePeriodMs: 12.5);
        Assert.Equal(10.0, withSat);
    }

    [Fact]
    public void WmmQosProber_UsesWallClockSecondsAndAllowsReprobeAfter60s()
    {
        var prober = new StreamerScheduling.WmmQosProber();
        // High queue delay sustained for 2.5 s wall-clock (even at 30 Hz feedback) triggers AC_BE probe.
        Assert.Equal(StreamerScheduling.QosAction.None,
            prober.Step(nowSec: 1.0, qosDisabled: false, queueDelayMs: 5.5, framePeriodMs: 12.5, lossCount: 0, holdCongestion: false, emaRxSpanMs: 6.0, sampleRxSpanMs: 6.0));
        Assert.Equal(StreamerScheduling.QosAction.None,
            prober.Step(nowSec: 3.4, qosDisabled: false, queueDelayMs: 5.5, framePeriodMs: 12.5, lossCount: 0, holdCongestion: false, emaRxSpanMs: 6.0, sampleRxSpanMs: 6.0));
        Assert.Equal(StreamerScheduling.QosAction.Release,
            prober.Step(nowSec: 3.6, qosDisabled: false, queueDelayMs: 5.5, framePeriodMs: 12.5, lossCount: 0, holdCongestion: false, emaRxSpanMs: 6.0, sampleRxSpanMs: 6.0));

        // 5.0 s probe window with no improvement restores AC_VI and enters 60 s cooldown.
        Assert.Equal(StreamerScheduling.QosAction.None,
            prober.Step(nowSec: 8.4, qosDisabled: true, queueDelayMs: 5.5, framePeriodMs: 12.5, lossCount: 0, holdCongestion: false, emaRxSpanMs: 5.9, sampleRxSpanMs: 5.9));
        Assert.Equal(StreamerScheduling.QosAction.Restore,
            prober.Step(nowSec: 8.7, qosDisabled: true, queueDelayMs: 5.5, framePeriodMs: 12.5, lossCount: 0, holdCongestion: false, emaRxSpanMs: 5.9, sampleRxSpanMs: 5.9));
        Assert.True(prober.InCooldown(30.0));
        Assert.False(prober.InCooldown(70.0));
    }

    [Fact]
    public void ComputeFoveatedCapsFocusFirst_RaisesCeilingForWideFocusSections()
    {
        // Wide focus (2524x2506) vs peripheral (1600x1480): proportional focus share is ~78%.
        // During an ABR trim (frameBudget < configuredBudget), Focus must NOT be starved down to 58%.
        int configuredBudget = 800_000;
        int trimmedBudget = 600_000;
        var (periphCap, focusCap) = FoveatedGeometry.ComputeFoveatedCapsFocusFirst(
            trimmedBudget, configuredBudget, periphW: 1600, periphH: 1480, focusW: 2524, focusH: 2506,
            focusShareCeilingPercent: 58);

        double perEye = trimmedBudget / 2.0;
        double focusShare = focusCap / perEye;
        Assert.InRange(focusShare, 0.70, 0.781);
        Assert.True(periphCap >= perEye * 0.219);
    }

    [Fact]
    public void ClientGpuGovernor_StepsDownFocusMultiplierWhenAlready420()
    {
        var gov = new StreamerScheduling.ClientGpuGovernor();
        gov.Reset(nowSec: 0.0);
        const long hugeFocusPx = 3660L * 3634L;

        // Already on 4:2:0 with FocusMultiplier = 1.45 -> sustained overload (past startup grace) steps FocusMultiplier proportionally in 1 step.
        gov.Step(nowSec: 10.0, emaGpuDecodeMs: 8.5, emaGpuDrawMs: 2.0, waitPeriodRatio: 1.5, framePeriodMs: 12.5,
            focusPixels: hugeFocusPx, focusCurrently444: false, currentFocusMultiplier: 1.45, requestedFocusMultiplier: 1.45);
        gov.Step(nowSec: 12.6, emaGpuDecodeMs: 8.5, emaGpuDrawMs: 2.0, waitPeriodRatio: 1.5, framePeriodMs: 12.5,
            focusPixels: hugeFocusPx, focusCurrently444: false, currentFocusMultiplier: 1.45, requestedFocusMultiplier: 1.45);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.StepDownFocusMultiplier, gov.LastAction);
        Assert.True(gov.FocusMultiplierCap <= 1.05, $"Expected proportional jump <= 1.05x, got {gov.FocusMultiplierCap:0.00}x");
        Assert.False(gov.Overloaded);

        // Cooldown: overload at t=13.0s (< 3.0s since t=11.6s) must NOT trigger another step-down.
        gov.Step(nowSec: 13.0, emaGpuDecodeMs: 8.0, emaGpuDrawMs: 2.0, waitPeriodRatio: 1.4, framePeriodMs: 12.5,
            focusPixels: 1800L * 1800L, focusCurrently444: false, currentFocusMultiplier: 0.60, requestedFocusMultiplier: 1.45);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.None, gov.LastAction);

        // Still overloaded at 0.60x floor after cooldown -> escalates peripheral scale.
        gov.Step(nowSec: 15.7, emaGpuDecodeMs: 8.0, emaGpuDrawMs: 2.0, waitPeriodRatio: 1.4, framePeriodMs: 12.5,
            focusPixels: 1800L * 1800L, focusCurrently444: false, currentFocusMultiplier: 0.60, requestedFocusMultiplier: 1.45);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.EscalatePeripheral, gov.LastAction);
        Assert.True(gov.PeriphEscalationActive);
    }

    [Fact]
    public void UpdateVrAbrStep_CapsMinFeedbackRttUpwardDriftAtExpectedFrameFloor()
    {
        var rc = new PyrolinkVR.Transport.RateController { MaxBps = 600_000_000, CurrentBps = 500_000_000 };
        double minRtt = 5.0;
        int delayStreak = 0;
        long lastCutTick = 0;
        // pingMinRtt = 2.5 ms @ 80 Hz (12.5 ms) -> expectedFrameFloor = 5.625 ms.
        // Sustained 10 ms feedback RTT must NOT drift minRtt above 5.625 ms.
        for (int i = 0; i < 60; i++)
        {
            StreamerScheduling.UpdateVrAbrStep(
                rc, ref minRtt, ref delayStreak, ref lastCutTick,
                nowTick: (i + 1) * 1000L,
                elapsedMs: 5000.0 + i * 100.0,
                feedbackRttMs: 10.0f,
                lossFrames: 0,
                periodMs: 12.5,
                pingMinRttMs: 2.5);
        }
        Assert.True(minRtt <= 5.63, $"minRtt drifted to {minRtt:F3} ms above expected frame floor 5.625 ms");
    }

    [Fact]
    public void GameEyeResolutionFilter_AppliesHysteresisAndCooldownForDynamicResGames()
    {
        var filter = new FoveatedGeometry.GameEyeResolutionFilter();

        // Fallback to full canvas when no game layer is reported.
        Assert.Equal((6312, 6268), filter.Resolve(6312, 6268, 0, 0, nowSec: 1.0));

        // First valid L0 game layer adopts immediately.
        Assert.Equal((5156, 5116), filter.Resolve(6312, 6268, 5156, 5116, nowSec: 2.0));

        // Single-frame dynamic-res blip (e.g. overlay close at 3645x3617) after > 3.0 s dwell
        // MUST NOT switch immediately; returning to 5156x5116 cancels the candidate cleanly.
        Assert.Equal((5156, 5116), filter.Resolve(6312, 6268, 3645, 3617, nowSec: 10.0));
        Assert.Equal((5156, 5116), filter.Resolve(6312, 6268, 5156, 5116, nowSec: 10.04));

        // Small dynamic-res step (< 8%) is ignored even when sustained.
        Assert.Equal((5156, 5116), filter.Resolve(6312, 6268, 4900, 4860, nowSec: 12.0));
        Assert.Equal((5156, 5116), filter.Resolve(6312, 6268, 4900, 4860, nowSec: 15.0));

        // Large step (>= 8%) must remain continuously steady for >= 1.5 s (and >= 3.0 s since last switch).
        Assert.Equal((5156, 5116), filter.Resolve(6312, 6268, 4200, 4160, nowSec: 16.0));
        Assert.Equal((5156, 5116), filter.Resolve(6312, 6268, 4200, 4160, nowSec: 17.2));
        Assert.Equal((4200, 4160), filter.Resolve(6312, 6268, 4200, 4160, nowSec: 17.6));
    }

    [Fact]
    public void GameEyeResolutionFilter_IgnoresSub256DummyStartupTextures()
    {
        var filter = new FoveatedGeometry.GameEyeResolutionFilter();

        // 16x16 dummy L0 texture during game launch must not latch or shrink Focus.
        Assert.Equal((6312, 6268), filter.Resolve(6312, 6268, 16, 16, nowSec: 1.0));
        Assert.Equal((6312, 6268), filter.Resolve(6312, 6268, 64, 64, nowSec: 1.2));

        // Real game eye texture arriving 0.45 s later adopts immediately (not blocked by 3 s dwell).
        Assert.Equal((5532, 5116), filter.Resolve(6312, 6268, 5532, 5116, nowSec: 1.45));

        // Mid-session dummy blip holds the settled game resolution instead of switching.
        Assert.Equal((5532, 5116), filter.Resolve(6312, 6268, 16, 16, nowSec: 6.0));
        Assert.Equal((5532, 5116), filter.Resolve(6312, 6268, 16, 16, nowSec: 9.0));
    }

    [Fact]
    public void ComputeFoveatedCapsFocusPriority_FundsWideFocusBeforeSurplus()
    {
        // Wide 0.40x0.40 Focus (2062x2046) vs peripheral (1600x1480) at steady 700 Mbps @ 80 Hz (~1.09 MB/frame, ~546 KB/eye).
        var (periphCap, focusCap) = FoveatedGeometry.ComputeFoveatedCaps(
            frameBudgetBytes: 1_093_750, periphW: 1600, periphH: 1480, focusW: 2062, focusH: 2046);
        double focusBpp = (focusCap * 8.0) / (2062.0 * 2046.0);
        double periphBpp = (periphCap * 8.0) / (1600.0 * 1480.0);
        Assert.True(focusBpp >= 0.78, $"Expected Focus bpp >= 0.78, got {focusBpp:F2}");
        Assert.True(periphBpp >= 0.29, $"Expected shimmer-free peripheral bpp >= 0.29, got {periphBpp:F2}");
        Assert.True(periphCap + focusCap <= 1_093_750 / 2);
    }

    [Fact]
    public void FocusStatus_AtDefault1xInGame_IsNotCappedAndBadgeIsHidden()
    {
        var split = PyrolinkVR.Video.ViewSplitSettings.Default with { FocusSectionX = 0.30, FocusSectionY = 0.30, FocusMultiplier = 1.00 };
        var status = FocusResolutionStatus.Resolve(
            canvasEyeW: 6312, canvasEyeH: 6268,
            settledGameEyeW: 5156, settledGameEyeH: 5116,
            requestedSplit: split,
            gpuGovernorMultCap: double.PositiveInfinity,
            runtimeMaxFocusW: 3840, runtimeMaxFocusH: 3552);

        Assert.Equal(FocusCapReason.None, status.CapReason);
        Assert.False(status.IsCapped);
        Assert.Equal(1.00f, status.EffectiveMultiplier, 2);
        Assert.Equal("1.00×", FocusResolutionStatus.FormatFocusMultiplierReadout(status));
        Assert.Null(FocusResolutionStatus.FormatFocusCapBadge(status));
    }

    [Fact]
    public void FocusStatus_Above1xInGame_CapsAt1xGameNative()
    {
        var split = PyrolinkVR.Video.ViewSplitSettings.Default with { FocusSectionX = 0.30, FocusSectionY = 0.30, FocusMultiplier = 1.50 };
        var status = FocusResolutionStatus.Resolve(
            canvasEyeW: 6312, canvasEyeH: 6268,
            settledGameEyeW: 5156, settledGameEyeH: 5116,
            requestedSplit: split,
            gpuGovernorMultCap: double.PositiveInfinity,
            runtimeMaxFocusW: 3840, runtimeMaxFocusH: 3552);

        Assert.Equal(FocusCapReason.GameRenderResolution, status.CapReason);
        Assert.True(status.IsCapped);
        Assert.Equal(1.00f, status.EffectiveMultiplier, 2);
        Assert.Equal("1.50× → 1.00×", FocusResolutionStatus.FormatFocusMultiplierReadout(status));
        Assert.Equal("Capped at 1.00× (game native 5156×5116)", FocusResolutionStatus.FormatFocusCapBadge(status));
    }

    [Fact]
    public void FocusStatus_GpuGovernorBelowRequested_ShowsGpuLimit()
    {
        var split = PyrolinkVR.Video.ViewSplitSettings.Default with { FocusSectionX = 0.30, FocusSectionY = 0.30, FocusMultiplier = 1.00 };
        var status = FocusResolutionStatus.Resolve(
            canvasEyeW: 6312, canvasEyeH: 6268,
            settledGameEyeW: 0, settledGameEyeH: 0,
            requestedSplit: split,
            gpuGovernorMultCap: 0.85,
            runtimeMaxFocusW: 3840, runtimeMaxFocusH: 3552);

        Assert.Equal(FocusCapReason.HeadsetGpuGovernor, status.CapReason);
        Assert.True(status.IsCapped);
        Assert.Equal(0.85f, status.EffectiveMultiplier, 2);
        Assert.Equal("1.00× → 0.85×", FocusResolutionStatus.FormatFocusMultiplierReadout(status));
        Assert.Equal("Capped at 0.85× (headset GPU limit)", FocusResolutionStatus.FormatFocusCapBadge(status));
    }

    [Fact]
    public void FocusStatus_ExceedsRuntimeMaxImageRect_ShowsHeadsetMax()
    {
        var split = PyrolinkVR.Video.ViewSplitSettings.Default with { FocusSectionX = 0.80, FocusSectionY = 0.80, FocusMultiplier = 1.00 };
        var status = FocusResolutionStatus.Resolve(
            canvasEyeW: 6312, canvasEyeH: 6268,
            settledGameEyeW: 5156, settledGameEyeH: 5116,
            requestedSplit: split,
            gpuGovernorMultCap: double.PositiveInfinity,
            runtimeMaxFocusW: 3840, runtimeMaxFocusH: 3552);

        Assert.Equal(FocusCapReason.HeadsetSwapchainMax, status.CapReason);
        Assert.True(status.IsCapped);
        Assert.True(status.EffectiveMultiplier < 1.00f);
        Assert.Contains("headset max 3840×3552", FocusResolutionStatus.FormatFocusCapBadge(status));
    }

    [Fact]
    public void ClientGpuGovernor_JumpsDirectlyToKnownHealthyBudgetOn2xOverload()
    {
        var gov = new StreamerScheduling.ClientGpuGovernor();
        gov.Reset(nowSec: 0.0);
        const long healthyPx = 2062L * 2046L;
        const long overloadedPx = 3840L * 3552L;

        // Sustain 1.00x cleanly for > 4.0 s (past 8.0 s startup grace) so LastHealthyFocusPixels is learned.
        gov.Step(nowSec: 10.0, emaGpuDecodeMs: 4.0, emaGpuDrawMs: 2.0, waitPeriodRatio: 1.0, framePeriodMs: 12.5,
            focusPixels: healthyPx, focusCurrently444: false, currentFocusMultiplier: 1.00, requestedFocusMultiplier: 1.00);
        gov.Step(nowSec: 14.5, emaGpuDecodeMs: 4.0, emaGpuDrawMs: 2.0, waitPeriodRatio: 1.0, framePeriodMs: 12.5,
            focusPixels: healthyPx, focusCurrently444: false, currentFocusMultiplier: 1.00, requestedFocusMultiplier: 1.00);
        Assert.Equal(healthyPx, gov.LastHealthyFocusPixels);

        // User drags to 2.00x and overloads -> jumps directly down near 1.00x-1.10x in 1 step.
        gov.Step(nowSec: 15.0, emaGpuDecodeMs: 9.6, emaGpuDrawMs: 5.3, waitPeriodRatio: 1.59, framePeriodMs: 12.5,
            focusPixels: overloadedPx, focusCurrently444: false, currentFocusMultiplier: 2.00, requestedFocusMultiplier: 2.00);
        gov.Step(nowSec: 17.6, emaGpuDecodeMs: 9.6, emaGpuDrawMs: 5.3, waitPeriodRatio: 1.59, framePeriodMs: 12.5,
            focusPixels: overloadedPx, focusCurrently444: false, currentFocusMultiplier: 2.00, requestedFocusMultiplier: 2.00);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.StepDownFocusMultiplier, gov.LastAction);
        Assert.InRange(gov.FocusMultiplierCap, 0.95, 1.15);
    }

    [Fact]
    public void ClientGpuGovernor_IgnoresStartupAndPostResizeGraceSpikesAndRecoversFaster()
    {
        var gov = new StreamerScheduling.ClientGpuGovernor();
        gov.Reset(nowSec: 0.0);
        const long focusPx = 800L * 800L;
        const long reducedFocusPx = 480L * 480L;

        // Startup grace (8.0 s): severe wait=2.91x spike at t=2.0 s..6.0 s must NOT trigger step-down.
        gov.Step(nowSec: 2.0, emaGpuDecodeMs: 2.0, emaGpuDrawMs: 2.2, waitPeriodRatio: 2.91, framePeriodMs: 13.9,
            focusPixels: focusPx, focusCurrently444: false, currentFocusMultiplier: 1.00, requestedFocusMultiplier: 1.00);
        gov.Step(nowSec: 6.0, emaGpuDecodeMs: 2.0, emaGpuDrawMs: 2.2, waitPeriodRatio: 2.91, framePeriodMs: 13.9,
            focusPixels: focusPx, focusCurrently444: false, currentFocusMultiplier: 1.00, requestedFocusMultiplier: 1.00);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.None, gov.LastAction);
        Assert.True(double.IsPositiveInfinity(gov.FocusMultiplierCap));

        // Post-resize grace (3.0 s): NotifyResize(10.0) suppresses transient wait=2.4x spikes through t=12.9 s.
        gov.NotifyResize(nowSec: 10.0);
        gov.Step(nowSec: 10.5, emaGpuDecodeMs: 2.0, emaGpuDrawMs: 2.2, waitPeriodRatio: 2.40, framePeriodMs: 13.9,
            focusPixels: focusPx, focusCurrently444: false, currentFocusMultiplier: 1.00, requestedFocusMultiplier: 1.00);
        gov.Step(nowSec: 12.8, emaGpuDecodeMs: 2.0, emaGpuDrawMs: 2.2, waitPeriodRatio: 2.40, framePeriodMs: 13.9,
            focusPixels: focusPx, focusCurrently444: false, currentFocusMultiplier: 1.00, requestedFocusMultiplier: 1.00);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.None, gov.LastAction);
        Assert.True(double.IsPositiveInfinity(gov.FocusMultiplierCap));

        // Sustained real overload after grace steps FocusMultiplier down.
        gov.Step(nowSec: 14.0, emaGpuDecodeMs: 9.0, emaGpuDrawMs: 4.0, waitPeriodRatio: 1.60, framePeriodMs: 13.9,
            focusPixels: focusPx, focusCurrently444: false, currentFocusMultiplier: 1.00, requestedFocusMultiplier: 1.00);
        gov.Step(nowSec: 16.6, emaGpuDecodeMs: 9.0, emaGpuDrawMs: 4.0, waitPeriodRatio: 1.60, framePeriodMs: 13.9,
            focusPixels: focusPx, focusCurrently444: false, currentFocusMultiplier: 1.00, requestedFocusMultiplier: 1.00);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.StepDownFocusMultiplier, gov.LastAction);
        var steppedCap = gov.FocusMultiplierCap;
        Assert.True(steppedCap < 1.00);

        // Faster healthy-headroom recovery: dec+draw = 4.2 ms (< 50% of 13.9 ms) & wait=1.00x restores +0.10 after 5.0 s.
        gov.Step(nowSec: 16.0, emaGpuDecodeMs: 2.0, emaGpuDrawMs: 2.2, waitPeriodRatio: 1.00, framePeriodMs: 13.9,
            focusPixels: reducedFocusPx, focusCurrently444: false, currentFocusMultiplier: steppedCap, requestedFocusMultiplier: 1.00);
        gov.Step(nowSec: 21.1, emaGpuDecodeMs: 2.0, emaGpuDrawMs: 2.2, waitPeriodRatio: 1.00, framePeriodMs: 13.9,
            focusPixels: reducedFocusPx, focusCurrently444: false, currentFocusMultiplier: steppedCap, requestedFocusMultiplier: 1.00);
        Assert.Equal(StreamerScheduling.ClientGpuGovernorAction.RestoreFocusMultiplier, gov.LastAction);
        Assert.True(gov.FocusMultiplierCap > steppedCap);
    }

    [Fact]
    public void ComputeFocusCodedExtent_ClampsToMaxSwapchainPreservingAspectRatio()
    {
        var split = PyrolinkVR.Video.ViewSplitSettings.Default with { FocusSectionX = 0.40, FocusSectionY = 0.40, FocusMultiplier = 2.00 };
        var (fw, fh) = FoveatedGeometry.ComputeFocusCodedExtent(
            5156, 5116, split, maxSwapchainW: 3840, maxSwapchainH: 3552);
        Assert.True(fw <= 3840 && fh <= 3552, $"Expected <= 3840x3552, got {fw}x{fh}");
        Assert.InRange((double)fw / fh, 0.99, 1.02);
    }

    [Fact]
    public void BringUpHandshake_ParsesOptionalMaxImageRectTrailerInUnpaddedAndMtuPaddedHellos()
    {
        var pubKey = new byte[32];
        pubKey[0] = 7;
        var optics = new ClientOpticsHint(
            [-0.8f, 0.8f, 0.8f, -0.8f], [-0.8f, 0.8f, 0.8f, -0.8f],
            [0f, 0f, 0f, 1f], [0f, 0f, 0f, 1f], 0.064f, 80f);
        var dev = new ClientDeviceHint(
            PyrolinkVR.Protocol.ControllerFamily.PlayForDreamMR, true, "YVR", "Play For Dream MR", "pfd", "YVR", "/interaction_profiles/yvr/touch");

        int baseLen = BringUpHandshake.Size + BringUpHandshake.ClientOpticsExtraSize + BringUpHandshake.ClientDeviceExtraSize;
        var unpadded = new byte[baseLen + BringUpHandshake.ClientMaxRectExtraSize];
        BringUpHandshake.WriteClientHelloWithOpticsAndDevice(unpadded, pubKey, 80, 0, optics, dev);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(unpadded.AsSpan(baseLen, 4), BringUpHandshake.ClientMaxRectMagic);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(unpadded.AsSpan(baseLen + 4, 4), 3840u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(unpadded.AsSpan(baseLen + 8, 4), 3552u);

        Assert.True(BringUpHandshake.TryRead(unpadded, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out var parsedDev));
        Assert.NotNull(parsedDev);
        Assert.Equal(3840, parsedDev!.Value.MaxImageRectWidth);
        Assert.Equal(3552, parsedDev!.Value.MaxImageRectHeight);

        var padded = new byte[BringUpHandshake.FullMtuProbeUdpPayloadSize];
        unpadded.CopyTo(padded, 0);
        Assert.True(BringUpHandshake.TryRead(padded, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out var parsedPaddedDev));
        Assert.NotNull(parsedPaddedDev);
        Assert.Equal(3840, parsedPaddedDev!.Value.MaxImageRectWidth);
        Assert.Equal(3552, parsedPaddedDev!.Value.MaxImageRectHeight);
    }

    [Fact]
    public void ComputeDynamicFocusRoi_TapersRadiusAndEdgeWeightAsFocusWidens()
    {
        var (rSmall, eSmall) = FoveatedGeometry.ComputeDynamicFocusRoi(0.20, 0.20, liveGaze: true);
        var (rWide, eWide) = FoveatedGeometry.ComputeDynamicFocusRoi(0.40, 0.40, liveGaze: true);
        Assert.Equal(0.68f, rSmall, 2);
        Assert.Equal(0.72f, eSmall, 2);
        Assert.InRange(rWide, 0.62f, 0.80f);
        Assert.InRange(eWide, 0.55f, 1.00f);
        Assert.True(eWide < eSmall, $"expected wider focus edgeWeight ({eWide}) < small focus ({eSmall})");
    }

    [Fact]
    public void DynamicPeripheralScale_HonorsUserScaleBelow025()
    {
        // Explicit user peripheral_multiplier = 0.15 must NOT be forced back up to 0.25x.
        double target = StreamerScheduling.ComputeTargetDynamicPeripheralScale(
            baseMbps: 700.0, fecHeadroom: 0.90, targetFps: 80,
            eyeWidth: 3840, eyeHeight: 3552, focusWidth: 2048, focusHeight: 2048,
            userMaxScale: 0.15);
        Assert.Equal(0.15, target, 2);

        double hold = 0.0, cooldown = 0.0;
        double updated = StreamerScheduling.UpdateDynamicPeripheralScale(
            currentScale: 0.15, desiredScale: 0.15, userMaxScale: 0.15, dtSec: 0.1,
            ref hold, ref cooldown);
        Assert.Equal(0.15, updated, 2);
    }

    [Fact]
    public void ComputeDynamicFocusRoi_ReturnsUniformWhenNoLiveGaze()
    {
        var (r, e) = FoveatedGeometry.ComputeDynamicFocusRoi(0.55, 0.75, liveGaze: false);
        Assert.Equal(1.0f, r, 3);
        Assert.Equal(1.0f, e, 3);
    }

    [Fact]
    public void ComputeFoveatedCapsFocusFirst_AbrBranchGrantsUpTo92PercentForLargeFocus()
    {
        // Play For Dream MR-like large focus (1990x2688) + small periphery (666x720)
        // under an ABR dip (frameBudgetBytes < configuredBudgetBytes): Focus must NOT
        // be capped at the old 0.78 ceiling when legacy focus bpp is below 2.50.
        int configuredBudgetBytes = 750_000;
        int abrBudgetBytes = 500_000;
        int perEyeBudget = abrBudgetBytes / 2;
        var (periphBytes, focusBytes) = FoveatedGeometry.ComputeFoveatedCapsFocusFirst(
            frameBudgetBytes: abrBudgetBytes,
            configuredBudgetBytes: configuredBudgetBytes,
            periphW: 666, periphH: 720,
            focusW: 1990, focusH: 2688);

        double focusShare = (double)focusBytes / perEyeBudget;
        Assert.True(focusShare > 0.78, $"Expected focus share > 0.78 under ABR, got {focusShare:F3}");
        Assert.True(focusShare <= 0.921, $"Expected focus share <= 0.92 hard ceiling, got {focusShare:F3}");
        Assert.InRange(periphBytes + focusBytes, perEyeBudget - 8, perEyeBudget);
    }

    [Fact]
    public void ComputeEffectiveBitrateMbps_DoesNotDoubleCutWhenAbrAlreadyReduced()
    {
        // Cap = 500 Mbps, ABR already cut to 300 Mbps, Motion scale = 0.78 (390 Mbps).
        // Must stay at 300 Mbps rather than double-cutting to 300 * 0.78 = 234 Mbps.
        double effective = BringUpStreamer.ComputeEffectiveBitrateMbps(
            abrBaseMbps: 300.0,
            configuredCapMbps: 500.0,
            motionScale: 0.78);
        Assert.Equal(300.0, effective, precision: 3);

        // When ABR is at full 500 Mbps cap, motion scale trims to 390 Mbps.
        double motionTrimmed = BringUpStreamer.ComputeEffectiveBitrateMbps(
            abrBaseMbps: 500.0,
            configuredCapMbps: 500.0,
            motionScale: 0.78);
        Assert.Equal(390.0, motionTrimmed, precision: 3);
    }

    [Fact]
    public void ShouldApplyMotionBitrateScaling_DisabledWhenAbrFixedOrInterFrameOrNonVr()
    {
        Assert.True(BringUpStreamer.ShouldApplyMotionBitrateScaling(
            adaptiveBitrateEnabled: true, motionBitrateEnabled: true, isVrSource: true, isInterFrame: false));
        Assert.False(BringUpStreamer.ShouldApplyMotionBitrateScaling(
            adaptiveBitrateEnabled: false, motionBitrateEnabled: true, isVrSource: true, isInterFrame: false));
        Assert.False(BringUpStreamer.ShouldApplyMotionBitrateScaling(
            adaptiveBitrateEnabled: true, motionBitrateEnabled: false, isVrSource: true, isInterFrame: false));
        Assert.False(BringUpStreamer.ShouldApplyMotionBitrateScaling(
            adaptiveBitrateEnabled: true, motionBitrateEnabled: true, isVrSource: false, isInterFrame: false));
        Assert.False(BringUpStreamer.ShouldApplyMotionBitrateScaling(
            adaptiveBitrateEnabled: true, motionBitrateEnabled: true, isVrSource: true, isInterFrame: true));
    }

    [Fact]
    public void MotionFloorConstants_RespectSoftenedMinimums()
    {
        Assert.Equal(0.88, StreamerScheduling.MotionCleanMinScale, precision: 3);
        Assert.Equal(0.65, StreamerScheduling.MotionMinScale, precision: 3);
        Assert.Equal(0.68, StreamerScheduling.MotionSectorMinScale, precision: 3);
    }

    [Fact]
    public void ComputeFocusCeilingPct_ProtectsPeripheryWhenAbrReduced()
    {
        Assert.Equal(68, BringUpStreamer.ComputeFocusCeilingPct(0.80, 500.0, 500.0));
        Assert.Equal(58, BringUpStreamer.ComputeFocusCeilingPct(0.80, 300.0, 500.0));
        Assert.Equal(58, BringUpStreamer.ComputeFocusCeilingPct(1.00, 500.0, 500.0));
    }

    [Fact]
    public void SaccadeSuppressionBucketOffset_AppliesOnlyInFlightOrBlinkAndClearsOnLanding()
    {
        Assert.Equal(0, FoveatedGeometry.ComputeSaccadeSuppressionBucketOffset(false, false, false, false));
        Assert.Equal(12, FoveatedGeometry.ComputeSaccadeSuppressionBucketOffset(true, false, false, false));
        Assert.Equal(8, FoveatedGeometry.ComputeSaccadeSuppressionBucketOffset(true, false, false, true));
        Assert.Equal(14, FoveatedGeometry.ComputeSaccadeSuppressionBucketOffset(false, true, false, false));
        Assert.Equal(10, FoveatedGeometry.ComputeSaccadeSuppressionBucketOffset(false, true, false, true));
        // Post-blink eyelid-lift settle holds the tile while the eye is opening: keep full quality.
        Assert.Equal(0, FoveatedGeometry.ComputeSaccadeSuppressionBucketOffset(false, true, true, false));
    }
}
