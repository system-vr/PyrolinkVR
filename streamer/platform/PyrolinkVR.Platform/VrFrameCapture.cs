using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PyrolinkVR.Platform;

/// <summary>
/// Receives stereo frames from the PyrolinkVR SteamVR driver instead of capturing the desktop.
/// </summary>
/// <remarks>
/// <para>
/// This is what makes the stream VR rather than a mirror. The driver advertises a virtual HMD
/// with no real display, so SteamVR's compositor renders the game's two eyes into textures the
/// driver owns, composites them side-by-side, and publishes the result through a shared-memory
/// slot. Everything downstream — encode, packetise, authenticate, send — is the same tested
/// path the desktop capture uses, because this implements <see cref="IScreenCapture"/>.
/// </para>
/// <para>
/// The slot is a <em>seqlock</em>, not a mutex: the writer makes the sequence odd before
/// touching pixels and even afterwards. A reader that sees an odd sequence, or an even one that
/// changed across its copy, was racing a write and retries. A cross-process mutex would let a
/// crashed or suspended compositor block the streamer indefinitely.
/// </para>
/// <para>
/// Latest-wins: a VR frame is worthless once a newer one exists, so nothing is queued. The
/// caller sees a frame only when <c>frame_index</c> has advanced.
/// </para>
/// </remarks>
public sealed class VrFrameCapture : IScreenCapture, IVrFrameTelemetry
{
    /// <summary>Must match <c>kFrameChannelMagic</c> in streamer/vrbridge/frame_channel.h.</summary>
    private const uint Magic = 0x4B564C50;  // 'PLVK'
    private const uint Version1 = 1;
    private const uint Version2 = 2;
    private const int HeaderSizeV1 = 64;
    private const int HeaderSizeV2 = 128;

    // Named object; Local\ keeps it per-session so two users on one machine do not collide.
    private const string ChannelName = @"Local\PyrolinkVR.Frame";
    private const string ReadyEventName = @"Local\PyrolinkVR.FrameReady";
    private const uint ZeroCopyFlag = 0x80000000u;
    private const uint FenceSyncFlag = 0x40000000u;
    private const uint GameGpuValidFlag = 0x20000000u;
    private const uint DuplicateFlag = 0x10000000u;
    private const uint FullRatePresentsFlag = 0x08000000u;
    private const int GameGpuShift = 8;

    public const string FenceHandleName = VrZeroCopy.FenceHandleName;

    public static readonly string[] TargetHandleNames = VrZeroCopy.TargetHandleNames;

    /// <summary>
    /// Name of the channel to open. Production always uses <see cref="ChannelName"/>; tests
    /// point this at a private slot so a test can never leave the real channel in a state the
    /// streamer then picks up (a 5x4 canvas from a unit test once made a real run unusable).
    /// </summary>
        public static string ChannelNameOverride { get; set; } = ChannelName;

    private static string ActiveChannelName => ChannelNameOverride;

    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private readonly VrSharedMemory.VrWakeSignal? _readyEvent;
    private VrSharedMemory.LinuxVrTargetChannel? _linuxTargets;
    private bool _linuxTargetsTried;
    private readonly byte[] _pixels;
    private readonly int _stride;
    private readonly int _headerSize;
    private readonly uint _version;
    private ulong _lastFrameIndex;
    private bool _disposed;

    private VrFrameCapture(MemoryMappedFile mapping, MemoryMappedViewAccessor view,
        int width, int height, int stride, uint version, int headerSize)
    {
        _mapping = mapping;
        _view = view;
        Width = width;
        Height = height;
        _stride = stride;
        _version = version;
        _headerSize = headerSize;
        _pixels = new byte[width * height * 4];
        _readyEvent = VrSharedMemory.VrWakeSignal.TryOpen(ReadyEventName);
        ReadAdapterLuidFromHeader();
    }

    public int Width { get; }

    public int Height { get; }

    public string? UnavailableReason { get; private set; }

    /// <summary>The head pose the newest frame was rendered for, or 0 when unknown.</summary>
    /// <remarks>
    /// The client presents a frame at the pose it was made for and lets the runtime reproject
    /// only the remaining delta. Losing this would pin a stale image to the current head pose,
    /// which is what makes a streamed world swim.
    /// </remarks>
    public ulong LastPoseId { get; private set; }

