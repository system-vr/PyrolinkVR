using Xunit;

namespace PyrolinkVR.Codec.Reference.Tests;

public class DeadzoneQuantizerTests
{
    [Fact]
    public void StepOne_IsLossless()
    {
        var q = new DeadzoneQuantizer(1);
        foreach (var v in new[] { 0, 1, -1, 7, -7, 1000, -1000 })
        {
            Assert.Equal(v, q.Quantize(v));
            Assert.Equal(v, q.Dequantize(q.Quantize(v)));
        }
        Assert.Equal(0, q.MaxError);
    }

    [Fact]
    public void SmallCoefficients_GoToZero()
    {
        // The dead zone is the mechanism behind the peripheral floor: cheap bits
        // for detail nobody can see at high eccentricity.
        var q = new DeadzoneQuantizer(16);
        var threshold = q.ZeroThreshold;

        for (var v = -(threshold - 1); v < threshold; v++)
        {
            Assert.Equal(0, q.Quantize(v));
        }

        Assert.NotEqual(0, q.Quantize(threshold));
        Assert.NotEqual(0, q.Quantize(-threshold));
    }

    [Fact]
    public void ZeroThresholdFollowsTheDeadbandRatio()
    {
        var q = new DeadzoneQuantizer(16);
        // 16 * 3/4 = 12
        Assert.Equal(12, q.ZeroThreshold);
    }

    [Fact]
    public void Quantize_PreservesSign()
    {
        var q = new DeadzoneQuantizer(8);
        Assert.True(q.Quantize(100) > 0);
        Assert.True(q.Quantize(-100) < 0);
    }

    [Fact]
    public void Quantize_IsMonotonicInMagnitude()
    {
        var q = new DeadzoneQuantizer(4);
        var prev = 0;
        for (var v = 1; v < 1000; v++)
        {
            var cur = q.Quantize(v);
            Assert.True(cur >= prev, $"quantize({v}) = {cur} regressed below {prev}");
            prev = cur;
        }
    }

    [Fact]
    public void ReconstructionError_IsBoundedByMaxError()
    {
        var q = new DeadzoneQuantizer(12);
        for (var v = -5000; v <= 5000; v += 7)
        {
            var reconstructed = q.Dequantize(q.Quantize(v));
            var error = Math.Abs(reconstructed - v);
            Assert.True(error <= q.MaxError, $"coefficient {v} reconstructed as {reconstructed}, error {error} > {q.MaxError}");
        }
    }

        [Fact]
        public void QuantizeDequantize_IsIdempotent()
        {
            // Requantising a reconstruction must return the same symbol, otherwise
            // the rate-control loop's accounting diverges from what the decoder sees.
            foreach (var step in new[] { 2, 3, 5, 8, 16, 64 })
            {
                var q = new DeadzoneQuantizer(step);
                for (var v = -2000; v <= 2000; v++)
                {
                    var symbol = q.Quantize(v);
                    var reconstructed = q.Dequantize(symbol);
                    Assert.Equal(symbol, q.Quantize(reconstructed));
                }
            }
        }

        [Fact]
        public void QuantizeDequantize_IsBoundedForEveryStepValue()
        {
            // Regression guard: the first implementation used ceil division and
            // reconstruction then landed outside the bin, exceeding MaxError.
            foreach (var step in new[] { 2, 3, 4, 5, 7, 8, 16, 31, 64, 255 })
            {
                var q = new DeadzoneQuantizer(step);
                for (var v = -3000; v <= 3000; v++)
                {
                    var error = Math.Abs(q.Dequantize(q.Quantize(v)) - v);
                    Assert.True(error <= q.MaxError,
                        $"step {step}, coefficient {v}: error {error} exceeds MaxError {q.MaxError}");
                }
            }
        }

    [Fact]
    public void LargerStep_MeansFewerNonZeroCoefficients()
    {
        // Rate control's primary lever: bigger step, fewer symbols, fewer bits.
        var random = new Random(3);
        var coefficients = new int[1000];
        for (var i = 0; i < coefficients.Length; i++) coefficients[i] = random.Next(-1000, 1000);

        int NonZeroFor(int step)
        {
            var q = new DeadzoneQuantizer(step);
            var count = 0;
            foreach (var c in coefficients) if (q.Quantize(c) != 0) count++;
            return count;
        }

        var previous = int.MaxValue;
        foreach (var step in new[] { 2, 4, 8, 16, 32 })
        {
            var count = NonZeroFor(step);
            Assert.True(count <= previous, $"step {step} produced {count} non-zeros, more than the smaller step's {previous}");
            previous = count;
        }
    }

    [Fact]
    public void Quantize_IsDeterministic()
    {
        var q = new DeadzoneQuantizer(7);
        var random = new Random(11);
        for (var i = 0; i < 1000; i++)
        {
            var v = random.Next(int.MinValue / 2, int.MaxValue / 2);
            Assert.Equal(q.Quantize(v), q.Quantize(v));
        }
    }

    [Fact]
    public void ForBpp_ClampsToSanity()
    {
            // A budget far above the normal operating range must land in the
            // near-lossless regime, not a fractional or zero step.
            Assert.True(DeadzoneQuantizer.ForBpp(10.0).Step <= 2);
            Assert.True(DeadzoneQuantizer.ForBpp(0.01).Step > 1);
            Assert.True(DeadzoneQuantizer.ForBpp(0.01).Step <= 4096);
            Assert.Throws<ArgumentOutOfRangeException>(() => DeadzoneQuantizer.ForBpp(0));
        }

        [Fact]
        public void ForBpp_AtTheReferenceOperatingPoint_IsInTheExpectedBand()
        {
            // Plan §1: the reference quality point is ~0.45 bpp; the foveated
            // peripheral floor is ~0.05 bpp. Those must map to sane steps.
            var atReference = DeadzoneQuantizer.ForBpp(0.45).Step;
            var atFloor = DeadzoneQuantizer.ForBpp(0.05).Step;

            Assert.InRange(atReference, 4, 12);
            Assert.InRange(atFloor, atReference * 2, 4096);
        }

    [Fact]
    public void ForBpp_IsMonotonic()
    {
        // A tighter budget must never produce a smaller step.
        var steps = new[] { 1.0, 0.5, 0.3, 0.2, 0.1, 0.05 }
            .Select(bpp => DeadzoneQuantizer.ForBpp(bpp).Step)
            .ToArray();

        for (var i = 1; i < steps.Length; i++)
        {
            Assert.True(steps[i] >= steps[i - 1], $"step regressed at index {i}: {steps[i - 1]} -> {steps[i]}");
        }
    }

    [Fact]
    public void ExtremeInput_DoesNotOverflow()
    {
        var q = new DeadzoneQuantizer(3);
        Assert.Equal(int.MinValue == 0 ? 0 : q.Quantize(int.MinValue), q.Quantize(int.MinValue));
        _ = q.Quantize(int.MaxValue);
        _ = q.Dequantize(int.MaxValue);
        _ = q.Dequantize(int.MinValue);
    }
}