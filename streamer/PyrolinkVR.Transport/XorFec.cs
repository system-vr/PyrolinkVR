using System.Buffers.Binary;

namespace PyrolinkVR.Transport;

/// <summary>
/// XOR forward error correction over a group of fragments.
///
/// The scheme is deliberately simple: for a group of <c>dataCount</c> data
/// fragments, produce <c>parityCount</c> parity fragments where parity p is the
/// XOR of every data fragment whose index satisfies <c>i % parityCount == p</c>.
/// That is a "staircase" interleave, closer to interleaved parity than to a
/// proper erasure code, and it is chosen because:
///
///  - it is O(n) to compute and trivial to verify, so it fits the per-frame
///    budget without a GPU pass;
///  - it recovers any single loss per group immediately, which is the dominant
///    loss pattern on a clean Wi-Fi link;
///  - it degrades predictably: two losses in the same group are unrecoverable.
///
/// A stronger code (Reed-Solomon, LDPC) would recover more, but at substantially
/// more compute and complexity, whereas clean Wi-Fi links lose mostly isolated
/// packets or short bursts that XOR parity with burst adaptation handles directly.
/// </summary>
public static class XorFec
{
    /// <summary>
    /// Computes parity fragments for a group. <paramref name="data"/> must be
    /// non-empty and all fragments are zero-padded to <paramref name="fragmentLength"/>.
    /// </summary>
    public static byte[][] ComputeParity(
        IReadOnlyList<ReadOnlyMemory<byte>> data,
        int parityCount,
        int fragmentLength)
    {
        if (data.Count == 0) throw new ArgumentException("A FEC group must contain data", nameof(data));
        if (parityCount < 1) throw new ArgumentOutOfRangeException(nameof(parityCount));
        if (parityCount > data.Count) throw new ArgumentOutOfRangeException(
            nameof(parityCount), "Parity count cannot exceed data count (that would be pure waste)");
        if (fragmentLength < 0) throw new ArgumentOutOfRangeException(nameof(fragmentLength));

        var parity = new byte[parityCount][];
        for (var p = 0; p < parityCount; p++)
        {
            parity[p] = new byte[fragmentLength];
        }

        for (var i = 0; i < data.Count; i++)
        {
            var target = parity[i % parityCount];
            var source = data[i].Span;
            var len = Math.Min(source.Length, fragmentLength);
            for (var b = 0; b < len; b++)
            {
                target[b] ^= source[b];
            }
        }

        return parity;
    }

    /// <summary>
    /// Attempts to rebuild one missing data fragment in a group.
    ///
    /// <paramref name="received"/> must have exactly one null entry; all other
    /// data entries and the parity entries must be present. Returns false if the
    /// group is not recoverable (zero or more than one missing).
    /// </summary>
    public static bool TryRepair(
        ReadOnlyMemory<byte>?[] received,
        IReadOnlyList<ReadOnlyMemory<byte>> parity,
        int fragmentLength,
        out byte[] repaired,
        out int repairedIndex)
    {
        repaired = [];
        repairedIndex = -1;

        var missing = -1;
        for (var i = 0; i < received.Length; i++)
        {
            if (received[i] is not null) continue;
            if (missing >= 0) return false; // two or more losses in one group
            missing = i;
        }

        if (missing < 0) return false;      // nothing to repair
        if (parity.Count == 0) return false;

        // The missing fragment contributes to exactly one parity fragment.
        var parityIndex = missing % parity.Count;
        var result = new byte[fragmentLength];
        parity[parityIndex].Span[..fragmentLength].CopyTo(result);

        for (var i = 0; i < received.Length; i++)
        {
            if (i == missing || i % parity.Count != parityIndex) continue;
            var span = received[i]!.Value.Span;
            var len = Math.Min(span.Length, fragmentLength);
            for (var b = 0; b < len; b++)
            {
                result[b] ^= span[b];
            }
        }

        repaired = result;
        repairedIndex = missing;
        return true;
    }

    /// <summary>
    /// Overhead ratio for a given data:parity configuration, as a fraction of
    /// the data volume. 4:1 reports 0.25 — the value the bandwidth model uses.
    /// </summary>
    public static double OverheadRatio(int dataCount, int parityCount)
    {
        if (dataCount <= 0) throw new ArgumentOutOfRangeException(nameof(dataCount));
        if (parityCount < 0) throw new ArgumentOutOfRangeException(nameof(parityCount));
        return (double)parityCount / dataCount;
    }
}