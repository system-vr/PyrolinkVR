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
    private const int LsbHistBins = 256;
    private const double LsbHistBinWidth = 0.125; // 0.000 .. 31.875+ LSB

    private readonly record struct SubbandRange(int StartBlock, int EndBlock, int Level, int Component, int Band);

    private readonly object _gate = new();
    private readonly long[] _ballotHist = new long[65536];
    private readonly long[] _planeBytes = new long[MaxPlanes];
    private readonly long[] _planeOnes = new long[MaxPlanes];
    private readonly long[][] _planeHist = CreateHistograms();
    private readonly Dictionary<uint, long> _sideHist = new();
    private readonly long[] _lumaHfLsbHist = new long[LsbHistBins];
    private int _cachedSubbandW;
    private int _cachedSubbandH;
    private bool _cachedSubband444;
    private SubbandRange[]? _cachedSubbands;
    private long _lumaHfSamples;
    private double _lumaHfStepSum;
    private double _lumaHfStepSqSum;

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
    private long _logQuantCompact1Blocks;
    private long _compact1Blocks;
    private long _rawMultiBlocks;
    private long _e2MultiBlocks;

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

    /// <summary>Number of 32x32 blocks parsed in LogQuant + Compact1 format.</summary>
    public long LogQuantCompact1Blocks { get { lock (_gate) return _logQuantCompact1Blocks; } }

    /// <summary>Active 8x8 blocks encoded in LogQuant + Compact1 Mode 0 (Compact1).</summary>
    public long Compact1Blocks { get { lock (_gate) return _compact1Blocks; } }

    /// <summary>Active 8x8 blocks encoded in LogQuant + Compact1 Mode 1 (RawMulti).</summary>
    public long RawMultiBlocks { get { lock (_gate) return _rawMultiBlocks; } }

    /// <summary>Active 8x8 blocks encoded in LogQuant + Compact1 Mode 2 (E2Multi).</summary>
    public long E2MultiBlocks { get { lock (_gate) return _e2MultiBlocks; } }

    /// <summary>Number of active 8x8 luma HF (L0-L1) blocks sampled for quantization quality.</summary>
    public long LumaHfSamples { get { lock (_gate) return _lumaHfSamples; } }

    /// <summary>Mean effective quantization step in 8-bit LSBs across active luma HF (L0-L1) 8x8 blocks.</summary>
    public double LumaHfMeanStepLsb { get { lock (_gate) return _lumaHfSamples > 0 ? _lumaHfStepSum / _lumaHfSamples : 0.0; } }

    /// <summary>Median (p50) effective quantization step in 8-bit LSBs across active luma HF (L0-L1) 8x8 blocks.</summary>
    public double LumaHfP50StepLsb { get { lock (_gate) return QuantileLsb(_lumaHfLsbHist, _lumaHfSamples, 0.50); } }

    /// <summary>90th-percentile (p90) effective quantization step in 8-bit LSBs across active luma HF (L0-L1) 8x8 blocks.</summary>
    public double LumaHfP90StepLsb { get { lock (_gate) return QuantileLsb(_lumaHfLsbHist, _lumaHfSamples, 0.90); } }

    /// <summary>
    /// Estimated luma HF PSNR (dB) from the RMS effective quantization step size assuming
    /// uniform quantization variance <c>step^2 / 12</c> over 8-bit full scale (255).
    /// </summary>
    public double LumaHfEstimatedPsnrDb
    {
        get
        {
            lock (_gate)
            {
                if (_lumaHfSamples <= 0) return 0.0;
                var meanSq = _lumaHfStepSqSum / _lumaHfSamples;
                if (meanSq <= 1e-9) return 99.0;
                return Math.Clamp(10.0 * Math.Log10(12.0 * 255.0 * 255.0 / meanSq), 0.0, 99.0);
            }
        }
    }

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
            Array.Clear(_lumaHfLsbHist);
            _lumaHfSamples = 0;
            _lumaHfStepSum = 0.0;
            _lumaHfStepSqSum = 0.0;
            _streams = _totalBytes = _seqHeaderBytes = _blocks = _blockHeaderBytes = 0;
            _active8x8 = _codeWordBytes = _qScaleBytes = _payloadBytes = _signBytes = 0;
            _paddingBytes = _parseErrors = _subBlocks = _zeroPlaneSubBlocks = _nonZeroCoefficients = 0;
            _e2GammaPackedBits = _e2BestPackedBits = _e2GammaAlignedBits = 0;
            _e2GammaPackedBytes = _e2BestPackedBytes = _e2ModeBSubBlocks = 0;
            _logQuantCompact1Blocks = _compact1Blocks = _rawMultiBlocks = _e2MultiBlocks = 0;
        }
    }

    /// <summary>
    /// Accounts one packetized stream (the concatenated packets of one view for one frame).
    /// </summary>
    public void Add(ReadOnlySpan<byte> stream, bool logQuantCompact1 = false)
    {
        lock (_gate)
        {
            _streams++;
            _totalBytes += stream.Length;
            var pos = 0;
            var failed = false;
            SubbandRange[]? activeSubbands = null;
            var activeIsCdf53 = false;
            while (pos + 8 <= stream.Length)
            {
                var w0 = ReadU32(stream, pos);
                var w1 = ReadU32(stream, pos + 4);
                if ((w0 >> 31) != 0)
                {
                    var seqCode = (w1 >> 24) & 0x3u;
                    if (seqCode == 0 || seqCode == 1)
                    {
                        var seqW = (int)(w0 & 0x3FFFu) + 1;
                        var seqH = (int)((w0 >> 14) & 0x3FFFu) + 1;
                        var seq444 = ((w1 >> 26) & 0x1u) != 0;
                        activeIsCdf53 = seqCode == 1;
                        activeSubbands = GetOrBuildSubbandsLocked(seqW, seqH, seq444);
                    }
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

                var quantCode = (byte)(w1 & 0xFFu);
                var blockIndex = (int)(w1 >> 8);
                if (logQuantCompact1)
                    AccountBlockV2(stream.Slice(pos, size), ballot, quantCode, blockIndex, activeSubbands, activeIsCdf53);
                else
                    AccountBlock(stream.Slice(pos, size), ballot, quantCode, blockIndex, activeSubbands, activeIsCdf53);
                pos += size;
            }

            if (!failed && pos != stream.Length)
                _parseErrors++;
        }
    }

    private void AccountBlock(ReadOnlySpan<byte> block, ushort ballot, byte quantCode, int blockIndex, SubbandRange[]? subbands, bool isCdf53)
    {
        var n = BitOperations.PopCount(ballot);
        var isLumaHf = false;
        var blockBaseStepLsb = 0.0;
        if (subbands is not null && TryLookupSubband(subbands, blockIndex, out var sbInfo) &&
            sbInfo.Component == 0 && sbInfo.Level <= 1 && sbInfo.Band >= 1)
        {
            isLumaHf = true;
            blockBaseStepLsb = 255.0 * DecodeQuant(quantCode) * SynthesisBasisL2(sbInfo.Level, sbInfo.Band, isCdf53);
        }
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
            if (isLumaHf)
            {
                var qScaleCode = (qScaleByte >> 4) & 0xF;
                var stepLsb = blockBaseStepLsb * DecodeQuantScale(qScaleCode);
                _lumaHfSamples++;
                _lumaHfStepSum += stepLsb;
                _lumaHfStepSqSum += stepLsb * stepLsb;
                var bin = Math.Clamp((int)(stepLsb / LsbHistBinWidth), 0, LsbHistBins - 1);
                _lumaHfLsbHist[bin]++;
            }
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

    private static int ExpandActMaskToCodeWord(int actMask)
    {
        var m = actMask & 0xFF;
        m = (m | (m << 4)) & 0x0F0F;
        m = (m | (m << 2)) & 0x3333;
        m = (m | (m << 1)) & 0x5555;
        return m;
    }

    private static int ComputeRawPlaneBytes(int codeWord, int basePlanes)
    {
        var lsbs = codeWord & 0x5555;
        var msbs = codeWord & 0xAAAA;
        msbs |= msbs >> 1;
        return BitOperations.PopCount((uint)lsbs) + BitOperations.PopCount((uint)msbs) + basePlanes * 8;
    }

    private void AccountBlockV2(ReadOnlySpan<byte> block, ushort ballot, byte quantCode, int blockIndex, SubbandRange[]? subbands, bool isCdf53)
    {
        var n = BitOperations.PopCount(ballot);
        var isLumaHf = false;
        var blockBaseStepLsb = 0.0;
        if (subbands is not null && TryLookupSubband(subbands, blockIndex, out var sbInfo) &&
            sbInfo.Component == 0 && sbInfo.Level <= 1 && sbInfo.Band >= 1)
        {
            isLumaHf = true;
            blockBaseStepLsb = 255.0 * DecodeQuant(quantCode) * SynthesisBasisL2(sbInfo.Level, sbInfo.Band, isCdf53);
        }

        _blocks++;
        _logQuantCompact1Blocks++;
        _blockHeaderBytes += 8;
        _ballotHist[ballot]++;
        _active8x8 += n;

        if (10 > block.Length)
        {
            _parseErrors++;
            return;
        }

        var compact1Ballot = (ushort)(block[8] | (block[9] << 8));
        if ((compact1Ballot & ~ballot) != 0)
        {
            _parseErrors++;
            return;
        }

        Span<int> codeWords = stackalloc int[16];
        Span<int> basePlanes = stackalloc int[16];
        Span<int> payLens = stackalloc int[16];

        var hdrCursor = 10;
        var totalHdrBytes = 0;
        var activeIdx = 0;
        for (var bit = 0; bit < 16; bit++)
        {
            if (((ballot >> bit) & 1) == 0) continue;
            var isCompact1 = ((compact1Ballot >> bit) & 1) != 0;
            var hsz = isCompact1 ? 2 : 3;
            if (hdrCursor + hsz > block.Length)
            {
                _parseErrors++;
                return;
            }

            int cw, bp, qScaleCode;
            if (isCompact1)
            {
                var am = block[hdrCursor];
                qScaleCode = block[hdrCursor + 1] & 0xF;
                cw = ExpandActMaskToCodeWord(am);
                bp = 0;
                payLens[activeIdx] = BitOperations.PopCount(am);
                _compact1Blocks++;
            }
            else
            {
                cw = block[hdrCursor] | (block[hdrCursor + 1] << 8);
                var b2 = block[hdrCursor + 2];
                bp = b2 & 0xF;
                qScaleCode = (b2 >> 4) & 0xF;
                payLens[activeIdx] = ComputeRawPlaneBytes(cw, bp);
                _rawMultiBlocks++;
            }

            codeWords[activeIdx] = cw;
            basePlanes[activeIdx] = bp;

            var sideKey = (uint)(cw | (bp << 16) | (qScaleCode << 20));
            _sideHist[sideKey] = _sideHist.TryGetValue(sideKey, out var sc) ? sc + 1 : 1;

            if (isLumaHf)
            {
                var stepLsb = blockBaseStepLsb * DecodeQuantScaleV2(qScaleCode);
                _lumaHfSamples++;
                _lumaHfStepSum += stepLsb;
                _lumaHfStepSqSum += stepLsb * stepLsb;
                var bin = Math.Clamp((int)(stepLsb / LsbHistBinWidth), 0, LsbHistBins - 1);
                _lumaHfLsbHist[bin]++;
            }

            hdrCursor += hsz;
            totalHdrBytes += hsz;
            activeIdx++;
        }

        _codeWordBytes += 2 + Math.Max(0, totalHdrBytes - n);
        _qScaleBytes += n;

        var cursor = hdrCursor;
        long blockPayload = 0;
        long sharedSignBits = 0;
        for (var i = 0; i < n; i++)
        {
            var plen = payLens[i];
            if (cursor + plen > block.Length)
            {
                _parseErrors++;
                return;
            }

            var cw = codeWords[i];
            var bp = basePlanes[i];
            var subCursor = cursor;
            for (var sb = 0; sb < 8; sb++)
            {
                var planes = ((cw >> (2 * sb)) & 0x3) + bp;
                _subBlocks++;
                if (planes == 0)
                {
                    _zeroPlaneSubBlocks++;
                    continue;
                }
                var any = 0;
                for (var p = 0; p < planes; p++)
                {
                    var b = block[subCursor + p];
                    any |= b;
                    var lsbIdx = planes - 1 - p;
                    if (lsbIdx < MaxPlanes)
                    {
                        _planeBytes[lsbIdx]++;
                        _planeOnes[lsbIdx] += BitOperations.PopCount(b);
                        _planeHist[lsbIdx][b]++;
                    }
                }
                subCursor += planes;
                sharedSignBits += BitOperations.PopCount((uint)any);
            }
            cursor += plen;
            blockPayload += plen;
        }

        var signBytes = (sharedSignBits + 7) / 8;
        var used = hdrCursor + blockPayload + signBytes;
        var padding = block.Length - used;
        if (padding < 0 || padding >= 4)
            _parseErrors++;
        else
            _paddingBytes += padding;

        _payloadBytes += blockPayload;
        _signBytes += signBytes;
        _nonZeroCoefficients += sharedSignBits;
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
            if (_logQuantCompact1Blocks > 0)
            {
                var v2Tot = Math.Max(1L, _compact1Blocks + _rawMultiBlocks);
                sb.Append(inv, $" | v2 modes: compact1 {100.0 * _compact1Blocks / v2Tot:F0}% raw {100.0 * _rawMultiBlocks / v2Tot:F0}%");
            }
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
            if (_logQuantCompact1Blocks == 0)
            {
                sb.Append(inv, $"    E2 est on planes+signs ({raw / 1024.0:F0} KB): gamma packed {Save(_e2GammaPackedBytes)} ");
                sb.Append(inv, $"(stream {StreamSave(_e2GammaPackedBytes)}), gamma byte-aligned {Save((_e2GammaAlignedBits + 7) / 8)}, ");
                sb.Append(inv, $"best-of gamma/rice1 {Save(_e2BestPackedBytes)} (stream {StreamSave(_e2BestPackedBytes)}); ");
                sb.Append(inv, $"mode-b sub-blocks {(_subBlocks > 0 ? 100.0 * _e2ModeBSubBlocks / _subBlocks : 0.0):F0}%");
                sb.AppendLine();
            }
            sb.Append("    planes (LSB idx: share of plane bytes, byte-entropy bits, bit density) ");
            long planeTotal = 0;
            for (var i = 0; i < MaxPlanes; i++) planeTotal += _planeBytes[i];
            for (var i = 0; i < MaxPlanes; i++)
            {
                if (_planeBytes[i] == 0) continue;
                var density = _planeOnes[i] / (8.0 * _planeBytes[i]);
                sb.Append(inv, $"| {i}: {100.0 * _planeBytes[i] / Math.Max(1L, planeTotal):F0}% H{Entropy(_planeHist[i], _planeBytes[i]):F2} d{density:F2} ");
            }
            if (_lumaHfSamples > 0)
            {
                var meanLsb = _lumaHfStepSum / _lumaHfSamples;
                var p50Lsb = QuantileLsb(_lumaHfLsbHist, _lumaHfSamples, 0.50);
                var p90Lsb = QuantileLsb(_lumaHfLsbHist, _lumaHfSamples, 0.90);
                var meanSq = _lumaHfStepSqSum / _lumaHfSamples;
                var estPsnr = meanSq <= 1e-9 ? 99.0 : Math.Clamp(10.0 * Math.Log10(12.0 * 255.0 * 255.0 / meanSq), 0.0, 99.0);
                sb.AppendLine();
                sb.Append(inv, $"    qual (luma L0-L1 HF, {_lumaHfSamples} 8x8s): step mean {meanLsb:F2} p50 {p50Lsb:F2} p90 {p90Lsb:F2} LSB (est PSNR {estPsnr:F1} dB)");
            }

            return sb.ToString();
        }
    }

    /// <summary>Matches <c>PyroWave::decode_quant</c> in <c>pyrowave_common.hpp</c>.</summary>
    public static double DecodeQuant(byte quantCode)
    {
        var e = 4 - (quantCode >> 3);
        var m = quantCode & 0x7;
        return Math.ScaleB(8 + m, e - 3);
    }

    /// <summary>Matches v1 <c>decode_quant_scale</c> in <c>dwt_quant_scale.h</c>.</summary>
    public static double DecodeQuantScale(int qScaleCode) => (qScaleCode & 0xF) / 8.0 + 0.25;

    /// <summary>Matches LogQuant + Compact1 log-spaced <c>decode_quant_scale</c> (<c>0.5 * 2^(code/8)</c>, identity 1.0 at code 8).</summary>
    public static double DecodeQuantScaleV2(int qScaleCode) => 0.5 * Math.Pow(2.0, (qScaleCode & 0xF) / 8.0);

    /// <summary>
    /// Exact 2D wavelet synthesis impulse L2 norm for L0/L1 HF subbands matching <c>dwt.comp</c>/<c>idwt.comp</c>
    /// (CDF 9/7 with K=1.230174 rescaling; unscaled LeGall 5/3).
    /// </summary>
    public static double SynthesisBasisL2(int level, int band, bool isCdf53) => isCdf53
        ? (level == 0 ? (band < 3 ? 1.0383 : 0.7188) : (band < 3 ? 1.5575 : 1.0781))
        : (level == 0 ? (band < 3 ? 1.0113 : 0.5202) : (band < 3 ? 1.9881 : 1.0227));

    /// <summary>
    /// Fast header-only estimator of L0-L1 luma HF quantization quality (skips bitplanes and histograms)
    /// for lightweight closed-loop bitrate control even when debug codec accounting is disabled.
    /// </summary>
    public static bool TryEstimateStreamLumaHfPsnrDb(ReadOnlySpan<byte> stream, out double estPsnrDb, out double meanStepLsb, bool logQuantCompact1 = false)
    {
        estPsnrDb = 0.0;
        meanStepLsb = 0.0;
        SubbandRange[]? subbands = null;
        var isCdf53 = false;
        long samples = 0;
        double stepSum = 0.0;
        double stepSqSum = 0.0;

        var pos = 0;
        while (pos + 8 <= stream.Length)
        {
            var w0 = ReadU32(stream, pos);
            var w1 = ReadU32(stream, pos + 4);
            if ((w0 >> 31) != 0)
            {
                var seqCode = (w1 >> 24) & 0x3u;
                if (seqCode == 0 || seqCode == 1)
                {
                    var seqW = (int)(w0 & 0x3FFFu) + 1;
                    var seqH = (int)((w0 >> 14) & 0x3FFFu) + 1;
                    var seq444 = ((w1 >> 26) & 0x1u) != 0;
                    isCdf53 = seqCode == 1;
                    subbands = BuildSubbands(seqW, seqH, seq444);
                }
                pos += 8;
                continue;
            }

            var words = (int)((w0 >> 16) & 0xFFF);
            var size = words * 4;
            if (words < 2 || pos + size > stream.Length)
                break;

            if (subbands is not null)
            {
                var blockIndex = (int)(w1 >> 8);
                if (TryLookupSubband(subbands, blockIndex, out var sb) &&
                    sb.Component == 0 && sb.Level <= 1 && sb.Band >= 1)
                {
                    var n = BitOperations.PopCount((ushort)(w0 & 0xFFFF));
                    var baseStep = 255.0 * DecodeQuant((byte)(w1 & 0xFFu)) * SynthesisBasisL2(sb.Level, sb.Band, isCdf53);
                    if (logQuantCompact1)
                    {
                        var blockEnd = pos + size;
                        if (pos + 10 <= blockEnd)
                        {
                            var ballot = (ushort)(w0 & 0xFFFF);
                            var compact1Ballot = (ushort)(stream[pos + 8] | (stream[pos + 9] << 8));
                            var hdrPos = pos + 10;
                            for (var bit = 0; bit < 16; bit++)
                            {
                                if (((ballot >> bit) & 1) == 0) continue;
                                var isCompact1 = ((compact1Ballot >> bit) & 1) != 0;
                                var hsz = isCompact1 ? 2 : 3;
                                if (hdrPos + hsz > blockEnd) break;
                                var qsCode = isCompact1
                                    ? (stream[hdrPos + 1] & 0xF)
                                    : ((stream[hdrPos + 2] >> 4) & 0xF);
                                var stepLsb = baseStep * DecodeQuantScaleV2(qsCode);
                                samples++;
                                stepSum += stepLsb;
                                stepSqSum += stepLsb * stepLsb;
                                hdrPos += hsz;
                            }
                        }
                    }
                    else if (8 + 3 * n <= size)
                    {
                        var qScaleBase = pos + 8 + 2 * n;
                        for (var i = 0; i < n; i++)
                        {
                            var stepLsb = baseStep * DecodeQuantScale((stream[qScaleBase + i] >> 4) & 0xF);
                            samples++;
                            stepSum += stepLsb;
                            stepSqSum += stepLsb * stepLsb;
                        }
                    }
                }
            }
            pos += size;
        }

        if (samples <= 0) return false;
        meanStepLsb = stepSum / samples;
        var meanSq = stepSqSum / samples;
        estPsnrDb = meanSq <= 1e-9 ? 99.0 : Math.Clamp(10.0 * Math.Log10(12.0 * 255.0 * 255.0 / meanSq), 0.0, 99.0);
        return true;
    }

    private SubbandRange[] GetOrBuildSubbandsLocked(int width, int height, bool chroma444)
    {
        if (_cachedSubbands is not null && _cachedSubbandW == width && _cachedSubbandH == height && _cachedSubband444 == chroma444)
            return _cachedSubbands;

        _cachedSubbandW = width;
        _cachedSubbandH = height;
        _cachedSubband444 = chroma444;
        _cachedSubbands = BuildSubbands(width, height, chroma444);
        return _cachedSubbands;
    }

    private static SubbandRange[] BuildSubbands(int width, int height, bool chroma444)
    {
        const int decompositionLevels = 5;
        const int alignment = 1 << decompositionLevels;
        const int minImageSize = 4 << decompositionLevels;
        var alignedW = Math.Max((width + alignment - 1) & ~(alignment - 1), minImageSize);
        var alignedH = Math.Max((height + alignment - 1) & ~(alignment - 1), minImageSize);

        var list = new List<SubbandRange>(54);
        var offset = 0;
        for (var level = decompositionLevels - 1; level >= 0; level--)
        {
            var lw = Math.Max(1, (alignedW >> 1) >> level);
            var lh = Math.Max(1, (alignedH >> 1) >> level);
            var count = ((lw + 31) / 32) * ((lh + 31) / 32);
            for (var comp = 0; comp < 3; comp++)
            {
                if (level == 0 && comp != 0 && !chroma444)
                    continue;
                for (var band = level == decompositionLevels - 1 ? 0 : 1; band < 4; band++)
                {
                    list.Add(new SubbandRange(offset, offset + count, level, comp, band));
                    offset += count;
                }
            }
        }

        return list.ToArray();
    }

    private static bool TryLookupSubband(SubbandRange[] subbands, int blockIndex, out SubbandRange result)
    {
        int lo = 0, hi = subbands.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            var cur = subbands[mid];
            if (blockIndex < cur.StartBlock) hi = mid - 1;
            else if (blockIndex >= cur.EndBlock) lo = mid + 1;
            else { result = cur; return true; }
        }
        result = default;
        return false;
    }

    private static double QuantileLsb(long[] hist, long total, double quantile)
    {
        if (total <= 0) return 0.0;
        var target = (long)Math.Ceiling(total * quantile);
        if (target < 1) target = 1;
        long acc = 0;
        for (var i = 0; i < hist.Length; i++)
        {
            acc += hist[i];
            if (acc >= target)
                return (i + 0.5) * LsbHistBinWidth;
        }
        return (hist.Length - 0.5) * LsbHistBinWidth;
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
