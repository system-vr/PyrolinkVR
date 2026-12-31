using System.IO.MemoryMappedFiles;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

/// <summary>
/// Cross-platform shared memory, wake signals, and Linux SCM_RIGHTS FD helpers used by the
/// SteamVR driver and OpenXR channels.
/// </summary>
public static partial class VrSharedMemory
{
    internal static string CanonicalName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Shared memory name must not be empty.", nameof(name));

        var s = name.AsSpan();
        if (s.StartsWith("Local\\", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("Global\\", StringComparison.OrdinalIgnoreCase))
        {
            var sep = s.IndexOf('\\');
            if (sep >= 0) s = s[(sep + 1)..];
        }

        return s.ToString().Replace('\\', '.').Replace('/', '.');
    }

    internal static string LinuxShmPath(string name) =>
        Path.Combine("/dev/shm", CanonicalName(name));

    /// <summary>
    /// Opens an existing named shared memory channel for reading or read/write access.
    /// </summary>
    public static bool TryOpenExisting(
        string name,
        long? size,
        bool writable,
        out MemoryMappedFile? mapping,
        out MemoryMappedViewAccessor? view,
        out string? error)
    {
        mapping = null;
        view = null;
        error = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                mapping = MemoryMappedFile.OpenExisting(
                    name,
                    writable ? MemoryMappedFileRights.ReadWrite : MemoryMappedFileRights.Read);
                view = mapping.CreateViewAccessor(
                    0,
                    size ?? 0,
                    writable ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read);
                return true;
            }

