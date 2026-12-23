using System.Numerics;

namespace PyrolinkVR.Codec.Reference;

/// <summary>
/// Archived offline per-4x2 sub-block entropy mode selector prototype (not used on the active GPU wire path,
/// which uses 128-way parallel <c>Compact1</c> via <c>compact1_ballot</c>; see <c>docs/bitstream-logquant-compact1-spec.md</c>).
/// </summary>
public enum SubBlockEntropyMode : byte
{
    /// <summary>Raw bitplanes + sign bits (identical to standard PyroWave; worst-case fallback).</summary>
    RawBitplanes = 0,

    /// <summary>Archived prototype: 8-bit significance bitmap + Elias-gamma positive magnitudes + sign bits.</summary>
    EliasGamma = 1,

    /// <summary>Archived prototype: 8-bit significance bitmap + Golomb-Rice (k = 1) positive magnitudes + sign bits.</summary>
    Rice1 = 2,
}

/// <summary>
/// Reference helpers for PyroWave LogQuant + archived offline entropy prototype:
/// <list type="bullet">
///   <item><b>Normative (active wire spec):</b> Log-spaced per-8x8 quant scale <c>0.5 * 2^(code / 8.0)</c> (exact <c>1.0</c> at <c>code = 8</c>) via <see cref="DecodeQuantScale"/> / <see cref="EncodeQuantScale"/>.</item>
///   <item><b>Archived prototype (not on GPU wire path):</b> <see cref="EncodeBlock8x8"/> / <see cref="DecodeBlock8x8"/> implement an earlier serial Elias-Gamma / Rice-1 experiment superseded by GPU-parallel <c>Compact1</c> (<c>compact1_ballot</c>).</item>
/// </list>
/// </summary>
public static class LogQuantCompact1
{
    /// <summary>Quant scale code that evaluates to exact <c>1.0</c> (<c>0.5 * 2^(8/8)</c>).</summary>
    public const int IdentityQuantScaleCode = 8;

    /// <summary>
    /// Decodes a 4-bit log-spaced quant scale code [0..15] into [0.50, ~1.834] with uniform 9.05% steps
    /// and exact identity (<c>1.0</c>) at <see cref="IdentityQuantScaleCode"/>.
    /// </summary>
    public static double DecodeQuantScale(int code)
    {
        var c = Math.Clamp(code, 0, 15);
        return 0.5 * Math.Pow(2.0, c / 8.0);
    }

