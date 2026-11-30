using Xunit;

namespace PyrolinkVR.Video.Tests;

public class ViewBudgetTests
{
    private const long CanvasPxPerEye = 5530L * 5120L;   // 28,313,600

    /// <summary>
    /// The per-frame payload budget at the 500 Mbps wire operating point:
    /// 4:1 FEC, 48 B headers per 1400 B, 2.5 Mbps side channels, 90 Hz.
    /// </summary>
    private const long A2bFrameBudgetBytes = 534_000;

    [Fact]
    public void FocusBytes_UseTheReferenceBpp_PeripheralUsesTheFloor()
    {
        var s = ViewSplitSettings.Default;
        var focus = ViewBudget.NominalBytesFor(ViewId.FocusLeft, CanvasPxPerEye, s);
        var peripheral = ViewBudget.NominalBytesFor(ViewId.PeripheralLeft, CanvasPxPerEye, s);

        var focusPx = CanvasPxPerEye * s.FocusCanvasFraction;
            var expectedFocus = focusPx * ViewBudget.FocusBpp / 8.0 * ViewBudget.EntropyFactor;
            var expectedPeripheral = CanvasPxPerEye * s.PeripheralCanvasFraction * ViewBudget.PeripheralBpp / 8.0 * ViewBudget.EntropyFactor;

            Assert.InRange(focus, (long)(expectedFocus - 1), (long)(expectedFocus + 1));
            Assert.InRange(peripheral, (long)(expectedPeripheral - 1), (long)(expectedPeripheral + 1));
            Assert.True(focus > peripheral, "the focus view carries more bytes than the peripheral view");
        }

    [Fact]
    public void IsFocus_ClassifiesEveryView()
    {
        Assert.True(ViewBudget.IsFocus(ViewId.FocusLeft));
        Assert.True(ViewBudget.IsFocus(ViewId.FocusRight));
        Assert.False(ViewBudget.IsFocus(ViewId.PeripheralLeft));
        Assert.False(ViewBudget.IsFocus(ViewId.PeripheralRight));
    }

    [Fact]
    public void DefaultSettings_FitTheA2bBudget()
    {
        var plan = ViewBudget.Plan(A2bFrameBudgetBytes, CanvasPxPerEye, ViewSplitSettings.Default);

        Assert.False(plan.Degraded);
        Assert.Equal(ViewSplitSettings.Default, plan.Settings);
        Assert.True(plan.TotalBytes <= A2bFrameBudgetBytes);
        Assert.InRange(plan.Headroom, 0.10, 0.30);
    }

    [Fact]
    public void TotalBytesMatchTheDocumentedWireRate()
    {
            // The model doc derives ~409 Mbps wire from these same constants. Rebuild
            // that figure from the byte budget to prove the implementation and the
            // document agree: payload -> wire via the overhead factor.
            var pixelBytes = ViewBudget.NominalTotalBytes(CanvasPxPerEye, ViewSplitSettings.Default);
            var payloadMbps = pixelBytes * 8.0 * 90 / 1e6;
            var overheadFactor = (1.0 + 0.25) * (1.0 + 48.0 / 1400.0);
            var wireMbps = payloadMbps * overheadFactor + 2.5;

            Assert.InRange(payloadMbps, 310, 325);
            Assert.InRange(wireMbps, 405, 415);
        }

    [Fact]
        public void TightBudget_DegradesThePeripheralScaleFirst()
        {
            // A budget with room for the focus views plus a peripheral view well below
            // the default scale.
            var focusOnly = ViewBudget.NominalTotalBytes(
                CanvasPxPerEye,
                ViewSplitSettings.Default with { PeripheralScale = ViewSplitSettings.MinPeripheralScale });

            var tightBudget = (long)(focusOnly * 1.15);
            var plan = ViewBudget.Plan(tightBudget, CanvasPxPerEye, ViewSplitSettings.Default);

            Assert.True(plan.Degraded, "the plan must report that it had to degrade");
            Assert.True(plan.Settings.PeripheralScale < ViewSplitSettings.Default.PeripheralScale,
                "the peripheral scale must shrink");
            Assert.Equal(ViewSplitSettings.Default.FocusSectionX, plan.Settings.FocusSectionX);
            Assert.True(plan.TotalBytes <= tightBudget);
        }

    [Fact]
    public void DegradedPlan_RespectsTheBudget()
    {
        var tightBudget = 400_000;
        var plan = ViewBudget.Plan(tightBudget, CanvasPxPerEye, ViewSplitSettings.Default);
        Assert.True(plan.TotalBytes <= tightBudget,
            $"degraded plan needs {plan.TotalBytes} bytes against a {tightBudget} budget");
    }

    [Fact]
    public void ImpossiblyTightBudget_IsReportedNotHidden()
    {
        // Below what the focus views alone need: the plan cannot fit, and reports a
        // negative headroom rather than silently over-allocating.
        var plan = ViewBudget.Plan(1_000, CanvasPxPerEye, ViewSplitSettings.Default);
        Assert.True(plan.Degraded);
        Assert.True(plan.Headroom < 0, "the caller must be able to see that the budget cannot be met");
        Assert.Equal(ViewSplitSettings.MinPeripheralScale, plan.Settings.PeripheralScale);
    }

    [Fact]
    public void LargerBudget_LeavesMoreHeadroom()
    {
        var small = ViewBudget.Plan(600_000, CanvasPxPerEye, ViewSplitSettings.Default);
        var large = ViewBudget.Plan(1_200_000, CanvasPxPerEye, ViewSplitSettings.Default);
        Assert.True(large.Headroom > small.Headroom);
        Assert.False(large.Degraded);
    }

    [Fact]
    public void SettingsWithSmallerFocus_NeedFewerBytes()
    {
        var big = ViewBudget.NominalTotalBytes(CanvasPxPerEye, ViewSplitSettings.Default);
        var small = ViewBudget.NominalTotalBytes(
            CanvasPxPerEye,
            ViewSplitSettings.Default with { FocusSectionX = 0.25, FocusSectionY = 0.25 });

        Assert.True(small < big);
    }

    [Fact]
    public void BudgetScalesWithCanvasArea()
    {
        var a = ViewBudget.NominalTotalBytes(5530L * 5120L, ViewSplitSettings.Default);
        var b = ViewBudget.NominalTotalBytes(6000L * 6000L, ViewSplitSettings.Default);
        Assert.Equal(6000.0 * 6000.0 / (5530.0 * 5120.0), (double)b / a, 0.01);
    }

    [Fact]
    public void Plan_RejectsNonsenseInput()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ViewBudget.Plan(0, CanvasPxPerEye, ViewSplitSettings.Default));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ViewBudget.Plan(A2bFrameBudgetBytes, 0, ViewSplitSettings.Default));
    }

    [Fact]
    public void Plan_ClampsWildSettingsBeforeAllocating()
    {
        var wild = new ViewSplitSettings { FocusSectionX = 99, FocusSectionY = 99, PeripheralScale = 99 };
        var plan = ViewBudget.Plan(A2bFrameBudgetBytes, CanvasPxPerEye, wild);
        Assert.True(plan.Settings.FocusSectionX <= ViewSplitSettings.MaxSection);
        Assert.True(plan.Settings.PeripheralScale <= ViewSplitSettings.MaxPeripheralScale);
    }
}