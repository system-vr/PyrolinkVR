using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace PyrolinkVR.Platform;

/// <summary>
/// Holds an OS-managed kernel lock while PyrolinkVR is actively hosting a VR session.
/// The SteamVR driver checks for this lock in Provider::Init() and aborts with
/// VRInitError_Init_HmdNotFound if it is not held, preventing phantom devices when
/// PyrolinkVR is not running (e.g., on clean boot or when using Steam Link).
/// </summary>
public sealed class DriverSessionLock : IDisposable
{
    public const string WindowsEventName = @"Local\PyrolinkVR.DriverActive";
    public const string LinuxLockFileName = "pyrolinkvr_driver_active.lock";

    private EventWaitHandle? _windowsEvent;
    private FileStream? _linuxLockStream;
    private bool _disposed;

    private DriverSessionLock(EventWaitHandle? windowsEvent, FileStream? linuxLockStream)
    {
        _windowsEvent = windowsEvent;
        _linuxLockStream = linuxLockStream;
    }

    public static string GetLinuxLockPath()
    {
        var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtimeDir) && Directory.Exists(runtimeDir))
        {
            return Path.Combine(runtimeDir, LinuxLockFileName);
        }
        return Path.Combine("/dev/shm", LinuxLockFileName);
    }

    public static DriverSessionLock Acquire()
    {
        if (OperatingSystem.IsWindows())
        {
            // ManualReset event signaled while active; kernel destroys it automatically
            // when all handles close (including on process crash).
            var ev = new EventWaitHandle(initialState: true, EventResetMode.ManualReset, WindowsEventName);
            ev.Set();
            return new DriverSessionLock(ev, null);
        }

        // Linux: open + flock(LOCK_EX | LOCK_NB). Kernel releases flock on process exit/crash.
        var path = GetLinuxLockPath();
        var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        _ = TryAcquireLinuxFlock(fs.SafeFileHandle.DangerousGetHandle().ToInt32());
        return new DriverSessionLock(null, fs);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_windowsEvent is not null)
        {
            try { _windowsEvent.Reset(); } catch { /* best effort */ }
            _windowsEvent.Dispose();
            _windowsEvent = null;
        }

        if (_linuxLockStream is not null)
        {
            try { ReleaseLinuxFlock(_linuxLockStream.SafeFileHandle.DangerousGetHandle().ToInt32()); } catch { }
            _linuxLockStream.Dispose();
            _linuxLockStream = null;
        }
    }

    private const int LOCK_EX = 2;
    private const int LOCK_NB = 4;
    private const int LOCK_UN = 8;

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(int fd, int operation);

    private static bool TryAcquireLinuxFlock(int fd) => flock(fd, LOCK_EX | LOCK_NB) == 0;
    private static void ReleaseLinuxFlock(int fd) => _ = flock(fd, LOCK_UN);
}
