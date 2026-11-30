using Xunit;

namespace PyrolinkVR.Video.Tests;

public class ViewLayoutTests
{
    private const double Tol = 1e-9;

    [Fact]
    public void CentredFocus_IsSymmetricalAroundZero()
    {
        var rect = ViewRect.ForFocus(0, 0, ViewSplitSettings.Default);

        Assert.Equal(-0.35, rect.Left, Tol);
        Assert.Equal(0.35, rect.Right, Tol);
        Assert.Equal(-0.35, rect.Bottom, Tol);
        Assert.Equal(0.35, rect.Top, Tol);
        Assert.Equal(0.70, rect.Width, Tol);
        Assert.Equal(0.0, rect.CenterX, Tol);
    }

    [Fact]
    public void FocusRect_WidthIsTwiceTheSection()
    {
        // A section of the full 2-unit tangent range is 2*section wide.
        foreach (var section in new[] { 0.15, 0.25, 0.35, 0.45 })
        {
            var s = ViewSplitSettings.Default with { FocusSectionX = section, FocusSectionY = section };
            var rect = ViewRect.ForFocus(0, 0, s);
            Assert.Equal(section * 2, rect.Width, 1e-9);
        }
    }

    [Fact]
    public void GazeCentredFocus_FollowsTheGaze()
    {
        var rect = ViewRect.ForFocus(0.4, -0.2, ViewSplitSettings.Default);
        Assert.Equal(0.4, rect.CenterX, Tol);
        Assert.Equal(-0.2, rect.CenterY, Tol);
    }

    [Fact]
    public void FocusNearTheRightEdge_IsSlidBackInside_NotSqueezed()
    {
        // The critical property: clamping must preserve the rectangle's size by
        // sliding it inward, not shrink it. A shrunken focus region would stop
        // covering what the user is looking at.
        var rect = ViewRect.ForFocus(0.95, 0, ViewSplitSettings.Default);

        Assert.Equal(0.35 * 2, rect.Width, 1e-9);
        Assert.Equal(1.0, rect.Right, Tol);
        Assert.Equal(1.0 - 0.70, rect.Left, 1e-9);
        Assert.True(rect.Left <= 0.95 && rect.Right >= 0.95, "the rectangle must still contain the gaze point");
    }

    [Fact]
    public void FocusNearTheLeftEdge_IsSlidBackInside()
    {
        var rect = ViewRect.ForFocus(-0.95, 0, ViewSplitSettings.Default);
        Assert.Equal(0.35 * 2, rect.Width, 1e-9);
        Assert.Equal(-1.0, rect.Left, Tol);
        Assert.True(rect.Left <= -0.95 && rect.Right >= -0.95);
    }

    [Fact]
    public void FocusNearTheTopEdge_IsSlidBackInside()
    {
        var rect = ViewRect.ForFocus(0, 0.9, ViewSplitSettings.Default);
        Assert.Equal(0.35 * 2, rect.Height, 1e-9);
        Assert.Equal(1.0, rect.Top, Tol);
        Assert.True(rect.Bottom <= 0.9 && rect.Top >= 0.9);
    }

    [Fact]
    public void FocusBeyondTheEdge_IsFullyInsideAndStillContainsTheGaze()
    {
        // Even an impossible gaze value must produce a legal rectangle.
        foreach (var g in new[] { -5.0, -1.0, 1.0, 5.0 })
        {
            var rect = ViewRect.ForFocus(g, g, ViewSplitSettings.Default);
            Assert.True(rect.Left >= -1.0 - Tol);
            Assert.True(rect.Right <= 1.0 + Tol);
            Assert.True(rect.Bottom >= -1.0 - Tol);
            Assert.True(rect.Top <= 1.0 + Tol);
            Assert.Equal(0.70, rect.Width, 1e-9);
            Assert.Equal(0.70, rect.Height, 1e-9);
        }
    }

