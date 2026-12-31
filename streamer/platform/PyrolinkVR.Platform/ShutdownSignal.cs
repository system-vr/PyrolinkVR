using System.Net.Sockets;
using System.Runtime.Versioning;

namespace PyrolinkVR.Platform;

/// <summary>
/// Asks a running streamer to shut down, from another process.
/// </summary>
/// <remarks>
/// <para>
/// The installer needs this. Upgrading replaces files the running streamer holds open, so
/// the old copy has to exit first. Killing it works, but a kill during a stream leaves the
/// headset client waiting for a reconnect that never arrives, and it skips the session's
/// own teardown. A named event lets the running instance stop the way the tray's Quit item
/// does.
/// </para>
/// <para>
/// A named <see cref="EventWaitHandle"/> is used rather than a socket or a pipe because it
/// needs no port, no protocol, and no listener thread beyond one blocking wait. It is
/// Windows-only: .NET has no named events on Unix, and the tray app that needs this is
/// Windows-only too. Elsewhere <see cref="Listen"/> returns null and the caller carries on
/// without a shutdown path, which is correct because there is nothing to signal.
/// </para>
/// <para>
/// The name is per-session, not global. Two users logged in at once each have their own
/// streamer, and one user's upgrade must not stop the other's.
/// </para>
/// </remarks>
public static class ShutdownSignal
{
    /// <summary>The event name the tray app listens on.</summary>
    public const string DefaultName = "PyrolinkVR.Quit";

    /// <summary>
    /// Starts listening for a shutdown request.
    /// </summary>
    /// <param name="onRequested">Invoked once, on a background thread, when asked to quit.</param>
    /// <param name="name">Event name; must match what <see cref="Request"/> uses.</param>
    /// <returns>
    /// A handle to dispose when the process is done, or null when the platform has no
    /// named events.
    /// </returns>
    public static IShutdownListener? Listen(Action onRequested, string name = DefaultName)
    {
        ArgumentNullException.ThrowIfNull(onRequested);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (OperatingSystem.IsWindows())
            return ListenWindows(onRequested, name);
        return ListenUnix(onRequested, name);
    }

    /// <summary>
    /// Asks the running streamer to quit.
    /// </summary>
    /// <param name="name">Event name; must match what <see cref="Listen"/> uses.</param>
    /// <returns>
    /// True when a listener was signalled, false when nothing was listening — which is the
    /// normal case when the streamer is not running.
    /// </returns>
    public static bool Request(string name = DefaultName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (OperatingSystem.IsWindows())
            return RequestWindows(name);
        return RequestUnix(name);
    }

    [SupportedOSPlatform("windows")]
    private static IShutdownListener? ListenWindows(Action onRequested, string name)
    {
        EventWaitHandle handle;
        try
        {
            // createdNew is ignored: a leftover event from a crashed instance is harmless,
            // because the wait below is the only thing that consumes it.
            handle = new EventWaitHandle(false, EventResetMode.AutoReset, name, out _);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                                      or PlatformNotSupportedException)
        {
            return null;
        }

        var listener = new Listener(handle, onRequested);
        listener.Start();
        return listener;
    }

    [SupportedOSPlatform("windows")]
    private static bool RequestWindows(string name)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out var handle))
                return false;
            using (handle)
            {
                handle.Set();
                return true;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException
                                      or PlatformNotSupportedException
                                      or WaitHandleCannotBeOpenedException)
        {
            return false;
        }
    }

    private sealed class Listener(EventWaitHandle handle, Action onRequested) : IShutdownListener
    {
        private readonly CancellationTokenSource _cts = new();
        private Thread? _thread;

        public void Start()
        {
            _thread = new Thread(WaitLoop)
            {
                IsBackground = true,
                Name = "PyrolinkVR shutdown listener",
            };
            _thread.Start();
        }

        private void WaitLoop()
        {
            try
            {
                var handles = new[] { handle, _cts.Token.WaitHandle };
                while (true)
                {
                    // WaitAny rather than WaitOne so disposal can end the thread instead of
                    // leaving it blocked on an event that will never be set.
                    var index = WaitHandle.WaitAny(handles);
                    if (index != 0)
                        return;
                    onRequested();
                    return;
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or AbandonedMutexException)
            {
                // Disposed underneath us during shutdown; nothing left to do.
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            // Not joined: the thread is a background thread and the process is exiting.
            // Joining here would block shutdown on a wait that has already been cancelled.
            handle.Dispose();
            _cts.Dispose();
        }
    }

    private static string UnixSocketPath(string name)
    {
        var safe = new char[name.Length];
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            safe[i] = char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_';
        }
        var path = Path.Combine(AppPaths.LockDirectory, $"pyrolinkvr-{new string(safe)}.quit.sock");
        // Linux AF_UNIX sun_path is capped at 107 bytes; hash into /tmp when the state directory is deep.
        if (System.Text.Encoding.UTF8.GetByteCount(path) >= 104)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path));
            path = $"/tmp/pvr-q-{Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant()}.sock";
        }
        return path;
    }

    private static IShutdownListener? ListenUnix(Action onRequested, string name)
    {
        var path = UnixSocketPath(name);
        Socket? server = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path)) File.Delete(path);
            server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            server.Bind(new UnixDomainSocketEndPoint(path));
            server.Listen(1);
            var listener = new UnixListener(server, path, onRequested);
            server = null;
            listener.Start();
            return listener;
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            server?.Dispose();
            return null;
        }
    }

    private static bool RequestUnix(string name)
    {
        var path = UnixSocketPath(name);
        if (!File.Exists(path)) return false;
        try
        {
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            client.Connect(new UnixDomainSocketEndPoint(path));
            return true;
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class UnixListener(Socket server, string socketPath, Action onRequested) : IShutdownListener
    {
        private volatile bool _disposed;
        private Thread? _thread;

        public void Start()
        {
            _thread = new Thread(AcceptLoop)
            {
                IsBackground = true,
                Name = "PyrolinkVR unix shutdown listener",
            };
            _thread.Start();
        }

        private void AcceptLoop()
        {
            try
            {
                using var accepted = server.Accept();
                if (!_disposed) onRequested();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { server.Dispose(); } catch { }
            try { if (File.Exists(socketPath)) File.Delete(socketPath); } catch { }
        }
    }
}

/// <summary>A running shutdown listener; dispose to stop listening.</summary>
public interface IShutdownListener : IDisposable
{
}
