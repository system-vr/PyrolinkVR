using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace PyrolinkVR.Platform;

/// <summary>
/// Captures a Wayland monitor stream through <c>org.freedesktop.portal.ScreenCast</c>
/// over D-Bus and reads frames directly from PipeWire via <c>libpipewire-0.3.so.0</c>.
/// </summary>
/// <remarks>
/// <para>
/// A persistent <c>restore_token</c> is cached under <see cref="AppPaths.StateDirectory"/>
/// so subsequent sessions resume without re-prompting the compositor dialog when the portal
/// grants persistent permission.
/// </para>
/// </remarks>
public sealed class PortalScreenCapture : IScreenCapture
{
    private const string PortalBus = "org.freedesktop.portal.Desktop";
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private const string ScreenCastIface = "org.freedesktop.portal.ScreenCast";
    private const string RequestIface = "org.freedesktop.portal.Request";
    private const string SessionIface = "org.freedesktop.portal.Session";

    private const uint PortalSourceMonitor = 1;
    private const uint PortalCursorEmbedded = 2;
    private const uint PortalPersistUntilRevoked = 2;

    private const uint PwVersionStreamEvents = 2;
    private const uint PwStreamFlagAutoconnect = 1;
    private const uint PwStreamFlagMapBuffers = 4;
    private const uint PwDirectionInput = 0;
    private const uint PwIdAny = 0xFFFFFFFFu;

    private const int SpaDataMemPtr = 1;
    private const int SpaDataMemFd = 2;
    private const int SpaDataDmaBuf = 3;
    private const uint SpaParamEnumFormat = 3;
    private const uint SpaParamFormat = 4;
    private const uint SpaParamBuffers = 5;
    private const uint SpaFormatVideoFormat = 131073;
    private const uint SpaFormatVideoModifier = 131074;
    private const uint SpaFormatVideoSize = 131075;
    private const uint SpaTypeLong = 5;
    private const uint SpaTypeRectangle = 10;
    private const uint SpaTypeId = 3;
    private const uint SpaTypeChoice = 19;
    private const ulong InvalidDrmModifier = 0x00FFFFFFFFFFFFFFUL;

    private const uint SpaVideoFormatRgbx = 7;
    private const uint SpaVideoFormatBgrx = 8;
    private const uint SpaVideoFormatRgba = 11;
    private const uint SpaVideoFormatBgra = 12;

    // Exact 120-byte SPA_TYPE_OBJECT_Format EnumFormat POD verified against libspa:
    // mediaType=video, mediaSubtype=raw, VIDEO_format=ChoiceEnum(BGRx, BGRx, BGRA, RGBx, RGBA).
    private static readonly uint[] EnumFormatPodWords =
    [
        0x00000070u, 0x0000000fu, 0x00040003u, 0x00000003u,
        0x00000001u, 0x00000000u, 0x00000004u, 0x00000003u,
        0x00000002u, 0x00000000u, 0x00000002u, 0x00000000u,
        0x00000004u, 0x00000003u, 0x00000001u, 0x00000000u,
        0x00020001u, 0x00000000u, 0x00000024u, 0x00000013u,
        0x00000003u, 0x00000000u, 0x00000004u, 0x00000003u,
        0x00000008u, 0x00000008u, 0x0000000cu, 0x00000007u,
        0x0000000bu, 0x00000000u,
    ];

    // Exact 56-byte SPA_TYPE_OBJECT_ParamBuffers POD:
    // ParamBuffers.dataType = ChoiceFlags((1 << MemPtr) | (1 << MemFd) | (1 << DmaBuf)).
    private static readonly uint[] ParamBuffersPodWords =
    [
        0x00000030u, 0x0000000fu, 0x00040004u, SpaParamBuffers,
        0x00000006u, 0x00000000u, 0x00000018u, 0x00000013u,
        0x00000004u, 0x00000000u, 0x00000004u, 0x00000004u,
        (1u << SpaDataMemPtr) | (1u << SpaDataMemFd) | (1u << SpaDataDmaBuf),
        (1u << SpaDataMemPtr) | (1u << SpaDataMemFd) | (1u << SpaDataDmaBuf),
    ];

    private readonly Connection _dbus;
    private readonly string _sessionPath;
    private readonly object _frameLock = new();
    private readonly AutoResetEvent _frameReady = new(false);

    private nint _loop;
    private nint _context;
    private nint _core;
    private nint _stream;
    private nint _hookMem;
    private nint _eventsMem;
    private GCHandle _selfHandle;

