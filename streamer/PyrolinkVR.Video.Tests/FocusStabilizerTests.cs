using Xunit;

namespace PyrolinkVR.Video.Tests;

public class FocusStabilizerTests
{
    private const double Tol = 1e-9;

    [Fact]
    public void FirstFrame_AdoptsTheRequestDirectly()
    {
        // Starting from zero would make the focus region sweep in from the centre.
        var s = new FocusStabilizer();
        s.Update(0.5, -0.3, ViewSplitSettings.Default);
        Assert.Equal(0.5, s.CenterX, Tol);
        Assert.Equal(-0.3, s.CenterY, Tol);
        Assert.Equal(0.35, s.SectionX, Tol);
    }

    [Fact]
    public void Position_SmoothsTowardTheRequest()
    {
        var s = new FocusStabilizer(positionSmoothing: 0.5);
        s.Update(0, 0, ViewSplitSettings.Default);

        var after = s.Update(1.0, 0, ViewSplitSettings.Default);
        Assert.True(s.CenterX > 0 && s.CenterX < 1.0, "the centre must move part way");
        Assert.Equal(0.5, s.CenterX, Tol);
        _ = after;
    }

    [Fact]
    public void Position_ConvergesOnAConstantRequest()
    {
        var s = new FocusStabilizer(positionSmoothing: 0.5);
        s.Update(0, 0, ViewSplitSettings.Default);
        for (var i = 0; i < 40; i++) s.Update(0.8, -0.4, ViewSplitSettings.Default);

        Assert.Equal(0.8, s.CenterX, 1e-6);
        Assert.Equal(-0.4, s.CenterY, 1e-6);
    }

    [Fact]
    public void SmallGazeJitter_DoesNotMoveTheCentreMuch()
    {
        // A hand tremor sized oscillation must be damped to near nothing.
        var s = new FocusStabilizer(positionSmoothing: 0.2);
        s.Update(0, 0, ViewSplitSettings.Default);

        double min = 0, max = 0;
        for (var i = 0; i < 60; i++)
        {
            var jitter = (i % 2 == 0) ? 0.01 : -0.01;
            s.Update(jitter, 0, ViewSplitSettings.Default);
            min = Math.Min(min, s.CenterX);
            max = Math.Max(max, s.CenterX);
        }

        Assert.True(max - min < 0.01, $"jitter of +/-0.01 produced a swing of {max - min:F4}");
    }

    [Fact]
    public void Section_IsHeldInsideTheHysteresisBand()
    {
        var s = new FocusStabilizer(sectionHysteresis: 0.05);
        s.Update(0, 0, ViewSplitSettings.Default);

        // A request inside the dead band must not change the section.
        var nudged = ViewSplitSettings.Default with { FocusSectionX = 0.36 };
        var result = s.Update(0, 0, nudged);
        Assert.Equal(0.35, result.FocusSectionX, Tol);
        Assert.Equal(0.35, s.SectionX, Tol);
    }

    [Fact]
    public void Section_StepsOutsideTheHysteresisBand()
    {
        var s = new FocusStabilizer(sectionHysteresis: 0.05);
        s.Update(0, 0, ViewSplitSettings.Default);

        var bigger = ViewSplitSettings.Default with { FocusSectionX = 0.45 };
        var result = s.Update(0, 0, bigger);
        Assert.Equal(0.45, result.FocusSectionX, Tol);
    }

    [Fact]
    public void SectionOscillationAcrossTheBoundary_DoesNotPump()
    {
        // The failure this prevents: a request hovering either side of the band
        // edge must not flip the section every frame.
        var s = new FocusStabilizer(sectionHysteresis: 0.05);
        s.Update(0, 0, ViewSplitSettings.Default);

        var changes = 0;
        var last = s.SectionX;
        for (var i = 0; i < 20; i++)
        {
            var section = (i % 2 == 0) ? 0.36 : 0.34;   // both inside the band
            s.Update(0, 0, ViewSplitSettings.Default with { FocusSectionX = section });
            if (Math.Abs(s.SectionX - last) > 1e-12) changes++;
            last = s.SectionX;
        }

        Assert.Equal(0, changes);
    }

