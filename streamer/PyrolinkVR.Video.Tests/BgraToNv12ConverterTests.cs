using PyrolinkVR.Video;
using Xunit;

namespace PyrolinkVR.Video.Tests;

/// <summary>
/// Verifies the BGRA→NV12 conversion, including the resampling path.
/// </summary>
/// <remarks>
/// The interesting failures here are all silent: a wrong colour matrix, an ignored alpha
/// channel, a scale factor applied to the wrong axis, or a chroma block sampled from the
/// wrong rows all produce a plausible-looking image that is subtly wrong. Each test below
/// pins one of those with flat colours, where the correct answer is arithmetic.
/// </remarks>
public class BgraToNv12ConverterTests
{
    private static byte[] FillBgra(int width, int height, byte b, byte g, byte r, byte a = 255)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = a;
        }
        return pixels;
    }

    [Fact]
    public void Flat_colour_converts_to_its_bt709_luma()
    {
        const int Width = 8;
        const int Height = 4;
        // Dominantly RED: R=235, G=40, B=40. The parameter order is (b, g, r), so a
                // transposed call silently tests blue instead — which an earlier version of this
                // test did, and which the luma value caught.
                var (luma, chroma) = Convert(FillBgra(Width, Height, b: 40, g: 40, r: 235), Width, Height, Width, Height);

                // Full-range BT.709: 0.2126*235 + 0.7152*40 + 0.0722*40 = 80.3
                Assert.All(luma, value => Assert.InRange(value, 79, 82));

        // Chroma of a saturated red must sit well off centre.
        Assert.All(Enumerable.Range(0, Width * Height / 4),
            i => Assert.True(chroma[i * 2 + 1] > 180, $"Cr was {chroma[i * 2 + 1]} for a red block"));
    }

    [Fact]
    public void Grey_has_neutral_chroma()
    {
        // The single most diagnostic colour: any error in the matrix, the range, or the
        // chroma siting shows up as non-neutral chroma on grey.
        const int Width = 8;
        const int Height = 4;
        var (_, chroma) = Convert(FillBgra(Width, Height, 128, 128, 128), Width, Height, Width, Height);

        Assert.All(chroma, value => Assert.InRange(value, 126, 130));
    }

    [Fact]
    public void Alpha_channel_is_ignored()
    {
        // A desktop capture carries alpha, but luma must not read it. If channel indices
        // were off by one this would produce a brightness ramp from the alpha byte.
        var opaque = FillBgra(8, 4, 100, 100, 100, 255);
        var transparent = FillBgra(8, 4, 100, 100, 100, 0);

        var (lumaOpaque, _) = Convert(opaque, 8, 4, 8, 4);
        var (lumaTransparent, _) = Convert(transparent, 8, 4, 8, 4);

        Assert.Equal(lumaOpaque, lumaTransparent);
    }

    [Fact]
    public void Resampling_preserves_a_flat_colour()
    {
        // Flat colour is scale-invariant, so a correct resize reproduces it exactly and a
        // wrong axis mapping still reproduces it — but wrong bounds clamping would smear
        // the edges. Checking the corners catches that.
        var source = FillBgra(64, 32, 60, 60, 60);
        var (luma, chroma) = Convert(source, 64, 32, 32, 16);

        Assert.All(luma, value => Assert.InRange(value, 59, 61));
        Assert.All(chroma, value => Assert.InRange(value, 0, 255));
        Assert.Equal(60, luma[0]);
        Assert.Equal(60, luma[^1]);
    }

    [Fact]
    public void Resampling_handles_non_square_scaling_per_axis()
    {
        // A 4:1 horizontal squeeze and a 1:1 vertical map. Forcing one scale factor for
        // both axes (a bug this caught) would read the wrong source rows and turn each
        // horizontal band into the wrong colour.
        const int SourceWidth = 64;
        const int SourceHeight = 16;
        const int TargetWidth = 16;
        const int TargetHeight = 16;

        var source = new byte[SourceWidth * SourceHeight * 4];
        for (var y = 0; y < SourceHeight; y++)
        {
            // Each source row is a distinct grey level, so reading the wrong row is obvious.
            var level = (byte)(y * 16);
            for (var x = 0; x < SourceWidth; x++)
            {
                var i = (y * SourceWidth + x) * 4;
                source[i] = level;
                source[i + 1] = level;
                source[i + 2] = level;
                source[i + 3] = 255;
            }
        }

        var (luma, _) = Convert(source, SourceWidth, SourceHeight, TargetWidth, TargetHeight);

        // Each target row should carry roughly its corresponding source row's level.
        for (var y = 0; y < TargetHeight; y++)
        {
            var expected = y * 16;
            var actual = luma[y * TargetWidth + TargetWidth / 2];
            Assert.InRange(actual, Math.Max(0, expected - 12), expected + 12);
        }
    }

    [Fact]
    public void Odd_destination_extent_is_rejected()
    {
        // 4:2:0 cannot represent an odd extent, and silently rounding here would desync the
        // canvas size the encoder was created with.
        var source = FillBgra(8, 4, 1, 2, 3);
        Assert.Throws<ArgumentException>(() =>
            BgraToNv12Converter.Convert(source, 8, 4, new byte[9 * 4], new byte[9 * 4 / 2], 9, 4));
    }

    [Fact]
    public void Short_buffers_are_rejected()
    {
        var source = FillBgra(8, 4, 1, 2, 3);
        Assert.Throws<ArgumentException>(() =>
            BgraToNv12Converter.Convert(source, 8, 4, new byte[8 * 4 - 1], new byte[8 * 4 / 2], 8, 4));
        Assert.Throws<ArgumentException>(() =>
            BgraToNv12Converter.Convert(source, 8, 4, new byte[8 * 4], new byte[8 * 4 / 2 - 1], 8, 4));
        Assert.Throws<ArgumentException>(() =>
            BgraToNv12Converter.Convert(new byte[10], 8, 4, new byte[8 * 4], new byte[8 * 4 / 2], 8, 4));
    }

    [Fact]
    public void Two_by_two_chroma_uses_the_block_average()
    {
        // A checkerboard of black and white: the block average is grey, so chroma must be
        // neutral. Point-sampling one texel of the block would also give neutral chroma, so
        // this also checks the luma of both block members is preserved independently.
        const int Width = 4;
        const int Height = 2;
        var source = new byte[Width * Height * 4];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var level = (byte)(((x + y) & 1) == 0 ? 0 : 255);
                var i = (y * Width + x) * 4;
                source[i] = level;
                source[i + 1] = level;
                source[i + 2] = level;
                source[i + 3] = 255;
            }
        }

        var (luma, chroma) = Convert(source, Width, Height, Width, Height);

        Assert.Equal(new byte[] { 0, 255, 0, 255, 255, 0, 255, 0 }, luma);
        Assert.All(chroma, value => Assert.InRange(value, 126, 130));
    }

    private static (byte[] Luma, byte[] Chroma) Convert(
        byte[] source, int sourceWidth, int sourceHeight, int width, int height)
    {
        var luma = new byte[width * height];
        var chroma = new byte[width * height / 2];
        BgraToNv12Converter.Convert(source, sourceWidth, sourceHeight, luma, chroma, width, height);
        return (luma, chroma);
    }
}