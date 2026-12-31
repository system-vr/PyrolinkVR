using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

/// <summary>
/// Stops a running SteamVR so the streamer can restart it with its own driver settings.
/// </summary>
/// <remarks>
/// <para>
/// SteamVR reads its driver configuration at startup, so a streamer that attaches to an
/// already-running SteamVR gets whatever settings were in place when the user last launched
/// it. Restarting is the only way to apply the streamer's own configuration.
/// </para>
/// <para>
/// This is deliberately a separate type rather than a few lines inside the session: it is
/// the most destructive thing the streamer does, and it needs to be callable from a test and
/// replaceable by a host that would rather not kill the user's processes at all.
/// </para>
/// </remarks>
public interface ISteamVrProcessControl
{
    /// <summary>Whether any SteamVR process is currently running.</summary>
    bool IsRunning();

    /// <summary>
    /// Asks SteamVR to close, then kills whatever is left.
    /// </summary>
    /// <param name="ct">Cancels the wait between the polite and the forceful step.</param>
    /// <returns>True when no SteamVR process remains.</returns>
    /// <remarks>
    /// Closing the main window first gives SteamVR a chance to shut down cleanly and save
    /// its own state. Only what survives that is killed, because a hard kill of
    /// <c>vrserver</c> can leave the driver in a state that needs a reboot to clear.
    /// </remarks>
    bool Stop(CancellationToken ct = default);
}

/// <summary>
/// The default <see cref="ISteamVrProcessControl"/>, which operates on real processes.
/// </summary>
public sealed class SteamVrProcessControl : ISteamVrProcessControl
{
    /// <summary>
    /// The SteamVR processes, in the order they are asked to close.
    /// </summary>
    /// <remarks>
    /// <c>vrstartup</c> is included because it relaunches the others: leaving it alive means
    /// the processes that were just stopped come straight back.
    /// </remarks>
    private static readonly string[] ProcessNames =
        ["vrmonitor", "vrcompositor", "vrserver", "vrdashboard", "vrwebhelper", "vrstartup"];

    /// <summary>How long SteamVR gets to close itself before it is killed.</summary>
    internal static readonly TimeSpan GracePeriod = TimeSpan.FromMilliseconds(1500);

    /// <summary>How long a kill gets to take effect before the call gives up.</summary>
    private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(5);

    public static SteamVrProcessControl Instance { get; } = new();

    public bool IsRunning()
    {
        foreach (var name in ProcessNames)
        {
            var procs = Process.GetProcessesByName(name);
            var found = procs.Length > 0;
            foreach (var p in procs)
                p.Dispose();
            if (found)
                return true;
        }
        return false;
    }

    public bool Stop(CancellationToken ct = default)
    {
        // Checked before anything else: with nothing running there is nothing to wait for,
        // so a cancelled token must not turn a successful no-op into a failure.
        if (!IsRunning())
            return true;

        foreach (var name in ProcessNames)
        {
            foreach (var proc in Process.GetProcessesByName(name))
            {
                using (proc)
                {
                    try
                    {
                        if (proc.HasExited) continue;
                        if (OperatingSystem.IsWindows())
                        {
                            // Only a process with a window can be asked politely; the rest have to
                            // be killed, which is why the grace period below is not optional.
                            if (proc.MainWindowHandle != IntPtr.Zero)
                                proc.CloseMainWindow();
                        }
                        else if (OperatingSystem.IsLinux())
                        {
                            // MainWindowHandle is always zero on Linux; SIGTERM gives vrserver a
                            // chance to flush state cleanly before escalating to SIGKILL.
                            _ = PosixKill(proc.Id, 15 /* SIGTERM */);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                    }
                }
            }
        }

        if (WaitForExit(GracePeriod, ct))
            return true;

        foreach (var name in ProcessNames)
        {
            foreach (var proc in Process.GetProcessesByName(name))
            {
                using (proc)
                {
                    try
                    {
                        if (!proc.HasExited)
                            proc.Kill(entireProcessTree: true);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                    }
                }
            }
        }

        return WaitForExit(KillTimeout, ct);
    }

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int PosixKill(int pid, int sig);

    /// <summary>
    /// Waits until no SteamVR process is left, or the timeout expires.
    /// </summary>
    /// <remarks>
    /// Polls rather than using process handles because the set of processes is discovered by
    /// name each time: SteamVR starts helpers of its own while shutting down, and a handle
    /// captured up front would miss them.
    /// </remarks>
    private static bool WaitForExit(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (!ProcessNames.Any(name => Process.GetProcessesByName(name).Length > 0))
                return true;
            if (ct.IsCancellationRequested)
                return false;
            Thread.Sleep(100);
        }
        return !ProcessNames.Any(name => Process.GetProcessesByName(name).Length > 0);
    }
}
