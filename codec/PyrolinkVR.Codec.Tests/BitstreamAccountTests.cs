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
}
