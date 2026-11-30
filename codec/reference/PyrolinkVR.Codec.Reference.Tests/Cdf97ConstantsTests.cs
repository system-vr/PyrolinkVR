using Xunit;

namespace PyrolinkVR.Codec.Reference.Tests;

public class Cdf97ConstantsTests
{
    /// <summary>
    /// Path to the vendored shader header. Walking up from the test binary is how
    /// the other suites locate repo-relative files.
    /// </summary>
    private static string VendorHeaderPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "codec", "vendor", "shaders", "dwt_common.h")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "codec", "vendor", "shaders", "dwt_common.h");
    }

    [Fact]
    public void Constants_MatchTheVendoredShader()
    {
        // The whole point: a transcription error here would make every other test
        // in this suite verify the wrong transform, and it would pass.
        var header = File.ReadAllText(VendorHeaderPath());

        Assert.Contains($"ALPHA = FLOAT({Cdf97Constants.Alpha.ToString("F15", System.Globalization.CultureInfo.InvariantCulture)})", header);
        Assert.Contains($"BETA = FLOAT({Cdf97Constants.Beta.ToString("F15", System.Globalization.CultureInfo.InvariantCulture)})", header);
        Assert.Contains($"GAMMA = FLOAT({Cdf97Constants.Gamma.ToString("F15", System.Globalization.CultureInfo.InvariantCulture)})", header);
        Assert.Contains($"DELTA = FLOAT({Cdf97Constants.Delta.ToString("F15", System.Globalization.CultureInfo.InvariantCulture)})", header);
        Assert.Contains($"K = FLOAT({Cdf97Constants.K.ToString("F15", System.Globalization.CultureInfo.InvariantCulture)})", header);
    }

    [Fact]
    public void InvK_IsTheReciprocalOfK()
    {
        // The shader defines inv_K as 1.0 / literal, so it must agree numerically.
        Assert.Equal(1.0 / Cdf97Constants.K, Cdf97Constants.InvK, 15);
    }

    [Fact]
    public void Levels_MatchesTheBitstreamSpecification()
    {
        // bitstream.md: "PyroWave uses the Discrete Wavelet Transform (DWT) with 5
        // levels of decomposition."
        var spec = File.ReadAllText(Path.Combine(
            VendorHeaderPath(), "..", "..", "bitstream", "bitstream.md"));
        Assert.Contains("5 levels of decomposition", spec);
        Assert.Equal(5, Cdf97Constants.Levels);
    }

    [Fact]
    public void TheCodecHasNoIntegerTransform()
    {
        // Guards the shader type assumption: the codec uses half/float arithmetic, not an
        // integer transform.
        var header = File.ReadAllText(VendorHeaderPath());
        Assert.Contains("float16_t", header);
        Assert.DoesNotContain("ivec2 values", header);
    }
}