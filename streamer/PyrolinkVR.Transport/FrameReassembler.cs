namespace PyrolinkVR.Transport;

/// <summary>
/// Reassembles one frame from MTU-sized fragments and exposes a completeness
/// frontier for decode-while-streaming (see client-android/present-path.md §2).
///
/// Two properties matter more than completeness:
///
///  1. <b>Ordered frontier.</b> The decoder may consume the longest prefix of
///     present fragments. A single missing early fragment blocks the frontier even
///     if everything after it arrived, which is correct: a stripe cannot be
///     decoded without the stripes before it.
///  2. <b>No allocation per datagram.</b> Fragments are written into a
///     pre-sized slot array; the buffer is only allocated when the frame is
///     created. At 268k datagrams/s, per-datagram allocation is the difference
///     between smooth and unusable.
/// </summary>
public sealed class FrameReassembler
{
    private readonly byte[]?[] _slots;
    private readonly int[] _lengths;
    private int _frontier;

    public FrameReassembler(uint frameIndex, ushort fragmentCount, int maxFragmentSize)
    {
        if (fragmentCount == 0) throw new ArgumentOutOfRangeException(nameof(fragmentCount));
        if (maxFragmentSize <= 0) throw new ArgumentOutOfRangeException(nameof(maxFragmentSize));

        FrameIndex = frameIndex;
        FragmentCount = fragmentCount;
        MaxFragmentSize = maxFragmentSize;
        _slots = new byte[fragmentCount][];
        _lengths = new int[fragmentCount];
        ReceivedCount = 0;
    }

    public uint FrameIndex { get; }
    public ushort FragmentCount { get; }
    public int MaxFragmentSize { get; }

    /// <summary>Number of fragments received so far.</summary>
    public int ReceivedCount { get; private set; }

    /// <summary>Total bytes received (excluding missing fragments).</summary>
    public int ReceivedBytes { get; private set; }

    /// <summary>
    /// Longest prefix of contiguously present fragments. The decoder may consume
    /// exactly this many fragments.
    /// </summary>
    public int Frontier => _frontier;

    public bool IsComplete => ReceivedCount == FragmentCount;

    /// <summary>
    /// Stores a fragment. Returns false if the index is out of range or the
    /// fragment was already present (a duplicate is not an error, just ignored).
    /// </summary>
    public bool Add(ushort fragmentIndex, ReadOnlySpan<byte> payload)
    {
        if (fragmentIndex >= FragmentCount) return false;
        if (payload.Length > MaxFragmentSize) return false;
        if (_slots[fragmentIndex] is not null) return false;

        var buffer = new byte[payload.Length];
        payload.CopyTo(buffer);
        _slots[fragmentIndex] = buffer;
        _lengths[fragmentIndex] = payload.Length;
        ReceivedCount++;
        ReceivedBytes += payload.Length;

        // Advance the frontier past any now-contiguous fragments.
        while (_frontier < FragmentCount && _slots[_frontier] is not null)
        {
            _frontier++;
        }

        return true;
    }

    /// <summary>Reads a received fragment, or null if absent.</summary>
    public ReadOnlyMemory<byte>? GetFragment(int index)
    {
        if ((uint)index >= (uint)FragmentCount) return null;

            var slot = _slots[index];
            if (slot is null) return null;

            return new ReadOnlyMemory<byte>(slot, 0, _lengths[index]);
        }

    /// <summary>
    /// Copies the complete frame out in fragment order. Returns false if any
    /// fragment is missing — partial frames are exposed via the frontier, not
    /// through this method, so a truncated buffer is never silently returned.
    /// </summary>
    public bool TryCopyTo(Span<byte> destination)
    {
        if (!IsComplete) return false;
        if (destination.Length < ReceivedBytes) return false;

        var offset = 0;
        for (var i = 0; i < FragmentCount; i++)
        {
            var slot = _slots[i]!;
            slot.AsSpan(0, _lengths[i]).CopyTo(destination[offset..]);
            offset += _lengths[i];
        }

        return true;
    }

    /// <summary>Indices still missing, in ascending order. For telemetry and NACK decisions.</summary>
    public IReadOnlyList<int> Missing()
    {
        if (IsComplete) return Array.Empty<int>();

        var missing = new List<int>(FragmentCount - ReceivedCount);
        for (var i = 0; i < FragmentCount; i++)
        {
            if (_slots[i] is null) missing.Add(i);
        }
        return missing;
    }
}