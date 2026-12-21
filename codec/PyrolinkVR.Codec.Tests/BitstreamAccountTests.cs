using PyrolinkVR.Codec;
using Xunit;

namespace PyrolinkVR.Codec.Tests;

public class BitstreamAccountTests
{
    /// <summary>
    /// One 32x32 block with a single active 8x8: sub-block 0 carries two bitplanes holding
    /// [0,0,0,1,0,0,2,1] (the worked example from the entropy plan), every other sub-block has
    /// zero planes. Followed by a start-of-frame header in front.
    /// </summary>
    private static byte[] BuildStream()
    {
        var bytes = new List<byte>();

        // 8 B start-of-frame header: extended bit (bit 31 of the first u32) set.
        bytes.AddRange(new byte[] { 0x1F, 0x00, 0x1F, 0x80, 0x01, 0x00, 0x00, 0x00 });

        // 8 B block header: ballot = 0x0001, payload_words = 4 (16 B), sequence 0, not extended,
        // quant_code 0, block_index 0.
        bytes.AddRange(new byte[] { 0x01, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00 });

        // CodeWords[0]: sub-block 0 plane delta = 2 -> 0x0002. QScale[0]: base planes 0.
        bytes.AddRange(new byte[] { 0x02, 0x00 });
        bytes.Add(0x00);

        // Two bitplanes, MSB first. mags = [0,0,0,1,0,0,2,1]:
        //   plane MSB (bit 1): element 6 -> 0x40
        //   plane LSB (bit 0): elements 3 and 7 -> 0x88
        bytes.AddRange(new byte[] { 0x40, 0x88 });

        // Three non-zero coefficients -> one sign byte, then 2 B of alignment padding.
        bytes.Add(0x05);
        bytes.AddRange(new byte[] { 0x00, 0x00 });
        return bytes.ToArray();
    }

    [Fact]
    public void Accounts_header_codeword_payload_sign_and_padding_bytes()
    {
        var account = new BitstreamAccount();
        account.Add(BuildStream());

        Assert.Equal(0, account.ParseErrors);
        Assert.Equal(1, account.Streams);
        Assert.Equal(24, account.TotalBytes);
        Assert.Equal(8, account.SequenceHeaderBytes);
        Assert.Equal(1, account.Blocks);
        Assert.Equal(8, account.BlockHeaderBytes);
        Assert.Equal(1, account.Active8x8Blocks);
        Assert.Equal(2, account.CodeWordBytes);
        Assert.Equal(1, account.QScaleBytes);
        Assert.Equal(2, account.PayloadBytes);
        Assert.Equal(1, account.SignBytes);
        Assert.Equal(2, account.PaddingBytes);
        Assert.Equal(3, account.NonZeroCoefficients);
        Assert.Equal(8, account.SubBlocks);
        Assert.Equal(7, account.ZeroPlaneSubBlocks);
        Assert.Equal(1, account.PlaneBytes(0));
        Assert.Equal(1, account.PlaneBytes(1));
        Assert.Equal(0.0, account.SideEntropyBitsPer8x8(), 6);
        Assert.Equal(0.0, account.BallotEntropyBitsPerBlock(), 6);
    }

    [Fact]
    public void Estimates_adaptive_coder_cost_for_the_worked_example()
    {
        var account = new BitstreamAccount();
        account.Add(BuildStream());

        // Raw: 2 planes * 8 + 3 signs = 19 bits -> 3 B (payload 2 + signs 1).
        Assert.Equal(3, account.RawCoefficientBytes);

        // Significance bitmap (8) + gamma(1)+gamma(2)+gamma(1) = 5 + 3 signs = 16 bits -> 2 B.
        Assert.Equal(2, account.E2GammaPackedBytes);
        Assert.Equal(2, account.E2GammaAlignedBytes);
        Assert.Equal(1, account.E2ModeBSubBlocks);

        // Rice-1 would cost 8 + 6 + 3 = 17 bits, so best-of equals gamma here.
        Assert.Equal(2, account.E2BestPackedBytes);
    }

    [Fact]
    public void Dense_uniform_sub_block_keeps_the_raw_layout()
    {
        // [7,7,7,7,7,7,7,7]: 3 planes of 0xFF, raw 24 + 8 = 32 bits; gamma 8 + 8*5 + 8 = 56 bits.
        var bytes = new List<byte>();
        bytes.AddRange(new byte[] { 0x01, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00 });
        bytes.AddRange(new byte[] { 0x03, 0x00 }); // sub-block 0 delta 3
        bytes.Add(0x00);
        bytes.AddRange(new byte[] { 0xFF, 0xFF, 0xFF });
        bytes.Add(0xFF); // 8 signs -> 1 byte
        bytes.Add(0x00); // size 8 + 3 + 3 + 1 = 15 -> 1 B padding to 16 B = 4 words

        var account = new BitstreamAccount();
        account.Add(bytes.ToArray());

        Assert.Equal(0, account.ParseErrors);
        Assert.Equal(4, account.RawCoefficientBytes);
        Assert.Equal(0, account.E2ModeBSubBlocks);
        Assert.Equal(4, account.E2GammaPackedBytes);
    }