    [Fact]
    public void Reset_ClearsState()
    {
        var s = new FocusStabilizer();
        s.Update(0.5, 0.5, ViewSplitSettings.Default);
        Assert.True(s.HasState);

        s.Reset();
        Assert.False(s.HasState);

        // After reset the next frame adopts its request directly again.
        s.Update(-0.2, 0.1, ViewSplitSettings.Default);
        Assert.Equal(-0.2, s.CenterX, Tol);
    }

    [Fact]
    public void NullGaze_FallsBackToCentred_ButKeepsTheDampedSection()
    {
        // Changing both position and size at once is two visible events; the
        // fail-safe should only change the one that matters.
        var s = new FocusStabilizer();
        var wide = ViewSplitSettings.Default with { FocusSectionX = 0.45, FocusSectionY = 0.45 };
        s.Update(0.7, 0.7, wide);

        var layout = s.UpdateLayout(null, null, null, null, wide);
        Assert.Equal(0.0, layout.FocusLeft.CenterX, Tol);
        Assert.Equal(0.45, s.SectionX, Tol);
    }

    [Fact]
    public void PerEyeCentres_StayIndependent()
    {
        var s = new FocusStabilizer(positionSmoothing: 1.0);
        var layout = s.UpdateLayout(0.5, 0.2, -0.5, -0.2, ViewSplitSettings.Default);

        Assert.Equal(0.5, layout.FocusLeft.CenterX, 1e-6);
        Assert.Equal(-0.5, layout.FocusRight.CenterX, 1e-6);
    }

    [Fact]
    public void UpdateLayout_ProducesAClampedRect()
    {
        var s = new FocusStabilizer(positionSmoothing: 1.0);
        var layout = s.UpdateLayout(5.0, -5.0, 5.0, -5.0, ViewSplitSettings.Default);

        foreach (var rect in new[] { layout.FocusLeft, layout.FocusRight })
        {
            Assert.True(rect.Left >= -1.0 - Tol && rect.Right <= 1.0 + Tol);
            Assert.True(rect.Bottom >= -1.0 - Tol && rect.Top <= 1.0 + Tol);
        }
    }

    [Fact]
    public void Constructor_RejectsImpossibleParameters()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FocusStabilizer(positionSmoothing: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FocusStabilizer(positionSmoothing: 1.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FocusStabilizer(sectionHysteresis: -1));
    }

    [Fact]
    public void MaxSmoothing_SnapsToTheRequest()
    {
        // positionSmoothing = 1 is the "no damping" case, useful for A/B testing.
        var s = new FocusStabilizer(positionSmoothing: 1.0);
        s.Update(0, 0, ViewSplitSettings.Default);
        s.Update(0.6, 0.4, ViewSplitSettings.Default);
        Assert.Equal(0.6, s.CenterX, Tol);
        Assert.Equal(0.4, s.CenterY, Tol);
    }

    [Fact]
    public void Adaptive_Deadband_HoldsSteadyOnMicroTremor()
    {
        var s = new FocusStabilizer();
        s.UpdateLayoutAdaptive(true, 0.2, 0.1, 0.2, 0.1, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 1.0 / 90.0);

        // Micro-jitter inside the 0.025 NDC deadband (~1.25 deg) must not move the focus tile.
        s.UpdateLayoutAdaptive(true, 0.215, 0.105, 0.215, 0.105, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 1.0 / 90.0);
        Assert.Equal(0.2, s.CenterX, Tol);
        Assert.Equal(0.1, s.CenterY, Tol);
        Assert.False(s.LastFrameSnapped);
    }

    [Fact]
    public void Adaptive_Saccade_SnapsImmediately()
    {
        var s = new FocusStabilizer();
        s.UpdateLayoutAdaptive(true, 0.0, 0.0, 0.0, 0.0, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 1.0 / 90.0);

        // A 0.25 NDC (~12 deg) saccade must snap in a single frame with zero lag (and optional bounded lead).
        var layout = s.UpdateLayoutAdaptive(true, 0.25, -0.15, 0.23, -0.15, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 1.0 / 90.0, saccadeLeadSec: 0.0);
        Assert.True(s.LastFrameSnapped);
        Assert.Equal(0.25, layout.FocusLeft.CenterX, 1e-6);
        Assert.Equal(-0.15, layout.FocusLeft.CenterY, 1e-6);
        Assert.Equal(0.23, layout.FocusRight.CenterX, 1e-6);
    }

