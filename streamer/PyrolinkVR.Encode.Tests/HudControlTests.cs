using PyrolinkVR.Encode;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

public sealed class HudControlTests
{
    [Fact]
    public void NextHudCommandSeq_wrapsSkippingZero()
    {
        Assert.Equal(1, StreamerScheduling.NextHudCommandSeq(0));
        Assert.Equal(2, StreamerScheduling.NextHudCommandSeq(1));
        Assert.Equal(1, StreamerScheduling.NextHudCommandSeq(255));
    }

    [Fact]
    public void EncodeHudControlPayload_writesHeaderStateAndSeq()
    {
        Span<byte> buf = stackalloc byte[6];
        StreamerScheduling.EncodeHudControlPayload(enabled: true, seq: 7, buf);
        Assert.Equal((byte)'H', buf[0]);
        Assert.Equal((byte)'U', buf[1]);
        Assert.Equal((byte)'D', buf[2]);
        Assert.Equal((byte)'O', buf[3]);
        Assert.Equal(1, buf[4]);
        Assert.Equal(7, buf[5]);

        StreamerScheduling.EncodeHudControlPayload(enabled: false, seq: 8, buf);
        Assert.Equal(0, buf[4]);
        Assert.Equal(8, buf[5]);
    }

    [Fact]
    public void EncodeLogLevelControlPayload_writesHeaderLevelAndSeq()
    {
        Span<byte> buf = stackalloc byte[6];
        StreamerScheduling.EncodeLogLevelControlPayload(StreamerLogLevel.Debug, seq: 5, buf);
        Assert.Equal((byte)'L', buf[0]);
        Assert.Equal((byte)'O', buf[1]);
        Assert.Equal((byte)'G', buf[2]);
        Assert.Equal((byte)'L', buf[3]);
        Assert.Equal(1, buf[4]);
        Assert.Equal(5, buf[5]);

        StreamerScheduling.EncodeLogLevelControlPayload(StreamerLogLevel.Info, seq: 6, buf);
        Assert.Equal(0, buf[4]);
        Assert.Equal(6, buf[5]);
    }
}
