using Xunit;

namespace PyrolinkVR.Codec.Reference.Tests;

public class DivergenceReportTests
{
    private static float[] Ramp(int w, int h)
    {
        var p = new float[w * h];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++) p[y * w + x] = (x * 4 + y * 2) % 256;
        }
        return p;
    }

    private static float[] Noise(int w, int h, int seed)
    {
        var r = new Random(seed);
        var p = new float[w * h];
        for (var i = 0; i < p.Length; i++) p[i] = (float)(r.NextDouble() * 255.0);
        return p;
    }

    [Fact]
    public void SmoothContent_AgreesAcrossPrecisions()
    {
        // Low-frequency content keeps coefficients well away from quantisation
        // boundaries, so a float/double split should not flip anything.
        var result = DivergenceReport.Analyse(Ramp(32, 32), 32, 32, quantStep: 8);

        Assert.Equal(1024, result.CoefficientCount);
        Assert.True(result.Agrees, $"expected agreement, got: {result}");
    }

    [Fact]
    public void Result_ReportsAllTheFieldsNeededToJudgeRisk()
    {
        var result = DivergenceReport.Analyse(Noise(16, 16, 3), 16, 16, quantStep: 16);

        Assert.Equal(256, result.CoefficientCount);
        Assert.True(result.MaxFloatDelta >= 0);
        Assert.True(result.MinBoundaryMargin >= 0);
        Assert.True(result.AtRiskCount >= 0);
        Assert.True(result.AtRiskCount <= result.CoefficientCount);
    }

    [Fact]
    public void SmallerQuantStep_PutsMoreCoefficientsNearBoundaries()
    {
        // A finer quantiser has boundaries closer together, so the same float
        // divergence threatens more coefficients. This is the reason the audit
        // matters more at low bpp than at high.
        var coarse = DivergenceReport.Analyse(Noise(32, 32, 7), 32, 32, quantStep: 64);
        var fine = DivergenceReport.Analyse(Noise(32, 32, 7), 32, 32, quantStep: 2);

        Assert.True(fine.MinBoundaryMargin < coarse.MinBoundaryMargin,
            $"fine step should have a smaller margin: {fine.MinBoundaryMargin} vs {coarse.MinBoundaryMargin}");
        Assert.True(fine.AtRiskCount >= coarse.AtRiskCount);
    }

    [Fact]
    public void BoundaryMargin_IsZeroAtABoundaryAndMaximalInTheMiddle()
    {
        const int step = 10;
        // Dead band is 10 * 3/4 = 7.5, so boundaries are at 7.5, 17.5, 27.5 ...
        Assert.Equal(0.0, DivergenceReport.BoundaryMargin(7.5, step), 9);
        Assert.Equal(0.0, DivergenceReport.BoundaryMargin(17.5, step), 9);
        // Mid-bin at 12.5 is 5 from either boundary.
        Assert.Equal(5.0, DivergenceReport.BoundaryMargin(12.5, step), 9);
    }

    [Fact]
    public void BoundaryMargin_IsSymmetricAroundZero()
    {
        const int step = 8;
        Assert.Equal(
            DivergenceReport.BoundaryMargin(33.7, step),
            DivergenceReport.BoundaryMargin(-33.7, step), 12);
    }

    [Fact]
    public void BoundaryMargin_InsideTheDeadBand_IsTheDistanceToItsEdge()
    {
        const int step = 16;      // dead band 12
        Assert.Equal(12.0, DivergenceReport.BoundaryMargin(0.0, step), 9);
        Assert.Equal(2.0, DivergenceReport.BoundaryMargin(10.0, step), 9);
        Assert.Equal(0.5, DivergenceReport.BoundaryMargin(-11.5, step), 9);
    }

    [Fact]
    public void Analyse_RejectsNonsenseInput()
    {
        Assert.Throws<ArgumentException>(() => DivergenceReport.Analyse(new float[16], 3, 4));
        Assert.Throws<ArgumentException>(() => DivergenceReport.Analyse(new float[16], 4, 3));
        Assert.Throws<ArgumentException>(() => DivergenceReport.Analyse(new float[4], 4, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => DivergenceReport.Analyse(new float[16], 4, 4, quantStep: 0));
    }

    [Fact]
    public void Agrees_AndSafe_AreDistinctProperties()
    {
        // It is possible (and useful to distinguish) for both precisions to produce
        // identical quantised output while some coefficient still sits near a
        // boundary -- harmless here, but a warning that another platform might flip it.
        var result = DivergenceReport.Analyse(Ramp(16, 16), 16, 16, quantStep: 4);
        Assert.True(result.Agrees);
        // Whether it is also Safe depends on content; both answers are informative.
        Assert.True(result.Safe || result.AtRiskCount > 0);
    }
}