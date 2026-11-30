namespace PyrolinkVR.Codec.Reference;

/// <summary>
/// Measures how far two floating-point transform paths diverge *after
/// quantisation*, which is the only divergence that matters.
///
/// <para>
/// The codec is float CDF 9/7, so byte-exact agreement between an x64 CPU path and
/// an arm64 GPU path is not attainable — different rounding, possibly different
/// precision (the shader defaults to half storage). What must hold is that both
/// paths produce the <b>same quantised coefficients</b>. If they do, the bitstream
/// is identical; if one coefficient flips, quality drifts in ways that are nearly
/// impossible to debug.
/// </para>
///
/// <para>
/// So the useful metric is not "how different are the floats" but <b>how close is
/// the nearest coefficient to a quantisation boundary</b>. A tiny float divergence
/// is harmless if coefficients sit far from boundaries, and a large divergence only
/// matters for the few that straddle one. This class reports both.
/// </para>
/// </summary>
public static class DivergenceReport
{
    /// <summary>
    /// Performs the same transform in <c>double</c> and <c>float</c>, quantises
    /// both, and reports where they disagree plus the margin to the nearest
    /// boundary.
    /// </summary>
    /// <param name="plane">Source plane, row-major, <paramref name="width"/> x <paramref name="height"/>.</param>
    /// <param name="width">Plane width; must be even.</param>
    /// <param name="height">Plane height; must be even.</param>
    /// <param name="quantStep">Quantisation step to audit against (1..n).</param>
    public static DivergenceResult Analyse(
        ReadOnlySpan<float> plane, int width, int height, int quantStep = 16)
    {
        if (width <= 0 || height <= 0 || width % 2 != 0 || height % 2 != 0)
        {
            throw new ArgumentException("Width and height must be positive and even");
        }
        if (plane.Length < width * height)
        {
            throw new ArgumentException("Plane buffer too small");
        }
        if (quantStep < 1) throw new ArgumentOutOfRangeException(nameof(quantStep));

        var count = width * height;

        // High precision truth.
        var hi = new double[count];
        for (var i = 0; i < count; i++) hi[i] = plane[i];
        Cdf97.Forward2D<double>(hi, width, height);

        // A float path, modelling a full-precision GPU.
        var lo = new float[count];
        plane[..count].CopyTo(lo);
        Cdf97.Forward2D<float>(lo, width, height);

        var quantiser = new DeadzoneQuantizer(quantStep);

        var differing = 0;
        var maxAbsFloatDelta = 0.0;
        var minBoundaryMargin = double.MaxValue;
        var atRisk = 0;

        // A coefficient is "at risk" if its distance to the nearest quantisation
        // boundary is small relative to the observed float divergence. That is the
        // population that could flip on a different platform.
        for (var i = 0; i < count; i++)
        {
            var delta = Math.Abs(hi[i] - lo[i]);
            if (delta > maxAbsFloatDelta) maxAbsFloatDelta = delta;

            var qHi = quantiser.Quantize((int)Math.Round(hi[i]));
            var qLo = quantiser.Quantize((int)Math.Round(lo[i]));
            if (qHi != qLo) differing++;

            // Distance from the high-precision value to the nearest boundary of the
            // dead-zone quantiser, in coefficient units.
            var margin = BoundaryMargin(hi[i], quantStep);
            if (margin < minBoundaryMargin) minBoundaryMargin = margin;
            if (margin <= delta * 4 + 1e-9) atRisk++;
        }

        return new DivergenceResult(
            CoefficientCount: count,
            DifferingQuantised: differing,
            MaxFloatDelta: maxAbsFloatDelta,
            MinBoundaryMargin: minBoundaryMargin,
            AtRiskCount: atRisk);
    }

    /// <summary>
    /// Distance in coefficient units from <paramref name="value"/> to the nearest
    /// quantisation boundary of the codec's dead-zone quantiser.
    ///
    /// Boundaries sit at the dead-band edge and at each step thereafter, so the
    /// margin is the distance to the nearest of those.
    /// </summary>
    public static double BoundaryMargin(double value, int step)
    {
        var magnitude = Math.Abs(value);
        var deadband = step * DeadzoneQuantizer.DeadbandNumerator / (double)DeadzoneQuantizer.DeadbandDenominator;

        if (magnitude < deadband)
        {
            // Inside the dead band everything quantises to zero; the only boundary
            // that matters is the outer edge.
            return deadband - magnitude;
        }

        var offset = magnitude - deadband;
        var remainder = offset % step;
        return Math.Min(remainder, step - remainder);
    }
}

/// <summary>Result of a divergence audit. The last two fields are the ones that matter.</summary>
public readonly record struct DivergenceResult(
    int CoefficientCount,
    int DifferingQuantised,
    double MaxFloatDelta,
    double MinBoundaryMargin,
    int AtRiskCount)
{
    /// <summary>True if both precisions produced identical quantised coefficients.</summary>
    public bool Agrees => DifferingQuantised == 0;

    /// <summary>
    /// True if no coefficient sits close enough to a boundary to flip under the
    /// observed float divergence.
    /// </summary>
    public bool Safe => AtRiskCount == 0;

    public override string ToString()
        => $"{CoefficientCount} coefficients: {DifferingQuantised} quantised differently, "
           + $"max float delta {MaxFloatDelta:E3}, "
           + $"min boundary margin {MinBoundaryMargin:E3}, "
           + $"{AtRiskCount} at risk";
    }