using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

public enum VoidHandColor : uint
{
    ClassicWhite = 0,
    StealthCarbon = 1,
    CyberpunkCyan = 2,
    AmberGold = 3,
    Crimson = 4,
    Emerald = 5,
    LightSkin = 6,
    MediumSkin = 7,
    DeepSkin = 8,
}

/// <summary>
/// Publishes headset 26-joint hand &amp; finger tracking packets (<c>'PLHT'</c>) to
/// <c>Local\PyrolinkVR.HandTracking</c> (POSIX <c>/PyrolinkVR.HandTracking</c> on Linux)
/// for the PC OpenXR API layer and SteamVR Skeletal Input driver.
/// </summary>
public sealed class VrHandTrackingPublisher : IVrHandTrackingPublisher
{
    public const string ChannelName = @"Local\PyrolinkVR.HandTracking";
    public const uint Magic = 0x54484C50u; // 'PLHT'
    public const ushort Version = 1;
    public const int JointCount = 26;
    public const int HeaderSize = 24;
    public const int LegacyHandStateSize = 576;
    public const int HandStateSize = 600;
    public const int LegacyWireSize = HeaderSize + 2 * LegacyHandStateSize; // 1176
    public const int WireSize = HeaderSize + 2 * HandStateSize; // 1224
    public const int VoidHandColorOffset = 24 + WireSize; // 1248
    public const int ShmSize = 2048;

    private uint _voidHandColor = (uint)VoidHandColor.StealthCarbon;

    private const int OffsetSequence = 0;
    private const int OffsetTimestampQpc = 8;
    private const int OffsetEnabled = 16;
    private const int OffsetHostMode = 20;
    private const int OffsetPacket = 24;

    private readonly string _channelName;
    private readonly object _sync = new();
    private MemoryMappedFile? _mapping;
    private MemoryMappedViewAccessor? _view;
    private ulong _sequence;
    private uint _enabled;
    private uint _hostMode;
    private long _published;
    private bool _disposed;

    public VrHandTrackingPublisher(string? channelName = null)
    {
        _channelName = string.IsNullOrWhiteSpace(channelName) ? ChannelName : channelName;
    }

    public long Published => Volatile.Read(ref _published);

    public void SetMode(byte mode)
    {
        lock (_sync)
        {
            SetModeLocked(mode);
        }
    }

