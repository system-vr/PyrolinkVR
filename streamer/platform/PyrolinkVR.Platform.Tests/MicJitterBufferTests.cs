using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

public sealed class MicJitterBufferTests
{
    private static byte[] MakePacket(short sampleValue, ushort flags = 0x0001, int frames = MicJitterBuffer.ChunkFrames)
    {
        var buf = new byte[AudioFormat.HeaderSize + frames * 2];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), AudioFormat.SampleRate);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(6, 2), flags);
        var pcm = MemoryMarshal.Cast<byte, short>(buf.AsSpan(AudioFormat.HeaderSize));
        pcm.Fill(sampleValue);
        return buf;
    }

    [Fact]
    public void IsolatedSinglePacketLoss_IsFullyRecoveredByRedundantCopy_WithZeroPlc()
    {
        var jb = new MicJitterBuffer();
        const int total = 40;

        // Drop every 5th primary packet (20% isolated loss), but deliver its redundant copy on the next tick.
        for (uint seq = 0; seq < total; seq++)
        {
            if (seq % 5 != 2)
            {
                jb.PushPacket(seq, MakePacket((short)(100 + seq), flags: 0x0001));
            }
            if (seq > 0)
            {
                jb.PushPacket(seq - 1, MakePacket((short)(100 + seq - 1), flags: (ushort)(0x0001 | MicJitterBuffer.AudioFlagRedundant)));
            }

            // Once 4 packets are in flight, drain one per tick to mimic steady WASAPI playout.
            if (seq >= 4)
            {
                Assert.True(jb.TryDequeuePlayChunk(isBufferLow: false, out var chunk, out var usedPlc));
                Assert.False(usedPlc);
                Assert.NotNull(chunk);
                Assert.Equal((short)(100 + seq - 4), chunk![0]);
            }
        }

        var stats = jb.GetStats();
        Assert.Equal(0, stats.PlcFrames);
        Assert.True(stats.RedundantRecovered > 0);
    }

    [Fact]
    public void BurstArrival_RetainsAllChunksWithoutDropping()
    {
        var jb = new MicJitterBuffer();
        for (uint seq = 0; seq < 8; seq++)
        {
            jb.PushPacket(seq, MakePacket((short)(1000 + seq)));
        }

        for (uint seq = 0; seq < 8; seq++)
        {
            Assert.True(jb.TryDequeuePlayChunk(isBufferLow: false, out var chunk, out var usedPlc));
            Assert.False(usedPlc);
            Assert.Equal((short)(1000 + seq), chunk![0]);
        }
    }

    [Fact]
    public void UnrecoveredLoss_SynthesizesSmoothDecayingPlcInsteadOfZeroClick()
    {
        var jb = new MicJitterBuffer();
        // Prefill seq 0, 1, 2, then drop seq 3 completely, then deliver seq 4.
        jb.PushPacket(0, MakePacket(10000));
        jb.PushPacket(1, MakePacket(10000));
        jb.PushPacket(2, MakePacket(10000));
        jb.PushPacket(4, MakePacket(10000));

        // Play 0, 1, 2
        for (int i = 0; i < 3; i++)
        {
            Assert.True(jb.TryDequeuePlayChunk(isBufferLow: false, out var c, out var plc));
            Assert.False(plc);
            Assert.Equal(10000, c![0]);
        }

        // Seq 3 is missing while seq 4 is buffered -> PLC with ~0.707 decay (~7070)
        Assert.True(jb.TryDequeuePlayChunk(isBufferLow: false, out var plcChunk, out var usedPlc));
        Assert.True(usedPlc);
        Assert.InRange(plcChunk![0], (short)6900, (short)7200);

        // Seq 4 plays cleanly next
        Assert.True(jb.TryDequeuePlayChunk(isBufferLow: false, out var c4, out var plc4));
        Assert.False(plc4);
        Assert.Equal(10000, c4![0]);
    }

    [Fact]
    public void GainAndSoftLimiter_BoostsQuietSpeechAndPreventsClipping()
    {
        var jb = new MicJitterBuffer();
        jb.SetGainDb(24.0f);

        var src = new short[MicJitterBuffer.ChunkFrames];
        var dst = new short[MicJitterBuffer.ChunkFrames];
        Array.Fill(src, (short)8000);

        jb.ApplyGainAndSoftLimit(src, dst);
        Assert.All(dst, s => Assert.InRange(s, (short)28000, short.MaxValue));
        Assert.True(jb.GetStats().PeakDbfs > -2.0f);
    }

    [Fact]
    public void PushPacket_ResyncsCleanly_WhenSequenceResetsToZeroAfterReconnect()
    {
        var jb = new MicJitterBuffer();
        jb.PushPacket(401645, MakePacket(2000));
        jb.PushPacket(401646, MakePacket(2000));
        jb.PushPacket(401647, MakePacket(2000));
        Assert.True(jb.TryDequeuePlayChunk(isBufferLow: false, out var pre, out var prePlc));
        Assert.False(prePlc);
        Assert.Equal(2000, pre![0]);

        // Client reconnects and resets mic_frame_index_ to 0: must resync instead of dropping forever.
        jb.PushPacket(0, MakePacket(7777));
        jb.PushPacket(1, MakePacket(7778));
        jb.PushPacket(2, MakePacket(7779));

        Assert.True(jb.TryDequeuePlayChunk(isBufferLow: false, out var c0, out var plc0));
        Assert.False(plc0);
        Assert.Equal(7777, c0![0]);
        Assert.True(jb.TryDequeuePlayChunk(isBufferLow: false, out var c1, out var plc1));
        Assert.False(plc1);
        Assert.Equal(7778, c1![0]);

        // Explicit Reset() clears buffered sequence state for immediate reuse.
        jb.Reset();
        jb.PushPacket(0, MakePacket(4321));
        jb.PushPacket(1, MakePacket(4322));
        jb.PushPacket(2, MakePacket(4323));
        Assert.True(jb.TryDequeuePlayChunk(isBufferLow: false, out var r0, out var rPlc));
        Assert.False(rPlc);
        Assert.Equal(4321, r0![0]);
    }
}
