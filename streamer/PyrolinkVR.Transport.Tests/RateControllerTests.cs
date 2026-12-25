using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class RateControllerTests
{
    private const double Ceiling = 1_200_000_000; // 1.2 Gbps
    private const double Start = 600_000_000;     // 600 Mbps

    private static RateController Make(double start = Start, double max = Ceiling, double min = 8_000_000)
        => new() { MaxBps = max, CurrentBps = start, MinBps = min };

    [Fact]
    public void CleanLink_RaisesTheRateAfterTheHold()
    {
        var c = Make();
        for (var i = 0; i < c.IncreaseHoldIntervals; i++)
        {
            Assert.Equal(Start, c.Update(queueingDelayMs: 2, lossPercent: 0));
        }

        var raised = c.Update(queueingDelayMs: 2, lossPercent: 0);
        Assert.True(raised > Start);
        Assert.False(c.LastUpdateDecreased);
    }

    [Fact]
    public void DelayAboveThreshold_CutsImmediately()
    {
        var c = Make();
        var after = c.Update(queueingDelayMs: 30, lossPercent: 0);

        Assert.True(after < Start, "a congested interval must cut on the first sample, not after a hold");
        Assert.True(c.LastUpdateDecreased);
    }

    [Fact]
    public void LossAlone_CutsEvenWithLowDelay()
    {
        // The measured path queues before it drops, but when drops appear the
        // rate is definitively too high regardless of the delay figure.
        var c = Make();
        var after = c.Update(queueingDelayMs: 1, lossPercent: 2.5);
        Assert.True(after < Start);
        Assert.True(c.LastUpdateDecreased);
    }

    [Fact]
    public void CutIsScaledBySeverity()
    {
        var mild = Make();
        var severe = Make();

        var afterMild = mild.Update(queueingDelayMs: 25, lossPercent: 0);
        var afterSevere = severe.Update(queueingDelayMs: 500, lossPercent: 0);

        Assert.True(afterSevere < afterMild, "a much deeper queue must cut further");
    }

    [Fact]
    public void NeverExceedsTheProfileCeiling()
    {
        var c = Make(start: Ceiling - 1);
        for (var i = 0; i < 20; i++) c.Update(1, 0);
        Assert.Equal(Ceiling, c.CurrentBps);
    }

    [Fact]
    public void NeverFallsBelowTheFloor()
    {
        var c = Make();
        for (var i = 0; i < 500; i++) c.Update(500, 10);
        Assert.Equal(c.MinBps, c.CurrentBps);
        Assert.True(c.AtFloor);
    }

    [Fact]
    public void CongestionResetsTheIncreaseHold()
    {
        var c = Make();
        // Accumulate some clean intervals but not enough to increase.
        c.Update(1, 0);
        c.Update(1, 0);
        // Now a congestion event must clear the credit.
        c.Update(100, 0);
        var afterCut = c.CurrentBps;

        // Subsequent clean samples must hold, not immediately increase.
        var next = c.Update(1, 0);
        Assert.Equal(afterCut, next);
        Assert.True(c.InHold);
    }

    [Fact]
    public void IncreaseIsAdditiveNotMultiplicative()
    {
        // Additive increase is what makes recovery gradual; a multiplicative
        // increase would overshoot back into congestion immediately.
        var c = Make();
        for (var i = 0; i < c.IncreaseHoldIntervals; i++) c.Update(1, 0);
        var before = c.CurrentBps;
        c.Update(1, 0);
        Assert.Equal(before + c.AdditiveIncreaseBps, c.CurrentBps, 1.0);
    }

    [Fact]
    public void FrameBudget_MatchesTheModelInThePlan()
    {
        // Nominal 500 Mbps wire operating point: 4:1 FEC, 48 B headers on a
        // 1400 B payload, 2.5 Mbps of side channels, 90 Hz.
        var c = Make(start: 500_000_000, max: 500_000_000, min: 1_000_000);
        var budget = c.FrameBudgetBytes(
            refreshHz: 90,
            fecRatio: 0.25,
            headerBytes: 48,
            payloadBytesPerFragment: 1400,
            sideChannelBps: 2_500_000);

        // ~534 kB per frame, per streamer/rate-control.md §2.
        Assert.InRange(budget, 530_000, 538_000);
    }

    [Fact]
    public void FrameBudget_ShrinksWithTheTargetRate()
    {
        var fast = Make(start: 1_000_000_000);
        var slow = Make(start: 500_000_000);

        int Budget(RateController rc) => rc.FrameBudgetBytes(90, 0.25, 48, 1400, 2_500_000);

        Assert.True(Budget(fast) > Budget(slow));
        Assert.Equal(2, Budget(fast) / Budget(slow));
    }

    [Fact]
    public void FrameBudget_HandlesSideChannelsExceedingTheRate()
    {
        // At the floor with heavy side channels there is no video budget left;
        // must return zero rather than a negative number.
        var c = Make(start: 1_000_000, max: 1_000_000, min: 1_000_000);
        var budget = c.FrameBudgetBytes(90, 0.25, 48, 1400, 5_000_000);
        Assert.Equal(0, budget);
    }

    [Fact]
    public void FrameBudget_AccountsForFecAndHeaders()
    {
        var c = Make(start: 500_000_000, max: 500_000_000, min: 1_000_000);

        var withFec = c.FrameBudgetBytes(90, fecRatio: 0.25, 48, 1400, 0);
        var withoutFec = c.FrameBudgetBytes(90, fecRatio: 0, 48, 1400, 0);

        // Removing FEC frees 25% of the wire rate for payload.
        Assert.True(withoutFec > withFec);
        Assert.Equal(1.25, (double)withoutFec / withFec, 0.02);
    }

    [Fact]
    public void RecoversGraduallyAfterACut()
    {
        var c = Make();
        c.Update(100, 0);
        var afterCut = c.CurrentBps;

        // Should take several intervals to approach the pre-cut rate.
        var rates = new List<double>();
        for (var i = 0; i < 10; i++) rates.Add(c.Update(1, 0));

        Assert.Equal(afterCut, rates[0]); // hold
        Assert.True(rates[^1] > afterCut, "must eventually recover");
        Assert.True(rates[^1] < Start, "must not snap back in one step");
    }

    [Fact]
    public void ZeroDelayZeroLoss_IsTreatedAsClean()
    {
        var c = Make();
        for (var i = 0; i < c.IncreaseHoldIntervals; i++) c.Update(0, 0);
        Assert.True(c.Update(0, 0) > Start);
    }

    [Fact]
    public void SetCeilingBps_UpdatesCeilingAndAppliesRateImmediately()
    {
        var c = Make(start: 900_000_000, max: 900_000_000, min: 120_000_000);
        c.Update(100, 0);
        Assert.True(c.CurrentBps < 900_000_000);

        c.SetCeilingBps(600_000_000);
        Assert.Equal(600_000_000, c.MaxBps);
        Assert.Equal(600_000_000, c.CurrentBps);

        c.SetCeilingBps(1_200_000_000);
        Assert.Equal(1_200_000_000, c.MaxBps);
        Assert.Equal(1_200_000_000, c.CurrentBps);
    }

    [Fact]
    public void LearnedKnee_TapersNearCongestionAndReprobesAfterCleanSoak()
    {
        var c = new RateController
        {
            MaxBps = 600_000_000,
            MinBps = 120_000_000,
            CurrentBps = 600_000_000,
            DelayThresholdMs = 12.0,
            DecreaseFactor = 0.85,
            AdditiveIncreaseBps = 5_000_000,
            IncreaseHoldIntervals = 4,
        };

        // Cut at 600 Mbps sets learned knee near ~558 Mbps (0.93 * preCut) instead of slamming 600 Mbps.
        c.Update(queueingDelayMs: 60.0, lossPercent: 0);
        Assert.InRange(c.LearnedCeilingBps, 550_000_000, 565_000_000);

        // Hold for IncreaseHoldIntervals, then recover: rate stabilizes at learned knee over short clean run.
        for (var i = 0; i < 40; i++)
            c.Update(queueingDelayMs: 2.0, lossPercent: 0);
        Assert.InRange(c.CurrentBps, 540_000_000, 565_000_000);
        Assert.True(c.CurrentBps < 600_000_000, "Must avoid slamming straight back into congested 600 Mbps ceiling");

        // After sustained clean soaking (~12+ s at 10 Hz), learned knee relaxes upward toward MaxBps.
        for (var i = 0; i < 250; i++)
            c.Update(queueingDelayMs: 2.0, lossPercent: 0);
        Assert.True(c.CurrentBps > 565_000_000);
    }

    [Fact]
    public void LossAlone_CutsMeaningfullyAndScalesWithLossPercent()
    {
        var mildLoss = Make(start: 600_000_000, max: 1_200_000_000);
        var heavyLoss = Make(start: 600_000_000, max: 1_200_000_000);

        var afterMild = mildLoss.Update(queueingDelayMs: 0.5, lossPercent: 2.5);
        var afterHeavy = heavyLoss.Update(queueingDelayMs: 0.5, lossPercent: 10.0);

        // Mild loss (> 1%) must apply at least the 0.25 severity floor (~3.75% cut on 0.85 DecreaseFactor).
        Assert.True(afterMild <= 600_000_000 * 0.97, $"Expected meaningful cut on 2.5% loss, got {afterMild}");
        Assert.True(afterHeavy < afterMild, "Heavier packet loss must cut further than mild loss");
        Assert.Equal(600_000_000 * 0.85, afterHeavy, 1.0);
    }

    [Fact]
    public void UnsaturatedTransientSpike_DoesNotTrapCeilingAndHighHeadroomRelaxesFaster()
    {
        var transient = new RateController
        {
            MaxBps = 600_000_000,
            MinBps = 120_000_000,
            CurrentBps = 600_000_000,
            DelayThresholdMs = 12.0,
            DecreaseFactor = 0.85,
            AdditiveIncreaseBps = 5_000_000,
            IncreaseHoldIntervals = 4,
        };
        transient.Update(queueingDelayMs: 40.0, lossPercent: 0, throughputSaturated: false);
        Assert.True(transient.CurrentBps < 600_000_000);
        Assert.Equal(0.0, transient.LearnedCeilingBps);

        var tight = new RateController
        {
            MaxBps = 600_000_000,
            MinBps = 120_000_000,
            CurrentBps = 600_000_000,
            DelayThresholdMs = 12.0,
            DecreaseFactor = 0.85,
            AdditiveIncreaseBps = 5_000_000,
            IncreaseHoldIntervals = 4,
        };
        var roomy = new RateController
        {
            MaxBps = 600_000_000,
            MinBps = 120_000_000,
            CurrentBps = 600_000_000,
            DelayThresholdMs = 12.0,
            DecreaseFactor = 0.85,
            AdditiveIncreaseBps = 5_000_000,
            IncreaseHoldIntervals = 4,
        };
        tight.Update(queueingDelayMs: 40.0, lossPercent: 0, throughputSaturated: true);
        roomy.Update(queueingDelayMs: 40.0, lossPercent: 0, throughputSaturated: true);

        for (var i = 0; i < 80; i++)
        {
            tight.Update(queueingDelayMs: 1.5, lossPercent: 0, headroomRatio: 0.0);
            roomy.Update(queueingDelayMs: 1.5, lossPercent: 0, headroomRatio: 0.8);
        }
        Assert.True(roomy.LearnedCeilingBps > tight.LearnedCeilingBps);
        Assert.True(roomy.CurrentBps > tight.CurrentBps);
    }
}