            var path = LinuxShmPath(name);
            var fs = new FileStream(
                path,
                FileMode.Open,
                writable ? FileAccess.ReadWrite : FileAccess.Read,
                FileShare.ReadWrite);
            long viewSize;
            try
            {
                var fileLength = fs.Length;
                if (fileLength <= 0 || (size.HasValue && fileLength < size.Value))
                {
                    fs.Dispose();
                    return false;
                }

                viewSize = size ?? fileLength;
                mapping = MemoryMappedFile.CreateFromFile(
                    fs,
                    mapName: null,
                    fileLength,
                    writable ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read,
                    HandleInheritability.None,
                    leaveOpen: false);
            }
            catch
            {
                fs.Dispose();
                throw;
            }
            view = mapping.CreateViewAccessor(
                0,
                viewSize,
                writable ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read);
            return true;
        }
        catch (FileNotFoundException)
        {
            view?.Dispose();
            mapping?.Dispose();
            view = null;
            mapping = null;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            error = "access to the VR shared-memory channel was denied";
            view?.Dispose();
            mapping?.Dispose();
            view = null;
            mapping = null;
            return false;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            error = ex.Message;
            view?.Dispose();
            mapping?.Dispose();
            view = null;
            mapping = null;
            return false;
        }
    }

    /// <summary>
    /// Creates or opens a read/write named shared memory channel with the specified size.
    /// </summary>
    public static void CreateOrOpen(
        string name,
        long size,
        out MemoryMappedFile mapping,
        out MemoryMappedViewAccessor view)
    {
        if (OperatingSystem.IsWindows())
        {
            mapping = MemoryMappedFile.CreateOrOpen(name, size);
            try
            {
                view = mapping.CreateViewAccessor(0, size, MemoryMappedFileAccess.ReadWrite);
                return;
            }
            catch
            {
                mapping.Dispose();
                throw;
            }
        }

        var path = LinuxShmPath(name);
        var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        try
        {
            if (fs.Length < size)
                fs.SetLength(size);

            mapping = MemoryMappedFile.CreateFromFile(
                fs,
                mapName: null,
                size,
                MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None,
                leaveOpen: false);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
        try
        {
            view = mapping.CreateViewAccessor(0, size, MemoryMappedFileAccess.ReadWrite);
        }
        catch
        {
            mapping.Dispose();
            throw;
        }
    }

    /// <summary>Best-effort removal of a Linux POSIX shared memory object created in tests.</summary>
    public static void TryDelete(string name)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var path = LinuxShmPath(name);
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }

    public static string LinuxVrTargetSocketPath()
    {
        var uid = OperatingSystem.IsLinux() ? LinuxNative.geteuid() : 0u;
        var shmSock = $"/dev/shm/pyrolinkvr-vr-targets-{uid}.sock";
        if (File.Exists(shmSock))
            return shmSock;

        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtime))
        {
            var xdgSock = Path.Combine(runtime, "pyrolinkvr-vr-targets.sock");
            if (File.Exists(xdgSock))
                return xdgSock;
        }
        return $"/tmp/pyrolinkvr-vr-targets-{uid}.sock";
    }

    internal static unsafe LinuxVrTargetChannel? TryConnectLinuxVrTargets()
    {
        if (!OperatingSystem.IsLinux()) return null;

        var sockPath = LinuxVrTargetSocketPath();
        if (!File.Exists(sockPath)) return null;

        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.ReceiveTimeout = 200;
            socket.Connect(new UnixDomainSocketEndPoint(sockPath));

            var fd = (int)socket.Handle;
            var payload = new byte[24];
            var fds = stackalloc int[8];
            var fdCount = 0;

            fixed (byte* pPayload = payload)
            {
                var iov = new LinuxNative.IoVec
                {
                    Base = (nint)pPayload,
                    Len = (nuint)payload.Length,
                };
                var ctrlBuf = stackalloc byte[64];
                var msg = new LinuxNative.MsgHdr
                {
                    MsgIov = (nint)(&iov),
                    MsgIovLen = 1,
                    MsgControl = (nint)ctrlBuf,
                    MsgControlLen = 64,
                };

                nint n;
                do
                {
                    n = LinuxNative.recvmsg(fd, &msg, 0);
                } while (n < 0 && Marshal.GetLastPInvokeError() == LinuxNative.Eintr);

                // Parse cmsghdr chain for SCM_RIGHTS immediately whenever recvmsg succeeded so any
                // kernel-installed FDs are always closed even if payload length or magic is invalid.
                if (n >= 0)
                {
                    var offset = 0;
                    var ctrlLen = (int)msg.MsgControlLen;
                    while (offset + 16 <= ctrlLen)
                    {
                        var cmsgLen = (int)*(nuint*)(ctrlBuf + offset);
                        var level = *(int*)(ctrlBuf + offset + 8);
                        var type = *(int*)(ctrlBuf + offset + 12);
                        if (cmsgLen < 16 || offset + cmsgLen > ctrlLen)
                            break;

                        if (level == LinuxNative.SolSocket && type == LinuxNative.ScmRights)
                        {
                            var dataBytes = cmsgLen - 16;
                            var count = dataBytes / 4;
                            for (var i = 0; i < count; i++)
                            {
                                var rfd = *(int*)(ctrlBuf + offset + 16 + i * 4);
                                if (fdCount < 8)
                                    fds[fdCount++] = rfd;
                                else if (rfd >= 0)
                                    LinuxNative.close(rfd);
                            }
                        }

                        var aligned = (cmsgLen + 7) & ~7;
                        if (aligned <= 0) break;
                        offset += aligned;
                    }
                }

                // Header layout: magic('PLVT' = 0x54564C50), width, height, stride, format, targetCount(optional).
                if (n < 20 || MemoryMarshal.Read<uint>(payload.AsSpan(0, 4)) != 0x54564C50u || fdCount < 3)
                {
                    for (var i = 0; i < fdCount; i++)
                    {
                        if (fds[i] >= 0) LinuxNative.close(fds[i]);
                    }
                    socket.Dispose();
                    return null;
                }

                var width = MemoryMarshal.Read<uint>(payload.AsSpan(4, 4));
                var height = MemoryMarshal.Read<uint>(payload.AsSpan(8, 4));
                var stride = MemoryMarshal.Read<uint>(payload.AsSpan(12, 4));
                var format = MemoryMarshal.Read<uint>(payload.AsSpan(16, 4));

                var targets = new int[3];
                targets[0] = fds[0];
                targets[1] = fds[1];
                targets[2] = fds[2];
                var semFd = fdCount >= 4 ? fds[3] : -1;
                for (var i = 4; i < fdCount; i++)
                {
                    if (fds[i] >= 0) LinuxNative.close(fds[i]);
                }

                return new LinuxVrTargetChannel(socket, targets, semFd, width, height, stride, format);
            }
        }
        catch
        {
            socket?.Dispose();
            return null;
        }
    }

    internal sealed class LinuxVrTargetChannel : IDisposable
    {
        private Socket? _socket;
        private readonly int[] _targetFds;
        private int _semFd;
        private bool _disposed;

        internal LinuxVrTargetChannel(
            Socket socket,
            int[] targetFds,
            int semFd,
            uint width,
            uint height,
            uint stride,
            uint vkFormat)
        {
            _socket = socket;
            _targetFds = targetFds;
            _semFd = semFd;
            Width = width;
            Height = height;
            Stride = stride;
            VkFormat = vkFormat;
        }

        public uint Width { get; }
        public uint Height { get; }
        public uint Stride { get; }
        public uint VkFormat { get; }
        public int SemaphoreFd => _semFd;

        public int GetTargetFd(int slot) =>
            (uint)slot < (uint)_targetFds.Length ? _targetFds[slot] : -1;

        public bool SendZeroCopyAck(bool enabled)
        {
            if (_disposed || _socket is null) return false;
            try
            {
                Span<byte> ack = stackalloc byte[1];
                ack[0] = enabled ? (byte)1 : (byte)0;
                return _socket.Send(ack) == 1;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _socket?.Dispose(); } catch { }
            _socket = null;
            for (var i = 0; i < _targetFds.Length; i++)
            {
                if (_targetFds[i] >= 0)
                {
                    LinuxNative.close(_targetFds[i]);
                    _targetFds[i] = -1;
                }
            }
            if (_semFd >= 0)
            {
                LinuxNative.close(_semFd);
                _semFd = -1;
            }
        }
    }

    internal sealed class VrWakeSignal : IDisposable
    {
        private EventWaitHandle? _winEvent;
        private nint _posixSem;
        private bool _disposed;

        private VrWakeSignal(EventWaitHandle winEvent) => _winEvent = winEvent;
        private VrWakeSignal(nint posixSem) => _posixSem = posixSem;

        public static VrWakeSignal? TryOpen(string name)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                    return new VrWakeSignal(new EventWaitHandle(false, EventResetMode.AutoReset, name));

                if (OperatingSystem.IsLinux())
                {
                    var semName = "/" + CanonicalName(name);
                    var sem = LinuxNative.sem_open(semName, LinuxNative.OCreat, 0x180 /* 0600 */, 0);
                    if (sem == 0 || sem == new nint(-1))
                        return null;
                    return new VrWakeSignal(sem);
                }
            }
            catch
            {
            }
            return null;
        }

        public void Set()
        {
            if (_disposed) return;
            if (_winEvent is not null)
            {
                try { _winEvent.Set(); } catch (ObjectDisposedException) { }
                return;
            }
            if (_posixSem != 0)
            {
                if (LinuxNative.sem_getvalue(_posixSem, out var val) == 0 && val == 0)
                    _ = LinuxNative.sem_post(_posixSem);
            }
        }

        public unsafe bool WaitOne(int timeoutMs)
        {
            if (_disposed) return false;
            if (_winEvent is not null)
                return _winEvent.WaitOne(timeoutMs);

            if (_posixSem == 0)
                return false;

            if (timeoutMs <= 0)
                return LinuxNative.sem_trywait(_posixSem) == 0;

            LinuxNative.Timespec ts;
            if (LinuxNative.clock_gettime(LinuxNative.ClockRealtime, &ts) != 0)
                return false;

            ts.TvSec += timeoutMs / 1000;
            ts.TvNsec += (timeoutMs % 1000) * 1_000_000L;
            if (ts.TvNsec >= 1_000_000_000L)
            {
                ts.TvSec += 1;
                ts.TvNsec -= 1_000_000_000L;
            }

            while (LinuxNative.sem_timedwait(_posixSem, &ts) != 0)
            {
                if (Marshal.GetLastPInvokeError() != LinuxNative.Eintr)
                    return false;
            }
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _winEvent?.Dispose();
            _winEvent = null;
            if (_posixSem != 0)
            {
                LinuxNative.sem_close(_posixSem);
                _posixSem = 0;
            }
        }
    }

    private static unsafe partial class LinuxNative
    {
        internal const int OCreat = 64;
        internal const int ClockRealtime = 0;
        internal const int Eintr = 4;
        internal const int SolSocket = 1;
        internal const int ScmRights = 1;

        [StructLayout(LayoutKind.Sequential)]
        internal struct Timespec
        {
            public long TvSec;
            public long TvNsec;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct IoVec
        {
            public nint Base;
            public nuint Len;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MsgHdr
        {
            public nint MsgName;
            public uint MsgNameLen;
            public uint _pad0;
            public nint MsgIov;
            public nuint MsgIovLen;
            public nint MsgControl;
            public nuint MsgControlLen;
            public int MsgFlags;
            public int _pad1;
        }

        [DllImport("libc", EntryPoint = "geteuid")]
        internal static extern uint geteuid();

        [DllImport("libc", EntryPoint = "close")]
        internal static extern int close(int fd);

        [DllImport("libc", EntryPoint = "recvmsg", SetLastError = true)]
        internal static extern nint recvmsg(int sockfd, MsgHdr* msg, int flags);

        [DllImport("libc", EntryPoint = "sem_open", CharSet = CharSet.Ansi, SetLastError = true)]
        internal static extern nint sem_open(string name, int oflag, uint mode, uint value);

        [DllImport("libc", EntryPoint = "sem_post")]
        internal static extern int sem_post(nint sem);

        [DllImport("libc", EntryPoint = "sem_trywait")]
        internal static extern int sem_trywait(nint sem);

        [DllImport("libc", EntryPoint = "sem_timedwait", SetLastError = true)]
        internal static extern int sem_timedwait(nint sem, Timespec* absTimeout);

        [DllImport("libc", EntryPoint = "sem_getvalue")]
        internal static extern int sem_getvalue(nint sem, out int sval);

        [DllImport("libc", EntryPoint = "sem_close")]
        internal static extern int sem_close(nint sem);

        [DllImport("libc", EntryPoint = "clock_gettime")]
        internal static extern int clock_gettime(int clkId, Timespec* tp);
    }
}
