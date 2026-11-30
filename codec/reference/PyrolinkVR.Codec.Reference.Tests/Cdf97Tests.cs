using Xunit;

namespace PyrolinkVR.Codec.Reference.Tests;

public class Cdf97Tests
{
    [Fact]
    public void ForwardInverse_ReconstructsWithinFloatTolerance()
    {
        // Irreversible means "not exact", not "not invertible": the round trip must
        // reconstruct closely or the codec could not decode what it encodes.
        var random = new Random(11);
        for (var n = 4; n <= 64; n *= 2)
        {
            var original = new double[n];
            for (var i = 0; i < n; i++) original[i] = random.NextDouble() * 255.0;

            var buffer = original.ToArray();
            Cdf97.Forward<double>(buffer);
            Cdf97.Inverse<double>(buffer);

            for (var i = 0; i < n; i++)
            {
                Assert.True(Math.Abs(buffer[i] - original[i]) < 1e-6,
                    $"n={n} index {i}: {original[i]} -> {buffer[i]}");
            }
        }
    }

    [Fact]
    public void Forward_IsDeterministic()
    {
        var a = new double[] { 10, 20, 30, 40, 50, 60, 70, 80 };
        var b = a.ToArray();
        Cdf97.Forward<double>(a);
        Cdf97.Forward<double>(b);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Forward_CompactsEnergyIntoTheLowPassBand()
    {
        // The property foveation and rate control both rely on.
        var n = 32;
        var ramp = new double[n];
        for (var i = 0; i < n; i++) ramp[i] = i * 4.0;

        Cdf97.Forward<double>(ramp);

        var half = n / 2;
        var lowEnergy = 0.0;
        var highEnergy = 0.0;
        for (var i = 0; i < half; i++)
        {
            lowEnergy += Math.Abs(ramp[i]);
            highEnergy += Math.Abs(ramp[i + half]);
        }

        Assert.True(highEnergy < lowEnergy * 0.25,
            $"high band {highEnergy:F1} should be much smaller than low band {lowEnergy:F1}");
    }

    [Fact]
    public void Forward_ConstantInput_ProducesNearZeroHighPass()
    {
        var n = 16;
        var data = new double[n];
        Array.Fill(data, 100.0);

        Cdf97.Forward<double>(data);

        for (var i = n / 2; i < n; i++)
        {
            Assert.True(Math.Abs(data[i]) < 1e-6, $"high-pass coefficient {i} was {data[i]}");
        }
    }

    [Fact]
    public void TwoD_RoundTrips()
    {
        const int w = 32;
        const int h = 32;
        var random = new Random(3);
        var original = new double[w * h];
        for (var i = 0; i < original.Length; i++) original[i] = random.NextDouble() * 255.0;

        var plane = original.ToArray();
        Cdf97.Forward2D<double>(plane, w, h);
        Cdf97.Inverse2D<double>(plane, w, h);

        for (var i = 0; i < original.Length; i++)
        {
            Assert.True(Math.Abs(plane[i] - original[i]) < 1e-5,
                $"index {i}: {original[i]} -> {plane[i]}");
        }
    }

    [Fact]
    public void TwoD_IsDeterministic()
    {
        const int w = 16;
        const int h = 16;
        var random = new Random(5);
        var seed = new double[w * h];
        for (var i = 0; i < seed.Length; i++) seed[i] = random.NextDouble() * 255.0;

        var a = seed.ToArray();
        var b = seed.ToArray();
        Cdf97.Forward2D<double>(a, w, h);
        Cdf97.Forward2D<double>(b, w, h);

        Assert.Equal(a, b);
    }

    [Fact]
    public void TwoD_StopsDecomposingWhenTheAxisIsTooSmall()
    {
        // A 4x4 plane cannot support 5 levels; it must stop rather than corrupt.
        const int w = 4;
        const int h = 4;
        var original = new double[w * h];
        for (var i = 0; i < original.Length; i++) original[i] = i;

        var plane = original.ToArray();
        Cdf97.Forward2D<double>(plane, w, h);
        Cdf97.Inverse2D<double>(plane, w, h);

        for (var i = 0; i < original.Length; i++)
        {
            Assert.True(Math.Abs(plane[i] - original[i]) < 1e-9, $"index {i}");
        }
    }

    [Fact]
    public void SingleSample_IsANoOp()
    {
        var one = new double[] { 42.0 };
        Cdf97.Forward<double>(one);
        Assert.Equal(42.0, one[0], 12);
    }

    [Fact]
    public void FloatAndDoublePaths_BothReconstruct()
    {
        // The float path is what a full-precision GPU would do; it must at least be
        // self-consistent, or the divergence audit measures noise.
        var n = 64;
        var random = new Random(9);
        var original = new float[n];
        for (var i = 0; i < n; i++) original[i] = (float)(random.NextDouble() * 255.0);

        var buffer = original.ToArray();
        Cdf97.Forward<float>(buffer);
        Cdf97.Inverse<float>(buffer);

        for (var i = 0; i < n; i++)
        {
            Assert.True(Math.Abs(buffer[i] - original[i]) < 1e-3,
                $"index {i}: {original[i]} -> {buffer[i]}");
        }
    }
}