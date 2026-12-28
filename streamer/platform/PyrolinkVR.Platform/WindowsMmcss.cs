using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

/// <summary>
/// Scoped Windows Multimedia Class Scheduler Service (MMCSS) thread boost
/// (<c>AvSetMmThreadCharacteristicsW</c>). Gives real-time audio and UDP pacing
/// threads deterministic scheduling on Windows without starving system processes,
/// and acts as a safe no-op on non-Windows platforms or if <c>avrt.dll</c> is unavailable.
/// </summary>
public struct MmcssScope : IDisposable
{
    private nint _handle;

    /// <summary>True when MMCSS registration succeeded on the current thread.</summary>
    public bool IsActive => _handle != nint.Zero;

    private MmcssScope(nint handle)
    {
        _handle = handle;
    }

    /// <summary>
    /// Enters an MMCSS task profile (default <c>"Pro Audio"</c>) on the current thread.
    /// Dispose the returned scope on the same thread before it exits.
    /// </summary>
    public static MmcssScope Enter(string taskName = "Pro Audio")
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(taskName))
            return default;

        try
        {
            uint taskIndex = 0;
            var handle = AvSetMmThreadCharacteristicsW(taskName, ref taskIndex);
            if (handle != nint.Zero)
            {
                // Elevate within the MMCSS task group (AVRT_PRIORITY_HIGH = 1) for deterministic wakeups.
                try { AvSetMmThreadPriority(handle, 1); } catch { }
            }
            return handle != nint.Zero ? new MmcssScope(handle) : default;
        }
        catch (DllNotFoundException)
        {
            return default;
        }
        catch (EntryPointNotFoundException)
        {
            return default;
        }
    }

    /// <summary>Reverts the MMCSS thread characteristic if active. Safe to call twice.</summary>
    public void Dispose()
    {
        var handle = _handle;
        if (handle == nint.Zero)
            return;
        _handle = nint.Zero;
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            AvRevertMmThreadCharacteristics(handle);
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    [DllImport("avrt.dll", EntryPoint = "AvSetMmThreadCharacteristicsW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", EntryPoint = "AvSetMmThreadPriority", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvSetMmThreadPriority(nint avrtHandle, int priority);

    [DllImport("avrt.dll", EntryPoint = "AvRevertMmThreadCharacteristics", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(nint avrtHandle);
}