    /// <summary>
    /// When SteamVR submitted the eyes for the last frame, on the PC's steady clock (µs).
    /// </summary>
    /// <remarks>
    /// Together with <see cref="LastRenderTimeUs"/> this separates the driver's own queueing
    /// from the game's render time, so "the PC is slow" can be attributed to a stage instead of
    /// guessed at. Both are on the same clock as <see cref="System.Diagnostics.Stopwatch"/>.
    /// </remarks>
    public ulong LastSubmitTimeUs { get; private set; }

    /// <summary>When the driver finished publishing the last frame, same clock (µs).</summary>
    public ulong LastRenderTimeUs { get; private set; }

    /// <summary>True when the driver reported actual SteamVR game/compositor GPU render timing.</summary>
    public bool LastHasGameGpuMs { get; private set; }

    /// <summary>SteamVR-reported GPU render duration (ms) for the last frame, if <see cref="LastHasGameGpuMs"/> is true.</summary>
    public double LastGameGpuMs { get; private set; }

    /// <summary>True when the driver published a zero-copy D3D11 shared texture slot instead of CPU pixels.</summary>
    public bool LastIsZeroCopy { get; private set; }

    /// <summary>Which zero-copy target slot (0..2) holds the last frame when <see cref="LastIsZeroCopy"/> is true.</summary>
    public int LastZeroCopySlot { get; private set; }

    /// <summary>Shared D3D11 fence value to wait on in Vulkan before encoding the zero-copy slot, or 0 if unused.</summary>
    public ulong LastFenceValue { get; private set; }

    /// <summary>True when the driver flagged this frame as a deterministic single-layer duplicate re-publish.</summary>
    public bool LastIsDuplicate { get; private set; }
    /// <summary>True when SteamVR Compositor_FrameTiming reported full-rate delivery (pres &lt;= 1, mis == 0, drop == 0).</summary>
    public bool LastIsFullRatePresents { get; private set; }

    /// <summary>Active Layer-0 game eye width submitted to the driver (0 = unknown / compositor-only).</summary>
    public int LastActiveGameEyeWidth { get; private set; }

    /// <summary>Active Layer-0 game eye height submitted to the driver (0 = unknown / compositor-only).</summary>
    public int LastActiveGameEyeHeight { get; private set; }

    /// <summary>8-byte Win32 DXGI AdapterLuid reported by the SteamVR driver, or null when unavailable.</summary>
    public byte[]? AdapterLuid { get; private set; }

    private void ReadAdapterLuidFromHeader()
    {
        if (_version < Version2 || _headerSize < HeaderSizeV2) return;
        var valid = _view.ReadUInt32(80);
        if (valid == 0u) return;
        var luid = new byte[8];
        _view.ReadArray(72, luid, 0, 8);
        bool nonZero = false;
        for (var i = 0; i < 8; i++) { if (luid[i] != 0) { nonZero = true; break; } }
        if (nonZero)
            AdapterLuid = luid;
    }

    /// <inheritdoc/>
    public int LinuxSemaphoreFd => _linuxTargets?.SemaphoreFd ?? -1;

    /// <inheritdoc/>
    public bool TryEnableLinuxZeroCopy(bool enabled)
    {
        if (!OperatingSystem.IsLinux() || _disposed) return false;
        if (!enabled)
        {
            _linuxTargets?.SendZeroCopyAck(false);
            _linuxTargets?.Dispose();
            _linuxTargets = null;
            _linuxTargetsTried = true;
            return false;
        }
        if (_linuxTargets is null || _linuxTargets.Width != Width || _linuxTargets.Height != Height)
        {
            _linuxTargets?.Dispose();
            _linuxTargets = VrSharedMemory.TryConnectLinuxVrTargets();
            _linuxTargetsTried = true;
        }
        return _linuxTargets is not null && _linuxTargets.SendZeroCopyAck(true);
    }

    /// <summary>Frames read since construction.</summary>
    public long FramesRead { get; private set; }

    /// <summary>Reads that had to be retried because the driver was writing.</summary>
    public long TornReads { get; private set; }

    /// <summary>
    /// Frames the driver published that this capture never read, because a newer one
    /// replaced it in the single slot first. Counted from gaps in the driver's frame index.
    /// </summary>
    /// <remarks>
    /// The slot is newest-only, so a skipped frame is silent everywhere else: the streamer
    /// just reports a lower frame rate. This is the PC-side half of "frames sent vs frames
    /// rendered", and the number that shows whether pickup pacing is losing frames.
    /// </remarks>
    public long SkippedFrames { get; private set; }

    bool IVrFrameTelemetry.IsVr => true;

