using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PyrolinkVR.Platform;

/// <summary>
/// A sub-millisecond sleep, used to drain a paced burst of datagrams without spinning a
/// whole core between them.
/// </summary>
public interface IHighResolutionTimer : IDisposable
{
    /// <summary>
    /// True when <see cref="Wait"/> actually sleeps. False means the caller should fall back
    /// to yielding or spinning.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Sleeps for roughly <paramref name="ticks"/> <see cref="System.Diagnostics.Stopwatch"/>
    /// ticks. Returns false when no precise wait is available.
    /// </summary>
    bool Wait(long ticks);
}

/// <summary>
/// Creates the best sub-millisecond wait the current platform offers.
/// </summary>
/// <remarks>
/// Windows has a high-resolution waitable timer, which is what makes a 0.5 ms sleep
/// possible at all: <see cref="Thread.Sleep(int)"/> rounds up to the 15.6 ms system tick
/// unless the timer period has been raised, and even then it rounds up to 1 ms. Linux has
/// no equivalent object, but its scheduler granularity is already fine enough that
/// <see cref="Thread.Sleep(int)"/> with a zero timeout is a usable yield, so the fallback
/// reports itself unavailable and lets the caller spin.
/// </remarks>
public static class HighResolutionTimer
{
    /// <summary>
    /// Creates a timer, or a no-op instance when the platform has none.
    /// </summary>
    public static IHighResolutionTimer Create()
    {
        if (!OperatingSystem.IsWindows())
            return Unavailable.Instance;
        return WindowsWaitableTimer.TryCreate() ?? (IHighResolutionTimer)Unavailable.Instance;
    }

    private sealed class Unavailable : IHighResolutionTimer
    {
        public static readonly Unavailable Instance = new();

        public bool IsAvailable => false;

        public bool Wait(long ticks) => false;

        public void Dispose() { }
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsWaitableTimer : IHighResolutionTimer
    {
        private const uint CreateWaitableTimerHighResolution = 0x00000002;
        private const uint TimerAllAccess = 0x001F0003;

        private readonly SafeWaitHandle _handle;

        private WindowsWaitableTimer(SafeWaitHandle handle) => _handle = handle;

        public bool IsAvailable => !_handle.IsInvalid && !_handle.IsClosed;

        public static WindowsWaitableTimer? TryCreate()
        {
            try
            {
                var handle = CreateWaitableTimerExW(
                    nint.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    return null;
                }
                return new WindowsWaitableTimer(handle);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
        }

        public bool Wait(long ticks)
        {
            if (!IsAvailable)
                return false;

            // Negative means relative, in 100 ns units. The floor keeps a very short request
            // from rounding to "no wait at all", which would turn the sleep into a spin.
            var due100Ns = -Math.Max(5_000L, ticks * 10_000_000L / System.Diagnostics.Stopwatch.Frequency);
            if (!SetWaitableTimer(_handle, ref due100Ns, 0, nint.Zero, nint.Zero, false))
                return false;
            WaitForSingleObject(_handle, 5);
            return true;
        }

        public void Dispose() => _handle.Dispose();

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeWaitHandle CreateWaitableTimerExW(
            nint lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetWaitableTimer(
            SafeWaitHandle hTimer, ref long pDueTime, int lPeriod,
            nint pfnCompletionRoutine, nint lpArgToCompletionRoutine, bool fResume);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeWaitHandle hHandle, uint dwMilliseconds);
    }
}
