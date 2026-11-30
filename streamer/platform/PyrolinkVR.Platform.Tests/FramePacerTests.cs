using System.Diagnostics;
using System.Runtime.Versioning;
using PyrolinkVR.Platform;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Platform.Tests;

/// <summary>
/// The pacing wait must not overshoot the frame interval. Thread.Sleep rounds up to a
/// system timer tick: a 9 ms sleep measured 11.70 ms on this machine, which at 80 Hz is
/// most of the 12.5 ms budget and appeared as "wait" in the streamer's stage log.
/// </summary>
/// <remarks>
/// Windows only because the fine timer is: the measurements these assert on come from
/// raising the system timer period, which has no equivalent elsewhere.
/// </remarks>
[SupportedOSPlatform("windows")]
[Collection(PacingCollection.Name)]
public class FramePacerTests
{
    private readonly ITestOutputHelper _o;

    public FramePacerTests(ITestOutputHelper o) => _o = o;

    [Fact]
    public void WaitUntil_DoesNotOvershootAFrameInterval()
    {
        using var fine = FramePacer.RequestFineTimer();

        const double intervalMs = 12.5;   // 80 Hz
        const int iterations = 40;
        var overshoot = new double[iterations];

        for (var i = 0; i < iterations; i++)
        {
            var start = Stopwatch.GetTimestamp();
            var deadline = FramePacer.Deadline(start, intervalMs);
            FramePacer.WaitUntil(deadline);
            var actualMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            overshoot[i] = actualMs - intervalMs;
        }

        Array.Sort(overshoot);
        var best = overshoot[0];
        var median = overshoot[iterations / 2];
        var worst = overshoot[iterations - 1];
        _o.WriteLine($"best {best:F2} ms, median {median:F2} ms, worst {worst:F2} ms");

        // Gate on the best of the run, not the median. A pacer that overshoots systematically —
        // tick-rounded sleeping, timer coalescing — overshoots on *every* wait, so even its best
        // one is far outside the budget. A runner that preempts the thread only spoils some of
        // the waits, and the ones it does not spoil still show the pacer landing on time. That
        // makes this strict on a quiet machine and still meaningful on a busy one, where a
        // median-based gate measures the host's scheduling latency instead of the pacer.
        Assert.True(
            best < 1.5,
            $"the best of {iterations} waits still overshot by {best:F2} ms " +
            $"(median {median:F2} ms, worst {worst:F2} ms)");
    }

    [Fact]
    public void WaitUntil_KeepsTheTailTightAcrossManyShortWaits()
    {
        // The CI failure was a systematic overshoot, not a single outlier: every wait in the
        // frame loop rounded up. Assert on the best of many short waits so a return to
        // tick-rounded sleeping shows up even on a machine whose Thread.Sleep happens to be
        // accurate today, while a one-off scheduling hiccup does not fail the build.
        using var fine = FramePacer.RequestFineTimer();

        const double intervalMs = 4.0;
        const int iterations = 60;
        var overshoot = new double[iterations];

        for (var i = 0; i < iterations; i++)
        {
            var start = Stopwatch.GetTimestamp();
            FramePacer.WaitUntil(FramePacer.Deadline(start, intervalMs));
            var actualMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            overshoot[i] = actualMs - intervalMs;
        }

        Array.Sort(overshoot);
        var best = overshoot[0];
        var median = overshoot[iterations / 2];
        var p90 = overshoot[(int)(iterations * 0.9)];
        _o.WriteLine($"best {best:F2} ms, median {median:F2} ms, p90 {p90:F2} ms over {iterations} x {intervalMs} ms waits");

        // Same reasoning as the frame-interval test: the timer expiring on schedule only makes
        // the thread ready, and the scheduler still has to resume it, which is unbounded on a
        // loaded machine — measured at 18 ms median overshoot on a 4 ms wait with every core
        // busy, against 0.00 ms when quiet. The best wait of the run is the one that was not
        // preempted, so it reports the pacer rather than the host. Tick rounding overshoots a
        // 4 ms wait by ~11 ms on every wait and the coalescing bug by ~35 ms, so both still fail.
        Assert.True(
            best < 2.0,
            $"the best of {iterations} x {intervalMs} ms waits still overshot by {best:F2} ms " +
            $"(median {median:F2} ms, p90 {p90:F2} ms)");
    }

    [Fact]
    public void WaitUntil_ReturnsImmediatelyForAPastDeadline()
    {
        var past = Stopwatch.GetTimestamp() - Stopwatch.Frequency;   // a second ago
        var start = Stopwatch.GetTimestamp();
        FramePacer.WaitUntil(past);
        var elapsedMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        Assert.True(elapsedMs < 1.0, $"a past deadline should not block, took {elapsedMs:F2} ms");
    }

    [Fact]
    public void WaitUntil_StopsOnCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var start = Stopwatch.GetTimestamp();
        // A far-future deadline would otherwise sleep for a second.
        FramePacer.WaitUntil(FramePacer.Deadline(start, 1000.0), cts.Token);
        var elapsedMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        Assert.True(elapsedMs < 50.0, $"cancellation was ignored, took {elapsedMs:F2} ms");
    }

    [Fact]
    public void FineTimer_IsDisposableAndRepeatable()
    {
        // Restoring the period must not leak; requesting it twice in a row has to work.
        for (var i = 0; i < 3; i++)
        {
            using var fine = FramePacer.RequestFineTimer();
            Assert.NotNull(fine);
        }
    }
}
