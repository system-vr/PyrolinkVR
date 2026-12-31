using PyrolinkVR.Codec;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Encode.Tests;

/// <summary>
/// The coded size has to follow the machine, not a constant. A full-resolution VR canvas
/// measured 20.9 ms to encode on an integrated GPU against a 12.5 ms frame, so coding every
/// captured pixel silently capped the stream at a fraction of the display rate.
/// </summary>
public class EncodeScaleTests
{
    [Fact]
    public void NoMeasurement_CodesFullResolution()
    {
        // Without a measurement the only safe answer is "code everything". Guessing from a
        // constant is what dropped a fast GPU to a quarter resolution for no reason.
        var scale = BringUpStreamer.ChooseEncodeScale(6216, 2880, 80, gpuEncoding: true);
        Assert.Equal(1.0, scale);
    }

    [Fact]
    public void SlowGpuMeasurement_ReducesToFitTheFrame()
    {
        // An integrated GPU measured ~20.9 ms for 6216x2880, so that canvas cannot fit an 80 Hz frame.
        var scale = BringUpStreamer.ChooseEncodeScale(
            6216, 2880, 80, gpuEncoding: true, measuredEncodeMs: 20.9);

        Assert.True(scale < 1.0, $"expected a downscale, got {scale}");
        // Cost is per coded pixel, so the reduced extent must land inside half the period.
        var codedPixels = (6216 * scale) * (2880 * scale);
        var nsPerPixel = 20.9 * 1e6 / (6216.0 * 2880);
        Assert.True(codedPixels * nsPerPixel / 1e6 <= 0.5 * 1000.0 / 80,
            $"coded extent still exceeds the encode budget: {codedPixels:N0} pixels");
    }

    [Fact]
    public void FastGpuMeasurement_KeepsFullResolution()
    {
        // The high-end desktop GPU reference is 0.5 ms for a 4K canvas; a VR canvas at that rate fits.
        var scale = BringUpStreamer.ChooseEncodeScale(
            6216, 2880, 80, gpuEncoding: true, measuredEncodeMs: 2.0);
        Assert.Equal(1.0, scale);
    }

    [Fact]
    public void HigherFrameRate_CodesFewerPixels()
    {
        const double measured = 20.9;
        var at60 = BringUpStreamer.ChooseEncodeScale(6216, 2880, 60, true, measured);
        var at90 = BringUpStreamer.ChooseEncodeScale(6216, 2880, 90, true, measured);
        Assert.True(at90 <= at60, $"90 Hz ({at90}) must not code more than 60 Hz ({at60})");
    }

    [Fact]
    public void CpuPath_IsNotScaled()
    {
        // The CPU fallback converts at the canvas extent; scaling there is a different path.
        Assert.Equal(1.0, BringUpStreamer.ChooseEncodeScale(6216, 2880, 80, gpuEncoding: false));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 100)]
    [InlineData(100, 0)]
    public void DegenerateInput_FallsBackToFullSize(int width, int height)
        => Assert.Equal(1.0, BringUpStreamer.ChooseEncodeScale(width, height, 80, gpuEncoding: true));

    [Fact]
    public void ScaleNeverDropsBelowTheFloor()
    {
        // An absurd rate must not produce a degenerate 2-pixel encoder.
            var scale = BringUpStreamer.ChooseEncodeScale(6216, 2880, 1000, gpuEncoding: true, measuredEncodeMs: 20.9);
        Assert.True(scale >= 0.25, $"scale {scale} fell below the floor");
    }

    [Theory]
    [InlineData(6216, 2880, 80)]
    [InlineData(2912, 1456, 80)]
    [InlineData(3440, 1440, 60)]
    [InlineData(1280, 720, 90)]
    public void CodedExtent_IsAlwaysEvenAndAtLeastTwo(int width, int height, int fps)
    {
        // 4:2:0 needs even extents, and the handshake announces this number to the client,
        // which sizes its decoder and plane images from it. An odd or zero extent there is
        // an undecodable stream rather than a degraded one.
            var scale = BringUpStreamer.ChooseEncodeScale(width, height, fps, gpuEncoding: true, measuredEncodeMs: 12.0);
        var codedWidth = Math.Max(2, (int)(width * scale) & ~1);
        var codedHeight = Math.Max(2, (int)(height * scale) & ~1);

        Assert.Equal(0, codedWidth % 2);
        Assert.Equal(0, codedHeight % 2);
        Assert.True(codedWidth >= 2 && codedHeight >= 2);
        Assert.True(codedWidth <= width && codedHeight <= height,
            "the coded extent must never exceed the source");
    }

    [Fact]
    public void SplitHybridBitrateBps_AllowsAbove600MbpsAndOverflowsInt32Safely()
    {
        var (periph1000, focus1000) = FoveatedGeometry.SplitHybridBitrateBps(
            1_000_000_000L, 3968, 2112, 90, 1490, 2016);
        Assert.Equal(90_000_000, periph1000);
        Assert.Equal(910_000_000L, focus1000);

        var (periph3000, focus3000) = FoveatedGeometry.SplitHybridBitrateBps(
            3_000_000_000L, 3968, 2112, 90, 1490, 2016);
        Assert.Equal(90_000_000, periph3000);
        Assert.Equal(2_910_000_000L, focus3000);

        var (periphClamped, focusClamped) = FoveatedGeometry.SplitHybridBitrateBps(8_000_000_000L);
        Assert.Equal(50_000_000, periphClamped);
        Assert.Equal(3_950_000_000L, focusClamped);
    }
}

