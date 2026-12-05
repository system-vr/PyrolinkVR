using System.Globalization;
using System.Numerics;
using System.Text;

namespace PyrolinkVR.Codec;

/// <summary>
/// Read-only byte accounting for a packetized PyroWave stream (E0 measurement).
/// </summary>
/// <remarks>
/// Walks the contiguous block stream exactly as the format spec defines it
/// (<c>codec/vendor/bitstream/bitstream.md</c>): an 8 B start-of-frame header followed by 32x32
/// blocks back to back, each with an 8 B header, <c>popcount(ballot)</c> 2 B code words and 1 B
/// QScale values, raw magnitude bitplanes, packed sign bits, and padding to a u32 boundary.
/// Nothing here changes the bitstream: it only reports where the bytes go, and what a
/// per-sub-block adaptive coder (significance bitmap + Elias-gamma / Rice-1 magnitudes, with the
/// raw bitplane layout as a per-sub-block fallback) <b>would</b> have cost on the same quantized
/// coefficients. The parse is self-validating: any block whose computed size disagrees with its
/// <c>payload_words</c> is counted in <see cref="ParseErrors"/>.
/// </remarks>
public sealed class BitstreamAccount
{
    /// <summary>Largest plane count a sub-block can carry: a 2-bit delta plus a 4-bit base.</summary>
    public const int MaxPlanes = 18;

    private readonly object _gate = new();
    private readonly long[] _ballotHist = new long[65536];
    private readonly long[] _planeBytes = new long[MaxPlanes];
    private readonly long[] _planeOnes = new long[MaxPlanes];
    private readonly long[][] _planeHist = CreateHistograms();
    private readonly Dictionary<uint, long> _sideHist = new();

    private long _streams;
    private long _totalBytes;
    private long _seqHeaderBytes;
    private long _blocks;
    private long _blockHeaderBytes;
    private long _active8x8;
    private long _codeWordBytes;
    private long _qScaleBytes;
    private long _payloadBytes;
    private long _signBytes;
    private long _paddingBytes;
    private long _parseErrors;
    private long _subBlocks;
    private long _zeroPlaneSubBlocks;
    private long _nonZeroCoefficients;
    private long _e2GammaPackedBits;
    private long _e2BestPackedBits;
    private long _e2GammaAlignedBits;
    private long _e2GammaPackedBytes;
    private long _e2BestPackedBytes;
    private long _e2ModeBSubBlocks;

    /// <summary>Number of streams (views) accounted.</summary>
    public long Streams { get { lock (_gate) return _streams; } }

    /// <summary>Total bytes parsed, including the start-of-frame header.</summary>
    public long TotalBytes { get { lock (_gate) return _totalBytes; } }

    /// <summary>Bytes spent on 8 B start-of-frame headers.</summary>
    public long SequenceHeaderBytes { get { lock (_gate) return _seqHeaderBytes; } }

    /// <summary>Number of 32x32 blocks transmitted.</summary>
    public long Blocks { get { lock (_gate) return _blocks; } }

    /// <summary>Bytes spent on 8 B per-block headers.</summary>
    public long BlockHeaderBytes { get { lock (_gate) return _blockHeaderBytes; } }

    /// <summary>Number of active (ballot-set) 8x8 blocks.</summary>
    public long Active8x8Blocks { get { lock (_gate) return _active8x8; } }

    /// <summary>Bytes spent on 2 B per-8x8 code words.</summary>
    public long CodeWordBytes { get { lock (_gate) return _codeWordBytes; } }

    /// <summary>Bytes spent on 1 B per-8x8 QScale values.</summary>
    public long QScaleBytes { get { lock (_gate) return _qScaleBytes; } }

    /// <summary>Bytes spent on raw magnitude bitplanes.</summary>
    public long PayloadBytes { get { lock (_gate) return _payloadBytes; } }

    /// <summary>Bytes spent on packed sign bits.</summary>
    public long SignBytes { get { lock (_gate) return _signBytes; } }

    /// <summary>Alignment padding at the end of blocks.</summary>
    public long PaddingBytes { get { lock (_gate) return _paddingBytes; } }

    /// <summary>Blocks (or trailing bytes) that did not parse consistently.</summary>
    public long ParseErrors { get { lock (_gate) return _parseErrors; } }

    /// <summary>Total 4x2 sub-blocks inside active 8x8 blocks.</summary>
    public long SubBlocks { get { lock (_gate) return _subBlocks; } }