    /// <summary>
    /// Opens the driver's frame channel. Returns null with <paramref name="reason"/> set when
    /// the driver is not running, rather than throwing: "start SteamVR" is a normal state.
    /// </summary>
    public static VrFrameCapture? TryOpen(out string? reason)
    {
        reason = null;
        if (!VrSharedMemory.TryOpenExisting(ActiveChannelName, HeaderSizeV1, writable: false,
                out var mapping, out var header, out var openErr) || mapping is null || header is null)
        {
            reason = openErr ?? "the PyrolinkVR SteamVR driver is not running (start SteamVR with the driver installed)";
            return null;
        }

        MemoryMappedViewAccessor? view = null;
        try
        {
            var magic = header.ReadUInt32(0);
            var version = header.ReadUInt32(4);
            if (magic != Magic)
            {
                reason = "the VR frame channel exists but its magic is wrong (another application?)";
                mapping.Dispose();
                return null;
            }
            if (version != Version1 && version != Version2)
            {
                reason = $"VR frame channel version {version} is not supported (expected {Version1} or {Version2}); rebuild the driver";
                mapping.Dispose();
                return null;
            }
            var headerSize = version == Version2 ? HeaderSizeV2 : HeaderSizeV1;

            var width = (int)header.ReadUInt32(8);
            var height = (int)header.ReadUInt32(12);
            var stride = (int)header.ReadUInt32(16);
            if (width < 2 || height < 2 || stride < width * 4)
            {
                reason = $"VR frame channel advertises an unusable canvas {width}x{height} stride {stride}";
                mapping.Dispose();
                return null;
            }

            view = mapping.CreateViewAccessor(0, headerSize + (long)stride * height,
                MemoryMappedFileAccess.Read);
            return new VrFrameCapture(mapping, view, width, height, stride, version, headerSize);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            reason = $"cannot open the VR frame channel: {e.Message}";
            view?.Dispose();
            mapping.Dispose();
            return null;
        }
        finally
        {
            header.Dispose();
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <paramref name="timeoutMs"/> is honoured by polling the slot: the driver writes at the
    /// compositor's rate, so a new frame normally appears within one display period.
        /// <para>
        /// A torn read is retried with NO sleep. Clearing 71 MB takes ~15 ms, which is longer than
        /// a display period, so the driver can overwrite the slot halfway through almost every
        /// attempt. Sleeping a millisecond between attempts only made it worse by landing the next
        /// attempt mid-write again: when every read tore, the capture produced nothing at all and
        /// the stream stopped while SteamVR kept rendering. Retrying immediately gives the read the
        /// best chance of starting in the gap between two writes.
        /// </para>
    /// </remarks>
    public CapturedFrame? TryCapture(int timeoutMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var deadline = System.Diagnostics.Stopwatch.GetTimestamp()
            + (long)Math.Max(0, timeoutMs) * System.Diagnostics.Stopwatch.Frequency / 1000;

            // Bounded, because a slot being written faster than it can be read is a real state:
            // report "no frame" and let the caller keep pacing rather than spin forever here.
            const int MaxAttempts = 64;
            for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
                        if (TryReadOnce(out var frameIndex, out var poseId, out var torn))
            {
                if (_lastFrameIndex != 0 && frameIndex > _lastFrameIndex + 1)
                    SkippedFrames += (long)(frameIndex - _lastFrameIndex - 1);
                _lastFrameIndex = frameIndex;
                LastPoseId = poseId;
                FramesRead++;
                // The pixels are already in a managed array (or on the GPU when LastIsZeroCopy is true).
                LinuxExternalFrameFd? externalFd = null;
                if (LastIsZeroCopy && OperatingSystem.IsLinux())
                {
                    if (!_linuxTargetsTried || (_linuxTargets is not null && (_linuxTargets.Width != Width || _linuxTargets.Height != Height)))
                    {
                        _linuxTargetsTried = true;
                        _linuxTargets?.Dispose();
                        _linuxTargets = VrSharedMemory.TryConnectLinuxVrTargets();
                    }

                    var targetFd = _linuxTargets?.GetTargetFd(LastZeroCopySlot) ?? -1;
                    if (targetFd >= 0)
                    {
                        externalFd = new LinuxExternalFrameFd(
                            targetFd,
                            IsDmaBuf: false,
                            IsRgbOrder: false,
                            SourceIsSrgb: false);
                    }
                }
                var captured = new CapturedFrame(Width, Height,
                    LastIsZeroCopy ? (nint)(LastZeroCopySlot + 1) : 0,
                    System.Diagnostics.Stopwatch.GetTimestamp(), static () => { })
                {
                    ExternalFd = externalFd,
                };
                if (!LastIsZeroCopy)
                    captured.Codec = _pixels;
                return captured;
            }

            if (System.Diagnostics.Stopwatch.GetTimestamp() >= deadline) return null;
            // A torn read is retried at once: the next attempt should start as early as
            // possible, in the gap between two writes. A missing frame is the opposite case --
            // nothing new has been published yet -- so wait on the driver's frame-ready event
            // (bounded to 1 ms so unit tests that write to the slot without signalling the
            // event still wake promptly).
            if (!torn)
            {
                if (_readyEvent is not null)
                    _readyEvent.WaitOne(1);
                else
                    Thread.Sleep(1);
            }
        }
            return null;
    }

    /// <summary>
    /// One seqlock read. Returns false when no new frame exists or the read raced a write.
    /// </summary>
        /// <param name="torn">
        /// True when the read was rejected because the driver wrote over the slot during the copy,
        /// as opposed to there simply being no new frame yet. The caller retries the first case
        /// immediately and waits on the second.
        /// </param>
        private bool TryReadOnce(out ulong frameIndex, out ulong poseId, out bool torn)
    {
        frameIndex = 0;
        poseId = 0;
            torn = false;

        var before = _view.ReadUInt64(48);
        Interlocked.MemoryBarrier();
        // Odd means the driver is mid-write; the pixels would be a mix of two frames.
            if ((before & 1) != 0) { TornReads++; torn = true; return false; }

        var index = _view.ReadUInt64(24);
        if (index == 0 || index == _lastFrameIndex) return false;

        var reserved0 = _view.ReadUInt32(20);
        var isZeroCopy = (reserved0 & ZeroCopyFlag) != 0;
        var hasFenceSync = isZeroCopy && (reserved0 & FenceSyncFlag) != 0;
        var id = _view.ReadUInt64(32);
            var submitUs = _view.ReadUInt64(56);
            var renderUs = _view.ReadUInt64(40);
        var gameEyeW = _version >= Version2 ? (int)_view.ReadUInt32(64) : 0;
        var gameEyeH = _version >= Version2 ? (int)_view.ReadUInt32(68) : 0;
        var fenceVal = hasFenceSync ? _view.ReadUInt64(_headerSize) : 0UL;
        if (!isZeroCopy)
            ReadPixels();

        // Re-check after the copy: an even sequence that changed means the driver overwrote
        // the slot while we were reading, so this copy is torn and must be discarded.
        Interlocked.MemoryBarrier();
        var after = _view.ReadUInt64(48);
                if (after != before) { TornReads++; torn = true; return false; }

        frameIndex = index;
        poseId = id;
            LastSubmitTimeUs = submitUs;
            LastRenderTimeUs = renderUs;
            LastHasGameGpuMs = (reserved0 & GameGpuValidFlag) != 0;
            LastGameGpuMs = LastHasGameGpuMs ? ((reserved0 >> GameGpuShift) & 0xFFFFu) / 100.0 : 0.0;
            LastIsZeroCopy = isZeroCopy;
            LastZeroCopySlot = isZeroCopy ? (int)(reserved0 & 0xFFu) : 0;
            LastFenceValue = hasFenceSync ? fenceVal : 0UL;
            LastIsDuplicate = (reserved0 & DuplicateFlag) != 0;
            LastIsFullRatePresents = (reserved0 & FullRatePresentsFlag) != 0;
            LastActiveGameEyeWidth = gameEyeW;
            LastActiveGameEyeHeight = gameEyeH;
            if (AdapterLuid is null)
                ReadAdapterLuidFromHeader();
        return true;
    }

    private unsafe void ReadPixels()
    {
        byte* source = null;
        try
        {
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref source);
            var origin = source + _headerSize;
            fixed (byte* dest = _pixels)
            {
                if (_stride == Width * 4)
                {
                    Buffer.MemoryCopy(origin, dest, _pixels.Length, _pixels.Length);
                }
                else
                {
                    // Row-by-row when the driver padded the stride: copying the whole block
                    // would shear the image by the padding on every row.
                    var rowBytes = Width * 4;
                    for (var y = 0; y < Height; y++)
                    {
                        Buffer.MemoryCopy(origin + (long)y * _stride,
                            dest + (long)y * rowBytes, rowBytes, rowBytes);
                    }
                }
            }
        }
        finally
        {
            if (source != null) _view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _linuxTargets?.Dispose();
        _linuxTargets = null;
        _readyEvent?.Dispose();
        _view.Dispose();
        _mapping.Dispose();
    }
}