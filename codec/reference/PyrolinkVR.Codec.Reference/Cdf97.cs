using System.Numerics;

namespace PyrolinkVR.Codec.Reference;

/// <summary>
/// Reference implementation of the CDF 9/7 lifting transform, matching the
/// vendored codec's shader structure.
///
/// <para>
/// <b>This is the transform the product actually uses.</b> It is irreversible and
/// floating-point, so cross-platform conformance targets quantised coefficient
/// agreement rather than bit-exact float equality.
/// </para>
///
/// <para>
/// The shader's four steps, verbatim from <c>shaders/dwt.comp</c>: update odd
/// indices by ALPHA, even by BETA, odd by GAMMA, even by DELTA, each using the two
/// neighbours; then low-pass is scaled by inv_K and high-pass by K. The shader
/// operates on a padded window, and this implementation reproduces that by
/// clamping neighbours at the ends (symmetric extension), which is what the
/// shader's apron provides.
/// </para>
///
/// <para>
/// Generic over the floating type so the same code runs in <c>double</c> (the
/// truth) and <c>float</c> (a model of a full-precision GPU path). That is what
/// makes divergence measurable rather than assumed.
/// </para>
/// </summary>
public static class Cdf97
{
    /// <summary>
    /// Forward transform in place, 1-D.
    ///
    /// Output layout: <c>data[0..n/2)</c> low-pass, <c>data[n/2..n)</c> high-pass —
    /// the de-interleaved layout the bitstream expects.
    /// </summary>
    public static void Forward<T>(Span<T> data) where T : IFloatingPointIeee754<T>
    {
        var n = data.Length;
        if (n < 2) return;
        if (n % 2 != 0) throw new ArgumentException("Length must be even", nameof(data));

        var half = n / 2;
        var even = new T[half];
        var odd = new T[half];
        for (var i = 0; i < half; i++)
        {
            even[i] = data[2 * i];
            odd[i] = data[2 * i + 1];
        }

        var alpha = T.CreateTruncating(Cdf97Constants.Alpha);
        var beta = T.CreateTruncating(Cdf97Constants.Beta);
        var gamma = T.CreateTruncating(Cdf97Constants.Gamma);
        var delta = T.CreateTruncating(Cdf97Constants.Delta);
        var k = T.CreateTruncating(Cdf97Constants.K);
        var invK = T.CreateTruncating(Cdf97Constants.InvK);

        // odd += ALPHA * (even[i] + even[i+1])
        for (var i = 0; i < half; i++)
            odd[i] += alpha * (even[i] + even[Math.Min(i + 1, half - 1)]);

        // even += BETA * (odd[i-1] + odd[i])
        for (var i = 0; i < half; i++)
            even[i] += beta * (odd[Math.Max(i - 1, 0)] + odd[i]);

        // odd += GAMMA * (even[i] + even[i+1])
        for (var i = 0; i < half; i++)
            odd[i] += gamma * (even[i] + even[Math.Min(i + 1, half - 1)]);

        // even += DELTA * (odd[i-1] + odd[i])
        for (var i = 0; i < half; i++)
            even[i] += delta * (odd[Math.Max(i - 1, 0)] + odd[i]);

        for (var i = 0; i < half; i++)
        {
            data[i] = even[i] * invK;
            data[i + half] = odd[i] * k;
        }
    }

    /// <summary>Inverse transform in place, 1-D. Reverses <see cref="Forward{T}"/>.</summary>
    public static void Inverse<T>(Span<T> data) where T : IFloatingPointIeee754<T>
    {
        var n = data.Length;
        if (n < 2) return;
        if (n % 2 != 0) throw new ArgumentException("Length must be even", nameof(data));

        var half = n / 2;
        var even = new T[half];
        var odd = new T[half];

        var k = T.CreateTruncating(Cdf97Constants.K);
        var invK = T.CreateTruncating(Cdf97Constants.InvK);

        for (var i = 0; i < half; i++)
        {
            even[i] = data[i] * k;
            odd[i] = data[i + half] * invK;
        }

        var alpha = T.CreateTruncating(Cdf97Constants.Alpha);
        var beta = T.CreateTruncating(Cdf97Constants.Beta);
        var gamma = T.CreateTruncating(Cdf97Constants.Gamma);
        var delta = T.CreateTruncating(Cdf97Constants.Delta);

        // Reverse order, negated factors.
        for (var i = 0; i < half; i++)
            even[i] -= delta * (odd[Math.Max(i - 1, 0)] + odd[i]);

        for (var i = 0; i < half; i++)
            odd[i] -= gamma * (even[i] + even[Math.Min(i + 1, half - 1)]);

        for (var i = 0; i < half; i++)
            even[i] -= beta * (odd[Math.Max(i - 1, 0)] + odd[i]);

        for (var i = 0; i < half; i++)
            odd[i] -= alpha * (even[i] + even[Math.Min(i + 1, half - 1)]);

        for (var i = 0; i < half; i++)
        {
            data[2 * i] = even[i];
            data[2 * i + 1] = odd[i];
        }
    }

    /// <summary>
    /// Multi-level 2-D forward transform: rows then columns, recursing on the LL
    /// band, matching the 5-level pyramid in <c>bitstream.md</c>.
    /// </summary>
    public static void Forward2D<T>(Span<T> plane, int width, int height, int levels = Cdf97Constants.Levels)
        where T : IFloatingPointIeee754<T>
    {
        var w = width;
        var h = height;
        for (var level = 0; level < levels && w >= 2 && h >= 2; level++)
        {
            TransformRows(plane, width, w, h, forward: true);
            TransformCols(plane, width, w, h, forward: true);
            w /= 2;
            h /= 2;
        }
    }

    /// <summary>Multi-level 2-D inverse transform.</summary>
    public static void Inverse2D<T>(Span<T> plane, int width, int height, int levels = Cdf97Constants.Levels)
        where T : IFloatingPointIeee754<T>
    {
        var applied = 0;
        var w = width;
        var h = height;
        while (applied < levels && w >= 2 && h >= 2)
        {
            w /= 2;
            h /= 2;
            applied++;
        }

        for (var level = applied - 1; level >= 0; level--)
        {
            var lw = width >> level;
            var lh = height >> level;
            TransformCols(plane, width, lw, lh, forward: false);
            TransformRows(plane, width, lw, lh, forward: false);
        }
    }

    private static void TransformRows<T>(Span<T> plane, int stride, int w, int h, bool forward)
        where T : IFloatingPointIeee754<T>
    {
        var row = new T[w];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++) row[x] = plane[y * stride + x];
            if (forward) Forward<T>(row); else Inverse<T>(row);
            for (var x = 0; x < w; x++) plane[y * stride + x] = row[x];
        }
    }

    private static void TransformCols<T>(Span<T> plane, int stride, int w, int h, bool forward)
        where T : IFloatingPointIeee754<T>
    {
        var col = new T[h];
        for (var x = 0; x < w; x++)
        {
            for (var y = 0; y < h; y++) col[y] = plane[y * stride + x];
            if (forward) Forward<T>(col); else Inverse<T>(col);
            for (var y = 0; y < h; y++) plane[y * stride + x] = col[y];
        }
    }
}