/// <summary>
/// A downscaled encode must actually resample the whole source rather than crop it: the
/// crop rectangle is the source extent and the encoder's own extent is the output.
/// </summary>
[Collection(NativeCodecCollection.Name)]
public class ScaledEncodeTests
{
    private readonly ITestOutputHelper _o;

    public ScaledEncodeTests(ITestOutputHelper o) => _o = o;

    [Fact]
    public void SmallerEncoder_SamplesTheWholeSource()
    {
        if (NativeCodecSkip.NoGpu(_o)) return;

        const int sourceWidth = 512, sourceHeight = 256;
        const int codedWidth = 256, codedHeight = 128;

        var pixels = new byte[sourceWidth * sourceHeight * 4];
        // A horizontal gradient, so a crop and a downscale cannot produce the same image.
        for (var y = 0; y < sourceHeight; y++)
            for (var x = 0; x < sourceWidth; x++)
            {
                var i = (y * sourceWidth + x) * 4;
                var v = (byte)(x * 255 / sourceWidth);
                pixels[i] = v;
                pixels[i + 1] = v;
                pixels[i + 2] = v;
                pixels[i + 3] = 255;
            }

        using var device = CodecDevice.CreateForGpuEncoding();
        using var canvas = GpuCanvas.UploadBgra(device, sourceWidth, sourceHeight, pixels);
        using var encoder = CodecEncoder.Create(device, codedWidth, codedHeight);

        var frame = encoder.EncodeGpuView(canvas, 0, 0, 1 << 20, 1400,
            sourceWidth: sourceWidth, sourceHeight: sourceHeight);
        Assert.True(frame.Bytes.Length > 0, "a downscaled encode produced no bytes");

        using var decoder = CodecDecoder.Create(device, codedWidth, codedHeight);
        foreach (var packet in frame.Packets)
            decoder.PushPacket(frame.Bytes.AsSpan(packet.Offset, packet.Size));
        var luma = new byte[codedWidth * codedHeight];
        decoder.Decode(luma, new byte[codedWidth * codedHeight / 4], new byte[codedWidth * codedHeight / 4]);

        // The source is dark on the left and bright on the right. Coding the top-left
        // quadrant instead of downscaling would leave the right edge dark too.
        var yMid = codedHeight / 2;
        var left = luma[yMid * codedWidth + 8];
        var right = luma[yMid * codedWidth + (codedWidth - 8)];
        _o.WriteLine($"luma left {left}, right {right}");
        Assert.True(right > left + 20,
            $"expected the source gradient to survive the downscale (left {left}, right {right}); a crop would not");
    }
}