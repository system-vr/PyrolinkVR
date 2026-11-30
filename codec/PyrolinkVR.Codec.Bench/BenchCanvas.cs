namespace PyrolinkVR.Codec.Bench;

/// <summary>
/// A named canvas the bench measures, derived from the headsets' render targets.
/// </summary>
/// <remarks>
/// Quest 3 uses 1680x1760 per eye (the SteamVR default profile resolution).
/// Play For Dream MR must reach 5530x5120 total, i.e. 2765x5120 per eye after
/// stereo packing (the requirement that motivated foveated streaming).
/// </remarks>
public readonly record struct BenchCanvas(string Name, int Width, int Height, string Note)
{
    public int Pixels => Width * Height;

    public static readonly BenchCanvas Quest3PerEye = new(
        "quest3-per-eye", 1680, 1760,
        "Quest 3 per-eye render target (SteamVR default profile).");

    public static readonly BenchCanvas PfdMrStereoPacked = new(
        "pfdmr-stereo-packed", 5530, 5120,
        "Play For Dream MR total canvas, stereo-packed (2 x 2765x5120).");

    public static readonly BenchCanvas PfdMrPerEye = new(
            "pfdmr-per-eye", 5530, 5120,
            "Play For Dream MR single eye: 3840x3552 panel supersampled 1.44x on both axes. NOTE: an earlier "
            + "version of this canvas was 2765x5120, which is HALF the width of an eye (aspect 0.54 vs the "
            + "panel's 1.081) and halved every cost measured on it.");

    public static readonly IReadOnlyList<BenchCanvas> All = new[] { Quest3PerEye, PfdMrPerEye, PfdMrStereoPacked };
}