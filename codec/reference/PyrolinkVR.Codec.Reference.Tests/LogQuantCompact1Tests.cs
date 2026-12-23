using Xunit;

namespace PyrolinkVR.Codec.Reference.Tests;

public class LogQuantCompact1Tests
{
    [Fact]
    public void LogQuantScale_HasExactIdentityAtCode8AndMonotonicRoundTrip()
    {
        Assert.Equal(0.5, LogQuantCompact1.DecodeQuantScale(0), 6);
        Assert.Equal(1.0, LogQuantCompact1.DecodeQuantScale(LogQuantCompact1.IdentityQuantScaleCode), 12);

        double prev = 0.0;
        for (int code = 0; code < 16; code++)
        {
            double s = LogQuantCompact1.DecodeQuantScale(code);
            Assert.True(s > prev, $"Scale must increase strictly at code {code}");
            Assert.Equal(code, LogQuantCompact1.EncodeQuantScale(s));
            prev = s;
        }

        // Intermediate values round up so quantizer dynamic range never overflows.
        double mid = 0.5 * (LogQuantCompact1.DecodeQuantScale(4) + LogQuantCompact1.DecodeQuantScale(5));
        Assert.Equal(5, LogQuantCompact1.EncodeQuantScale(mid));
    }

    [Fact]
    public void ComputeQuantScale_EliminatesLowAmplitudeDeadbandAndNeverOverflows()
    {
        // Sub-unit peaks keep identity scale.
        LogQuantCompact1.ComputeQuantScale(0.75, out var subCode, out var subScale);
        Assert.Equal(LogQuantCompact1.IdentityQuantScaleCode, subCode);
        Assert.Equal(1.0, subScale, 12);

        // Previously 1.0..1.25 collapsed to e=0 (target=0.75) and zeroed the entire 8x8 block.
        foreach (double mw in new[] { 1.0, 1.05, 1.15, 1.24, 1.25, 1.9375, 2.06, 2.07, 4.06, 4.07, 31.9, 512.0, 4095.9 })
        {
            LogQuantCompact1.ComputeQuantScale(mw, out var code, out var scale);
            Assert.InRange(code, 0, 15);
            double scaled = mw * scale;
            Assert.True(scaled >= 1.0, $"mw={mw} collapsed below 1.0 (scaled={scaled}, code={code})");
            int expectedPlanes = Math.Max(1, Math.ILogB(mw - 0.0625) + 1);
            Assert.True(Math.Floor(scaled) < (1 << expectedPlanes),
                $"mw={mw} overflowed {expectedPlanes} bitplane(s): scaled={scaled}, code={code}");
        }
    }

    [Fact]
    public void EncodeDecodeBlock8x8_RoundTripsLosslesslyAcrossEdgeCases()
    {
        var cases = new (int[] Coeffs, int QScale)[]
        {
            (new int[64], 8),
            (BuildSparseHfBlock(), 6),
            (BuildMixedModeBlock(), 11),
            (BuildDenseHighMagBlock(), 15),
            (BuildExtremeBoundaryBlock(), 0),
        };

        var decoded = new int[64];
        foreach (var (coeffs, qs) in cases)
        {
            var encoded = LogQuantCompact1.EncodeBlock8x8(coeffs, qs, out var bitLen);
            LogQuantCompact1.DecodeBlock8x8(encoded, decoded, out var decQs, out var bitsConsumed);

            Assert.Equal(bitLen, bitsConsumed);
            Assert.Equal(coeffs, decoded);
            if (coeffs.Any(c => c != 0))
                Assert.Equal(qs, decQs);
        }
    }

    [Fact]
    public void EncodeBlock8x8_BeatsV1BitCostOnSparseWaveletBlocks()
    {
        var sparse = BuildSparseHfBlock();
        var v1Bits = LogQuantCompact1.ComputeV1BlockBitCost(sparse);
        _ = LogQuantCompact1.EncodeBlock8x8(sparse, quantScaleCode: 6, out var v2Bits);

        // Expect clear E1 + E2 savings (> 10%) on typical sparse peripheral L0/L1 HF blocks.
        Assert.True(v2Bits < v1Bits * 0.90, $"Expected >10% savings vs v1 ({v1Bits} bits), got v2={v2Bits} bits");
    }

    private static int[] BuildSparseHfBlock()
    {
        var c = new int[64];
        c[1] = 1;
        c[3] = -1;
        c[18] = -9;
        c[36] = 10;
        c[48] = 1;
        return c;
    }

    private static int[] BuildMixedModeBlock()
    {
        var c = new int[64];
        c[0] = 3; c[1] = -2; c[3] = 1; c[6] = -1; c[7] = 4;
        c[16] = -7; c[17] = 1; c[20] = 2; c[21] = -1;
        return c;
    }

    private static int[] BuildDenseHighMagBlock()
    {
        var c = new int[64];
        for (int i = 0; i < 64; i++)
            c[i] = ((i & 1) == 0 ? 1 : -1) * ((i * 37) % 1023 + 1);
        return c;
    }

    private static int[] BuildExtremeBoundaryBlock()
    {
        var c = new int[64];
        c[0] = 32767;
        c[1] = -32767;
        c[2] = 1;
        c[3] = -1;
        c[4] = 2;
        c[5] = -2;
        return c;
    }
}
