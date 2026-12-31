using System.Runtime.InteropServices;
using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public sealed class VrHandTrackingTests
{
    [Fact]
    public void QuaternionQuantization_RoundTripErrorIsBelowOneTenThousandth()
    {
        var samples = new[]
        {
            0.0f, 1.0f, -1.0f, 0.5f, -0.5f,
            MathF.Sqrt(0.5f), -MathF.Sqrt(0.5f),
            0.123456f, -0.987654f, 0.70710678f,
        };

        foreach (var v in samples)
        {
            var q = VrHandTrackingPublisher.QuantizeQuaternionComponent(v);
            var back = VrHandTrackingPublisher.DequantizeQuaternionComponent(q);
            Assert.True(MathF.Abs(back - v) < 1e-4f, $"Quantization error too large for {v}: got {back}");
        }

        Assert.Equal((short)0, VrHandTrackingPublisher.QuantizeQuaternionComponent(float.NaN));
        Assert.Equal((short)32767, VrHandTrackingPublisher.QuantizeQuaternionComponent(2.5f));
        Assert.Equal((short)-32767, VrHandTrackingPublisher.QuantizeQuaternionComponent(-2.5f));
    }

    [Fact]
    public void VrHandTrackingPublisher_WritesValidPlhtSeqlockAndClearsOnDisable()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return;

        var channel = $"Local\\PyrolinkVR.HandTracking.Test.{Guid.NewGuid():N}";
        using var publisher = new VrHandTrackingPublisher(channel);

        publisher.SetMode(2);

        var pkt = new byte[VrHandTrackingPublisher.WireSize];
        MemoryMarshal.Write(pkt.AsSpan(0, 4), VrHandTrackingPublisher.Magic);
        MemoryMarshal.Write(pkt.AsSpan(4, 2), VrHandTrackingPublisher.Version);
        pkt[6] = 2; // HandsAndControllers
        MemoryMarshal.Write(pkt.AsSpan(16, 4), 42u); // sequence
        pkt[24] = 0x03; // left hand active | optical
        pkt[624] = 0x05; // right hand active | controller

        publisher.PublishPacket(pkt);
        Assert.Equal(1, publisher.Published);

        Assert.True(VrSharedMemory.TryOpenExisting(
            channel, VrHandTrackingPublisher.ShmSize, writable: false,
            out var mapping, out var view, out var err), err);
        using (mapping)
        using (view)
        {
            Assert.NotNull(view);
            var seq = view!.ReadUInt64(0);
            var ts = view.ReadInt64(8);
            var enabled = view.ReadUInt32(16);
            var mode = view.ReadUInt32(20);
            var magic = view.ReadUInt32(24);
            var pktSeq = view.ReadUInt32(24 + 16);
            var leftFlags = view.ReadByte(24 + 24);
            var rightFlags = view.ReadByte(24 + 624);

            Assert.True(seq > 0 && (seq & 1) == 0);
            Assert.True(ts > 0);
            Assert.Equal(1u, enabled);
            Assert.Equal(2u, mode);
            Assert.Equal(VrHandTrackingPublisher.Magic, magic);
            Assert.Equal(42u, pktSeq);
            Assert.Equal((byte)0x03, leftFlags);
            Assert.Equal((byte)0x05, rightFlags);

            publisher.SetEnabled(false);
            Assert.Equal(0u, view.ReadUInt32(16));
            Assert.Equal(0u, view.ReadUInt32(20));
            Assert.Equal(0L, view.ReadInt64(8));
            Assert.Equal(VrHandTrackingPublisher.Magic, view.ReadUInt32(24));
        }
    }

    [Fact]
    public void PublishPacket_unpacks_legacy_1176_byte_packet_to_1224_byte_shm()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var channel = $"Local\\PyrolinkVR.HandTracking.Legacy.{Guid.NewGuid():N}";
        using var publisher = new VrHandTrackingPublisher(channel);
        publisher.SetMode(2);

        var legacyPkt = new byte[VrHandTrackingPublisher.LegacyWireSize];
        MemoryMarshal.Write(legacyPkt.AsSpan(0, 4), VrHandTrackingPublisher.Magic);
        MemoryMarshal.Write(legacyPkt.AsSpan(4, 2), VrHandTrackingPublisher.Version);
        legacyPkt[6] = 2;
        legacyPkt[24] = 0x03;  // left hand at legacy offset 24
        legacyPkt[600] = 0x05; // right hand at legacy offset 600

        publisher.PublishPacket(legacyPkt);
        Assert.Equal(1, publisher.Published);

        Assert.True(VrSharedMemory.TryOpenExisting(
            channel, VrHandTrackingPublisher.ShmSize, writable: false,
            out var mapping, out var view, out var err), err);
        using (mapping)
        using (view)
        {
            Assert.NotNull(view);
            Assert.Equal((byte)0x03, view!.ReadByte(24 + 24));
            Assert.Equal((byte)0x00, view.ReadByte(24 + 600)); // zeroed aim tail for left
            Assert.Equal((byte)0x05, view.ReadByte(24 + 624)); // right hand unpacked to 624
            Assert.Equal((byte)0x00, view.ReadByte(24 + 1200)); // zeroed aim tail for right
        }
    }

    [Fact]
    public void VrHandTrackingPublisher_ConcurrentPublishModeColorAndDispose_NeverThrowsOrLeavesOddSequence()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return;

        var channel = $"Local\\PyrolinkVR.HandTracking.Race.{Guid.NewGuid():N}";
        try
        {
            var publisher = new VrHandTrackingPublisher(channel);
            publisher.SetMode(2);

            Assert.True(VrSharedMemory.TryOpenExisting(
                channel, VrHandTrackingPublisher.ShmSize, writable: false,
                out var mapping, out var view, out var err), err);

            using (mapping)
            using (view)
            {
                var pkt = new byte[VrHandTrackingPublisher.WireSize];
                MemoryMarshal.Write(pkt.AsSpan(0, 4), VrHandTrackingPublisher.Magic);
                MemoryMarshal.Write(pkt.AsSpan(4, 2), VrHandTrackingPublisher.Version);
                pkt[6] = 2;

                Exception? writerError = null;
                Exception? controlError = null;
                using var go = new ManualResetEventSlim(false);

                var writer = new Thread(() =>
                {
                    try
                    {
                        go.Wait();
                        for (var i = 0; i < 400; i++)
                            publisher.PublishPacket(pkt);
                    }
                    catch (Exception ex) { writerError = ex; }
                });
                var controller = new Thread(() =>
                {
                    try
                    {
                        go.Wait();
                        for (var i = 0; i < 200; i++)
                        {
                            publisher.SetMode((byte)((i % 3) + 1));
                            publisher.SetVoidHandColor((VoidHandColor)(i % 9));
                        }
                    }
                    catch (Exception ex) { controlError = ex; }
                });

                writer.Start();
                controller.Start();
                go.Set();
                Thread.Sleep(5);
                publisher.Dispose();
                writer.Join(3000);
                controller.Join(3000);

                Assert.Null(writerError);
                Assert.Null(controlError);
                Assert.Equal(0UL, view!.ReadUInt64(0) & 1UL);
            }
        }
        finally
        {
            VrSharedMemory.TryDelete(channel);
        }
    }
}