    [Fact]
    public void Adaptive_SaccadeLead_LeadsInFlightAndCapsInsideTile()
    {
        var s = new FocusStabilizer();
        var tight = ViewSplitSettings.Default with { FocusSectionX = 0.20, FocusSectionY = 0.20 };
        s.UpdateLayoutAdaptive(true, 0.0, 0.0, 0.0, 0.0, 0, 0, 0, 0, tight, dtSec: 0.0125);

        // Fast horizontal saccade (0.10 NDC in 12.5 ms = 8.0 NDC/s): lead = 8.0 * 0.014 = 0.112,
        // capped to 0.35 * 0.20 = 0.070 so the raw gaze always remains well inside the 20% tile.
        var layout = s.UpdateLayoutAdaptive(true, 0.10, 0.0, 0.10, 0.0, 0, 0, 0, 0, tight, dtSec: 0.0125);
        Assert.True(s.LastFrameSnapped);
        Assert.Equal(0.070, s.LastLeadNdc, 1e-6);
        Assert.Equal(0.170, layout.FocusLeft.CenterX, 1e-6);

        // Next frame: eye lands and stops (speed drops to 0) -> lead drops to 0 immediately, no overshoot.
        var landed = s.UpdateLayoutAdaptive(true, 0.10, 0.0, 0.10, 0.0, 0, 0, 0, 0, tight, dtSec: 0.0125);
        Assert.Equal(0.0, s.LastLeadNdc, 1e-9);
        Assert.True(landed.FocusLeft.CenterX < 0.170);
    }

    [Fact]
    public void Adaptive_BlinkHold_KeepsLastGazeBrieflyThenReturnsToStatic()
    {
        var s = new FocusStabilizer();
        s.UpdateLayoutAdaptive(true, 0.35, 0.20, 0.35, 0.20, 0.05, 0.0, -0.05, 0.0, ViewSplitSettings.Default, dtSec: 0.011);

        // 150 ms blink (< 220 ms hold): must hold exact last gaze.
        for (int i = 0; i < 10; i++)
        {
            s.UpdateLayoutAdaptive(false, null, null, null, null, 0.05, 0.0, -0.05, 0.0, ViewSplitSettings.Default, dtSec: 0.015);
            Assert.True(s.IsHoldingBlink);
            Assert.Equal(0.35, s.CenterX, Tol);
            Assert.Equal(0.20, s.CenterY, Tol);
        }

        // Exceed 1.25 s hold: begins smoothly returning toward static optical center.
        for (int i = 0; i < 70; i++)
        {
            s.UpdateLayoutAdaptive(false, null, null, null, null, 0.05, 0.0, -0.05, 0.0, ViewSplitSettings.Default, dtSec: 0.020);
        }
        Assert.False(s.IsHoldingBlink);
        Assert.True(Math.Abs(s.CenterX - 0.05) < 0.05, $"expected return toward 0.05, got {s.CenterX:F4}");
    }

    [Fact]
    public void Adaptive_PostBlinkSettleHoldsLiftingLidThenSnapsSharp()
    {
        var s = new FocusStabilizer();
        // Establish live gaze at (0.30, 0.15).
        s.UpdateLayoutAdaptive(true, 0.30, 0.15, 0.30, 0.15, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);

        // 0.9 s squint (< 1.25 s default hold): stays locked on (0.30, 0.15).
        for (int i = 0; i < 72; i++)
        {
            s.UpdateLayoutAdaptive(false, null, null, null, null, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);
            Assert.True(s.IsHoldingBlink);
            Assert.Equal(0.30, s.CenterX, Tol);
        }

        // First reopening frame with drooping eyelid artefact at (0.30, -0.35): holds 1 frame.
        s.UpdateLayoutAdaptive(true, 0.30, -0.35, 0.30, -0.35, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);
        Assert.True(s.IsHoldingPostBlinkSettle);
        Assert.Equal(0.15, s.CenterY, Tol);

        // Second frame recovers to (-0.25, 0.10): snaps immediately on Frame 2.
        s.UpdateLayoutAdaptive(true, -0.25, 0.10, -0.25, 0.10, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);
        Assert.False(s.IsHoldingPostBlinkSettle);
        Assert.True(s.LastFrameSnapped);
        Assert.Equal(-0.25, s.CenterX, Tol);
        Assert.Equal(0.10, s.CenterY, Tol);
    }

