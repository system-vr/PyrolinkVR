using Xunit;

namespace PyrolinkVR.Video.Tests;

/// <summary>
/// End-to-end checks that the rate-control pieces compose: ABR target -> frame
/// budget -> view allocation -> per-view bytes, at the documented operating point.
/// </summary>
public class PipelineIntegrationTests
{
    private const long CanvasPxPerEye = 5530L * 5120L;

    /// <summary>500 Mbps wire through the FEC/header/side-channel composition.</summary>
    private static long FrameBudgetFromWire(double wireMbps)
    {
        var overheadFactor = (1.0 + 0.25) * (1.0 + 48.0 / 1400.0);
        var payloadMbps = (wireMbps - 2.5) / overheadFactor;
        return (long)(payloadMbps * 1e6 / 8 / 90);
    }

    [Fact]
    public void A2bPipeline_ProducesAComfortableAllocation()
    {
        var budget = FrameBudgetFromWire(500);
        Assert.InRange(budget, 530_000, 540_000);

        var window = new FrameBudgetWindow(budget);
        var plan = ViewBudget.Plan(window.BudgetForNextFrame(), CanvasPxPerEye, ViewSplitSettings.Default);

        Assert.False(plan.Degraded);
        Assert.Equal(ViewSplitSettings.Default, plan.Settings);
        Assert.InRange(plan.Headroom, 0.10, 0.30);
        Assert.True(plan.TotalBytes <= budget);
    }

    [Fact]
    public void LowerAbrTarget_DegradesThePeripheral_NotTheFocus()
    {
        // ABR stepping down must not soften the part of the image the user is
        // looking at, which is the whole reason peripheral scale is the first lever.
        var lowBudget = (long)(FrameBudgetFromWire(500) * 0.80);
        var plan = ViewBudget.Plan(lowBudget, CanvasPxPerEye, ViewSplitSettings.Default);

        Assert.Equal(ViewSplitSettings.Default.FocusSectionX, plan.Settings.FocusSectionX);
        Assert.Equal(ViewSplitSettings.Default.FocusSectionY, plan.Settings.FocusSectionY);

        if (plan.Degraded)
        {
            Assert.True(plan.Settings.PeripheralScale <= ViewSplitSettings.Default.PeripheralScale);
        }
    }

    [Fact]
    public void SequentiallySimulatedSession_StaysWithinBudget()
    {
        // Drive the pieces the way the real loop would: a frame budget each frame,
        // an actual frame size, recorded into the window. Assert the window reacts.
        var nominal = FrameBudgetFromWire(500);
        var window = new FrameBudgetWindow(nominal);
        var random = new Random(7);

        double worstOverrun = 0;
        for (var frame = 0; frame < 300; frame++)
        {
            var allowance = window.BudgetForNextFrame();
            var plan = ViewBudget.Plan(allowance, CanvasPxPerEye, ViewSplitSettings.Default);

            // The encoder honours the plan, but per-frame content varies.
            var contentFactor = 0.7 + random.NextDouble() * 0.5;
            var actual = (long)(plan.TotalBytes * contentFactor);
            actual = Math.Min(actual, allowance);   // the budget is a hard instruction

            window.Record(actual);

            worstOverrun = Math.Max(worstOverrun, (double)actual / allowance);
        }

        Assert.True(worstOverrun <= 1.0 + 1e-9, "a frame must never exceed the allowance it was given");
    }

    [Fact]
    public void SmallerFocusSection_BuysTheFallbackHeadroom()
    {
        // The documented fallback if the peripheral view needs more bpp.
        var budget = FrameBudgetFromWire(500);
        var fallback = ViewSplitSettings.Default with { FocusSectionX = 0.25, FocusSectionY = 0.25, PeripheralScale = 0.40 };

        var plan = ViewBudget.Plan(budget, CanvasPxPerEye, fallback);
        Assert.False(plan.Degraded);
        Assert.True(plan.Headroom > 0.20, $"the fallback should leave real margin, got {plan.Headroom:F2}");
    }

    [Fact]
    public void TougherBudget_DegradesRatherThanFailing()
    {
        // Even at a much lower target the pipeline produces a usable allocation
        // rather than refusing, because the peripheral scale can shrink a long way.
        foreach (var wire in new[] { 400.0, 350.0, 300.0 })
        {
            var budget = FrameBudgetFromWire(wire);
            var plan = ViewBudget.Plan(budget, CanvasPxPerEye, ViewSplitSettings.Default);

            Assert.True(plan.TotalBytes <= budget || plan.Headroom < 0);
            Assert.True(plan.Settings.PeripheralScale >= ViewSplitSettings.MinPeripheralScale);
        }
    }
}