    private int _rawWidth;
    private int _rawHeight;
    private uint _videoFormat = SpaVideoFormatBgrx;
    private ulong _videoModifier = InvalidDrmModifier;
    private byte[]? _latestBgra;
    private byte[]? _emitClone;
    private int _latestDmaBufFd = -1;
    private uint _latestDmaBufOffset;
    private uint _latestDmaBufStride;
    private ulong _latestDmaBufModifier = InvalidDrmModifier;
    private bool _latestDmaBufIsRgb;
    private bool _hasFrame;
    private volatile bool _streamFailed;
    private string? _streamError;
    private bool _disposed;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public string? UnavailableReason { get; private set; }
    public double ReadbackMs { get; private set; }

    private PortalScreenCapture(Connection dbus, string sessionPath, int width, int height)
    {
        _dbus = dbus;
        _sessionPath = sessionPath;
        Width = width & ~1;
        Height = height & ~1;
    }

    /// <summary>
    /// Connects to <c>org.freedesktop.portal.ScreenCast</c> and starts receiving PipeWire
    /// video frames, or returns null with a diagnostic reason.
    /// </summary>
    public static PortalScreenCapture? TryCreate(out string? reason, int timeoutMs = 60000)
    {
        if (!OperatingSystem.IsLinux())
        {
            reason = "ScreenCast portal requires Linux";
            return null;
        }

        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
        {
            reason = "DBUS_SESSION_BUS_ADDRESS is not set";
            return null;
        }

        if (!NativeLibrary.TryLoad("libpipewire-0.3.so.0", out var pwLib) &&
            !NativeLibrary.TryLoad("libpipewire-0.3.so", out pwLib))
        {
            reason = "libpipewire-0.3.so.0 not found";
            return null;
        }

        if (!PwApi.TryEnsureLoaded(pwLib))
        {
            reason = "required PipeWire symbols missing in libpipewire-0.3.so.0";
            return null;
        }

        Connection? conn = null;
        string? sessionPath = null;
        SafeFileHandle? pipewireFd = null;
        PortalScreenCapture? capture = null;

        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            conn = new Connection(Address.Session!);
            conn.ConnectAsync().AsTask().WaitAsync(cts.Token).GetAwaiter().GetResult();

            var senderSegment = SanitizeSenderName(conn.UniqueName ?? "pyrolink");
            var tokenPath = Path.Combine(AppPaths.StateDirectory, "portal-screencast.token");
            var savedToken = TryReadRestoreToken(tokenPath);

            // 1. CreateSession
            var createReqToken = NewToken();
            var sessionToken = NewToken();
            var createReqPath = $"/org/freedesktop/portal/desktop/request/{senderSegment}/{createReqToken}";
            var createResult = CallPortalRequestAsync(conn, createReqPath, cts.Token, () =>
            {
                var w = conn.GetMessageWriter();
                w.WriteMethodCallHeader(
                    destination: PortalBus,
                    path: PortalPath,
                    @interface: ScreenCastIface,
                    member: "CreateSession",
                    signature: "a{sv}");
                w.WriteDictionary(new KeyValuePair<string, VariantValue>[]
                {
                    new("handle_token", VariantValue.String(createReqToken)),
                    new("session_handle_token", VariantValue.String(sessionToken)),
                });
                return w.CreateMessage();
            }).GetAwaiter().GetResult();

            if (createResult.Response != 0 || string.IsNullOrEmpty(createResult.SessionHandle))
            {
                reason = $"CreateSession rejected (code {createResult.Response})";
                conn.Dispose();
                return null;
            }
            sessionPath = createResult.SessionHandle;

            // 2. SelectSources
            var selectReqToken = NewToken();
            var selectReqPath = $"/org/freedesktop/portal/desktop/request/{senderSegment}/{selectReqToken}";
            var selectOpts = new List<KeyValuePair<string, VariantValue>>
            {
                new("handle_token", VariantValue.String(selectReqToken)),
                new("types", VariantValue.UInt32(PortalSourceMonitor)),
                new("multiple", VariantValue.Bool(false)),
                new("cursor_mode", VariantValue.UInt32(PortalCursorEmbedded)),
                new("persist_mode", VariantValue.UInt32(PortalPersistUntilRevoked)),
            };
            if (!string.IsNullOrEmpty(savedToken))
                selectOpts.Add(new("restore_token", VariantValue.String(savedToken)));

            var selectResult = CallPortalRequestAsync(conn, selectReqPath, cts.Token, () =>
            {
                var w = conn.GetMessageWriter();
                w.WriteMethodCallHeader(
                    destination: PortalBus,
                    path: PortalPath,
                    @interface: ScreenCastIface,
                    member: "SelectSources",
                    signature: "oa{sv}");
                w.WriteObjectPath(sessionPath);
                w.WriteDictionary(selectOpts);
                return w.CreateMessage();
            }).GetAwaiter().GetResult();

            if (selectResult.Response != 0)
            {
                if (selectResult.Response >= 2 && !string.IsNullOrEmpty(savedToken))
                    TryDeleteRestoreToken(tokenPath);
                ClosePortalSessionQuietly(conn, sessionPath);
                conn.Dispose();
                reason = $"SelectSources rejected (code {selectResult.Response})";
                return null;
            }

            // 3. Start (triggers prompt only if no restore_token was accepted)
            var startReqToken = NewToken();
            var startReqPath = $"/org/freedesktop/portal/desktop/request/{senderSegment}/{startReqToken}";
            var startResult = CallPortalRequestAsync(conn, startReqPath, cts.Token, () =>
            {
                var w = conn.GetMessageWriter();
                w.WriteMethodCallHeader(
                    destination: PortalBus,
                    path: PortalPath,
                    @interface: ScreenCastIface,
                    member: "Start",
                    signature: "osa{sv}");
                w.WriteObjectPath(sessionPath);
                w.WriteString(string.Empty);
                w.WriteDictionary(new KeyValuePair<string, VariantValue>[]
                {
                    new("handle_token", VariantValue.String(startReqToken)),
                });
                return w.CreateMessage();
            }).GetAwaiter().GetResult();

            if (startResult.Response != 0 || !startResult.NodeId.HasValue)
            {
                if (startResult.Response >= 2 && !string.IsNullOrEmpty(savedToken))
                    TryDeleteRestoreToken(tokenPath);
                ClosePortalSessionQuietly(conn, sessionPath);
                conn.Dispose();
                reason = startResult.Response == 1
                    ? "ScreenCast prompt cancelled by user"
                    : $"ScreenCast Start returned code {startResult.Response}";
                return null;
            }

            if (!string.IsNullOrEmpty(startResult.RestoreToken))
                TryWriteRestoreToken(tokenPath, startResult.RestoreToken);

            // 4. OpenPipeWireRemote
            var fdWriter = conn.GetMessageWriter();
            fdWriter.WriteMethodCallHeader(
                destination: PortalBus,
                path: PortalPath,
                @interface: ScreenCastIface,
                member: "OpenPipeWireRemote",
                signature: "oa{sv}");
            fdWriter.WriteObjectPath(sessionPath);
            fdWriter.WriteDictionary(Array.Empty<KeyValuePair<string, VariantValue>>());
            pipewireFd = conn.CallMethodAsync(
                fdWriter.CreateMessage(),
                static (Message m, object? _) => m.GetBodyReader().ReadHandle<SafeFileHandle>(),
                null).WaitAsync(cts.Token).GetAwaiter().GetResult();

            if (pipewireFd is null || pipewireFd.IsInvalid)
            {
                ClosePortalSessionQuietly(conn, sessionPath);
                conn.Dispose();
                reason = "OpenPipeWireRemote returned an invalid file descriptor";
                return null;
            }

            capture = new PortalScreenCapture(conn, sessionPath, 1920, 1080);
            if (!capture.StartPipeWireStream(pipewireFd, startResult.NodeId.Value, Math.Min(timeoutMs, 5000), out var pwError))
            {
                capture.Dispose();
                reason = pwError;
                return null;
            }

            var actualW = capture._rawWidth & ~1;
            var actualH = capture._rawHeight & ~1;
            if (actualW >= 2 && actualH >= 2)
            {
                // Update in place rather than allocating a second object: PipeWire's thread loop
                // already holds GCHandle(capture) as user_data for OnProcess/OnParamChanged.
                capture.Width = actualW;
                capture.Height = actualH;
            }
            Console.WriteLine(
                $"  portal      PipeWire {capture.Width}x{capture.Height} format={capture._videoFormat} mod=0x{capture._videoModifier:x}");

            reason = null;
            return capture;
        }
        catch (Exception ex)
        {
            if (capture is not null)
            {
                capture.Dispose();
            }
            else
            {
                pipewireFd?.Dispose();
                if (conn is not null)
                {
                    if (sessionPath is not null) ClosePortalSessionQuietly(conn, sessionPath);
                    conn.Dispose();
                }
            }
            reason = ex.Message;
            return null;
        }
    }

    private unsafe bool StartPipeWireStream(SafeFileHandle fdHandle, uint nodeId, int waitMs, out string? error)
    {
        PwApi.pw_init(0, 0);
        var loopName = Marshal.StringToCoTaskMemUTF8("pyrolinkvr-pw-video");
        try
        {
            _loop = PwApi.pw_thread_loop_new((byte*)loopName, 0);
        }
        finally
        {
            Marshal.FreeCoTaskMem(loopName);
        }
        if (_loop == 0)
        {
            fdHandle.Dispose();
            error = "pw_thread_loop_new failed";
            return false;
        }

        PwApi.pw_thread_loop_lock(_loop);
        var locked = true;
        try
        {
            var mainLoop = PwApi.pw_thread_loop_get_loop(_loop);
            _context = PwApi.pw_context_new(mainLoop, 0, 0);
            if (_context == 0)
            {
                error = "pw_context_new failed";
                return false;
            }

            // Duplicate FD before relinquishing ownership to pw_context_connect_fd.
            var rawFd = PwApi.dup((int)fdHandle.DangerousGetHandle());
            fdHandle.Dispose();
            if (rawFd < 0)
            {
                error = "dup() on PipeWire remote FD failed";
                return false;
            }

            _core = PwApi.pw_context_connect_fd(_context, rawFd, 0, 0);
            if (_core == 0)
            {
                PwApi.close(rawFd);
                error = "pw_context_connect_fd failed";
                return false;
            }

            var propsStr = Marshal.StringToCoTaskMemUTF8("media.type=Video media.category=Capture media.role=Screen");
            var streamName = Marshal.StringToCoTaskMemUTF8("PyrolinkVR Screen");
            try
            {
                var props = PwApi.pw_properties_new_string((byte*)propsStr);
                _stream = PwApi.pw_stream_new(_core, (byte*)streamName, props);
            }
            finally
            {
                Marshal.FreeCoTaskMem(propsStr);
                Marshal.FreeCoTaskMem(streamName);
            }
            if (_stream == 0)
            {
                error = "pw_stream_new failed";
                return false;
            }

            _selfHandle = GCHandle.Alloc(this);
            _hookMem = Marshal.AllocHGlobal(64);
            NativeMemory.Clear((void*)_hookMem, 64);

            _eventsMem = Marshal.AllocHGlobal(96);
            NativeMemory.Clear((void*)_eventsMem, 96);
            *(uint*)_eventsMem = PwVersionStreamEvents;
            *(nint*)(_eventsMem + 16) = (nint)(delegate* unmanaged[Cdecl]<nint, int, int, byte*, void>)&OnStateChanged;
            *(nint*)(_eventsMem + 40) = (nint)(delegate* unmanaged[Cdecl]<nint, uint, byte*, void>)&OnParamChanged;
            *(nint*)(_eventsMem + 64) = (nint)(delegate* unmanaged[Cdecl]<nint, void>)&OnProcess;

            PwApi.pw_stream_add_listener(_stream, _hookMem, _eventsMem, GCHandle.ToIntPtr(_selfHandle));

            fixed (uint* fmtWords = EnumFormatPodWords)
            fixed (uint* bufWords = ParamBuffersPodWords)
            {
                nint* initParams = stackalloc nint[2];
                initParams[0] = (nint)fmtWords;
                initParams[1] = (nint)bufWords;
                var rc = PwApi.pw_stream_connect(
                    _stream, PwDirectionInput, nodeId,
                    PwStreamFlagAutoconnect | PwStreamFlagMapBuffers,
                    initParams, 2);
                if (rc < 0)
                {
                    error = $"pw_stream_connect failed ({rc})";
                    return false;
                }
            }

            PwApi.pw_thread_loop_unlock(_loop);
            locked = false;

            if (PwApi.pw_thread_loop_start(_loop) != 0)
            {
                error = "pw_thread_loop_start failed";
                return false;
            }
        }
        finally
        {
            if (locked && _loop != 0)
                PwApi.pw_thread_loop_unlock(_loop);
        }

        // Wait briefly for the first negotiated frame so Width/Height reflect the real monitor.
        var deadline = Environment.TickCount64 + waitMs;
        while (!_streamFailed && Environment.TickCount64 < deadline)
        {
            if (_frameReady.WaitOne(100))
                break;
        }

        if (_streamFailed || _rawWidth < 2 || _rawHeight < 2 || !_hasFrame)
        {
            error = _streamFailed
                ? (_streamError ?? "PipeWire ScreenCast stream entered error state")
                : (_rawWidth >= 2 && _rawHeight >= 2
                    ? "PipeWire format negotiated but no video frames arrived"
                    : "timed out waiting for first PipeWire ScreenCast frame");
            return false;
        }

        error = null;
        return true;
    }

    public CapturedFrame? TryCapture(int timeoutMs)
    {
        if (_disposed || _streamFailed) return null;

        if (!_hasFrame && timeoutMs > 0)
            _frameReady.WaitOne(timeoutMs);

        var t0 = Stopwatch.GetTimestamp();
        int? dupDmaBufFd = null;
        uint dmaOffset = 0;
        uint dmaStride = 0;
        ulong dmaModifier = InvalidDrmModifier;
        bool dmaIsRgb = false;
        byte[]? cpuClone = null;

        lock (_frameLock)
        {
            if (!_hasFrame)
                return null;

            if (_latestDmaBufFd >= 0)
            {
                var duped = PwApi.dup(_latestDmaBufFd);
                if (duped >= 0)
                {
                    dupDmaBufFd = duped;
                    dmaOffset = _latestDmaBufOffset;
                    dmaStride = _latestDmaBufStride;
                    dmaModifier = _latestDmaBufModifier;
                    dmaIsRgb = _latestDmaBufIsRgb;
                }
            }

            if (_latestBgra is not null)
            {
                _emitClone ??= new byte[_latestBgra.Length];
                if (_emitClone.Length != _latestBgra.Length)
                    _emitClone = new byte[_latestBgra.Length];
                Buffer.BlockCopy(_latestBgra, 0, _emitClone, 0, _latestBgra.Length);
                cpuClone = _emitClone;
            }

            if (dupDmaBufFd is null && cpuClone is null)
                return null;
        }

        ReadbackMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        var ownedFd = dupDmaBufFd ?? -1;
        return new CapturedFrame(
            Width,
            Height,
            0,
            Stopwatch.GetTimestamp(),
            ownedFd >= 0 ? () => PwApi.close(ownedFd) : static () => { })
        {
            Codec = cpuClone,
            ExternalFd = dupDmaBufFd is int validFd
                ? new LinuxExternalFrameFd(validFd, IsDmaBuf: true, dmaModifier, dmaOffset, dmaStride, dmaIsRgb, SourceIsSrgb: false)
                : null,
        };
    }

    public unsafe void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_loop != 0)
        {
            try { PwApi.pw_thread_loop_stop(_loop); } catch { }
        }
        lock (_frameLock)
        {
            if (_latestDmaBufFd >= 0)
            {
                try { PwApi.close(_latestDmaBufFd); } catch { }
                _latestDmaBufFd = -1;
            }
        }
        if (_stream != 0)
        {
            try { PwApi.pw_stream_destroy(_stream); } catch { }
            _stream = 0;
        }
        if (_core != 0)
        {
            try { PwApi.pw_core_disconnect(_core); } catch { }
            _core = 0;
        }
        if (_context != 0)
        {
            try { PwApi.pw_context_destroy(_context); } catch { }
            _context = 0;
        }
        if (_loop != 0)
        {
            try { PwApi.pw_thread_loop_destroy(_loop); } catch { }
            _loop = 0;
        }
        if (_selfHandle.IsAllocated) _selfHandle.Free();
        if (_hookMem != 0) { Marshal.FreeHGlobal(_hookMem); _hookMem = 0; }
        if (_eventsMem != 0) { Marshal.FreeHGlobal(_eventsMem); _eventsMem = 0; }

        try { ClosePortalSessionQuietly(_dbus, _sessionPath); } catch { }
        try { _dbus.Dispose(); } catch { }
        _frameReady.Dispose();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnStateChanged(nint userData, int oldState, int newState, byte* errorMsg)
    {
        var handle = GCHandle.FromIntPtr(userData);
        if (handle.Target is not PortalScreenCapture self) return;
        // pw_stream_state.PW_STREAM_STATE_ERROR == -1
        if (newState < 0)
        {
            self._streamError = errorMsg is not null ? Marshal.PtrToStringUTF8((nint)errorMsg) : null;
            self._streamFailed = true;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnParamChanged(nint userData, uint id, byte* param)
    {
        if (id != SpaParamFormat || param is null) return;
        var handle = GCHandle.FromIntPtr(userData);
        if (handle.Target is not PortalScreenCapture self) return;

        // Walk spa_pod_object: [podSize(4), podType(4), objType(4), objId(4)] followed by props.
        var podSize = *(uint*)param;
        var totalBytes = (int)(8 + podSize);
        if (totalBytes < 16 || totalBytes > 4096) return;

        var offset = 16;
        while (offset + 16 <= totalBytes)
        {
            var propKey = *(uint*)(param + offset);
            var valSize = *(uint*)(param + offset + 8);
            var valType = *(uint*)(param + offset + 12);
            var valOff = offset + 16;

            if (propKey == SpaFormatVideoFormat && valType == SpaTypeId && valOff + 4 <= totalBytes)
            {
                self._videoFormat = *(uint*)(param + valOff);
            }
            else if (propKey == SpaFormatVideoFormat && valType == SpaTypeChoice && valOff + 16 <= totalBytes)
            {
                // Choice header: [type(4), flags(4), child_size(4), child_type(4), values...]
                if (*(uint*)(param + valOff + 12) == SpaTypeId)
                    self._videoFormat = *(uint*)(param + valOff + 16);
            }
            else if (propKey == SpaFormatVideoSize && valType == SpaTypeRectangle && valOff + 8 <= totalBytes)
            {
                self._rawWidth = *(int*)(param + valOff);
                self._rawHeight = *(int*)(param + valOff + 4);
            }
            else if (propKey == SpaFormatVideoSize && valType == SpaTypeChoice && valOff + 20 <= totalBytes)
            {
                if (*(uint*)(param + valOff + 12) == SpaTypeRectangle)
                {
                    self._rawWidth = *(int*)(param + valOff + 16);
                    self._rawHeight = *(int*)(param + valOff + 20);
                }
            }
            else if (propKey == SpaFormatVideoModifier && valType == SpaTypeLong && valOff + 8 <= totalBytes)
            {
                self._videoModifier = *(ulong*)(param + valOff);
            }
            else if (propKey == SpaFormatVideoModifier && valType == SpaTypeChoice && valOff + 20 <= totalBytes)
            {
                if (*(uint*)(param + valOff + 12) == SpaTypeLong)
                    self._videoModifier = *(ulong*)(param + valOff + 16);
            }

            var padded = (int)((16 + valSize + 7) & ~7u);
            if (padded <= 16) break;
            offset += padded;
        }

        // Complete PipeWire buffer negotiation so the producer/server allocates MemFd/DmaBuf frames.
        if (self._stream != 0 && PwApi.pw_stream_update_params != null)
        {
            fixed (uint* bufWords = ParamBuffersPodWords)
            {
                var bufPtr = (nint)bufWords;
                PwApi.pw_stream_update_params(self._stream, &bufPtr, 1);
            }
        }
    }

    internal static bool HasValidFrameBounds(int width, int height, int stride, uint chunkSize)
    {
        if (width < 2 || height < 2) return false;
        long dstStride = (long)width * 4L;
        if (stride < dstStride) return false;
        long requiredBytes = (long)(height - 1) * stride + dstStride;
        return requiredBytes > 0 && (long)chunkSize >= requiredBytes;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnProcess(nint userData)
    {
        var handle = GCHandle.FromIntPtr(userData);
        if (handle.Target is not PortalScreenCapture self || self._disposed) return;

        var pwBuf = PwApi.pw_stream_dequeue_buffer(self._stream);
        if (pwBuf == 0) return;

        try
        {
            var spaBuf = *(nint*)pwBuf;
            if (spaBuf == 0) return;
            var nDatas = *(uint*)(spaBuf + 4);
            var datas = *(byte**)(spaBuf + 16);
            if (nDatas == 0 || datas is null) return;

            var dataType = *(uint*)(datas + 0);
            var rawFd = (int)*(long*)(datas + 8);
            var dataPtr = *(byte**)(datas + 24);
            var chunkPtr = *(byte**)(datas + 32);
            if (chunkPtr is null) return;

            var chunkOffset = *(uint*)(chunkPtr + 0);
            var chunkSize = *(uint*)(chunkPtr + 4);
            var stride = *(int*)(chunkPtr + 8);
            var w = self._rawWidth & ~1;
            var h = self._rawHeight & ~1;
            if (w < 2 || h < 2 || chunkSize == 0) return;

            if (stride <= 0) stride = self._rawWidth * 4;
            var swapRb = self._videoFormat == SpaVideoFormatRgbx || self._videoFormat == SpaVideoFormatRgba;
            int dupedDmaBuf = -1;
            if (dataType == SpaDataDmaBuf && rawFd >= 0)
                dupedDmaBuf = PwApi.dup(rawFd);

            var canCopyMemFd = dataPtr is not null && HasValidFrameBounds(w, h, stride, chunkSize);
            if (!canCopyMemFd && dupedDmaBuf < 0)
                return;

            var neededBytes = w * h * 4;
            lock (self._frameLock)
            {
                if (dupedDmaBuf >= 0)
                {
                    if (self._latestDmaBufFd >= 0)
                        PwApi.close(self._latestDmaBufFd);
                    self._latestDmaBufFd = dupedDmaBuf;
                    self._latestDmaBufOffset = chunkOffset;
                    self._latestDmaBufStride = (uint)stride;
                    self._latestDmaBufModifier = self._videoModifier;
                    self._latestDmaBufIsRgb = swapRb;
                }
                else if (self._latestDmaBufFd >= 0)
                {
                    PwApi.close(self._latestDmaBufFd);
                    self._latestDmaBufFd = -1;
                }

                if (canCopyMemFd)
                {
                    var src = dataPtr + chunkOffset;
                    if (self._latestBgra is null || self._latestBgra.Length != neededBytes)
                        self._latestBgra = new byte[neededBytes];

                    var dstStride = w * 4;
                    fixed (byte* dst = self._latestBgra)
                    {
                        if (!swapRb && stride == dstStride)
                        {
                            Buffer.MemoryCopy(src, dst, neededBytes, neededBytes);
                        }
                        else
                        {
                            for (var y = 0; y < h; y++)
                            {
                                var sRow = src + (long)y * stride;
                                var dRow = dst + (long)y * dstStride;
                                if (!swapRb)
                                {
                                    Buffer.MemoryCopy(sRow, dRow, dstStride, dstStride);
                                }
                                else
                                {
                                    for (var x = 0; x < dstStride; x += 4)
                                    {
                                        dRow[x] = sRow[x + 2];
                                        dRow[x + 1] = sRow[x + 1];
                                        dRow[x + 2] = sRow[x];
                                        dRow[x + 3] = sRow[x + 3];
                                    }
                                }
                            }
                        }
                    }
                }
                self._hasFrame = true;
            }
            self._frameReady.Set();
        }
        finally
        {
            PwApi.pw_stream_queue_buffer(self._stream, pwBuf);
        }
    }

    private sealed record PortalRequestResult(
        uint Response,
        string? SessionHandle,
        uint? NodeId,
        string? RestoreToken);

    private static async Task<PortalRequestResult> CallPortalRequestAsync(
        Connection conn,
        string requestPath,
        CancellationToken ct,
        Func<MessageBuffer> buildMessage)
    {
        var tcs = new TaskCompletionSource<PortalRequestResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rule = new MatchRule
        {
            Type = MessageType.Signal,
            Sender = PortalBus,
            Path = requestPath,
            Interface = RequestIface,
            Member = "Response",
        };

        using var sub = await conn.AddMatchAsync<PortalRequestResult>(
            rule,
            static (Message msg, object? _) =>
            {
                var r = msg.GetBodyReader();
                var code = r.ReadUInt32();
                var results = r.ReadDictionaryOfStringToVariantValue();
                string? sess = results.TryGetValue("session_handle", out var sv) ? sv.GetString() : null;
                string? restore = results.TryGetValue("restore_token", out var rv) ? rv.GetString() : null;
                uint? nodeId = null;
                if (results.TryGetValue("streams", out var streamsV) && streamsV.Count > 0)
                {
                    var streamItem = streamsV.GetItem(0);
                    if (streamItem.Count > 0)
                        nodeId = streamItem.GetItem(0).GetUInt32();
                }
                return new PortalRequestResult(code, sess, nodeId, restore);
            },
            (Exception? ex, PortalRequestResult res, object? _, object? _) =>
            {
                if (ex is not null) tcs.TrySetException(ex);
                else tcs.TrySetResult(res);
            },
            ObserverFlags.None).AsTask().ConfigureAwait(false);

        await conn.CallMethodAsync(buildMessage()).WaitAsync(ct).ConfigureAwait(false);
        return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private static void ClosePortalSessionQuietly(Connection conn, string sessionPath)
    {
        try
        {
            var w = conn.GetMessageWriter();
            w.WriteMethodCallHeader(
                destination: PortalBus,
                path: sessionPath,
                @interface: SessionIface,
                member: "Close");
            conn.CallMethodAsync(w.CreateMessage()).Wait(500);
        }
        catch { }
    }

    private static string SanitizeSenderName(string uniqueName) =>
        uniqueName.TrimStart(':').Replace('.', '_');

    private static string NewToken() => "pyrolink_" + Guid.NewGuid().ToString("N")[..12];

    private static string? TryReadRestoreToken(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            return text.Length > 0 ? text : null;
        }
        catch { return null; }
    }

    private static void TryWriteRestoreToken(string path, string token)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, token);
        }
        catch { }
    }

    private static void TryDeleteRestoreToken(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static unsafe class PwApi
    {
        private static bool _loaded;

        internal static delegate* unmanaged[Cdecl]<int, nint, void> pw_init;
        internal static delegate* unmanaged[Cdecl]<byte*, nint, nint> pw_thread_loop_new;
        internal static delegate* unmanaged[Cdecl]<nint, int> pw_thread_loop_start;
        internal static delegate* unmanaged[Cdecl]<nint, void> pw_thread_loop_stop;
        internal static delegate* unmanaged[Cdecl]<nint, void> pw_thread_loop_destroy;
        internal static delegate* unmanaged[Cdecl]<nint, void> pw_thread_loop_lock;
        internal static delegate* unmanaged[Cdecl]<nint, void> pw_thread_loop_unlock;
        internal static delegate* unmanaged[Cdecl]<nint, nint> pw_thread_loop_get_loop;
        internal static delegate* unmanaged[Cdecl]<nint, nint, nuint, nint> pw_context_new;
        internal static delegate* unmanaged[Cdecl]<nint, void> pw_context_destroy;
        internal static delegate* unmanaged[Cdecl]<nint, int, nint, nuint, nint> pw_context_connect_fd;
        internal static delegate* unmanaged[Cdecl]<nint, int> pw_core_disconnect;
        internal static delegate* unmanaged[Cdecl]<byte*, nint> pw_properties_new_string;
        internal static delegate* unmanaged[Cdecl]<nint, byte*, nint, nint> pw_stream_new;
        internal static delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void> pw_stream_add_listener;
        internal static delegate* unmanaged[Cdecl]<nint, uint, uint, uint, nint*, uint, int> pw_stream_connect;
        internal static delegate* unmanaged[Cdecl]<nint, nint*, uint, int> pw_stream_update_params;
        internal static delegate* unmanaged[Cdecl]<nint, void> pw_stream_destroy;
        internal static delegate* unmanaged[Cdecl]<nint, nint> pw_stream_dequeue_buffer;
        internal static delegate* unmanaged[Cdecl]<nint, nint, int> pw_stream_queue_buffer;

        [DllImport("libc", EntryPoint = "dup")]
        internal static extern int dup(int oldfd);

        [DllImport("libc", EntryPoint = "close")]
        internal static extern int close(int fd);

        internal static bool TryEnsureLoaded(nint lib)
        {
            if (_loaded) return true;
            if (!TryExport(lib, "pw_init", out var f0) ||
                !TryExport(lib, "pw_thread_loop_new", out var f1) ||
                !TryExport(lib, "pw_thread_loop_start", out var f2) ||
                !TryExport(lib, "pw_thread_loop_stop", out var f3) ||
                !TryExport(lib, "pw_thread_loop_destroy", out var f4) ||
                !TryExport(lib, "pw_thread_loop_lock", out var f5) ||
                !TryExport(lib, "pw_thread_loop_unlock", out var f6) ||
                !TryExport(lib, "pw_thread_loop_get_loop", out var f7) ||
                !TryExport(lib, "pw_context_new", out var f8) ||
                !TryExport(lib, "pw_context_destroy", out var f9) ||
                !TryExport(lib, "pw_context_connect_fd", out var f10) ||
                !TryExport(lib, "pw_core_disconnect", out var f11) ||
                !TryExport(lib, "pw_properties_new_string", out var f12) ||
                !TryExport(lib, "pw_stream_new", out var f13) ||
                !TryExport(lib, "pw_stream_add_listener", out var f14) ||
                !TryExport(lib, "pw_stream_connect", out var f15) ||
                !TryExport(lib, "pw_stream_update_params", out var f19) ||
                !TryExport(lib, "pw_stream_destroy", out var f16) ||
                !TryExport(lib, "pw_stream_dequeue_buffer", out var f17) ||
                !TryExport(lib, "pw_stream_queue_buffer", out var f18))
                return false;

            pw_init = (delegate* unmanaged[Cdecl]<int, nint, void>)f0;
            pw_thread_loop_new = (delegate* unmanaged[Cdecl]<byte*, nint, nint>)f1;
            pw_thread_loop_start = (delegate* unmanaged[Cdecl]<nint, int>)f2;
            pw_thread_loop_stop = (delegate* unmanaged[Cdecl]<nint, void>)f3;
            pw_thread_loop_destroy = (delegate* unmanaged[Cdecl]<nint, void>)f4;
            pw_thread_loop_lock = (delegate* unmanaged[Cdecl]<nint, void>)f5;
            pw_thread_loop_unlock = (delegate* unmanaged[Cdecl]<nint, void>)f6;
            pw_thread_loop_get_loop = (delegate* unmanaged[Cdecl]<nint, nint>)f7;
            pw_context_new = (delegate* unmanaged[Cdecl]<nint, nint, nuint, nint>)f8;
            pw_context_destroy = (delegate* unmanaged[Cdecl]<nint, void>)f9;
            pw_context_connect_fd = (delegate* unmanaged[Cdecl]<nint, int, nint, nuint, nint>)f10;
            pw_core_disconnect = (delegate* unmanaged[Cdecl]<nint, int>)f11;
            pw_properties_new_string = (delegate* unmanaged[Cdecl]<byte*, nint>)f12;
            pw_stream_new = (delegate* unmanaged[Cdecl]<nint, byte*, nint, nint>)f13;
            pw_stream_add_listener = (delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)f14;
            pw_stream_connect = (delegate* unmanaged[Cdecl]<nint, uint, uint, uint, nint*, uint, int>)f15;
            pw_stream_update_params = (delegate* unmanaged[Cdecl]<nint, nint*, uint, int>)f19;
            pw_stream_destroy = (delegate* unmanaged[Cdecl]<nint, void>)f16;
            pw_stream_dequeue_buffer = (delegate* unmanaged[Cdecl]<nint, nint>)f17;
            pw_stream_queue_buffer = (delegate* unmanaged[Cdecl]<nint, nint, int>)f18;
            _loaded = true;
            return true;
        }

        private static bool TryExport(nint lib, string name, out nint addr) =>
            NativeLibrary.TryGetExport(lib, name, out addr);
    }
}