    private unsafe void SetModeLocked(byte mode)
    {
        if (_disposed) return;
        _hostMode = mode <= 3 ? mode : 0u;
        _enabled = _hostMode != 0 ? 1u : 0u;

        // Avoid creating shared memory while mode is Off unless already mapped.
        if (_enabled == 0 && _view is null) return;
        if (!EnsureMappingLocked()) return;

        var view = _view;
        if (view is null) return;

        byte* ptr = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
        try
        {
            if (ptr is null) return;
            var seqStart = ++_sequence;
            if ((seqStart & 1) == 0) seqStart = ++_sequence;
            Volatile.Write(ref *(ulong*)(ptr + OffsetSequence), seqStart);
            *(uint*)(ptr + VoidHandColorOffset) = Volatile.Read(ref _voidHandColor);

            Thread.MemoryBarrier();

            Volatile.Write(ref *(uint*)(ptr + OffsetEnabled), _enabled);
            Volatile.Write(ref *(uint*)(ptr + OffsetHostMode), _hostMode);
            if (_enabled == 0)
            {
                *(long*)(ptr + OffsetTimestampQpc) = 0;
            }

            *(uint*)(ptr + VoidHandColorOffset) = Volatile.Read(ref _voidHandColor);

            Thread.MemoryBarrier();
            _sequence = seqStart + 1;
            Volatile.Write(ref *(ulong*)(ptr + OffsetSequence), _sequence);
        }
        finally
        {
            if (ptr is not null)
                view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    public void SetEnabled(bool enabled) => SetMode(enabled ? (byte)2 : (byte)0);

    public unsafe void SetVoidHandColor(VoidHandColor color)
    {
        var value = (uint)color;
        lock (_sync)
        {
            Volatile.Write(ref _voidHandColor, value);
            if (_disposed || !EnsureMappingLocked()) return;

            var view = _view;
            if (view is null) return;

            byte* ptr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            try
            {
                if (ptr is null) return;
                var seqStart = ++_sequence;
                if ((seqStart & 1) == 0) seqStart = ++_sequence;
                Volatile.Write(ref *(ulong*)(ptr + OffsetSequence), seqStart);
                Thread.MemoryBarrier();
                *(uint*)(ptr + VoidHandColorOffset) = value;
                Thread.MemoryBarrier();
                _sequence = seqStart + 1;
                Volatile.Write(ref *(ulong*)(ptr + OffsetSequence), _sequence);
            }
            finally
            {
                if (ptr is not null)
                    view.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
    }

    public unsafe void PublishPacket(ReadOnlySpan<byte> plhtPacket)
    {
        if (plhtPacket.Length < LegacyWireSize) return;
        if (MemoryMarshal.Read<uint>(plhtPacket) != Magic) return;
        lock (_sync)
        {
            if (_disposed || !EnsureMappingLocked()) return;

            var view = _view;
            if (view is null) return;

            byte* ptr = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
            try
            {
                if (ptr is null) return;
                var seqStart = ++_sequence;
                if ((seqStart & 1) == 0) seqStart = ++_sequence;
                Volatile.Write(ref *(ulong*)(ptr + OffsetSequence), seqStart);
                *(uint*)(ptr + VoidHandColorOffset) = Volatile.Read(ref _voidHandColor);

                Thread.MemoryBarrier();

                *(long*)(ptr + OffsetTimestampQpc) = Stopwatch.GetTimestamp();
                Volatile.Write(ref *(uint*)(ptr + OffsetEnabled), _enabled);
                Volatile.Write(ref *(uint*)(ptr + OffsetHostMode), _hostMode);
                var dstSpan = new Span<byte>(ptr + OffsetPacket, WireSize);
                if (plhtPacket.Length >= WireSize)
                {
                    plhtPacket.Slice(0, WireSize).CopyTo(dstSpan);
                }
                else
                {
                    // Legacy 1,176-byte layout: [0..23] header, [24..599] left (576 B), [600..1175] right (576 B)
                    // Target 1,224-byte layout: left at 24 (600..623 zeroed), right at 624 (1200..1223 zeroed).
                    dstSpan.Clear();
                    plhtPacket.Slice(0, HeaderSize).CopyTo(dstSpan.Slice(0, HeaderSize));
                    plhtPacket.Slice(HeaderSize, LegacyHandStateSize).CopyTo(dstSpan.Slice(HeaderSize, LegacyHandStateSize));
                    plhtPacket.Slice(HeaderSize + LegacyHandStateSize, LegacyHandStateSize)
                              .CopyTo(dstSpan.Slice(HeaderSize + HandStateSize, LegacyHandStateSize));
                }

                *(uint*)(ptr + VoidHandColorOffset) = Volatile.Read(ref _voidHandColor);

                Thread.MemoryBarrier();
                _sequence = seqStart + 1;
                Volatile.Write(ref *(ulong*)(ptr + OffsetSequence), _sequence);
                Interlocked.Increment(ref _published);
            }
            finally
            {
                if (ptr is not null)
                    view.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }
    }

    public static short QuantizeQuaternionComponent(float value)
    {
        if (!float.IsFinite(value)) return 0;
        var clamped = Math.Clamp(value, -1.0f, 1.0f);
        var scaled = (int)MathF.Round(clamped * 32767.0f, MidpointRounding.AwayFromZero);
        return (short)Math.Clamp(scaled, -32767, 32767);
    }

    public static float DequantizeQuaternionComponent(short quantized) =>
        quantized / 32767.0f;

    private bool EnsureMappingLocked()
    {
        if (_view is not null) return true;
        try
        {
            VrSharedMemory.CreateOrOpen(_channelName, ShmSize, out var mapping, out var view);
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
        lock (_sync)
        {
            if (_disposed) return;
            try
            {
                if (_view is not null)
                    SetModeLocked(0);
            }
            catch
            {
            }
            _disposed = true;
            _view?.Dispose();
            _mapping?.Dispose();
            _view = null;
            _mapping = null;
        }
    }
}