    /// <summary>Sub-blocks that carry zero bitplanes.</summary>
    public long ZeroPlaneSubBlocks { get { lock (_gate) return _zeroPlaneSubBlocks; } }

    /// <summary>Non-zero quantized coefficients seen (one sign bit each).</summary>
    public long NonZeroCoefficients { get { lock (_gate) return _nonZeroCoefficients; } }

    /// <summary>Raw bitplanes plus signs, as the current format stores them (bytes).</summary>
    public long RawCoefficientBytes { get { lock (_gate) return _payloadBytes + _signBytes; } }

    /// <summary>
    /// Estimated bytes for the same coefficients under "significance bitmap + Elias-gamma"
    /// per sub-block with raw fallback, bit-packed within each 32x32 block.
    /// </summary>
    public long E2GammaPackedBytes { get { lock (_gate) return _e2GammaPackedBytes; } }

    /// <summary>
    /// Estimated bytes for the gamma coder when every sub-block field is rounded up to a whole
    /// byte (the conservative, simplest-to-decode layout).
    /// </summary>
    public long E2GammaAlignedBytes { get { lock (_gate) return (_e2GammaAlignedBits + 7) / 8; } }

    /// <summary>Estimated bytes taking the best of raw / gamma / Rice-1 per sub-block (upper bound).</summary>
    public long E2BestPackedBytes { get { lock (_gate) return _e2BestPackedBytes; } }

    /// <summary>Sub-blocks where the adaptive mode beats raw bitplanes.</summary>
    public long E2ModeBSubBlocks { get { lock (_gate) return _e2ModeBSubBlocks; } }

    /// <summary>Bytes of the given LSB-indexed bitplane (0 = least significant plane).</summary>
    public long PlaneBytes(int lsbIndex) { lock (_gate) return _planeBytes[lsbIndex]; }

    /// <summary>Shannon entropy of the byte histogram of one LSB-indexed bitplane (bits per byte).</summary>
    public double PlaneByteEntropy(int lsbIndex)
    {
        lock (_gate) return Entropy(_planeHist[lsbIndex], _planeBytes[lsbIndex]);
    }

    /// <summary>Fraction of set bits in one LSB-indexed bitplane.</summary>
    public double PlaneDensity(int lsbIndex)
    {
        lock (_gate)
            return _planeBytes[lsbIndex] == 0 ? 0.0 : _planeOnes[lsbIndex] / (8.0 * _planeBytes[lsbIndex]);
    }

    /// <summary>Empirical entropy of the 16-bit ballot values, in bits per block.</summary>
    public double BallotEntropyBitsPerBlock()
    {
        lock (_gate) return Entropy(_ballotHist, _blocks);
    }

    /// <summary>
    /// Empirical joint entropy of the (code words, QScale) pair, in bits per active 8x8 block;
    /// the format spends 24 bits on it today.
    /// </summary>
    public double SideEntropyBitsPer8x8()
    {
        lock (_gate) return SideEntropy();
    }

    private double SideEntropy()
    {
        if (_active8x8 <= 0) return 0.0;
        var h = 0.0;
        foreach (var c in _sideHist.Values)
        {
            var p = (double)c / _active8x8;
            h -= p * Math.Log2(p);
        }

        return h;
    }

