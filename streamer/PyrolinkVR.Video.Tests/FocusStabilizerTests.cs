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
}