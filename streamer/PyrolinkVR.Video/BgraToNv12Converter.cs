using System.Runtime.CompilerServices;

namespace PyrolinkVR.Video;

/// <summary>
/// Converts a BGRA desktop frame to NV12 for the codec, resampling to a different extent in
/// the same pass when needed.
/// </summary>
/// <remarks>
/// <para>
/// CPU conversion, deliberately, for the bring-up path. GDI capture already returns pixels
/// in system memory, so the data is on the CPU regardless and a GPU shader would add a
/// pipeline, descriptors and an upload to reach the same place. The real fix is not a
/// faster converter but no converter at all: import the captured texture into Vulkan and
/// let the codec convert, which
/// <see cref="PyrolinkVR.Codec.CodecEncoder.EncodeGpuView"/> already supports. This type is
/// what makes a build runnable before that interop exists.
/// </para>
/// <para>
/// Resampling is fused into the conversion rather than being a separate pass. A desktop is
/// almost never the canvas size (a 2293×960 desktop against a 1280×720 canvas, here), and
/// two full passes measured at 51 ms/frame against a few ms for the conversion alone.
/// </para>
/// <para>
/// Colour maths is <b>full-range BT.709</b>, matching the codec's own scaled path — its
/// header states the YCbCr transform is always full-range with centre chroma siting.
/// Limited-range would shift every value and make the two paths disagree, so this is a
/// correctness requirement rather than a preference.
/// </para>
/// <para>
/// Takes arrays rather than spans for the primary entry point: a <see cref="Span{T}"/> is
/// ref-like and cannot be captured by the parallel worker. Overloads taking spans exist for
/// callers that do not need parallelism.
/// </para>
/// </remarks>
public static class BgraToNv12Converter
{
    /// <summary>
    /// Converts and resamples, in parallel across row groups.
    /// </summary>
    /// <param name="source">BGRA source, at least <c>sourceWidth × sourceHeight × 4</c> bytes.</param>
    /// <param name="destinationLuma">Destination luma, at least <c>destinationWidth × destinationHeight</c> bytes.</param>
    /// <param name="destinationCbCr">Destination chroma, at least half that.</param>
    public static void Convert(
        byte[] source,
        int sourceWidth,
        int sourceHeight,
        byte[] destinationLuma,
        byte[] destinationCbCr,
        int destinationWidth,
        int destinationHeight)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destinationLuma);
        ArgumentNullException.ThrowIfNull(destinationCbCr);
        Validate(source.Length, sourceWidth, sourceHeight, destinationLuma.Length, destinationCbCr.Length,
            destinationWidth, destinationHeight);

        // One work item per pair of destination rows: two luma rows plus one chroma row.
        // Keeping each chroma row wholly inside one item is what makes this safe without
        // locking — no two items ever write the same byte.
        var groups = destinationHeight / 2;
        var colourStride = destinationWidth / 2 * 2;

        if (groups >= 32 && Environment.ProcessorCount > 1)
        {
            Parallel.For(0, groups, group =>
                ConvertGroup(source, sourceWidth, sourceHeight,
                    destinationLuma, destinationCbCr, destinationWidth, destinationHeight,
                    group, colourStride));
        }
        else
        {
            for (var group = 0; group < groups; group++)
            {
                ConvertGroup(source, sourceWidth, sourceHeight,
                    destinationLuma, destinationCbCr, destinationWidth, destinationHeight,
                    group, colourStride);
            }
        }
    }

    /// <summary>Single-threaded convenience overload over spans.</summary>
    public static void Convert(
        ReadOnlySpan<byte> source,
        int sourceWidth,
        int sourceHeight,
        Span<byte> destinationLuma,
        Span<byte> destinationCbCr,
        int destinationWidth,
        int destinationHeight)
    {
        Validate(source.Length, sourceWidth, sourceHeight, destinationLuma.Length, destinationCbCr.Length,
            destinationWidth, destinationHeight);

        // Spans cannot reach the parallel path, so this fills per row group on one thread.
        var colourStride = destinationWidth / 2 * 2;
        for (var group = 0; group < destinationHeight / 2; group++)
        {
            var y0 = group * 2;
            ConvertLumaRowSpan(source, sourceWidth, sourceHeight, destinationWidth, destinationHeight, y0, destinationLuma);
            ConvertLumaRowSpan(source, sourceWidth, sourceHeight, destinationWidth, destinationHeight, y0 + 1, destinationLuma);
            ConvertChromaRowSpan(
                source, sourceWidth, sourceHeight, destinationWidth, destinationHeight,
                y0, destinationCbCr, group * colourStride);
        }
    }

    private static void Validate(
        int sourceLength, int sourceWidth, int sourceHeight,
        int lumaLength, int chromaLength,
        int destinationWidth, int destinationHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceWidth, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceHeight, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(destinationWidth, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(destinationHeight, 2);
        if ((destinationWidth & 1) != 0 || (destinationHeight & 1) != 0)
            throw new ArgumentException("4:2:0 requires an even destination extent", nameof(destinationWidth));

        var sourceBytes = sourceWidth * sourceHeight * 4;
        if (sourceLength < sourceBytes)
            throw new ArgumentException($"source needs {sourceBytes} bytes, got {sourceLength}", nameof(sourceLength));

        var pixels = destinationWidth * destinationHeight;
        if (lumaLength < pixels)
            throw new ArgumentException($"luma needs {pixels} bytes, got {lumaLength}", nameof(lumaLength));
        if (chromaLength < pixels / 2)
            throw new ArgumentException($"chroma needs {pixels / 2} bytes, got {chromaLength}", nameof(chromaLength));
    }

    private static void ConvertGroup(
        byte[] source, int sourceWidth, int sourceHeight,
        byte[] destinationLuma, byte[] destinationCbCr,
        int destinationWidth, int destinationHeight,
        int group, int colourStride)
    {
        var y0 = group * 2;
        ConvertLumaRow(source, sourceWidth, sourceHeight, destinationWidth, destinationHeight, y0, destinationLuma);
        ConvertLumaRow(source, sourceWidth, sourceHeight, destinationWidth, destinationHeight, y0 + 1, destinationLuma);
        ConvertChromaRow(
            source, sourceWidth, sourceHeight, destinationWidth, destinationHeight,
            y0, destinationCbCr, group * colourStride);
    }

    private static void ConvertLumaRow(
        byte[] source, int sourceWidth, int sourceHeight,
        int destinationWidth, int destinationHeight, int destinationY, byte[] destinationLuma)
    {
        var rowStart = destinationY * destinationWidth;
        // Sampling is only needed when the extents differ. Both axes must be compared:
        // checking height against *width* silently takes the wrong branch for any
        // non-square frame.
        var scaled = sourceWidth != destinationWidth || sourceHeight != destinationHeight;

        for (var x = 0; x < destinationWidth; x++)
        {
            int b, g, r;
            if (scaled)
            {
                SampleBilinear(source, sourceWidth, sourceHeight, x, destinationY,
                    destinationWidth, destinationHeight, out var sb, out var sg, out var sr);
                b = sb; g = sg; r = sr;
            }
            else
            {
                var i = (destinationY * sourceWidth + x) * 4;
                b = source[i];
                g = source[i + 1];
                r = source[i + 2];
            }

            // Integer BT.709. Fixed point avoids a double per pixel, which measured as a
            // real fraction of the cost. The +5000 rounds rather than truncates.
            var luma = (2126 * r + 7152 * g + 722 * b + 5000) / 10000;
            destinationLuma[rowStart + x] = (byte)(luma > 255 ? 255 : luma);
        }
    }

    private static void ConvertChromaRow(
        byte[] source, int sourceWidth, int sourceHeight,
        int destinationWidth, int destinationHeight, int destinationY,
        byte[] destinationCbCr, int destinationOffset)
    {
        var scaled = sourceWidth != destinationWidth || sourceHeight != destinationHeight;

        for (var x = 0; x < destinationWidth; x += 2)
        {
            int sumB, sumG, sumR;

            if (scaled)
            {
                SampleBilinear(source, sourceWidth, sourceHeight, x, destinationY, destinationWidth, destinationHeight, out var b0, out var g0, out var r0);
                SampleBilinear(source, sourceWidth, sourceHeight, x + 1, destinationY, destinationWidth, destinationHeight, out var b1, out var g1, out var r1);
                SampleBilinear(source, sourceWidth, sourceHeight, x, destinationY + 1, destinationWidth, destinationHeight, out var b2, out var g2, out var r2);
                SampleBilinear(source, sourceWidth, sourceHeight, x + 1, destinationY + 1, destinationWidth, destinationHeight, out var b3, out var g3, out var r3);
                sumB = b0 + b1 + b2 + b3;
                sumG = g0 + g1 + g2 + g3;
                sumR = r0 + r1 + r2 + r3;
            }
            else
            {
                var i00 = (destinationY * sourceWidth + x) * 4;
                var i10 = i00 + 4;
                var i01 = ((destinationY + 1) * sourceWidth + x) * 4;
                var i11 = i01 + 4;
                sumB = source[i00] + source[i10] + source[i01] + source[i11];
                sumG = source[i00 + 1] + source[i10 + 1] + source[i01 + 1] + source[i11 + 1];
                sumR = source[i00 + 2] + source[i10 + 2] + source[i01 + 2] + source[i11 + 2];
            }

            // Average the 2×2 block, then convert the average. Averaging first keeps chroma
            // aligned with the luma it belongs to; converting four samples and averaging the
            // results only agrees when the block is flat, and costs four times as much.
            var bAvg = sumB * 0.25;
            var gAvg = sumG * 0.25;
            var rAvg = sumR * 0.25;
            var yAvg = 0.2126 * rAvg + 0.7152 * gAvg + 0.0722 * bAvg;

            var destination = destinationOffset + (x / 2) * 2;
            destinationCbCr[destination] = RoundByte((bAvg - yAvg) / 1.8556 + 128.0);
            destinationCbCr[destination + 1] = RoundByte((rAvg - yAvg) / 1.5748 + 128.0);
        }
    }

    // ---- span mirror of the two row converters -------------------------------------
    // Duplicated rather than shared because a span and an array cannot both satisfy one
    // signature without giving up the parallelism that makes the array path worth having.

    private static void ConvertLumaRowSpan(
        ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight,
        int destinationWidth, int destinationHeight, int destinationY, Span<byte> destinationLuma)
    {
        var rowStart = destinationY * destinationWidth;
        var scaled = sourceWidth != destinationWidth || sourceHeight != destinationHeight;

        for (var x = 0; x < destinationWidth; x++)
        {
            int b, g, r;
            if (scaled)
            {
                SampleBilinearSpan(source, sourceWidth, sourceHeight, x, destinationY,
                    destinationWidth, destinationHeight, out var sb, out var sg, out var sr);
                b = sb; g = sg; r = sr;
            }
            else
            {
                var i = (destinationY * sourceWidth + x) * 4;
                b = source[i];
                g = source[i + 1];
                r = source[i + 2];
            }

            var luma = (2126 * r + 7152 * g + 722 * b + 5000) / 10000;
            destinationLuma[rowStart + x] = (byte)(luma > 255 ? 255 : luma);
        }
    }

    private static void ConvertChromaRowSpan(
        ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight,
        int destinationWidth, int destinationHeight, int destinationY,
        Span<byte> destinationCbCr, int destinationOffset)
    {
        var scaled = sourceWidth != destinationWidth || sourceHeight != destinationHeight;

        for (var x = 0; x < destinationWidth; x += 2)
        {
            int sumB, sumG, sumR;

            if (scaled)
            {
                SampleBilinearSpan(source, sourceWidth, sourceHeight, x, destinationY, destinationWidth, destinationHeight, out var b0, out var g0, out var r0);
                SampleBilinearSpan(source, sourceWidth, sourceHeight, x + 1, destinationY, destinationWidth, destinationHeight, out var b1, out var g1, out var r1);
                SampleBilinearSpan(source, sourceWidth, sourceHeight, x, destinationY + 1, destinationWidth, destinationHeight, out var b2, out var g2, out var r2);
                SampleBilinearSpan(source, sourceWidth, sourceHeight, x + 1, destinationY + 1, destinationWidth, destinationHeight, out var b3, out var g3, out var r3);
                sumB = b0 + b1 + b2 + b3;
                sumG = g0 + g1 + g2 + g3;
                sumR = r0 + r1 + r2 + r3;
            }
            else
            {
                var i00 = (destinationY * sourceWidth + x) * 4;
                var i10 = i00 + 4;
                var i01 = ((destinationY + 1) * sourceWidth + x) * 4;
                var i11 = i01 + 4;
                sumB = source[i00] + source[i10] + source[i01] + source[i11];
                sumG = source[i00 + 1] + source[i10 + 1] + source[i01 + 1] + source[i11 + 1];
                sumR = source[i00 + 2] + source[i10 + 2] + source[i01 + 2] + source[i11 + 2];
            }

            var bAvg = sumB * 0.25;
            var gAvg = sumG * 0.25;
            var rAvg = sumR * 0.25;
            var yAvg = 0.2126 * rAvg + 0.7152 * gAvg + 0.0722 * bAvg;

            var destination = destinationOffset + (x / 2) * 2;
            destinationCbCr[destination] = RoundByte((bAvg - yAvg) / 1.8556 + 128.0);
            destinationCbCr[destination + 1] = RoundByte((rAvg - yAvg) / 1.5748 + 128.0);
        }
    }

    // ---- sampling -------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (double X, double Y) MapPixel(
        int x, int y, int sourceWidth, int sourceHeight, int destinationWidth, int destinationHeight)
    {
        // Independent scale factors per axis. Forcing one factor for both (as an earlier
        // version did) stretches the image whenever the aspect ratios differ, which they
        // nearly always do between a desktop and a VR canvas.
        var scaleX = (double)sourceWidth / destinationWidth;
        var scaleY = (double)sourceHeight / destinationHeight;
        var sx = Math.Clamp((x + 0.5) * scaleX - 0.5, 0, sourceWidth - 1);
        var sy = Math.Clamp((y + 0.5) * scaleY - 0.5, 0, sourceHeight - 1);
        return (sx, sy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Weight(ReadOnlySpan<byte> source, int i00, int i10, int i01, int i11, int channel, int fx, int fy)
    {
        // 8-bit fixed point: fx and fy are 0..256.
        var top = source[i00 + channel] * (256 - fx) + source[i10 + channel] * fx;
        var bottom = source[i01 + channel] * (256 - fx) + source[i11 + channel] * fx;
        var value = (top * (256 - fy) + bottom * fy) >> 16;
        return (byte)(value > 255 ? 255 : value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SampleBilinear(
        byte[] source, int sourceWidth, int sourceHeight,
        int x, int y, int destinationWidth, int destinationHeight,
        out byte b, out byte g, out byte r)
    {
        var (sx, sy) = MapPixel(x, y, sourceWidth, sourceHeight, destinationWidth, destinationHeight);
        var x0 = (int)sx;
        var y0 = (int)sy;
        var x1 = Math.Min(x0 + 1, sourceWidth - 1);
        var y1 = Math.Min(y0 + 1, sourceHeight - 1);
        var fx = (int)((sx - x0) * 256);
        var fy = (int)((sy - y0) * 256);

        var i00 = (y0 * sourceWidth + x0) * 4;
        var i10 = (y0 * sourceWidth + x1) * 4;
        var i01 = (y1 * sourceWidth + x0) * 4;
        var i11 = (y1 * sourceWidth + x1) * 4;

        b = Weight(source, i00, i10, i01, i11, 0, fx, fy);
        g = Weight(source, i00, i10, i01, i11, 1, fx, fy);
        r = Weight(source, i00, i10, i01, i11, 2, fx, fy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SampleBilinearSpan(
        ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight,
        int x, int y, int destinationWidth, int destinationHeight,
        out byte b, out byte g, out byte r)
    {
        var (sx, sy) = MapPixel(x, y, sourceWidth, sourceHeight, destinationWidth, destinationHeight);
        var x0 = (int)sx;
        var y0 = (int)sy;
        var x1 = Math.Min(x0 + 1, sourceWidth - 1);
        var y1 = Math.Min(y0 + 1, sourceHeight - 1);
        var fx = (int)((sx - x0) * 256);
        var fy = (int)((sy - y0) * 256);

        var i00 = (y0 * sourceWidth + x0) * 4;
        var i10 = (y0 * sourceWidth + x1) * 4;
        var i01 = (y1 * sourceWidth + x0) * 4;
        var i11 = (y1 * sourceWidth + x1) * 4;

        b = Weight(source, i00, i10, i01, i11, 0, fx, fy);
        g = Weight(source, i00, i10, i01, i11, 1, fx, fy);
        r = Weight(source, i00, i10, i01, i11, 2, fx, fy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte RoundByte(double value)
    {
        var rounded = value + 0.5;
        if (rounded <= 0) return 0;
        if (rounded >= 255) return 255;
        return (byte)rounded;
    }
}