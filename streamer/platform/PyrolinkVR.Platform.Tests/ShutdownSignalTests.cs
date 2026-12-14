using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

[Collection("Console")]
public sealed class ShutdownSignalTests
{
    // A unique name per test: the event is machine-wide, so a fixed name would let one test
    // consume another's signal and make failures depend on ordering.
    private static string UniqueName() => "PyrolinkVR.Tests." + Guid.NewGuid().ToString("N");

    [Fact]
    public void Request_without_a_listener_reports_nothing_signalled()
    {
        // The installer calls Request unconditionally. When the streamer is not running this
        // must be a quiet false, not an exception, or every install on a clean machine fails.
        Assert.False(ShutdownSignal.Request(UniqueName()));
    }

    [Fact]
    public void Request_signals_a_listener()
    {
        var name = UniqueName();
        using var signalled = new ManualResetEventSlim();
        using var listener = ShutdownSignal.Listen(() => signalled.Set(), name);

        if (listener is null)
            return; // No named events on this platform; nothing to assert.

        Assert.True(ShutdownSignal.Request(name));
        Assert.True(signalled.Wait(TimeSpan.FromSeconds(10)), "listener was not invoked");
    }

    [Fact]
    public void Listener_fires_once_and_then_stops()
    {
        // Auto-reset plus the early return in the wait loop: a second request must not run
        // the callback again, because the callback shuts the application down.
        var name = UniqueName();
        var count = 0;
        using var first = new ManualResetEventSlim();
        using var listener = ShutdownSignal.Listen(() =>
        {
            Interlocked.Increment(ref count);
            first.Set();
        }, name);

        if (listener is null)
            return;

        Assert.True(ShutdownSignal.Request(name));
        Assert.True(first.Wait(TimeSpan.FromSeconds(10)));

        // The listener thread has returned, so the event still exists but nothing consumes it.
        ShutdownSignal.Request(name);
        Thread.Sleep(200);
        Assert.Equal(1, Volatile.Read(ref count));
    }

    [Fact]
    public void Disposing_the_listener_stops_it_without_throwing()
    {
        var name = UniqueName();
        var listener = ShutdownSignal.Listen(() => { }, name);
        if (listener is null)
            return;

        listener.Dispose();

        // The event object outlives the listener, so Request still succeeds; what matters is
        // that nothing throws and no callback runs.
        ShutdownSignal.Request(name);
    }

    [Fact]
    public void Listen_rejects_a_null_callback()
    {
        Assert.Throws<ArgumentNullException>(() => ShutdownSignal.Listen(null!));
    }

    [Fact]
    public void Request_rejects_a_blank_name()
    {
        Assert.Throws<ArgumentException>(() => ShutdownSignal.Request("  "));
    }
}
