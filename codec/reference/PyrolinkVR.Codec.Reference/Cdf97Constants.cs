namespace PyrolinkVR.Codec.Reference;

/// <summary>
/// The CDF 9/7 lifting constants, copied verbatim from the vendored codec's
/// <c>shaders/dwt_common.h</c> at pin <c>89f7e47</c>.
///
/// <para>
/// These are the load-bearing values: if the reference and the shader disagree by
/// one ULP in <c>ALPHA</c>, every coefficient shifts slightly and a boundary
/// audit becomes meaningless. The test suite asserts each one against the vendored
/// header so a transcription error cannot pass unnoticed.
/// </para>
///
/// <para>
/// Note the shader uses <c>float16_t</c> by default (<c>FP16</c> build) — the
/// constants are quantised to half precision there. The reference keeps full
/// <c>double</c> values so it represents the "high precision truth"; measuring the
/// gap to a half-float GPU path is exactly the point of the divergence harness.
/// </para>
/// </summary>
public static class Cdf97Constants
{
    public const double Alpha = -1.586134342059924;
    public const double Beta = -0.052980118572961;
    public const double Gamma = 0.882911075530934;
    public const double Delta = 0.443506852043971;

    /// <summary>Low-pass kernel rescale factor.</summary>
    public const double K = 1.230174104914001;

    /// <summary>High-pass kernel rescale factor: the reciprocal of <see cref="K"/>.</summary>
    public const double InvK = 1.0 / 1.230174104914001;

    /// <summary>Number of decomposition levels the codec uses (bitstream.md).</summary>
    public const int Levels = 5;
}