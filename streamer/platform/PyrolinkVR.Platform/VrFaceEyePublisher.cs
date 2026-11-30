using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PyrolinkVR.Platform;

/// <summary>
/// Publishes headset eye gaze, per-eye openness/blink, and 70-blendshape facial tracking
/// to <c>Local\PyrolinkVR.FaceEye</c> (POSIX <c>/PyrolinkVR.FaceEye</c> on Linux) for the PC
/// OpenXR API layer and third-party consumers.
/// </summary>
public sealed class VrFaceEyePublisher : IVrFaceEyePublisher
{
    public const string ChannelName = @"Local\PyrolinkVR.FaceEye";
    public const uint Magic = 0x45464C50u; // 'PLFE'
    public const ushort Version = 1;
    public const int ExpressionCount = 70;
    public const int WireSize = 360;
    public const int ShmSize = 512;

    public const ushort FlagGaze = 1 << 0;
    public const ushort FlagSocialEyes = 1 << 1;
    public const ushort FlagFace = 1 << 2;
    public const ushort FlagOpenness = 1 << 3;

    private MemoryMappedFile? _mapping;
    private MemoryMappedViewAccessor? _view;
    private ulong _sequence;
    private bool _disposed;

    public long Published { get; private set; }

    public unsafe void PublishRawWirePacket(ReadOnlySpan<byte> wirePacket360)
    {
        if (_disposed || wirePacket360.Length < WireSize) return;
        if (!EnsureMapping()) return;

        var view = _view;
        if (view is null) return;

        byte* ptr = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        try
        {
            if (ptr is null) return;
            var seqStart = ++_sequence;
            if ((seqStart & 1) == 0) seqStart = ++_sequence; // odd = write in progress
            Volatile.Write(ref *(ulong*)ptr, seqStart);
            Thread.MemoryBarrier();

            *(long*)(ptr + 8) = Stopwatch.GetTimestamp();
            fixed (byte* src = wirePacket360)
            {
                Buffer.MemoryCopy(src, ptr + 16, WireSize, WireSize);
            }

            Thread.MemoryBarrier();
            _sequence = seqStart + 1; // even = stable
            Volatile.Write(ref *(ulong*)ptr, _sequence);
            Published++;
        }
        finally
        {
            if (ptr is not null)
                view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    /// <summary>
    /// Publishes combined eye gaze only when face/social extensions are absent on the headset.
    /// </summary>
    public void PublishGazeOnly(ulong poseId, float qx, float qy, float qz, float qw)
    {
        Span<byte> wire = stackalloc byte[WireSize];
        wire.Clear();
        MemoryMarshal.Write(wire[0..4], Magic);
        MemoryMarshal.Write(wire[4..6], Version);
        MemoryMarshal.Write(wire[6..8], FlagGaze);
        MemoryMarshal.Write(wire[8..16], poseId);
        MemoryMarshal.Write(wire[16..20], qx);
        MemoryMarshal.Write(wire[20..24], qy);
        MemoryMarshal.Write(wire[24..28], qz);
        MemoryMarshal.Write(wire[28..32], qw);
        PublishRawWirePacket(wire);
    }

    private bool EnsureMapping()
    {
        if (_view is not null) return true;
        try
        {
            VrSharedMemory.CreateOrOpen(ChannelName, ShmSize, out var mapping, out var view);
            _mapping = mapping;
            _view = view;
            return true;
        }
        catch
        {
            _view?.Dispose();
            _mapping?.Dispose();
            _view = null;
            _mapping = null;
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _view?.Dispose();
        _mapping?.Dispose();
        _view = null;
        _mapping = null;
    }
}