    /// <summary>Clears all counters.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            Array.Clear(_ballotHist);
            _sideHist.Clear();
            Array.Clear(_planeBytes);
            Array.Clear(_planeOnes);
            foreach (var h in _planeHist) Array.Clear(h);
            _streams = _totalBytes = _seqHeaderBytes = _blocks = _blockHeaderBytes = 0;
            _active8x8 = _codeWordBytes = _qScaleBytes = _payloadBytes = _signBytes = 0;
            _paddingBytes = _parseErrors = _subBlocks = _zeroPlaneSubBlocks = _nonZeroCoefficients = 0;
            _e2GammaPackedBits = _e2BestPackedBits = _e2GammaAlignedBits = 0;
            _e2GammaPackedBytes = _e2BestPackedBytes = _e2ModeBSubBlocks = 0;
        }
    }

    /// <summary>
    /// Accounts one packetized stream (the concatenated packets of one view for one frame).
    /// </summary>
    public void Add(ReadOnlySpan<byte> stream)
    {
        lock (_gate)
        {
            _streams++;
            _totalBytes += stream.Length;
            var pos = 0;
            var failed = false;
            while (pos + 8 <= stream.Length)
            {
                var w0 = ReadU32(stream, pos);
                if ((w0 >> 31) != 0)
                {
                    _seqHeaderBytes += 8;
                    pos += 8;
                    continue;
                }

                var ballot = (ushort)(w0 & 0xFFFF);
                var words = (int)((w0 >> 16) & 0xFFF);
                var size = words * 4;
                if (words < 2 || pos + size > stream.Length)
                {
                    _parseErrors++;
                    failed = true;
                    break;
                }

                AccountBlock(stream.Slice(pos, size), ballot);
                pos += size;
            }

            if (!failed && pos != stream.Length)
                _parseErrors++;
        }
    }

    private void AccountBlock(ReadOnlySpan<byte> block, ushort ballot)
    {
        var n = BitOperations.PopCount(ballot);
        var payloadStart = 8 + 3 * n;
        _blocks++;
        _blockHeaderBytes += 8;
        _ballotHist[ballot]++;
        if (payloadStart > block.Length)
        {
            _parseErrors++;
            return;
        }

        _active8x8 += n;
        _codeWordBytes += 2L * n;
        _qScaleBytes += n;

        var cursor = payloadStart;
        long blockPayload = 0;
        long blockNonZero = 0;
        long blockGammaBits = 0, blockBestBits = 0;
        Span<int> mags = stackalloc int[8];

        for (var i = 0; i < n; i++)
        {
            var codeWords = block[8 + 2 * i] | (block[8 + 2 * i + 1] << 8);
            var qScaleByte = block[8 + 2 * n + i];
            var baseplanes = qScaleByte & 0xF;
            var sideKey = ((uint)codeWords << 8) | qScaleByte;
            _sideHist[sideKey] = _sideHist.GetValueOrDefault(sideKey) + 1;
            for (var sb = 0; sb < 8; sb++)
            {
                var planes = ((codeWords >> (2 * sb)) & 0x3) + baseplanes;
                _subBlocks++;
                if (cursor + planes > block.Length)
                {
                    _parseErrors++;
                    return;
                }

                if (planes == 0)
                {
                    _zeroPlaneSubBlocks++;
                    continue;
                }

                mags.Clear();
                var any = 0;
                for (var p = 0; p < planes; p++)
                {
                    int b = block[cursor + p];
                    any |= b;
                    var lsb = planes - 1 - p;
                    _planeBytes[lsb]++;
                    _planeOnes[lsb] += BitOperations.PopCount((uint)b);
                    _planeHist[lsb][b]++;
                    var shift = planes - 1 - p;
                    for (var j = 0; j < 8; j++)
                        mags[j] |= ((b >> j) & 1) << shift;
                }

                cursor += planes;
                blockPayload += planes;

                var nonZero = BitOperations.PopCount((uint)any);
                blockNonZero += nonZero;

                var gamma = 0;
                var rice = 0;
                for (var j = 0; j < 8; j++)
                {
                    var m = mags[j];
                    if (m == 0) continue;
                    gamma += 2 * (32 - BitOperations.LeadingZeroCount((uint)m)) - 1;
                    rice += ((m - 1) >> 1) + 2;
                }

                var rawBits = planes * 8 + nonZero;
                var gammaBits = 8 + gamma + nonZero;
                var riceBits = 8 + rice + nonZero;
                var chosenGamma = Math.Min(rawBits, gammaBits);
                var chosenBest = Math.Min(chosenGamma, riceBits);
                if (gammaBits < rawBits) _e2ModeBSubBlocks++;
                blockGammaBits += chosenGamma;
                blockBestBits += chosenBest;
                _e2GammaAlignedBits += (chosenGamma + 7) / 8 * 8;
            }
        }

        var signBytes = (blockNonZero + 7) / 8;
        var used = payloadStart + blockPayload + signBytes;
        var padding = block.Length - used;
        if (padding < 0 || padding >= 4)
            _parseErrors++;
        else
            _paddingBytes += padding;

        // Only the sign bytes the format would actually store are counted as sign overhead;
        // a block that did not parse consistently still contributes its measured planes.
        _payloadBytes += blockPayload;
        _signBytes += signBytes;
        _nonZeroCoefficients += blockNonZero;
        _e2GammaPackedBits += blockGammaBits;
        _e2BestPackedBits += blockBestBits;
        _e2GammaPackedBytes += (blockGammaBits + 7) / 8;
        _e2BestPackedBytes += (blockBestBits + 7) / 8;
    }

    /// <summary>Formats a compact multi-line report for logs and the bench.</summary>
    public string FormatReport(string label)
    {
        lock (_gate)
        {
            var inv = CultureInfo.InvariantCulture;
            var total = Math.Max(1L, _totalBytes);
            string Pct(long v) => (100.0 * v / total).ToString("F1", inv) + "%";
            var raw = _payloadBytes + _signBytes;
            string Save(long est) => raw > 0
                ? (-100.0 * (raw - est) / raw).ToString("+0.0;-0.0;0.0", inv) + "%"
                : "n/a";
            string StreamSave(long est) => (-100.0 * (raw - est) / total).ToString("+0.0;-0.0;0.0", inv) + "%";

            var sb = new StringBuilder();
            sb.Append(inv, $"{label}: {_streams} views, {_totalBytes / 1024.0:F0} KB, {_blocks} blocks, ");
            sb.Append(inv, $"{_active8x8} active 8x8 | seq {Pct(_seqHeaderBytes)} blkhdr {Pct(_blockHeaderBytes)} ");
            sb.Append(inv, $"codewords {Pct(_codeWordBytes)} qscale {Pct(_qScaleBytes)} planes {Pct(_payloadBytes)} ");
            sb.Append(inv, $"signs {Pct(_signBytes)} pad {Pct(_paddingBytes)}");
            if (_parseErrors > 0) sb.Append(inv, $" PARSE-ERRORS {_parseErrors}");
            sb.AppendLine();
            var ballotH = _blocks > 0 ? Entropy(_ballotHist, _blocks) : 0.0;
            sb.Append(inv, $"    E1 ballot entropy {ballotH:F1}/16 bits per block ");
            sb.Append(inv, $"(~{(_blocks > 0 ? (16.0 - ballotH) * _blocks / 8.0 / total * 100.0 : 0.0):F1}% of stream if table-coded); ");
            var sideH = SideEntropy();
            sb.Append(inv, $"codeword+qscale entropy {sideH:F1}/24 bits per 8x8 ");
            sb.Append(inv, $"(~{(_active8x8 > 0 ? (24.0 - sideH) * _active8x8 / 8.0 / total * 100.0 : 0.0):F1}% of stream if table-coded); ");
            sb.Append(inv, $"zero-plane sub-blocks {(_subBlocks > 0 ? 100.0 * _zeroPlaneSubBlocks / _subBlocks : 0.0):F0}%, ");
            sb.Append(inv, $"non-zero coeffs {_nonZeroCoefficients}");
            sb.AppendLine();
            sb.Append(inv, $"    E2 est on planes+signs ({raw / 1024.0:F0} KB): gamma packed {Save(_e2GammaPackedBytes)} ");
            sb.Append(inv, $"(stream {StreamSave(_e2GammaPackedBytes)}), gamma byte-aligned {Save((_e2GammaAlignedBits + 7) / 8)}, ");
            sb.Append(inv, $"best-of gamma/rice1 {Save(_e2BestPackedBytes)} (stream {StreamSave(_e2BestPackedBytes)}); ");
            sb.Append(inv, $"mode-b sub-blocks {(_subBlocks > 0 ? 100.0 * _e2ModeBSubBlocks / _subBlocks : 0.0):F0}%");
            sb.AppendLine();
            sb.Append("    planes (LSB idx: share of plane bytes, byte-entropy bits, bit density) ");
            long planeTotal = 0;
            for (var i = 0; i < MaxPlanes; i++) planeTotal += _planeBytes[i];
            for (var i = 0; i < MaxPlanes; i++)
            {
                if (_planeBytes[i] == 0) continue;
                var density = _planeOnes[i] / (8.0 * _planeBytes[i]);
                sb.Append(inv, $"| {i}: {100.0 * _planeBytes[i] / Math.Max(1L, planeTotal):F0}% H{Entropy(_planeHist[i], _planeBytes[i]):F2} d{density:F2} ");
            }

            return sb.ToString();
        }
    }

    private static long[][] CreateHistograms()
    {
        var h = new long[MaxPlanes][];
        for (var i = 0; i < h.Length; i++) h[i] = new long[256];
        return h;
    }

    private static uint ReadU32(ReadOnlySpan<byte> s, int pos) =>
        (uint)(s[pos] | (s[pos + 1] << 8) | (s[pos + 2] << 16) | (s[pos + 3] << 24));

    private static double Entropy(long[] histogram, long total)
    {
        if (total <= 0) return 0.0;
        var h = 0.0;
        foreach (var c in histogram)
        {
            if (c == 0) continue;
            var p = (double)c / total;
            h -= p * Math.Log2(p);
        }

        return h;
    }
}
