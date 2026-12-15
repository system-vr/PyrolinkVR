using System;
using System.Buffers.Binary;
using PyrolinkVR.Encode;
using PyrolinkVR.Protocol;
using PyrolinkVR.Transport;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

public sealed class MicTrackingAndGainTests
{
    [Fact]
    public void ReceiveClassified_AudioPacket_PassesChunkSequence_AndIsNotRejected()
    {
        var keysA = SessionCrypto.GenerateKeyPair();
        var keysB = SessionCrypto.GenerateKeyPair();
        var clientKeys = SessionCrypto.DeriveKeys(keysA.PrivateKey, keysB.PublicKey, keysA.PublicKey, 1, SessionRole.Client);
        var hostKeys = SessionCrypto.DeriveKeys(keysB.PrivateKey, keysA.PublicKey, keysB.PublicKey, 1, SessionRole.Streamer);

        var sender = new DatagramCodec(new SecureSession(clientKeys, 1));
        var receiver = new TrackingReceiver(new DatagramCodec(new SecureSession(hostKeys, 1)));

        var audioPayload = new byte[8 + 960];
        BinaryPrimitives.WriteUInt32LittleEndian(audioPayload, 48000);
        BinaryPrimitives.WriteUInt16LittleEndian(audioPayload.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(audioPayload.AsSpan(6), 1);
        audioPayload[8] = 0x42;

        var dgram = new byte[DatagramHeader.Size + audioPayload.Length + SessionCrypto.TagSize];
        var len = sender.SingleFragmented(audioPayload, Channel.Audio, 77, dgram);

        uint receivedSeq = 0;
        int receivedLen = 0;
        var result = receiver.ReceiveClassified(
            dgram.AsSpan(0, len),
            pcRecvTimeUs: 1000,
            onAudio: (seq, span) =>
            {
                receivedSeq = seq;
                receivedLen = span.Length;
            });

        Assert.Equal(TrackingReceiveResult.Audio, result);
        Assert.Equal(77u, receivedSeq);
        Assert.Equal(audioPayload.Length, receivedLen);
        Assert.Equal(0, receiver.Rejected);
    }

    [Fact]
    public void LiveTuningTracker_MicGain_ClampsAndDeduplicates()
    {
        var tracker = new LiveTuningTracker();
        tracker.Reset(new HeadsetProfileSettings { MicGainDb = 0 });

        Assert.False(tracker.TryCreateMicGainCommand(0, out _));
        Assert.True(tracker.TryCreateMicGainCommand(12, out var cmd));
        Assert.Equal("micgain 12", cmd);
        Assert.False(tracker.TryCreateMicGainCommand(12, out _));

        Assert.True(tracker.TryCreateMicGainCommand(30, out cmd));
        Assert.Equal("micgain 24", cmd);
        Assert.True(tracker.TryCreateMicGainCommand(-20, out cmd));
        Assert.Equal("micgain -12", cmd);
    }
}
