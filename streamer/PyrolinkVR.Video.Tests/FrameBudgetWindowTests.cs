using Xunit;

namespace PyrolinkVR.Video.Tests;

public class FrameBudgetWindowTests
{
    private const long Budget = 534_000;

    [Fact]
    public void FreshWindow_AllowsTheNominalBudget()
    {
        var w = new FrameBudgetWindow(Budget);
        Assert.Equal(Budget, w.BudgetForNextFrame());
        Assert.True(w.IsWithinBudget, "an empty window must not be treated as in debt");
    }

    [Fact]
    public void HardCeiling_Is115Percent()
    {
        var w = new FrameBudgetWindow(Budget);
        Assert.Equal((long)(Budget * 1.15), w.HardCeiling);
    }

    [Fact]
    public void UnderBudgetFrames_AccumulateCredit()
    {
        var w = new FrameBudgetWindow(Budget, windowFrames: 10);
        for (var i = 0; i < 5; i++) w.Record(Budget / 2);

        Assert.True(w.Credit > 0, "spending half the budget must build credit");
        Assert.True(w.BudgetForNextFrame() > Budget);
    }

    [Fact]
    public void CreditNeverExceedsTheHardCeiling()
    {
        // Even with enormous credit a single frame stays bounded, or the transport
        // gets a burst it cannot pace.
        var w = new FrameBudgetWindow(Budget, windowFrames: 10);
        for (var i = 0; i < 9; i++) w.Record(1);

        Assert.Equal(w.HardCeiling, w.BudgetForNextFrame());
    }

    [Fact]
    public void Overshoot_IsRepaidGradually()
    {
        var w = new FrameBudgetWindow(Budget, windowFrames: 15);
        // A single frame at the hard ceiling.
        w.Record(w.HardCeiling);

        var next = w.BudgetForNextFrame();
        Assert.True(next < Budget, "the following frame must be asked to give some back");
        Assert.True(next >= Budget - (long)(Budget * FrameBudgetWindow.MaxRepaymentFraction),
            $"repayment must be rate-limited, but asked for {next} against {Budget}");
    }

    [Fact]
    public void SustainedOvershoot_DrivesToTheMinimumButNoLower()
    {
        var w = new FrameBudgetWindow(Budget, windowFrames: 5);
        for (var i = 0; i < 100; i++)
        {
            w.Record(w.HardCeiling);
            var next = w.BudgetForNextFrame();
            Assert.True(next >= w.MinimumBudget, "the window must always leave something to encode with");
        }
    }

    [Fact]
    public void WindowAverage_IsWhatMatters_NotEachFrame()
    {
        // Alternating an expensive and a cheap frame is exactly the pattern a strict
        // per-frame ceiling would turn into visible pumping.
        var w = new FrameBudgetWindow(Budget, windowFrames: 10);
        for (var i = 0; i < 20; i++)
        {
            w.Record(i % 2 == 0 ? w.HardCeiling : Budget / 4);
        }

        Assert.True(w.IsWithinBudget, "the average over the window is what the budget constrains");
    }

    [Fact]
    public void IsWithinBudget_DetectsSustainedOverrun()
    {
        var w = new FrameBudgetWindow(Budget, windowFrames: 5);
        for (var i = 0; i < 10; i++) w.Record(Budget * 2);

        Assert.False(w.IsWithinBudget);
        Assert.True(w.Credit < 0);
    }

    [Fact]
    public void Reset_ClearsTheDebt()
    {
        // A settings change must not carry the old allocation's debt over, or the
        // new allocation starts life already in deficit.
        var w = new FrameBudgetWindow(Budget, windowFrames: 5);
        for (var i = 0; i < 5; i++) w.Record(Budget * 2);
        Assert.False(w.IsWithinBudget);

        w.Reset();
        Assert.True(w.IsWithinBudget);
        Assert.Equal(Budget, w.BudgetForNextFrame());
    }

    [Fact]
    public void OldFrames_FallOutOfTheWindow()
    {
        var w = new FrameBudgetWindow(Budget, windowFrames: 5);
        for (var i = 0; i < 5; i++) w.Record(Budget * 2);   // in debt
        for (var i = 0; i < 10; i++) w.Record(Budget / 4);  // well under

        Assert.True(w.IsWithinBudget, "the oversized frames must have aged out");
    }

    [Fact]
    public void BudgetIsMonotonicAsSpendingIsRecorded()
    {
        // Sanity: spending more must never increase the next frame's allowance.
        var w = new FrameBudgetWindow(Budget, windowFrames: 10);
        var before = w.BudgetForNextFrame();
        w.Record(Budget);
        var after = w.BudgetForNextFrame();
        Assert.True(after <= before);
    }

    [Fact]
    public void Constructor_RejectsNonsense()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameBudgetWindow(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FrameBudgetWindow(Budget, windowFrames: 1));
    }

    [Fact]
    public void Record_RejectsNegative()
    {
        var w = new FrameBudgetWindow(Budget);
        Assert.Throws<ArgumentOutOfRangeException>(() => w.Record(-1));
    }

    [Fact]
    public void FirstFrames_AreNotPenalisedForAnEmptyWindow()
    {
        // The bug this guards: treating unaccounted slots as zero-spend would hand
        // out an enormous allowance on frame 1, and treating them as full-budget
        // would put the session in debt before it started.
        var w = new FrameBudgetWindow(Budget, windowFrames: 15);
        Assert.Equal(Budget, w.BudgetForNextFrame());

        w.Record(Budget);
        Assert.Equal(Budget, w.BudgetForNextFrame());
    }
}