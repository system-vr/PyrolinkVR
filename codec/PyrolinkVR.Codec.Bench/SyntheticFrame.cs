using System.Text;

namespace PyrolinkVR.Codec.Bench;

/// <summary>
/// Deterministic synthetic test frame with a choice of content pattern.
/// </summary>
/// <remarks>
/// <para>
/// Not a natural image; these numbers are for codec-vs-codec and machine-vs-machine
/// comparison only, never for quality claims.
/// </para>
/// <para>
/// The pattern is a first-class choice because the codec's rate-distortion search stops
/// early on smooth content: at 4K on this machine, gradients measured ~4 ms per frame
/// faster than uniform noise. A published figure that does not state its pattern is
/// therefore not reproducible and not comparable with another run.
/// </para>
/// </remarks>
public static class SyntheticFrame
{
    public static byte Mirror(int v)
    {
        v &= 511;
        if (v > 255)
            v = 511 - v;
        return (byte)v;
    }

    /// <summary>
    /// Builds one NV12 frame.
    /// </summary>
    /// <param name="noise">
    /// Uniform random noise instead of gradients. This is the pattern
    /// <c>codec/gpu-encode-bench</c> uses, so it is the option that makes a C# measurement
    /// directly comparable with the harness's.
    /// </param>
    public static (byte[] Luma, byte[] InterleavedCbCr) BuildNv12(int width, int height, bool noise = false)
    {
        var luma = new byte[width * height];
        var cbcr = new byte[width * height / 2];

        if (noise)
        {
            // LCG rather than Random: deterministic across runtimes, and it matches the
            // harness's generator constant for constant.
            var state = 12345u;
            for (var i = 0; i < luma.Length; i++)
            {
                state = state * 1664525u + 1013904223u;
                luma[i] = (byte)(state >> 24);
            }
            for (var i = 0; i < cbcr.Length; i++)
            {
                state = state * 1664525u + 1013904223u;
                cbcr[i] = (byte)(state >> 24);
            }
            return (luma, cbcr);
        }

        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                luma[y * width + x] = Mirror(3 * x + 5 * y);

        for (var y = 0; y < height / 2; y++)
            for (var x = 0; x < width / 2; x++)
            {
                cbcr[(y * width / 2 + x) * 2] = Mirror(7 * x + y * 3);
                cbcr[(y * width / 2 + x) * 2 + 1] = Mirror(y * 5 + x * 7);
            }

        return (luma, cbcr);
    }

    public static string Describe(int width, int height, bool noise = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"  frame: {width}x{height} NV12 ({width * height * 1.5 / 1e6:F1} MB raw)");
        sb.AppendLine(noise
            ? "  content: uniform noise (worst case for the quantiser; comparable with codec/gpu-encode-bench)"
            : "  content: mirror-ramp gradients (understates cost; --noise matches the GPU harness)");
        return sb.ToString();
    }
}