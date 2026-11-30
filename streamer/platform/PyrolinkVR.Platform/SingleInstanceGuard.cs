using System.Diagnostics;
using System.Globalization;

namespace PyrolinkVR.Platform;

/// <summary>
/// Exclusive ownership of the streamer's listening ports, held for the lifetime of the
/// process that acquired it.
/// </summary>
public interface ISingleInstanceGuard : IDisposable
{
    /// <summary>True when this process owns the guard.</summary>
    bool IsAcquired { get; }

    /// <summary>
    /// The process that does own it, when this one does not. Null if it could not be read.
    /// </summary>
    int? OwnerProcessId { get; }

    /// <summary>The lock file, for diagnostics.</summary>
    string LockPath { get; }
}

/// <summary>
/// Detects that another streamer already owns the machine's discovery and handshake ports.
/// </summary>
/// <remarks>
/// <para>
/// This exists because the sockets cannot answer the question. <c>DiscoveryResponder</c>
/// sets <c>ReuseAddress</c> so a second bind succeeds silently and the two processes then
/// fight over the same broadcast traffic; the handshake socket does throw, but only after
/// discovery has already started, and it surfaces through a generic catch as
/// "Only one usage of each socket address", which tells a user nothing about the tray app
/// they forgot was running.
/// </para>
/// <para>
/// A lock file opened with <see cref="FileShare.None"/> is used rather than a named mutex
/// because it behaves the same on both platforms and needs no privileges. On Windows the
/// share mode is enforced by <c>CreateFile</c>; on Unix .NET maps it to a non-blocking
/// <c>flock</c>. Both are released by the kernel when the owning process exits, so a crash
/// cannot leave the guard stuck. The file is deliberately never deleted: on Unix a new
/// inode would mean a new lock, and two processes would both believe they own it.
/// </para>
/// <para>
/// The scope is the user, not the machine. Two users logged in at once can each acquire it,
/// and the second one then fails at the socket bind — which is the correct outcome, because
/// the ports really are machine-wide and only one streamer can serve them.
/// </para>
/// </remarks>
public static class SingleInstanceGuard
{
    /// <summary>The guard the streamer host takes.</summary>
    public const string DefaultName = "host";

    /// <summary>
    /// Takes the guard if it is free.
    /// </summary>
    /// <param name="name">Guard name; one lock file per name.</param>
    /// <returns>
    /// A guard whose <see cref="ISingleInstanceGuard.IsAcquired"/> says whether this process
    /// won. Never null, so the caller can report who does own it.
    /// </returns>
    public static ISingleInstanceGuard Acquire(string name = DefaultName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var dir = AppPaths.LockDirectory;
        var lockPath = Path.Combine(dir, $"pyrolinkvr-{name}.lock");
        var ownerPath = Path.Combine(dir, $"pyrolinkvr-{name}.pid");

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without a writable directory there is nothing to arbitrate with. Let the
            // process run and let the socket bind be the thing that fails, rather than
            // refusing to start over a log directory.
            return new Guard(lockPath, null, acquired: true);
        }

        FileStream? stream = null;
        try
        {
            stream = new FileStream(
                lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 1, FileOptions.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Guard(lockPath, ReadOwner(ownerPath), acquired: false);
        }

        WriteOwner(ownerPath, Environment.ProcessId);
        return new Guard(lockPath, Environment.ProcessId, acquired: true, stream);
    }

    private static int? ReadOwner(string ownerPath)
    {
        try
        {
            if (!File.Exists(ownerPath))
                return null;
            var text = File.ReadAllText(ownerPath).Trim();
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
                ? pid
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void WriteOwner(string ownerPath, int pid)
    {
        try
        {
            // Best effort: the pid is only used to make the refusal message specific, so a
            // failure here must not cost us the guard we already hold.
            File.WriteAllText(ownerPath, pid.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Describes the process holding the guard, for a message the user can act on.
    /// </summary>
    public static string DescribeOwner(ISingleInstanceGuard guard)
    {
        ArgumentNullException.ThrowIfNull(guard);
        if (guard.OwnerProcessId is not { } pid)
            return "another PyrolinkVR streamer is already running";

        try
        {
            using var process = Process.GetProcessById(pid);
            var name = process.ProcessName;
            return $"another PyrolinkVR streamer is already running (PID {pid}, {name})";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return $"another PyrolinkVR streamer is already running (PID {pid})";
        }
    }

    private sealed class Guard(string lockPath, int? ownerProcessId, bool acquired, FileStream? stream = null)
        : ISingleInstanceGuard
    {
        private int _disposed;

        public bool IsAcquired => acquired;

        public int? OwnerProcessId => ownerProcessId;

        public string LockPath => lockPath;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            stream?.Dispose();
        }
    }
}
