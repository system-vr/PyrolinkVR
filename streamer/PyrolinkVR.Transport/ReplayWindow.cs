namespace PyrolinkVR.Transport;

/// <summary>
/// Sliding-window replay protection.
///
/// The invariant: a datagram is accepted at most once per session. Because UDP
/// reorders and duplicates, "once" cannot be a single highest-sequence check —
/// a window bitmap is needed so a late-but-unseen datagram is still accepted
/// while a resent duplicate is rejected.
///
/// Sizing: the window must be wide enough to cover the worst reordering on a
/// real path plus the largest plausible in-flight burst. At 268k datagrams/s a
/// 4096-entry window is ~15 ms of traffic, which comfortably exceeds measured
/// Wi-Fi reordering. The cost is 512 bytes of bitmap per channel.
/// </summary>
public sealed class ReplayWindow
{
    private readonly ulong[] _bitmap;
    private readonly int _bits;
    private uint _highest;
    private bool _initialized;

    public const int DefaultSizeBits = 4096;

    public ReplayWindow(int sizeBits = DefaultSizeBits)
    {
        if (sizeBits <= 0 || sizeBits % 64 != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sizeBits), "Windows must be a positive multiple of 64 bits");
        }
        _bits = sizeBits;
        _bitmap = new ulong[sizeBits / 64];
    }

    /// <summary>Highest sequence number accepted so far.</summary>
    public uint Highest => _highest;

    /// <summary>Total datagrams accepted; useful for loss accounting.</summary>
    public long Accepted { get; private set; }

    /// <summary>Total datagrams rejected as duplicates or too old.</summary>
    public long Rejected { get; private set; }

    /// <summary>
    /// Offers a sequence number. Returns true if this datagram is fresh and
    /// should be processed, false if it is a duplicate or has fallen out of the
    /// window.
    /// </summary>
    public bool TryAccept(uint sequence)
    {
        if (!_initialized)
        {
            _initialized = true;
            _highest = sequence;
            SetBit(0);
            Accepted++;
            return true;
        }

        // Compare with wrap-around: sequences are u32 and will wrap.
        var distance = unchecked((int)(sequence - _highest));

        if (distance > 0)
        {
            var advance = Math.Min(distance, _bits);
            ShiftLeft(advance);
            _highest = sequence;
            SetBit(0);
            Accepted++;
            return true;
        }

        // Older than the window: not distinguishable from a duplicate replay.
        // Use unsigned subtraction so sequence - _highest == 0x8000_0000 (int.MinValue) never
        // overflows unary negation into a negative bitmap index.
        var behind = _highest - sequence;
        if (behind >= (uint)_bits)
        {
            Rejected++;
            return false;
        }

        var behindInt = (int)behind;
        if (IsBitSet(behindInt))
        {
            Rejected++;
            return false;
        }

        SetBit(behindInt);
        Accepted++;
        return true;
    }

    private void SetBit(int offset) => _bitmap[offset >> 6] |= 1UL << (offset & 63);

    private bool IsBitSet(int offset) => (_bitmap[offset >> 6] & (1UL << (offset & 63))) != 0;

    /// <summary>Shifts the bitmap so that bit <paramref name="n"/> becomes bit 0.</summary>
    private void ShiftLeft(int n)
    {
        if (n >= _bits)
        {
            Array.Clear(_bitmap);
            return;
        }

        var wordShift = n >> 6;
        var bitShift = n & 63;

        if (bitShift == 0)
        {
            for (var i = _bitmap.Length - 1; i >= wordShift; i--)
            {
                _bitmap[i] = _bitmap[i - wordShift];
            }
            for (var i = wordShift - 1; i >= 0; i--) _bitmap[i] = 0;
            return;
        }

        for (var i = _bitmap.Length - 1; i >= wordShift; i--)
        {
            var lower = i - wordShift - 1 >= 0 ? _bitmap[i - wordShift - 1] : 0UL;
            var higher = _bitmap[i - wordShift];
            _bitmap[i] = (higher << bitShift) | (lower >> (64 - bitShift));
        }
        for (var i = wordShift - 1; i >= 0; i--) _bitmap[i] = 0;
    }
}