    [Fact]
    public void Reports_truncated_and_inconsistent_blocks_as_parse_errors()
    {
        var stream = BuildStream();

        var truncated = new BitstreamAccount();
        truncated.Add(stream.AsSpan(0, stream.Length - 4));
        Assert.True(truncated.ParseErrors > 0);

        // Claim 3 words (12 B) for a block that needs 14 B of content: padding goes negative.
        var lying = (byte[])stream.Clone();
        lying[10] = 0x03;
        var inconsistent = new BitstreamAccount();
        inconsistent.Add(lying);
        Assert.True(inconsistent.ParseErrors > 0);
    }

    [Fact]
    public void Report_and_reset_round_trip()
    {
        var account = new BitstreamAccount();
        account.Add(BuildStream());
        var report = account.FormatReport("focus");
        Assert.Contains("focus:", report);
        Assert.Contains("E2 est", report);
        Assert.DoesNotContain("PARSE-ERRORS", report);

        account.Reset();
        Assert.Equal(0, account.TotalBytes);
        Assert.Equal(0, account.Blocks);
    }

    [Fact]
    public void Measures_luma_hf_quant_step_and_estimated_psnr()
    {
        Assert.Equal(1.0 / 512.0, BitstreamAccount.DecodeQuant(104), 10);
        Assert.Equal(1.0 / 256.0, BitstreamAccount.DecodeQuant(96), 10);
        Assert.Equal(1.0, BitstreamAccount.DecodeQuantScale(6), 10);

        static byte[] BuildTestStream(uint seqCode, byte hlQuant, byte hhQuant)
        {
            var dst = new List<byte>();
            // Sequence header: width=128 (127), height=128 (127 << 14), extended=1 (bit 31), total_blocks=51, seqCode (0=CDF9/7, 1=CDF5/3), 4:2:0.
            uint seqW0 = 127u | (127u << 14) | (1u << 31);
            uint seqW1 = 51u | ((seqCode & 0x3u) << 24);
            dst.AddRange(BitConverter.GetBytes(seqW0));
            dst.AddRange(BitConverter.GetBytes(seqW1));

            static void AppendZeroPayloadBlock(List<byte> buf, ushort ballot, byte quantCode, int blockIndex, byte qScaleCode)
            {
                int n = System.Numerics.BitOperations.PopCount(ballot);
                int contentBytes = 8 + 3 * n;
                int words = (contentBytes + 3) / 4;
                int pad = words * 4 - contentBytes;
                uint w0 = (uint)ballot | ((uint)words << 16);
                uint w1 = (uint)quantCode | ((uint)blockIndex << 8);
                buf.AddRange(BitConverter.GetBytes(w0));
                buf.AddRange(BitConverter.GetBytes(w1));
                for (int i = 0; i < n; i++) buf.AddRange(new byte[] { 0x00, 0x00 });
                for (int i = 0; i < n; i++) buf.Add((byte)((qScaleCode & 0xF) << 4));
                for (int i = 0; i < pad; i++) buf.Add(0x00);
            }

            AppendZeroPayloadBlock(dst, ballot: 0x00FF, quantCode: hlQuant, blockIndex: 39, qScaleCode: 6);
            AppendZeroPayloadBlock(dst, ballot: 0x0003, quantCode: hhQuant, blockIndex: 47, qScaleCode: 6);
            return dst.ToArray();
        }

        // CDF 9/7 (seqCode=0): 8x L0 HL (qc=96 -> 1.007 LSB) + 2x L0 HH (qc=80 -> 2.073 LSB).
        var cdf97Bytes = BuildTestStream(seqCode: 0, hlQuant: 96, hhQuant: 80);
        var account = new BitstreamAccount();
        account.Add(cdf97Bytes);

        Assert.Equal(0, account.ParseErrors);
        Assert.Equal(10, account.LumaHfSamples);
        Assert.InRange(account.LumaHfMeanStepLsb, 1.20, 1.24);
        Assert.InRange(account.LumaHfP50StepLsb, 0.95, 1.15);
        Assert.InRange(account.LumaHfP90StepLsb, 1.95, 2.15);
        Assert.InRange(account.LumaHfEstimatedPsnrDb, 56.2, 57.2);

        Assert.True(BitstreamAccount.TryEstimateStreamLumaHfPsnrDb(cdf97Bytes, out var fastPsnr97, out var fastMean97));
        Assert.Equal(account.LumaHfMeanStepLsb, fastMean97, 6);
        Assert.Equal(account.LumaHfEstimatedPsnrDb, fastPsnr97, 6);

        var report = account.FormatReport("focus");
        Assert.Contains("qual (luma L0-L1 HF, 10 8x8s):", report);
        Assert.Contains("est PSNR", report);

        // CDF 5/3 (seqCode=1): 8x L0 HL (qc=96 -> 1.034 LSB) + 2x L0 HH (qc=88 -> 1.432 LSB).
        account.Reset();
        Assert.Equal(0, account.LumaHfSamples);
        Assert.Equal(0.0, account.LumaHfMeanStepLsb);

        var cdf53Bytes = BuildTestStream(seqCode: 1, hlQuant: 96, hhQuant: 88);
        account.Add(cdf53Bytes);
        Assert.Equal(0, account.ParseErrors);
        Assert.Equal(10, account.LumaHfSamples);
        Assert.InRange(account.LumaHfMeanStepLsb, 1.10, 1.13);
        Assert.InRange(account.LumaHfEstimatedPsnrDb, 57.4, 58.4);
        Assert.True(BitstreamAccount.TryEstimateStreamLumaHfPsnrDb(cdf53Bytes, out var fastPsnr53, out var fastMean53));
        Assert.Equal(account.LumaHfMeanStepLsb, fastMean53, 6);
        Assert.Equal(account.LumaHfEstimatedPsnrDb, fastPsnr53, 6);
    }

