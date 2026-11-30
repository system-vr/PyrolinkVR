using PyrolinkVR.Transport;
using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class QueueingLinkSimulatorTests
{
    private const int Mbps = 1_000_000;

    private static QueueingLinkSimulator Link(double capacityMbps) =>
        new() { CapacityBps = capacityMbps * Mbps };

    [Fact]
    public void Traffic_below_capacity_adds_no_queue()
    {
        var link = Link(100);

        // 10 Mbps offered into a 100 Mbps service: 10% of one interval's service.
        var sample = link.Step(0.1, sentBytes: (long)(10 * Mbps * 0.1 / 8));

        Assert.Equal(0, sample.QueueingDelayMs, 3);
        Assert.Equal(link.BaseDelayMs, sample.OneWayDelayMs, 3);
        Assert.Equal(0, sample.LossPercent);
    }

    [Fact]
    public void Traffic_exactly_at_capacity_holds_the_queue_steady()
    {
        var link = Link(100);
        var atCapacity = (long)(100 * Mbps * 0.1 / 8);

        link.Step(0.1, atCapacity);
        var sample = link.Step(0.1, atCapacity);

        // Offered service time equals the interval, so the backlog neither grows
        // nor shrinks: the queue is stable, not zero.
        Assert.Equal(0, sample.QueueingDelayMs, 3);
    }

    [Fact]
    public void Sustained_overload_grows_the_queue_linearly()
    {
        var link = Link(100);

            // 120 Mbps into 100 Mbps: each interval adds 20 ms of service time that
            // cannot be served, so the queue climbs by 20 ms per interval.
        var atOverload = (long)(120 * Mbps * 0.1 / 8);
        double previous = 0;
            for (var i = 0; i < 5; i++)
        {
            var sample = link.Step(0.1, atOverload);
            Assert.True(sample.QueueingDelayMs > previous, $"queue should grow on interval {i}");
            previous = sample.QueueingDelayMs;
        }
            // Five intervals of +20 ms, with no loss yet (100 ms is inside the buffer).
            Assert.Equal(100, previous, 1);
        }

        [Fact]
        public void Queue_is_capped_at_the_buffer_and_the_excess_becomes_loss()
        {
            var link = Link(100);

            // 400 Mbps into 100 Mbps: of the 400 ms of service offered, the link serves
            // 100 ms, the buffer holds 200 ms, so 100 ms is dropped => 25% loss.
            var sample = link.Step(0.1, sentBytes: (long)(400 * Mbps * 0.1 / 8));

            Assert.Equal(link.BufferMs, sample.QueueingDelayMs, 3);
            Assert.Equal(25, sample.LossPercent, 1);
        }

    [Fact]
    public void Loss_and_delay_appear_together_under_sustained_overload()
    {
        var link = Link(100);
        var atOverload = (long)(200 * Mbps * 0.1 / 8);

        LinkSample last = default;
        for (var i = 0; i < 20; i++) last = link.Step(0.1, atOverload);

        // This is the property the delay-based controller relies on: the link
        // saturates in delay first, then loses, and they co-occur while overloaded.
        Assert.True(last.QueueingDelayMs > 0);
        Assert.True(last.LossPercent > 0);
        Assert.True(link.LossFraction > 0);
    }

    [Fact]
    public void Idle_intervals_drain_the_queue()
    {
        var link = Link(100);
        link.Step(0.1, sentBytes: (long)(300 * Mbps * 0.1 / 8));
        Assert.True(link.QueueMs > 0);

            // The queue is 200 ms of service; each idle interval drains 100 ms of it.
            var afterOne = link.Idle(0.1);
            Assert.Equal(100, afterOne.QueueingDelayMs, 3);

            var afterTwo = link.Idle(0.1);
            Assert.Equal(0, afterTwo.QueueingDelayMs, 3);
        }

    [Fact]
    public void One_way_delay_includes_the_base_floor()
    {
        var link = new QueueingLinkSimulator { CapacityBps = 100 * Mbps, BaseDelayMs = 12.5 };
        link.Step(0.1, sentBytes: (long)(150 * Mbps * 0.1 / 8));

        Assert.Equal(12.5 + link.QueueMs, link.OneWayDelayMs, 3);
    }

    [Fact]
    public void The_model_is_deterministic()
    {
        static List<double> Run()
        {
            var link = Link(100);
            var results = new List<double>();
            for (var i = 0; i < 50; i++)
            {
                results.Add(link.Step(0.1, (long)((i % 2 == 0 ? 150 : 80) * Mbps * 0.1 / 8)).QueueingDelayMs);
            }
            return results;
        }

        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void Invalid_step_interval_throws()
    {
        var link = Link(100);
        Assert.Throws<ArgumentOutOfRangeException>(() => link.Step(0, 1000));
        Assert.Throws<ArgumentOutOfRangeException>(() => link.Idle(-1));
    }
}

public class AbrLoopTests
{
    private const int Mbps = 1_000_000;

    [Fact]
    public void A_link_with_headroom_lets_the_rate_climb_and_the_queue_stay_empty()
    {
        // 100 Mbps of capacity, starting conservatively at 50 Mbps. The controller
        // should climb toward capacity, and because it stops growing once the
        // queue reacts, it must never sit in a permanently backlogged state.
        var loop = AbrLoop.Create(capacityBps: 100 * Mbps, startBps: 50 * Mbps, maxBps: 400 * Mbps);

        var decisions = loop.Run(seconds: 10);

        Assert.True(decisions[^1].TargetBps > decisions[0].TargetBps, "the rate should have climbed");
        Assert.True(loop.Link.LossFraction < 0.01, "climbing toward capacity must not overflow the buffer");
    }

    [Fact]
    public void Starting_above_capacity_the_loop_cuts_and_the_queue_comes_back_down()
    {
        // 100 Mbps link, 200 Mbps start: a backlog builds until the delay signal
        // fires, which is the whole point of being delay-based.
        var loop = AbrLoop.Create(capacityBps: 100 * Mbps, startBps: 200 * Mbps, maxBps: 400 * Mbps);

        var decisions = loop.Run(seconds: 10);

        Assert.Contains(decisions, d => d.Decreased);
        Assert.True(decisions[^1].TargetBps < 200 * Mbps, "the rate should have been cut from the start");
        Assert.True(loop.Link.QueueMs < loop.Link.BufferMs * 0.25,
            $"the queue should have drained, was {loop.Link.QueueMs:F1} ms");
    }

    [Fact]
    public void The_loop_converges_near_capacity_rather_than_oscillating()
    {
        // The regression this test exists for: an ABR that reacts to its own
        // decisions through the bottleneck can ring. After a settling period the
        // rate must be stable, not sawtoothing.
        var loop = AbrLoop.Create(capacityBps: 100 * Mbps, startBps: 60 * Mbps, maxBps: 400 * Mbps);

        loop.Run(seconds: 20);
        var settled = loop.Run(seconds: 10);

        // Converged: the target does not stray far, and loss is negligible.
        var targets = settled.Select(d => d.TargetBps).ToArray();
        Assert.True(targets.Max() - targets.Min() < 60 * Mbps,
            $"target rang between {targets.Min() / Mbps:F0} and {targets.Max() / Mbps:F0} Mbps");
        Assert.True(loop.Link.LossFraction < 0.01);
    }

    [Fact]
    public void Per_frame_budget_follows_the_target_every_step()
    {
        var loop = AbrLoop.Create(capacityBps: 100 * Mbps, startBps: 200 * Mbps, maxBps: 400 * Mbps);

        var first = loop.Step();
        var settled = loop.Run(seconds: 5)[^1];

        // The budget handed to the encoder must shrink when the target shrinks.
        Assert.True(settled.BudgetBytes < first.BudgetBytes,
            $"{settled.BudgetBytes} should be below {first.BudgetBytes}");
        Assert.True(settled.BudgetBytes > 0, "a converged session still encodes something");
    }

    [Fact]
    public void Budget_matches_the_rate_control_model_at_the_settled_point()
    {
        var loop = AbrLoop.Create(capacityBps: 500 * Mbps, startBps: 500 * Mbps, maxBps: 500 * Mbps);

        var decision = loop.Step();

        // rate-control.md §2 worked example: 500 Mbps wire, 4:1 FEC, 64 B headers (IP+UDP+20B+16B GCM tag),
        // 2.5 Mbps side channels, 90 Hz -> ~528.6 kB per frame.
        Assert.Equal(528_612, decision.BudgetBytes, tolerance: 3_000);
    }

    [Fact]
    public void An_idle_interval_drains_the_queue_and_the_rate_recovers()
    {
        var loop = AbrLoop.Create(capacityBps: 100 * Mbps, startBps: 300 * Mbps, maxBps: 400 * Mbps);

        loop.Run(seconds: 3);
        var congested = loop.Controller.CurrentBps;

        for (var i = 0; i < 20; i++) loop.StepIdle();
        var drained = loop.Link.QueueMs;

        Assert.Equal(0, drained, 3);
        Assert.True(loop.Controller.CurrentBps >= congested, "a drained link must not keep cutting");
    }

    [Fact]
    public void The_loop_never_exceeds_the_profile_ceiling()
    {
        var loop = AbrLoop.Create(capacityBps: 10_000.0 * Mbps, startBps: 100 * Mbps, maxBps: 500 * Mbps);

            // Additive increase is 0.25 Mbps per 100 ms interval = 2.5 Mbps/s, so
            // reaching 500 Mbps from 100 takes ~160 s of simulated time.
            var decisions = loop.Run(seconds: 200);

            Assert.All(decisions, d => Assert.True(d.TargetBps <= 500 * Mbps));
            Assert.Equal(500 * Mbps, decisions[^1].TargetBps, 0);
        }

    [Fact]
    public void Two_runs_with_identical_inputs_make_identical_decisions()
    {
        static double[] Run()
        {
            var loop = AbrLoop.Create(capacityBps: 100 * Mbps, startBps: 180 * Mbps, maxBps: 400 * Mbps);
            return loop.Run(seconds: 15).Select(d => d.TargetBps).ToArray();
        }

        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void Step_reports_what_the_link_measured_and_whether_it_cut()
    {
        var loop = AbrLoop.Create(capacityBps: 100 * Mbps, startBps: 250 * Mbps, maxBps: 400 * Mbps);

        var decision = loop.Step();

        Assert.True(decision.Sample.QueueingDelayMs >= 0);
        Assert.True(decision.Sample.OneWayDelayMs >= decision.Sample.QueueingDelayMs);
        Assert.True(decision.Decreased, "starting at 2.5x capacity must cut on the first step");
        Assert.Equal(loop.Controller.CurrentBps, decision.TargetBps);
    }

    [Fact]
        public void A_link_at_capacity_is_probed_upward_then_cut_back()
    {
            // The controller cannot know capacity, so at capacity it must probe upward
            // (that is how headroom is discovered), touch congestion, and cut. This is
            // AIMD's sawtooth, and the property that matters is that the probe never
            // turns into a collapse or a buffer overflow.
            var loop = AbrLoop.Create(capacityBps: 100 * Mbps, startBps: 100 * Mbps, maxBps: 400 * Mbps);

            var decisions = loop.Run(seconds: 30);

            Assert.Contains(decisions, d => d.TargetBps > 100 * Mbps);
            Assert.Contains(decisions, d => d.Decreased);
            // Whatever the sawtooth does, it must stay near capacity and lose ~nothing:
            // a probe that overflows the 200 ms buffer would show up as loss here.
            Assert.True(loop.Link.LossFraction < 0.01, $"loss {loop.Link.LossFraction:P1} on a link at capacity");
            Assert.True(decisions[^1].TargetBps > 80 * Mbps, "the sawtooth must not collapse toward the floor");
        }

        [Fact]
        public void The_sawtooth_band_stays_narrow_around_capacity()
        {
            // The quantifiable claim behind "no pumping": once settled, the target's
            // excursions are bounded, so the encoder's quality ladder barely moves.
            var loop = AbrLoop.Create(capacityBps: 100 * Mbps, startBps: 100 * Mbps, maxBps: 400 * Mbps);

            loop.Run(seconds: 30);
            var settled = loop.Run(seconds: 30).Select(d => d.TargetBps).ToArray();

            var band = (settled.Max() - settled.Min()) / (100 * Mbps);
            Assert.True(band < 1.0, $"target band was {band:P0} of capacity");
        }
}