    /// <summary>
    /// Encodes a quant scale into [0..15] rounding up so the quantizer dynamic range never overflows.
    /// </summary>
    public static int EncodeQuantScale(double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0.5)
            return 0;
        var s = Math.Clamp(scale, 0.5, DecodeQuantScale(15));
        var raw = Math.Ceiling(Math.Log2(s * 2.0) * 8.0 - 1e-12);
        return Math.Clamp((int)raw, 0, 15);
    }

    /// <summary>
    /// Mirrors <c>compute_quant_scale()</c> in <c>shaders/wavelet_quant.comp</c> under <c>LOGQUANT_COMPACT1</c>:
    /// eliminates the <c>1.0..1.25</c> zero-out deadband (<c>e &gt;= 1</c>) and tightens headroom to <c>0.0625</c>.
    /// </summary>
    public static void ComputeQuantScale(double maxWaveTexels, out int quantCode, out double quantScale)
    {
        if (!double.IsFinite(maxWaveTexels) || maxWaveTexels < 1.0)
        {
            quantCode = IdentityQuantScaleCode;
            quantScale = 1.0;
            return;
        }
        var x = maxWaveTexels - 0.0625;
        var e = Math.Max(1, Math.ILogB(x) + 1);
        var targetMax = (double)(1 << e) - 0.0625;
        quantCode = EncodeQuantScale(maxWaveTexels / targetMax);
        quantScale = 1.0 / DecodeQuantScale(quantCode);
    }

    /// <summary>
    /// Encodes one 8x8 quantized wavelet block (64 signed integer coefficients, arranged as 8 sub-blocks
    /// of 8 coefficients) using LogQuant + Compact1 E1 + E2 coding.
    /// </summary>
    public static byte[] EncodeBlock8x8(ReadOnlySpan<int> coeffs64, int quantScaleCode, out int bitLength)
    {
        if (coeffs64.Length != 64)
            throw new ArgumentException("Expected 64 coefficients for an 8x8 block.", nameof(coeffs64));

        var writer = new BitWriter();
        Span<int> sbPlanes = stackalloc int[8];
        var activityMask = 0;
        var maxPlanes = 0;

        for (var sb = 0; sb < 8; sb++)
        {
            var maxMag = 0;
            var baseIdx = sb * 8;
            for (var j = 0; j < 8; j++)
            {
                var m = Math.Abs(coeffs64[baseIdx + j]);
                if (m > maxMag) maxMag = m;
            }
            var planes = maxMag > 0 ? (32 - BitOperations.LeadingZeroCount((uint)maxMag)) : 0;
            sbPlanes[sb] = planes;
            if (planes > 0)
            {
                activityMask |= 1 << sb;
                if (planes > maxPlanes) maxPlanes = planes;
            }
        }

        // E1 header: 8-bit activity mask (0 => empty 8x8 block, 1 byte total).
        writer.WriteBits((uint)activityMask, 8);
        if (activityMask == 0)
        {
            bitLength = writer.BitLength;
            return writer.ToArray();
        }

        var basePlanes = Math.Max(0, maxPlanes - 3);
        writer.WriteBits((uint)Math.Clamp(quantScaleCode, 0, 15), 4);
        writer.WriteBits((uint)Math.Clamp(basePlanes, 0, 15), 4);

        Span<int> effPlanes = stackalloc int[8];
        for (var sb = 0; sb < 8; sb++)
        {
            if ((activityMask & (1 << sb)) == 0)
            {
                effPlanes[sb] = 0;
                continue;
            }
            var ep = Math.Max(sbPlanes[sb], basePlanes);
            var delta = Math.Clamp(ep - basePlanes, 0, 3);
            effPlanes[sb] = basePlanes + delta;
            writer.WriteBits((uint)delta, 2);
        }

        // E2 payload per active 4x2 sub-block.
        for (var sb = 0; sb < 8; sb++)
        {
            if ((activityMask & (1 << sb)) == 0)
                continue;

            var ep = effPlanes[sb];
            var sub = coeffs64.Slice(sb * 8, 8);
            var sigMask = 0;
            var nonZero = 0;
            var gammaMagBits = 0;
            var riceMagBits = 0;

            for (var j = 0; j < 8; j++)
            {
                var m = Math.Abs(sub[j]);
                if (m == 0) continue;
                sigMask |= 1 << j;
                nonZero++;
                gammaMagBits += 2 * (32 - BitOperations.LeadingZeroCount((uint)m)) - 1;
                riceMagBits += ((m - 1) >> 1) + 2;
            }

            var rawCost = ep * 8 + nonZero;
            var gammaCost = 8 + gammaMagBits + nonZero;
            var riceCost = 8 + riceMagBits + nonZero;

            var mode = rawCost <= gammaCost && rawCost <= riceCost
                ? SubBlockEntropyMode.RawBitplanes
                : gammaCost <= riceCost
                    ? SubBlockEntropyMode.EliasGamma
                    : SubBlockEntropyMode.Rice1;

            writer.WriteBits((uint)mode, 2);

            if (mode == SubBlockEntropyMode.RawBitplanes)
            {
                for (var p = ep - 1; p >= 0; p--)
                {
                    uint planeByte = 0;
                    for (var j = 0; j < 8; j++)
                    {
                        if (((Math.Abs(sub[j]) >> p) & 1) != 0)
                            planeByte |= 1u << j;
                    }
                    writer.WriteBits(planeByte, 8);
                }
                for (var j = 0; j < 8; j++)
                {
                    if (sub[j] != 0)
                        writer.WriteBit(sub[j] < 0 ? 1u : 0u);
                }
            }
            else if (mode == SubBlockEntropyMode.EliasGamma)
            {
                writer.WriteBits((uint)sigMask, 8);
                for (var j = 0; j < 8; j++)
                {
                    var m = Math.Abs(sub[j]);
                    if (m == 0) continue;
                    writer.WriteEliasGamma((uint)m);
                    writer.WriteBit(sub[j] < 0 ? 1u : 0u);
                }
            }
            else
            {
                writer.WriteBits((uint)sigMask, 8);
                for (var j = 0; j < 8; j++)
                {
                    var m = Math.Abs(sub[j]);
                    if (m == 0) continue;
                    writer.WriteRice1((uint)m);
                    writer.WriteBit(sub[j] < 0 ? 1u : 0u);
                }
            }
        }

        bitLength = writer.BitLength;
        return writer.ToArray();
    }

    /// <summary>
    /// Decodes a LogQuant + Compact1 8x8 block produced by <see cref="EncodeBlock8x8"/>.
    /// </summary>
    public static void DecodeBlock8x8(ReadOnlySpan<byte> payload, Span<int> coeffs64, out int quantScaleCode, out int bitsConsumed)
    {
        if (coeffs64.Length != 64)
            throw new ArgumentException("Expected 64-element destination span.", nameof(coeffs64));

        coeffs64.Clear();
        var reader = new BitReader(payload);
        var activityMask = (int)reader.ReadBits(8);
        if (activityMask == 0)
        {
            quantScaleCode = 0;
            bitsConsumed = reader.BitsRead;
            return;
        }

        quantScaleCode = (int)reader.ReadBits(4);
        var basePlanes = (int)reader.ReadBits(4);

        Span<int> effPlanes = stackalloc int[8];
        for (var sb = 0; sb < 8; sb++)
        {
            if ((activityMask & (1 << sb)) != 0)
                effPlanes[sb] = basePlanes + (int)reader.ReadBits(2);
        }

        Span<int> mags = stackalloc int[8];
        for (var sb = 0; sb < 8; sb++)
        {
            if ((activityMask & (1 << sb)) == 0)
                continue;

            var ep = effPlanes[sb];
            var mode = (SubBlockEntropyMode)reader.ReadBits(2);
            var dst = coeffs64.Slice(sb * 8, 8);

            if (mode == SubBlockEntropyMode.RawBitplanes)
            {
                mags.Clear();
                for (var p = ep - 1; p >= 0; p--)
                {
                    var planeByte = (int)reader.ReadBits(8);
                    for (var j = 0; j < 8; j++)
                    {
                        if (((planeByte >> j) & 1) != 0)
                            mags[j] |= 1 << p;
                    }
                }
                for (var j = 0; j < 8; j++)
                {
                    if (mags[j] > 0)
                        dst[j] = reader.ReadBit() != 0 ? -mags[j] : mags[j];
                }
            }
            else if (mode == SubBlockEntropyMode.EliasGamma)
            {
                var sigMask = (int)reader.ReadBits(8);
                for (var j = 0; j < 8; j++)
                {
                    if (((sigMask >> j) & 1) == 0) continue;
                    var mag = (int)reader.ReadEliasGamma();
                    dst[j] = reader.ReadBit() != 0 ? -mag : mag;
                }
            }
            else if (mode == SubBlockEntropyMode.Rice1)
            {
                var sigMask = (int)reader.ReadBits(8);
                for (var j = 0; j < 8; j++)
                {
                    if (((sigMask >> j) & 1) == 0) continue;
                    var mag = (int)reader.ReadRice1();
                    dst[j] = reader.ReadBit() != 0 ? -mag : mag;
                }
            }
            else
            {
                throw new InvalidDataException($"Unsupported LogQuant + Compact1 sub-block entropy mode: {(int)mode}");
            }
        }

        bitsConsumed = reader.BitsRead;
    }

    /// <summary>
    /// Computes the exact Bitstream v1 bit cost (24-bit codeword+qscale + raw planes + sign bits) for
    /// an 8x8 block so tests and diagnostics can measure exact E1+E2 savings.
    /// </summary>
    public static int ComputeV1BlockBitCost(ReadOnlySpan<int> coeffs64)
    {
        if (coeffs64.Length != 64)
            throw new ArgumentException("Expected 64 coefficients.", nameof(coeffs64));

        Span<int> sbPlanes = stackalloc int[8];
        var maxPlanes = 0;
        var nonZero = 0;
        for (var sb = 0; sb < 8; sb++)
        {
            var maxMag = 0;
            for (var j = 0; j < 8; j++)
            {
                var m = Math.Abs(coeffs64[sb * 8 + j]);
                if (m > 0) nonZero++;
                if (m > maxMag) maxMag = m;
            }
            var planes = maxMag > 0 ? (32 - BitOperations.LeadingZeroCount((uint)maxMag)) : 0;
            sbPlanes[sb] = planes;
            if (planes > maxPlanes) maxPlanes = planes;
        }
        if (nonZero == 0) return 0;

        var basePlanes = Math.Max(0, maxPlanes - 3);
        var planeBytes = 0;
        for (var sb = 0; sb < 8; sb++)
            planeBytes += Math.Max(sbPlanes[sb], basePlanes);

        return 24 + planeBytes * 8 + nonZero;
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = new(64);
        private int _bitPos;

        public int BitLength => _bitPos;

        public void WriteBit(uint bit)
        {
            var byteIdx = _bitPos >> 3;
            var bitOff = _bitPos & 7;
            if (byteIdx >= _bytes.Count)
                _bytes.Add(0);
            if ((bit & 1u) != 0)
                _bytes[byteIdx] |= (byte)(1 << bitOff);
            _bitPos++;
        }

        public void WriteBits(uint value, int count)
        {
            for (var i = 0; i < count; i++)
                WriteBit((value >> i) & 1u);
        }

        public void WriteEliasGamma(uint positiveValue)
        {
            var k = 31 - BitOperations.LeadingZeroCount(positiveValue);
            for (var i = 0; i < k; i++)
                WriteBit(0u);
            WriteBit(1u);
            for (var i = k - 1; i >= 0; i--)
                WriteBit((positiveValue >> i) & 1u);
        }

        public void WriteRice1(uint positiveValue)
        {
            var shifted = positiveValue - 1u;
            var q = shifted >> 1;
            var r = shifted & 1u;
            for (uint i = 0; i < q; i++)
                WriteBit(0u);
            WriteBit(1u);
            WriteBit(r);
        }

        public byte[] ToArray() => _bytes.ToArray();
    }

    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _bitPos;

        public BitReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _bitPos = 0;
        }

        public int BitsRead => _bitPos;

        public uint ReadBit()
        {
            var byteIdx = _bitPos >> 3;
            if (byteIdx >= _data.Length)
                throw new InvalidDataException("Unexpected end of LogQuant + Compact1 payload.");
            var bit = (uint)((_data[byteIdx] >> (_bitPos & 7)) & 1);
            _bitPos++;
            return bit;
        }

        public uint ReadBits(int count)
        {
            uint v = 0;
            for (var i = 0; i < count; i++)
                v |= ReadBit() << i;
            return v;
        }

        public uint ReadEliasGamma()
        {
            var k = 0;
            while (ReadBit() == 0u)
            {
                k++;
                if (k > 30)
                    throw new InvalidDataException("Invalid Elias-gamma prefix length.");
            }
            uint val = 1u << k;
            for (var i = k - 1; i >= 0; i--)
                val |= ReadBit() << i;
            return val;
        }

        public uint ReadRice1()
        {
            uint q = 0;
            while (ReadBit() == 0u)
            {
                q++;
                if (q > 65536u)
                    throw new InvalidDataException("Invalid Rice-1 quotient length.");
            }
            var r = ReadBit();
            return (q << 1) + r + 1u;
        }
    }
}
