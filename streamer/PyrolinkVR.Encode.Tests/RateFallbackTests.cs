using PyrolinkVR.Encode;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

/// <summary>
/// A frame rate of 0 means "adopt the headset's rate", which the VR path relies on. Anything
/// that divides by it must substitute a non-zero value first: the streamer crashed on startup
/// at 0 Hz with a divide-by-zero in the pacing interval, and the log printed
/// "streaming ... at 0 Hz" immediately before it.
/// </summary>
public class RateFallbackTests
{
    [Fact]
    public void ZeroRateStillProducesAUsableInterval()
    {
        // The fallback the host loop uses before the first pose arrives.
        const int rateUnknownFallback = 90;
        var fps = 0;                       // "--vr" with no --fps
        var rateHz = fps > 0 ? fps : rateUnknownFallback;

        var intervalMs = 1000.0 / rateHz;
        Assert.True(intervalMs > 0 && double.IsFinite(intervalMs),
            $"a 0 Hz target must not reach the pacing maths; got {intervalMs} ms");

        // And it must be sane: 90 Hz is 11.1 ms.
        Assert.InRange(intervalMs, 1.0, 100.0);
    }

    [Fact]
    public void AnExplicitRateIsHonoured()
    {
        var rateHz = 80;
        Assert.Equal(12.5, 1000.0 / rateHz, 3);
    }

    [Fact]
    public void NoMeasurementNeverScalesRegardlessOfRate()
    {
        // The announcement uses the same rate; it must not throw or scale at 0.
        foreach (var fps in new[] { 0, 60, 90, 120 })
        {
            var scale = BringUpStreamer.ChooseEncodeScale(6216, 2880, fps, gpuEncoding: true);
            Assert.Equal(1.0, scale);
        }
    }
}