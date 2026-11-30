namespace PyrolinkVR.Codec.Reference;

/// <summary>
/// Integer dead-zone quantiser — the point where the float-free pipeline becomes
/// the coded coefficient stream (codec/interface-contract.md §5).
///
/// Everything downstream of this class operates on integers, which is what makes
/// byte-exact cross-platform output achievable. Two properties matter:
///
///  1. <b>Dead zone.</b> The first quantisation interval is deliberately wider
///     (by <see cref="DeadbandNumerator"/>/<see cref="DeadbandDenominator"/>)
///     than the rest, so small coefficients snap to zero. That is what makes
///     foveation's peripheral floor cheap: coefficients below the floor cost one
///     symbol instead of many bits.
///  2. <b>Exact integer arithmetic.</b> No float multiplies, so the result is
///     identical everywhere.
/// </summary>
public sealed class DeadzoneQuantizer
{
    /// <summary>
    /// Width of the zero bin relative to the normal step, as a fraction.
    /// 3/4 is a common choice: wide enough to zero out perceptually irrelevant
    /// detail, narrow enough not to smear mid-range texture.
    /// </summary>
    public const int DeadbandNumerator = 3;
    public const int DeadbandDenominator = 4;

    public DeadzoneQuantizer(int step)
    {
        if (step < 1) throw new ArgumentOutOfRangeException(nameof(step), "Step must be >= 1");
        Step = step;
    }

    /// <summary>Quantisation step, >= 1. A step of 1 means lossless (no dead zone).</summary>
    public int Step { get; }

    /// <summary>
    /// Quantises one coefficient. Sign is preserved outside the dead zone, so
    /// reconstruction is symmetric.
        ///
        /// The division is floor (integer division of a non-negative value), which is
        /// what makes this the exact inverse of <see cref="Dequantize"/>'s
        /// bin-centre reconstruction. Using ceil here instead would put the
        /// reconstruction outside the bin it came from and inflate the error beyond
        /// the step — see <see cref="MaxError"/>.
        /// </summary>
        public int Quantize(int coefficient)
        {
            if (Step == 1) return coefficient; // lossless: no dead zone

            var magnitude = Math.Abs((long)coefficient);
            var step = (long)Step;
            var deadband = step * DeadbandNumerator / DeadbandDenominator;

            if (magnitude < deadband) return 0;

            var quantized = (magnitude - deadband) / step + 1;
            return coefficient < 0 ? -(int)quantized : (int)quantized;
        }

    /// <summary>
    /// Reconstructs an approximation. Lossy by definition; the error is bounded
    /// by the step, which is what the rate-control quality ladder reasons about.
    /// </summary>
    public int Dequantize(int quantized)
    {
        if (Step == 1) return quantized;

        if (quantized == 0) return 0;

        var magnitude = Math.Abs((long)quantized);
        var step = (long)Step;
        var deadband = step * DeadbandNumerator / DeadbandDenominator;

        var reconstructed = (magnitude - 1) * step + deadband + step / 2;
        return quantized < 0 ? -(int)reconstructed : (int)reconstructed;
    }

    /// <summary>
        /// Worst-case absolute reconstruction error.
        ///
        /// Two regimes, and the bound must cover both:
        ///
        ///  1. <b>Inside the dead band</b> — magnitudes below
        ///     <see cref="ZeroThreshold"/> map to symbol 0 and reconstruct to 0, so
        ///     the maximum error is <c>ZeroThreshold - 1</c>.
        ///  2. <b>Outside it</b> — a magnitude in bin q spans
        ///     [deadband + (q-1)*step, deadband + q*step - 1] and reconstructs to
        ///     deadband + (q-1)*step + step/2. The worst error within the bin is
        ///     therefore <c>max(step/2, step - 1 - step/2)</c>, which is
        ///     <c>ceil((step-1)/2)</c>.
        ///
        /// For small steps the dead band dominates (step 8 has a 6-wide dead band
        /// against a 4-wide bin error); for large steps the two converge on step/2.
        /// Reporting only the bin regime would let rate control under-estimate the
        /// error it is actually introducing.
        /// </summary>
        public int MaxError
        {
            get
            {
                if (Step == 1) return 0;

                var deadBandError = ZeroThreshold - 1;
                var halfStep = Step / 2;
                var binError = Math.Max(halfStep, Step - 1 - halfStep);
                return Math.Max(deadBandError, binError);
            }
        }

    /// <summary>
    /// Smallest coefficient that survives quantisation (i.e. maps to non-zero).
    /// Everything below this cost zero bits, which is the peripheral floor.
    /// </summary>
    public int ZeroThreshold => Step == 1 ? 1 : (int)((long)Step * DeadbandNumerator / DeadbandDenominator);

    /// <summary>
    /// Builds a quantiser for a target bits-per-pixel budget. This is the entry
    /// point per-frame rate control uses: the byte budget determines the step, not
    /// the other way round.
    ///
    /// The mapping is a coarse model on purpose — it is a starting point that
    /// the frame loop refines by measuring actual output, which is the only
    /// reliable way at 11.11 ms per frame.
    /// </summary>
    public static DeadzoneQuantizer ForBpp(double targetBpp)
    {
        if (targetBpp <= 0) throw new ArgumentOutOfRangeException(nameof(targetBpp));

        // Rule of thumb: at 0.45 bpp the step is roughly 4-8 for typical 8-bit
        // content after the 5/3 transform; halving the budget roughly doubles
        // the step. Clamp so we never leave the lossless regime by accident.
        var step = (int)Math.Round(8.0 * Math.Pow(0.45 / targetBpp, 1.0 / 2.0));
        return new DeadzoneQuantizer(Math.Clamp(step, 1, 4096));
    }
}