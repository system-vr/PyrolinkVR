using System.Buffers.Binary;
using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public sealed class WasapiLoopbackCaptureTests
{
    [Fact]
    public void WritePacketHeader_EncodesSampleRateChannelsAndFlagsLittleEndian()
    {
        Span<byte> buf = stackalloc byte[WasapiLoopbackCapture.HeaderSize + 16];
        var written = WasapiLoopbackCapture.WritePacketHeader(buf, 48000, 2, 0);

        Assert.Equal(WasapiLoopbackCapture.HeaderSize, written);
        Assert.Equal(48000u, BinaryPrimitives.ReadUInt32LittleEndian(buf[0..4]));
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(buf[4..6]));
        Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(buf[6..8]));
    }

    [Fact]
    public void TryStart_OpensOrFailsCleanlyWithoutThrowing()
    {
        using var capture = WasapiLoopbackCapture.TryStart(_ => { }, out var reason);
        if (capture is null)
            Assert.False(string.IsNullOrWhiteSpace(reason));
        else
            Assert.Null(reason);
    }
}