    [Fact]
    public void Adaptive_SingleDroppedSampleDuringSaccade_DoesNotHoldTile()
    {
        var s = new FocusStabilizer();
        s.UpdateLayoutAdaptive(true, 0.0, 0.0, 0.0, 0.0, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);

        // 1 dropped frame (12.5 ms < 45 ms): must NOT arm post-blink settle.
        s.UpdateLayoutAdaptive(false, null, null, null, null, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);
        for (int i = 1; i <= 3; i++)
        {
            double x = i * 0.10;
            s.UpdateLayoutAdaptive(true, x, 0.0, x, 0.0, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);
            Assert.False(s.IsHoldingPostBlinkSettle);
            Assert.True(s.CenterX >= x - 0.01);
        }
    }

    [Fact]
    public void Adaptive_RealBlinkThenHorizontalOrUpwardSaccade_SnapsOnFrameOne()
    {
        var s = new FocusStabilizer();
        s.UpdateLayoutAdaptive(true, 0.0, 0.0, 0.0, 0.0, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);
        for (int i = 0; i < 12; i++)
            s.UpdateLayoutAdaptive(false, null, null, null, null, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);

        // Horizontal saccade after blink: 0 hold frames, snaps on Frame 1.
        s.UpdateLayoutAdaptive(true, 0.50, 0.0, 0.50, 0.0, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);
        Assert.False(s.IsHoldingPostBlinkSettle);
        Assert.Equal(0.50, s.CenterX, Tol);
    }

    [Fact]
    public void Adaptive_RealBlinkThenSustainedFastMovement_NeverHoldsMoreThanOneFrame()
    {
        var s = new FocusStabilizer();
        s.UpdateLayoutAdaptive(true, 0.0, 0.0, 0.0, 0.0, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);
        for (int i = 0; i < 12; i++)
            s.UpdateLayoutAdaptive(false, null, null, null, null, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);

        int heldCount = 0;
        for (int i = 1; i <= 20; i++)
        {
            double y = -0.075 * i; // sustained downward movement
            s.UpdateLayoutAdaptive(true, 0.0, y, 0.0, y, 0, 0, 0, 0, ViewSplitSettings.Default, dtSec: 0.0125);
            if (s.IsHoldingPostBlinkSettle) heldCount++;
        }
        Assert.True(heldCount <= 1, $"Expected <= 1 settle hold frame, got {heldCount}");
    }

    [Fact]
    public void Adaptive_UsesTrueGazeTimestampDt_UnderPcFrameJitter()
    {
        var s = new FocusStabilizer();
        // Frame 1 at gaze t=1,000,000 us
        s.UpdateLayoutAdaptive(
            true, 0.0, 0.0, 0.0, 0.0, 0, 0, 0, 0, ViewSplitSettings.Default,
            dtSec: 0.025, saccadeSpeedNdcPerSec: 2.0, saccadeLeadSec: 0.015, gazeTimestampUs: 1_000_000);

        // PC frame took 30 ms (half-rate / hitch), which would make 0.04 NDC look like 1.33 NDC/s
        // (< 2.0 threshold) if using frame dt. True gaze delta is 8 ms -> 5.0 NDC/s -> triggers
        // saccade flight + lead cleanly!
        var layout = s.UpdateLayoutAdaptive(
            true, 0.04, 0.0, 0.04, 0.0, 0, 0, 0, 0, ViewSplitSettings.Default,
            dtSec: 0.030, saccadeSpeedNdcPerSec: 2.0, saccadeLeadSec: 0.015, gazeTimestampUs: 1_008_000);
        Assert.True(s.LastFrameSnapped);
        Assert.True(s.IsInSaccadeFlight);
        Assert.True(s.LastLeadNdc > 0.05, $"expected saccade lead from true 8ms gazeDt, got {s.LastLeadNdc:F4}");
        Assert.True(layout.FocusLeft.CenterX > 0.09);

        // On landing/fixation, IsInSaccadeFlight clears immediately so full Focus quality restores.
        s.UpdateLayoutAdaptive(
            true, 0.041, 0.0, 0.041, 0.0, 0, 0, 0, 0, ViewSplitSettings.Default,
            dtSec: 0.0125, saccadeSpeedNdcPerSec: 2.0, saccadeLeadSec: 0.015, gazeTimestampUs: 1_020_500);
        Assert.False(s.IsInSaccadeFlight);
    }
}