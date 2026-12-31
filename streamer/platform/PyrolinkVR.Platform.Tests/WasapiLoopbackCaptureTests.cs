using System.Buffers.Binary;
using System.Runtime.InteropServices;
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

    [Fact]
    public void ProcessLoopbackInteropStructs_MatchWindowsAbiLayout()
    {
        Assert.Equal(8, Marshal.SizeOf<WasapiLoopbackCapture.AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS>());
        Assert.Equal(12, Marshal.SizeOf<WasapiLoopbackCapture.AUDIOCLIENT_ACTIVATION_PARAMS>());
        Assert.Equal(8, (int)Marshal.OffsetOf<WasapiLoopbackCapture.PROPVARIANT_BLOB>(nameof(WasapiLoopbackCapture.PROPVARIANT_BLOB.cbSize)));
        int expectedBlobPtrOffset = IntPtr.Size == 8 ? 16 : 12;
        int expectedPropVariantSize = IntPtr.Size == 8 ? 24 : 16;
        Assert.Equal(expectedBlobPtrOffset, (int)Marshal.OffsetOf<WasapiLoopbackCapture.PROPVARIANT_BLOB>(nameof(WasapiLoopbackCapture.PROPVARIANT_BLOB.pBlobData)));
        Assert.Equal(expectedPropVariantSize, Marshal.SizeOf<WasapiLoopbackCapture.PROPVARIANT_BLOB>());
    }
}