    [Fact]
    public void LogQuantCompact1_AccountsCompact1AndRawModesAndMatchesFastPsnrEstimator()
    {
        // Synthetic fast 128-way LogQuant + Compact1 stream (128x128 4:2:0 CDF 5/3) with one L0 HL block (blockIndex=39)
        // carrying 2 active 8x8 blocks: block 0 Compact1 (2 B header, qs=8->1.0) and block 2 RawMulti (3 B header, qs=8->1.0).
        var bytes = new List<byte>();
        void WriteU32(uint v)
        {
            bytes.Add((byte)(v & 0xFF));
            bytes.Add((byte)((v >> 8) & 0xFF));
            bytes.Add((byte)((v >> 16) & 0xFF));
            bytes.Add((byte)((v >> 24) & 0xFF));
        }

        // Sequence header: 128x128 4:2:0 CDF 5/3 (seqCode=1), total_blocks=51
        WriteU32(0x80000000u | 127u | (127u << 14));
        WriteU32((1u << 24) | 51u);

        // 32x32 block: ballot=0x0005 (blocks 0 and 2 active), compact1_ballot=0x0001 (block 0 Compact1), quantCode=96, blockIndex=39
        // header: 8 B + 2 B compact1_ballot + [actMask=0x03, qs=8] (2 B) + [cw=0x0002, qb=0|qs=8<<4] (3 B) = 15 B
        // planes: block 0 [0x01, 0x03] (2 B, 3 nz signs) + block 2 [0x01, 0x01] (2 B, 1 nz sign) = 4 B
        // signs: 4 bits -> 1 B; total = 20 B (5 words, 0 pad)
        WriteU32(0x0005u | (5u << 16));
        WriteU32(96u | (39u << 8));
        bytes.Add(0x01); bytes.Add(0x00); // compact1_ballot = 0x0001
        bytes.Add(0x03); bytes.Add(0x08); // block 0 Compact1 header
        bytes.Add(0x02); bytes.Add(0x00); bytes.Add(0x80); // block 2 RawMulti header
        bytes.Add(0x01); bytes.Add(0x03); // block 0 planes
        bytes.Add(0x01); bytes.Add(0x01); // block 2 planes
        bytes.Add(0x05); // 4 shared sign bits

        var stream = bytes.ToArray();
        var account = new BitstreamAccount();
        account.Add(stream, logQuantCompact1: true);

        Assert.Equal(0, account.ParseErrors);
        Assert.Equal(1, account.LogQuantCompact1Blocks);
        Assert.Equal(1, account.Compact1Blocks);
        Assert.Equal(1, account.RawMultiBlocks);
        Assert.Equal(0, account.E2MultiBlocks);
        Assert.Equal(2, account.LumaHfSamples);
        Assert.Equal(1.0, BitstreamAccount.DecodeQuantScaleV2(8), 12);
        Assert.True(BitstreamAccount.TryEstimateStreamLumaHfPsnrDb(stream, out var fastPsnr, out var fastMean, logQuantCompact1: true));
        Assert.Equal(account.LumaHfMeanStepLsb, fastMean, 6);
        Assert.Equal(account.LumaHfEstimatedPsnrDb, fastPsnr, 6);
        var report = account.FormatReport("periph");
        Assert.Contains("v2 modes: compact1 50% raw 50%", report);
        Assert.DoesNotContain("-100.0%", report);
    }
}
