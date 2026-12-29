namespace PyrolinkVR.Platform;

/// <summary>
/// The per-user directories the streamer writes to.
/// </summary>
/// <remarks>
/// <para>
/// These used to be spelled out at each call site as
/// <c>LocalApplicationData/PyrolinkVR</c>. That is correct for a desktop app but wrong for
/// anything that runs under a different identity: a LocalSystem service resolves
/// <see cref="Environment.SpecialFolder.LocalApplicationData"/> to
/// <c>%SystemRoot%\System32\config\systemprofile\AppData\Local</c>, so a service and the
/// tray app would read different pairing keys and different headset profiles and look like
/// two unrelated installations.
/// </para>
/// <para>
/// <see cref="OverrideRoot"/> lets a host that knows better (a service, a test, a portable
/// build) point every path at one directory before anything else runs.
/// </para>
/// </remarks>
public static class AppPaths
{
    private const string FolderName = "PyrolinkVR";

    private static string? _overrideRoot;

    /// <summary>
    /// Redirects every path below to <paramref name="root"/>. Set once, before first use.
    /// </summary>
    /// <remarks>
    /// Null restores the default. Intended for a service that must share the interactive
    /// user's state, and for tests that must not touch the real profile.
    /// </remarks>
    public static void OverrideRoot(string? root)
    {
        if (root is not null && !Path.IsPathRooted(root))
            throw new ArgumentException("the state root must be an absolute path", nameof(root));
        _overrideRoot = root;
    }

    /// <summary>Where pairing keys, profiles and logs live.</summary>
    public static string StateDirectory => _overrideRoot ?? DefaultStateDirectory();

    /// <summary>Where <see cref="ConsoleLog"/> writes.</summary>
    public static string LogDirectory => Path.Combine(StateDirectory, "logs");

    /// <summary>Where verified update installers and downloaded headset APKs are cached.</summary>
    public static string UpdatesDirectory => Path.Combine(StateDirectory, "updates");

    /// <summary>
    /// Where <see cref="SessionLogCollector"/> writes one folder per streaming session.
    /// </summary>
    /// <remarks>
    /// Kept under <see cref="LogDirectory"/> so "open log folder" still lands somewhere
    /// recognisable, but in its own subtree: the per-session bundles are the thing a user
    /// is asked to attach to a bug report, and mixing them with the live
    /// <c>streamer.log</c> would make the folder impossible to navigate.
    /// </remarks>
    public static string SessionsDirectory => Path.Combine(LogDirectory, "sessions");

    /// <summary>
    /// Where the single-instance lock file lives.
    /// </summary>
    /// <remarks>
    /// On Linux this prefers <c>$XDG_RUNTIME_DIR</c>, which is a per-user tmpfs that the
    /// session manager cleans up on logout, so a stale lock cannot outlive the session that
    /// created it. It falls back to the state directory when the variable is unset, which
    /// happens under a bare <c>ssh</c> login or a systemd unit without a session.
    /// </remarks>
    public static string LockDirectory
    {
        get
        {
            if (_overrideRoot is not null)
                return _overrideRoot;
            if (!OperatingSystem.IsWindows())
            {
                var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
                if (!string.IsNullOrEmpty(runtime) && Directory.Exists(runtime))
                    return runtime;
            }
            return StateDirectory;
        }
    }

    private static string DefaultStateDirectory()
    {
        // LocalApplicationData is empty on a stripped-down Linux container; falling back to
        // the home directory keeps the streamer usable there instead of writing to "/PyrolinkVR".
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local))
            local = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(local))
            local = Path.GetTempPath();
        return Path.Combine(local, FolderName);
    }
}