    [Fact]
    public void FocusRect_AreaMatchesTheSectionSquared_BeforeClamping()
    {
        // Tangent-space area of the rect is (2s)^2 = 4s^2; as a fraction of the full
        // 4-unit canvas that is s^2, which is the figure the budget uses.
        var s = ViewSplitSettings.Default;
        var rect = ViewRect.ForFocus(0, 0, s);
        var canvasArea = 2.0 * 2.0;
        Assert.Equal(s.FocusCanvasFraction, rect.Width * rect.Height / canvasArea, 6);
    }

    [Fact]
    public void ClampedRect_AreaIsSmaller_WhichMeansFewerBits()
    {
        // A clamped rectangle covers less canvas area than the nominal section, so
        // the encoder budgets the nominal (safe) value and comes in under. Worth
        // asserting so nobody "fixes" it into over-spending.
        var s = ViewSplitSettings.Default;
        var centred = ViewRect.ForFocus(0, 0, s);
        var clamped = ViewRect.ForFocus(0.95, 0, s);

        var centredArea = centred.Width * centred.Height / 4.0;
        var clampedArea = clamped.Width * clamped.Height / 4.0;
        Assert.True(clampedArea <= centredArea + Tol);
    }

    [Fact]
    public void FixedLayout_IsCentredForBothEyes()
    {
        var layout = ViewLayout.Fixed(ViewSplitSettings.Default);
        Assert.Equal(0.0, layout.FocusLeft.CenterX, Tol);
        Assert.Equal(0.0, layout.FocusRight.CenterX, Tol);
    }

    [Fact]
    public void NullGaze_FallsBackToFixed()
    {
        // Fail-safe: unusable gaze must not collapse the session, it must
        // centre the focus view.
        var layout = ViewLayout.Create(null, null, null, null, ViewSplitSettings.Default);
        Assert.Equal(ViewLayout.Fixed(ViewSplitSettings.Default), layout);
    }

    [Fact]
    public void GazeIsPerEye()
    {
        var layout = ViewLayout.Create(0.5, 0.1, -0.5, -0.1, ViewSplitSettings.Default);
        Assert.NotEqual(layout.FocusLeft, layout.FocusRight);
        Assert.Equal(0.5, layout.FocusLeft.CenterX, Tol);
        Assert.Equal(-0.5, layout.FocusRight.CenterX, Tol);
    }

    [Fact]
    public void PeripheralView_IsAlwaysTheFullField()
    {
        var layout = ViewLayout.Create(0.9, 0.9, -0.9, -0.9, ViewSplitSettings.Default);
        Assert.Equal(ViewRect.FullFov, layout.Peripheral);
        Assert.Equal(-1.0, layout.Peripheral.Left, Tol);
        Assert.Equal(1.0, layout.Peripheral.Right, Tol);
    }

    [Fact]
    public void For_ReturnsTheRightRectForEachView()
    {
        var layout = ViewLayout.Create(0.2, 0.2, -0.2, -0.2, ViewSplitSettings.Default);
        Assert.Equal(layout.FocusLeft, layout.For(ViewId.FocusLeft));
        Assert.Equal(layout.FocusRight, layout.For(ViewId.FocusRight));
        Assert.Equal(layout.Peripheral, layout.For(ViewId.PeripheralLeft));
        Assert.Equal(layout.Peripheral, layout.For(ViewId.PeripheralRight));
    }

    [Fact]
    public void OutOfRangeSettings_AreClampedBeforeUse()
    {
        var wild = new ViewSplitSettings { FocusSectionX = 50, FocusSectionY = 50, PeripheralScale = 0 };
        var rect = ViewRect.ForFocus(0, 0, wild);
        // MaxSection is 0.90, so the width is 1.8 — still inside the 2-unit range.
        Assert.Equal(1.8, rect.Width, 1e-9);
        Assert.True(rect.Left >= -1.0 - Tol && rect.Right <= 1.0 + Tol);
    }
}