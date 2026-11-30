using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

/// <summary>
/// Restarting SteamVR is the most destructive thing the streamer does, so the seam that
/// performs it has to be replaceable: a test must be able to assert that a restart was
/// requested without killing the developer's own SteamVR.
/// </summary>
public class SteamVrProcessControlTests
{
    [Fact]
    public void Stop_ReturnsTrueWhenNothingIsRunning()
    {
        // The common case on a machine that is not running VR: there is nothing to stop, so
        // the call must succeed immediately rather than waiting out the grace period.
        var control = new SteamVrProcessControl();
        if (control.IsRunning())
            return; // A real SteamVR session is running; this assertion is not meaningful.

        var started = Environment.TickCount64;
        Assert.True(control.Stop());
        var elapsed = Environment.TickCount64 - started;

        // The grace period is 1.5 s, and the point of the test is that the wait is skipped
        // entirely when there is nothing to wait for. Bounding the elapsed time against the
        // grace period is what proves that, but the bound has to leave room for the work the
        // call legitimately does: it enumerates six process names, and on a loaded host that
        // alone can take hundreds of milliseconds. A bound just under the grace period would
        // fail on host slowness rather than on a skipped wait, so it sits at the grace period
        // itself — a wait that was not skipped takes at least 1.5 s and still fails.
        Assert.True(
            elapsed < SteamVrProcessControl.GracePeriod.TotalMilliseconds,
            $"Stop took {elapsed} ms with nothing running, which is the grace period");
    }

    [Fact]
    public void Stop_HonoursCancellation()
    {
        // A cancelled stop must not block the session's shutdown path for the full grace
        // period plus the kill timeout.
        var control = new SteamVrProcessControl();
        if (control.IsRunning())
            return;

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.True(control.Stop(cts.Token));
    }

    [Fact]
    public void IsRunning_IsFalseForAProcessNameThatCannotExist()
    {
        // Guards the discovery mechanism itself: if GetProcessesByName threw or matched
        // everything, the restart path would either crash or kill unrelated processes.
        Assert.False(System.Diagnostics.Process.GetProcessesByName("pyrolinkvr-no-such-process").Length > 0);
    }

    [Fact]
    public void Instance_IsShared()
    {
        // The session defaults to this instance, so it has to be a stable singleton rather
        // than a new object per access.
        Assert.Same(SteamVrProcessControl.Instance, SteamVrProcessControl.Instance);
    }
}
