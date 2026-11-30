using Xunit;

namespace PyrolinkVR.Video.Tests;

public class ViewSplitSettingsTests
{
    [Fact]
    public void Default_IsTheModelledOperatingPoint()
    {
        var s = ViewSplitSettings.Default;
        Assert.Equal(0.35, s.FocusSectionX);
        Assert.Equal(0.35, s.FocusSectionY);
        Assert.Equal(0.30, s.PeripheralScale);
    }

    [Fact]
    public void FocusCanvasFraction_IsSectionSquared()
    {
        var s = ViewSplitSettings.Default;
        Assert.Equal(0.1225, s.FocusCanvasFraction, 6);
    }

    [Fact]
    public void PeripheralCanvasFraction_IsScaleSquared()
    {
        var s = ViewSplitSettings.Default;
        Assert.Equal(0.09, s.PeripheralCanvasFraction, 6);
    }

    [Fact]
    public void CodedCanvasMultiple_MatchesThePlan()
    {
        // 21.3% of a canvas for the modelled foveated streaming operating point.
        Assert.Equal(0.2125, ViewSplitSettings.Default.CodedCanvasMultiple, 6);
    }

    [Fact]
    public void FocusDensity_IsTheInverseOfTheSection()
    {
        var s = ViewSplitSettings.Default;
        Assert.Equal(1.0 / 0.35, s.FocusDensityX, 6);
        Assert.True(s.FocusDensityX > 2.8, "the focus region must be sampled well above canvas density... ");
        // ...in the axis sense. In raw pixels the focus view is a crop at canvas
        // density, so its per-pixel density equals the canvas; the section is what
        // concentrates those pixels into fewer of them.
        Assert.True(s.FocusCanvasFraction < 1.0);
    }

    [Fact]
    public void PeripheralFraction_IgnoresTheFocusSection()
    {
        var a = ViewSplitSettings.Default with { FocusSectionX = 0.20, FocusSectionY = 0.20 };
        var b = ViewSplitSettings.Default with { FocusSectionX = 0.60, FocusSectionY = 0.60 };

        Assert.Equal(a.PeripheralCanvasFraction, b.PeripheralCanvasFraction, 9);
    }

    [Fact]
    public void Clamped_PullsOutOfRangeValuesIn()
    {
        var wild = new ViewSplitSettings
        {
            FocusSectionX = 0.01,
            FocusSectionY = 5.0,
            PeripheralScale = 0.0,
        }.Clamped();

        Assert.Equal(ViewSplitSettings.MinSection, wild.FocusSectionX);
        Assert.Equal(ViewSplitSettings.MaxSection, wild.FocusSectionY);
        Assert.Equal(ViewSplitSettings.MinPeripheralScale, wild.PeripheralScale);
    }

    [Fact]
    public void Clamped_LeavesValidValuesAlone()
    {
        var s = ViewSplitSettings.Default.Clamped();
        Assert.Equal(ViewSplitSettings.Default, s);
    }
}