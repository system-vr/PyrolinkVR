using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

/// <summary>
/// Waits out the remainder of a frame interval without overshooting it.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Thread.Sleep(TimeSpan)"/> rounds up to the next system timer tick, which is
/// 15.6 ms by default. Measured on this machine: a 9 ms sleep actually took 11.70 ms, and
/// 9.43 ms once the timer period was raised to 1 ms. At an 80 Hz target that overshoot is
/// most of the 12.5 ms budget, and it appeared in the stage log as "wait" — time the host
/// spent asleep after the driver had already published a frame.
/// </para>
/// <para>
/// Raising the timer period alone is not enough: it is a global setting, other processes
/// can reset it, and even 1 ms granularity still rounds up. So the wait sleeps only while
/// the remainder is comfortably larger than a tick and spins the final stretch, which is
/// bounded by <see cref="SpinMarginMs"/> and costs a fraction of a millisecond of CPU.
/// </para>
/// <para>
/// The sleep itself uses a high-resolution waitable timer where the OS provides one, because
/// <see cref="Thread.Sleep(TimeSpan)"/> is subject to timer coalescing: on a loaded or
/// power-managed machine an 8 ms sleep can take 35-45 ms, which is several frame intervals
/// at 80 Hz. See <see cref="SleepWindowsHighResolution"/>.
/// </para>
/// </remarks>
public static class FramePacer
{
    /// <summary>Remainder below this is spun rather than slept, to avoid a tick overshoot.</summary>
    private const double WindowsSpinMarginMs = 2.0;

    /// <summary>Linux hrtimer slack is ~50 us, so a short spin finishes the last sub-millisecond.</summary>
    private const double LinuxSpinMarginMs = 0.4;

    /// <summary>
    /// Requests a 1 ms system timer for the lifetime of the returned handle.
    /// </summary>
    /// <remarks>
    /// A no-op off Windows, so this is safe to call unconditionally: the caller does not have
    /// to know which platform it is on to ask for a finer timer. Dispose to restore the
    /// previous period. This makes the coarse part of the wait shorter and more predictable,
    /// but the spin below is what actually removes the overshoot.
    /// </remarks>
    public static IDisposable RequestFineTimer()
    {
        if (!OperatingSystem.IsWindows())
            return Noop.Instance;
        return timeBeginPeriod(1) == 0 ? new FineTimer() : Noop.Instance;
    }

    /// <summary>
    /// Blocks until <paramref name="deadline"/> on the <see cref="Stopwatch"/> clock.
    /// </summary>
    /// <remarks>
    /// Returns immediately if the deadline has passed. A deadline far in the future is
    /// slept in bounded chunks so a stop signal is still observed promptly.
    /// </remarks>
    public static void WaitUntil(long deadline, CancellationToken stop = default)
    {
        var spinMarginMs = OperatingSystem.IsWindows() ? WindowsSpinMarginMs : LinuxSpinMarginMs;
        while (!stop.IsCancellationRequested)
        {
            var remainingMs = (deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
            if (remainingMs <= 0)
                return;

            if (remainingMs > spinMarginMs)
            {
                // Leave the margin for the spin. Sleep in chunks so a long wait (a static
                // desktop, say) still notices cancellation.
                var sleepMs = Math.Min(remainingMs - spinMarginMs, 8.0);
                if (OperatingSystem.IsLinux() && sleepMs >= 0.25)
                {
                    SleepLinux(sleepMs);
                    continue;
                }
                if (sleepMs >= 1.0)
                {
                    if (OperatingSystem.IsWindows() && SleepWindowsHighResolution(sleepMs))
                        continue;
                    Thread.Sleep(TimeSpan.FromMilliseconds(sleepMs));
                    continue;
                }
            }

            // Final stretch: a yield keeps this from monopolising a core while still
            // returning within microseconds of the deadline.
            Thread.SpinWait(64);
        }
    }

    /// <summary>
    /// Sleeps <paramref name="sleepMs"/> on a high-resolution waitable timer.
    /// </summary>
    /// <remarks>
    /// <see cref="Thread.Sleep(TimeSpan)"/> is subject to timer coalescing, so on a loaded or
    /// power-managed machine a short sleep can overshoot by tens of milliseconds. A waitable
    /// timer created with <c>CREATE_WAITABLE_TIMER_HIGH_RESOLUTION</c> (Windows 10 1803+)
    /// expires on the requested tick instead. Returns false when the timer cannot be created,
    /// so the caller can fall back to <see cref="Thread.Sleep(TimeSpan)"/>.
    /// </remarks>
    private static bool SleepWindowsHighResolution(double sleepMs)
    {
        // One timer per thread, kept for the process lifetime: this runs once or twice per
        // frame, and creating a kernel object each time would be pure overhead.
        var handle = _threadTimer;
        if (handle == 0)
        {
            handle = CreateWaitableTimerExW(0, null, CreateWaitableTimerHighResolution, TimerAllAccess);
            if (handle == 0)
                return false;
            _threadTimer = handle;
        }

        // Negative due time means "relative", in 100 ns units.
        var dueTime = -(long)(sleepMs * 10_000.0);
        if (dueTime >= 0) dueTime = -1;
        if (!SetWaitableTimer(handle, ref dueTime, 0, 0, 0, false))
            return false;
        // Bounded rather than infinite: a timer that somehow never signals must not wedge
        // the pacing thread. The caller re-checks the deadline, so an early return is safe.
        var waitMs = (uint)Math.Ceiling(sleepMs) + 50;
        return WaitForSingleObject(handle, waitMs) == WaitObject0;
    }

    [ThreadStatic]
    private static nint _threadTimer;

    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x1F0003;
    private const uint WaitObject0 = 0;

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", SetLastError = true)]
    private static extern nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(
        nint handle, ref long dueTime, int period, nint completionRoutine, nint arg, bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    private static void SleepLinux(double sleepMs)
    {
        var nsTotal = (long)(sleepMs * 1_000_000.0);
        if (nsTotal <= 0) return;
        var req = new Timespec
        {
            TvSec = (nint)(nsTotal / 1_000_000_000L),
            TvNsec = (nint)(nsTotal % 1_000_000_000L),
        };
        clock_nanosleep(ClockMonotonic, 0, ref req, out _);
    }

    private const int ClockMonotonic = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public nint TvSec;
        public nint TvNsec;
    }

    [DllImport("libc", EntryPoint = "clock_nanosleep")]
    private static extern int clock_nanosleep(int clockId, int flags, ref Timespec request, out Timespec remain);

    /// <summary>Deadline for a frame that started at <paramref name="start"/>.</summary>
    public static long Deadline(long start, double intervalMs)
        => start + (long)(intervalMs * Stopwatch.Frequency / 1000.0);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint period);

    private sealed class FineTimer : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                timeEndPeriod(1);
        }
    }

    private sealed class Noop : IDisposable
    {
        public static readonly Noop Instance = new();
        public void Dispose() { }
    }
}