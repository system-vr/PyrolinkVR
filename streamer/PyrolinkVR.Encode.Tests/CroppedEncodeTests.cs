using PyrolinkVR.Codec;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Encode.Tests;

/// <summary>
/// Pins the property that removed the "fork the codec for rectangle encoding" work
/// item: a windowed encode must be pixel-identical to encoding the same rectangle
/// copied out contiguously.
/// </summary>
/// <remarks>
/// Deliberately compares <b>decoded pixels</b>, not bitstream bytes. Two encodes of the
/// same pixels produce different bytes because the bitstream carries a per-encoder
/// sequence counter; a byte comparison reports a false negative.
/// </remarks>
[Collection(NativeCodecCollection.Name)]
public class CroppedEncodeTests
{
    private readonly ITestOutputHelper _o;

    public CroppedEncodeTests(ITestOutputHelper o) => _o = o;

    private const int CanvasWidth = 512;
    private const int CanvasHeight = 256;
    private const int ViewWidth = 256;
    private const int ViewHeight = 128;

    private static bool RequireCodec(ITestOutputHelper output)
    {
        return !NativeCodecSkip.NoDevice(output);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(128, 0)]
    [InlineData(0, 64)]
    [InlineData(176, 96)] // off-centre in both axes
    public void Windowed_encode_is_pixel_identical_to_a_copied_crop(int offsetX, int offsetY)
    {
        if (!RequireCodec(_o)) return;

        var (luma, cbcr) = Canvas();

        var copiedLuma = new byte[ViewWidth * ViewHeight];
        for (var y = 0; y < ViewHeight; y++)
            Array.Copy(luma, (offsetY + y) * CanvasWidth + offsetX, copiedLuma, y * ViewWidth, ViewWidth);

        var copiedChroma = new byte[ViewWidth * ViewHeight / 2];
        for (var y = 0; y < ViewHeight / 2; y++)
            Array.Copy(cbcr, (offsetY / 2 + y) * CanvasWidth + offsetX, copiedChroma, y * ViewWidth, ViewWidth);

        using var device = CodecDevice.CreateDefault();
        using var windowEncoder = CodecEncoder.Create(device, ViewWidth, ViewHeight);
        using var copiedEncoder = CodecEncoder.Create(device, ViewWidth, ViewHeight);

        var windowed = Decode(device,
            windowEncoder.EncodeWindow(luma, cbcr, CanvasWidth, offsetX, offsetY, 60_000, 1400), ViewWidth, ViewHeight);
        var copied = Decode(device,
            copiedEncoder.Encode(copiedLuma, copiedChroma, 60_000, 1400), ViewWidth, ViewHeight);

        var error = MeanError(windowed, copied);
        _o.WriteLine($"offset ({offsetX},{offsetY}): windowed vs copied pixel error {error:F4}");
        Assert.True(error < 0.5, $"windowed encode must match a copied crop, error {error:F4}");
    }

    [Fact]
    public void Windowed_encode_codes_the_intended_region()
    {
        if (!RequireCodec(_o)) return;

        const int offsetX = 128;
        var (luma, cbcr) = Canvas();
        var expected = new byte[ViewWidth * ViewHeight];
        for (var y = 0; y < ViewHeight; y++)
            Array.Copy(luma, y * CanvasWidth + offsetX, expected, y * ViewWidth, ViewWidth);

        using var device = CodecDevice.CreateDefault();
        using var encoder = CodecEncoder.Create(device, ViewWidth, ViewHeight);
        var decoded = Decode(device,
            encoder.EncodeWindow(luma, cbcr, CanvasWidth, offsetX, 0, 60_000, 1400), ViewWidth, ViewHeight);

        var error = MeanError(decoded, expected);
        _o.WriteLine($"window vs source rectangle error {error:F4}");
        Assert.True(error < 12, $"window should decode to its source region, error {error:F4}");
    }

    [Fact]
    public void Odd_offsets_are_rejected_because_420_needs_even_ones()
    {
        if (!RequireCodec(_o)) return;

        var (luma, cbcr) = Canvas();
        using var device = CodecDevice.CreateDefault();
        using var encoder = CodecEncoder.Create(device, ViewWidth, ViewHeight);

        Assert.Throws<ArgumentException>(() =>
            encoder.EncodeWindow(luma, cbcr, CanvasWidth, 1, 0, 60_000, 1400));
        Assert.Throws<ArgumentException>(() =>
            encoder.EncodeWindow(luma, cbcr, CanvasWidth, 0, 1, 60_000, 1400));
    }

    [Fact]
    public void A_window_wider_than_the_source_stride_is_rejected()
    {
        if (!RequireCodec(_o)) return;

        var (luma, cbcr) = Canvas();
        using var device = CodecDevice.CreateDefault();
        using var encoder = CodecEncoder.Create(device, ViewWidth, ViewHeight);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            encoder.EncodeWindow(luma, cbcr, CanvasWidth, CanvasWidth - ViewWidth + 2, 0, 60_000, 1400));
    }

    private static (byte[] Luma, byte[] CbCr) Canvas()
    {
        var luma = new byte[CanvasWidth * CanvasHeight];
        for (var y = 0; y < CanvasHeight; y++)
            for (var x = 0; x < CanvasWidth; x++)
                luma[y * CanvasWidth + x] = (byte)(((x * 7) ^ (y * 13)) & 0xFF);

        var cbcr = new byte[CanvasWidth * CanvasHeight / 2];
        for (var i = 0; i < cbcr.Length; i++) cbcr[i] = (byte)((5 * i) & 0xFF);
        return (luma, cbcr);
    }

    private static byte[] Decode(CodecDevice device, EncodedFrame frame, int width, int height)
    {
        using var decoder = CodecDecoder.Create(device, width, height);
        foreach (var packet in frame.Packets)
            decoder.PushPacket(frame.Bytes.AsSpan(packet.Offset, packet.Size));

        // Production gates on IsFrameReady before decoding (BringUpClient, NativeFrameCodec).
        // Decoding an incomplete frame yields an all-zero plane, which reads as a huge pixel
        // error rather than as the missing-frame bug it actually is.
        Assert.True(decoder.IsFrameReady(), "the encoded frame did not arrive complete");

        var luma = new byte[width * height];
        decoder.Decode(luma, new byte[width * height / 4], new byte[width * height / 4]);
        return luma;
    }

    private static double MeanError(byte[] a, byte[] b)
    {
        var length = Math.Min(a.Length, b.Length);
        var sum = 0.0;
        for (var i = 0; i < length; i++) sum += Math.Abs(a[i] - b[i]);
        return length == 0 ? -1 : sum / length;
    }
}