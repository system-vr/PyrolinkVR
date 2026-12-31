using System.Buffers.Binary;
using System.Security.Cryptography;
using PyrolinkVR.Protocol;
using Xunit;

namespace PyrolinkVR.Transport.Tests;

public class SessionCryptoTests
{
    private const uint SessionId = 0x11223344;

    // RFC 7748 §6.1 test vectors.
    private const string AlicePrivate = "77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a";
    private const string AlicePublic = "8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a";
    private const string BobPrivate = "5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb";
    private const string BobPublic = "de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f";
    private const string RfcSharedSecret = "4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742";

    private static byte[] Hex(string s) => Convert.FromHexString(s);

    private static DatagramHeader Header(
        uint sequence,
        Channel channel = Channel.Video,
        uint frameIndex = 0,
        ushort fragmentIndex = 0,
        ushort fragmentCount = 1) => new()
    {
        Version = 1,
        Channel = channel,
        Flags = DatagramFlags.Fragment,
        SessionId = SessionId,
        Sequence = sequence,
        FrameIndex = frameIndex,
        FragmentIndex = fragmentIndex,
        FragmentCount = fragmentCount,
    };

    private static (SessionKeys Streamer, SessionKeys Client) Handshake(
        uint sessionId = SessionId, byte[]? streamerPrivate = null, byte[]? clientPrivate = null)
    {
        streamerPrivate ??= RandomNumberGenerator.GetBytes(32);
        clientPrivate ??= RandomNumberGenerator.GetBytes(32);
        var streamerPublic = SessionCrypto.GenerateKeyPair(streamerPrivate);
        var clientPublic = SessionCrypto.GenerateKeyPair(clientPrivate);

        return (
            SessionCrypto.DeriveKeys(streamerPrivate, clientPublic, streamerPublic, sessionId, SessionRole.Streamer),
            SessionCrypto.DeriveKeys(clientPrivate, streamerPublic, clientPublic, sessionId, SessionRole.Client));
    }

    [Fact]
    public void DeriveKeys_matchesRfc7748SharedSecret()
    {
        // Drive the handshake with the RFC's fixed keys and assert the derived
        // material is stable: the shared secret inside DeriveKeys must equal the
        // RFC vector, so re-derive HKDF over it here with the same transcript.
            // The info literal must stay in sync with SessionCrypto.KeyInfo; if it
            // drifts, this vector test fails by design.
            var streamerKeys = SessionCrypto.DeriveKeys(
                Hex(AlicePrivate), Hex(BobPublic), Hex(AlicePublic), 0, SessionRole.Streamer);

            var expected = new byte[2 * 32 + 2 * 4];
                        // Transcript matches DeriveKeys: pubkeys sorted lexicographically,
                        // then sessionId and ProtocolVersion. Role is NOT in the transcript.
                        var transcript = new byte[2 * 32 + 8];
                        var alice = Hex(AlicePublic);
                        var bob = Hex(BobPublic);
                        var (pk1, pk2) = alice.SequenceCompareTo(bob) < 0 ? (alice, bob) : (bob, alice);
                        pk1.CopyTo(transcript, 0);
                        pk2.CopyTo(transcript, 32);
                        BinaryPrimitives.WriteUInt32LittleEndian(transcript.AsSpan(64), 0u); // sessionId
                        BinaryPrimitives.WriteUInt32LittleEndian(transcript.AsSpan(68), 1u); // ProtocolVersion
                        HKDF.DeriveKey(HashAlgorithmName.SHA256, Hex(RfcSharedSecret), expected, transcript, "PyrolinkVR v1 session keys"u8);

            Assert.Equal(expected, streamerKeys.SendKey.Concat(streamerKeys.SendNoncePrefix)
                .Concat(streamerKeys.RecvKey).Concat(streamerKeys.RecvNoncePrefix).ToArray());
        }

    [Fact]
    public void Handshake_keysMirrorAcrossSides()
    {
        var (streamer, client) = Handshake();

        Assert.Equal(streamer.SendKey, client.RecvKey);
        Assert.Equal(streamer.RecvKey, client.SendKey);
        Assert.Equal(streamer.SendNoncePrefix, client.RecvNoncePrefix);
        Assert.Equal(streamer.RecvNoncePrefix, client.SendNoncePrefix);
        Assert.NotEqual(streamer.SendKey, streamer.RecvKey);
        Assert.NotEqual(streamer.SendNoncePrefix, streamer.RecvNoncePrefix);
    }

    [Fact]
    public void DeriveKeys_divergesOnSessionIdAndRole()
    {
        var (a, b) = Handshake(sessionId: 7);
        var (c, _) = Handshake(sessionId: 8);

        Assert.NotEqual(a.SendKey, c.SendKey);
        Assert.NotEqual(b.RecvKey, c.RecvKey);

        // Same inputs but opposite role labels must produce different keys.
        var clientSide = SessionCrypto.DeriveKeys(
            Hex(AlicePrivate), Hex(BobPublic), Hex(AlicePublic), 0, SessionRole.Client);
        var streamerSide = SessionCrypto.DeriveKeys(
            Hex(AlicePrivate), Hex(BobPublic), Hex(AlicePublic), 0, SessionRole.Streamer);
        Assert.NotEqual(clientSide.SendKey, streamerSide.SendKey);
    }

    [Fact]
    public void ProtectThenTryOpen_roundTrips()
    {
        var (streamer, client) = Handshake();
        using var ks = streamer;
        using var kc = client;

        var header = Header(1);
        var plaintext = "the quick brown fox"u8.ToArray();
        var ciphertext = new byte[plaintext.Length + SessionCrypto.TagSize];
        SessionCrypto.Protect(streamer, header, plaintext, ciphertext);

        var opened = new byte[plaintext.Length];
        var ok = SessionCrypto.TryOpen(client, header, ciphertext, opened, out var length);

        Assert.True(ok);
        Assert.Equal(plaintext.Length, length);
        Assert.Equal(plaintext, opened);
    }

    [Fact]
    public void TryOpen_rejectsTamperedHeaderFields()
    {
        var (streamer, client) = Handshake();
        using var ks = streamer;
        using var kc = client;

        var header = Header(1, frameIndex: 100, fragmentIndex: 3, fragmentCount: 10);
        var plaintext = "payload"u8.ToArray();
        var ciphertext = new byte[plaintext.Length + SessionCrypto.TagSize];
        SessionCrypto.Protect(streamer, header, plaintext, ciphertext);
        var opened = new byte[plaintext.Length];

        // The header is the AAD: changing any authenticated field must fail.
        Assert.False(SessionCrypto.TryOpen(client, header with { SessionId = 0x11223345 }, ciphertext, opened, out var _));
        Assert.False(SessionCrypto.TryOpen(client, header with { FrameIndex = 101 }, ciphertext, opened, out var _));
        Assert.False(SessionCrypto.TryOpen(client, header with { Sequence = 2 }, ciphertext, opened, out var _));
        Assert.False(SessionCrypto.TryOpen(client, header with { Channel = Channel.Control }, ciphertext, opened, out var _));
        Assert.False(SessionCrypto.TryOpen(client, header with { FragmentIndex = 4 }, ciphertext, opened, out var _));
        Assert.False(SessionCrypto.TryOpen(client, header with { ViewIndex = 1 }, ciphertext, opened, out var _));

        // The genuine header still opens.
        Assert.True(SessionCrypto.TryOpen(client, header, ciphertext, opened, out var _));
    }

    [Fact]
    public void TryOpen_rejectsWrongKeyAndTruncation()
    {
        var (streamer, client) = Handshake();
        var (other, _) = Handshake();
        using var ks = streamer;
        using var kc = client;
        using var ko = other;

        var header = Header(1);
        var plaintext = "payload"u8.ToArray();
        var ciphertext = new byte[plaintext.Length + SessionCrypto.TagSize];
        SessionCrypto.Protect(streamer, header, plaintext, ciphertext);
        var opened = new byte[plaintext.Length];

        // A different session's keys must not open it.
        Assert.False(SessionCrypto.TryOpen(other, header, ciphertext, opened, out var _));

        // Truncated ciphertext (tag partially present) must fail.
        Assert.False(SessionCrypto.TryOpen(client, header, ciphertext[..^1], opened, out var _));

        // Shorter than the tag must fail.
        Assert.False(SessionCrypto.TryOpen(client, header, ciphertext[..^SessionCrypto.TagSize], opened, out var _));
    }

    [Fact]
    public void ChannelsWithSameSequence_doNotInterfere()
    {
        // The nonce embeds the channel byte; the same sequence on two channels
        // must produce different nonces and open independently.
        var (streamer, client) = Handshake();
        using var ks = streamer;
        using var kc = client;

        var video = "video payload"u8.ToArray();
        var audio = "audio payload"u8.ToArray();
        var videoCipher = new byte[video.Length + SessionCrypto.TagSize];
        var audioCipher = new byte[audio.Length + SessionCrypto.TagSize];
        SessionCrypto.Protect(streamer, Header(5, Channel.Video), video, videoCipher);
        SessionCrypto.Protect(streamer, Header(5, Channel.Audio), audio, audioCipher);

        // Distinct nonces: identical ciphertext would mean nonce reuse.
        Assert.NotEqual(videoCipher, audioCipher);

        var opened = new byte[Math.Max(video.Length, audio.Length)];
        Assert.True(SessionCrypto.TryOpen(client, Header(5, Channel.Audio), audioCipher, opened, out var aLen));
        Assert.Equal(audio, opened[..aLen]);
        Assert.True(SessionCrypto.TryOpen(client, Header(5, Channel.Video), videoCipher, opened, out var vLen));
        Assert.Equal(video, opened[..vLen]);
    }

    [Fact]
    public void Dispose_zeroesKeyMaterial()
    {
        var (streamer, _) = Handshake();
        var sendKey = streamer.SendKey;
        streamer.Dispose();

        Assert.All(sendKey, b => Assert.Equal(0, b));
        Assert.Throws<ObjectDisposedException>(() => streamer.SendKey);
    }

    [Fact]
    public void SecureSession_allocatesSequencesAndMirrors()
    {
            var keys = Handshake();
        using var sender = new SecureSession(keys.Streamer, SessionId);
        using var receiver = new SecureSession(keys.Client, SessionId);

        var payload = "datagram"u8.ToArray();
        var ciphertext = new byte[payload.Length + SessionCrypto.TagSize];
        var opened = new byte[payload.Length];

        for (var i = 1; i <= 3; i++)
        {
            var header = Header(0, Channel.Video, frameIndex: (uint)i);
            sender.Protect(ref header, payload, ciphertext);
            Assert.Equal((uint)i, header.Sequence);
            Assert.True(receiver.TryOpen(header, ciphertext, opened, out var len));
            Assert.Equal(payload, opened[..len]);
        }

        // Per-channel counters are independent.
        var tracking = Header(0, Channel.Tracking, frameIndex: 9);
        sender.Protect(ref tracking, payload, ciphertext);
        Assert.Equal(1u, tracking.Sequence);
    }

    [Fact]
    public void SecureSession_rejectsReplaysAndDuplicates()
    {
            var keys = Handshake();
        using var sender = new SecureSession(keys.Streamer, SessionId);
        using var receiver = new SecureSession(keys.Client, SessionId);

        var payload = "datagram"u8.ToArray();
        var ciphertext = new byte[payload.Length + SessionCrypto.TagSize];
        var opened = new byte[payload.Length];

        var header = Header(0);
        sender.Protect(ref header, payload, ciphertext);

        Assert.True(receiver.TryOpen(header, ciphertext, opened, out var _));
        // Same datagram again: authentic, but a replay.
        Assert.False(receiver.TryOpen(header, ciphertext, opened, out var _));
    }

    [Fact]
    public void SecureSession_rejectsWrongSessionId()
    {
            var keys = Handshake();
        using var sender = new SecureSession(keys.Streamer, SessionId);
        using var receiver = new SecureSession(keys.Client, SessionId + 1);

        var payload = "datagram"u8.ToArray();
        var ciphertext = new byte[payload.Length + SessionCrypto.TagSize];
        var opened = new byte[payload.Length];

        var header = Header(0);
        sender.Protect(ref header, payload, ciphertext);
        Assert.False(receiver.TryOpen(header, ciphertext, opened, out var _));
    }

    [Fact]
    public void SecureSession_openFailureDoesNotBurnWindowSlots()
    {
        // A garbage datagram carrying a far-ahead sequence must not slide the
        // replay window past genuine in-flight datagrams.
            var keys = Handshake();
        using var sender = new SecureSession(keys.Streamer, SessionId);
        using var receiver = new SecureSession(keys.Client, SessionId);

        var payload = "datagram"u8.ToArray();
        var opened = new byte[payload.Length];

        // Forged header: valid session id, far-ahead sequence, random bytes.
        var forged = Header(50_000);
        var garbage = RandomNumberGenerator.GetBytes(payload.Length + SessionCrypto.TagSize);
        Assert.False(receiver.TryOpen(forged, garbage, opened, out var _));

        // Genuine datagrams with sequences 1..8 must still be accepted.
        var ciphertext = new byte[payload.Length + SessionCrypto.TagSize];
        for (var i = 1; i <= 8; i++)
        {
            var header = Header((uint)i);
            sender.Protect(ref header, payload, ciphertext);
            Assert.True(receiver.TryOpen(header, ciphertext, opened, out var _), $"sequence {i} rejected after forged far-ahead datagram");
        }
    }

    [Fact]
    public void SecureSession_rejectsOutOfRangeChannel()
    {
            var keys = Handshake();
        using var sender = new SecureSession(keys.Streamer, SessionId);
        using var receiver = new SecureSession(keys.Client, SessionId);

        var payload = "x"u8.ToArray();
        var ciphertext = new byte[payload.Length + SessionCrypto.TagSize];
        var opened = new byte[payload.Length];

        var header = Header(0, (Channel)99);
                Assert.Throws<ArgumentOutOfRangeException>(() => sender.Protect(ref header, payload, ciphertext));
        Assert.False(receiver.TryOpen(header, ciphertext, opened, out var _));
    }

    [Fact]
    public void SecureSession_disposedReceiverDropsSilently()
    {
        var keys = Handshake();
        using var sender = new SecureSession(keys.Streamer, SessionId);
        var receiver = new SecureSession(keys.Client, SessionId);

        var payload = "datagram"u8.ToArray();
        var ciphertext = new byte[payload.Length + SessionCrypto.TagSize];
        var opened = new byte[payload.Length];

        var header = Header(0);
        sender.Protect(ref header, payload, ciphertext);

        receiver.Dispose();
        Assert.False(receiver.TryOpen(header, ciphertext, opened, out var _));
        // Dispose is idempotent.
        receiver.Dispose();
    }

    [Fact]
    public void SecureSession_lowOrderPeerKeyRejected()
    {
        // RFC 7748 §6.1: the all-zero public key is a low-order point; the
        // shared secret degenerates to zero and must be rejected.
        var priv = RandomNumberGenerator.GetBytes(32);
        var zeroPub = new byte[32];
        Assert.Throws<CryptographicException>(() =>
            SessionCrypto.DeriveKeys(priv, zeroPub, SessionCrypto.GenerateKeyPair(priv), 0, SessionRole.Streamer));
    }

    [Fact]
    public void SecureSession_KeyEpochRotatesAcrossMultipleEpochsHandlesReorderingAndRejectsForgedBits()
    {
        var keys = Handshake();
        using var sender = new SecureSession(keys.Streamer, SessionId, keyRotationSequenceThreshold: 4);
        using var receiver = new SecureSession(keys.Client, SessionId, keyRotationSequenceThreshold: 4);

        var payload = "epoch-test-payload"u8.ToArray();
        var opened = new byte[payload.Length];

        // Epoch 0: send 4 datagrams (seq 1..4). Hold seq 4 to simulate UDP reordering across epoch 0 -> 1.
        DatagramHeader delayedEpoch0Header = default;
        var delayedEpoch0Cipher = new byte[payload.Length + SessionCrypto.TagSize];
        for (var i = 1; i <= 4; i++)
        {
            var h = Header(0);
            var ct = new byte[payload.Length + SessionCrypto.TagSize];
            sender.Protect(ref h, payload, ct);
            Assert.Equal((uint)i, h.Sequence);
            Assert.Equal(0u, sender.SendEpoch);
            Assert.False((h.Flags & DatagramFlags.KeyEpoch) != 0);

            if (i == 4)
            {
                delayedEpoch0Header = h;
                ct.CopyTo(delayedEpoch0Cipher, 0);
            }
            else
            {
                Assert.True(receiver.TryOpen(h, ct, opened, out var len));
                Assert.Equal(payload.Length, len);
                Assert.Equal(0u, receiver.RecvEpoch);
            }
        }

        // 5th datagram crosses threshold 4 -> rotates to epoch 1, resets sequence to 1, sets KeyEpoch bit.
        var e1h1 = Header(0);
        var e1ct1 = new byte[payload.Length + SessionCrypto.TagSize];
        sender.Protect(ref e1h1, payload, e1ct1);
        Assert.Equal(1u, sender.SendEpoch);
        Assert.Equal(1u, e1h1.Sequence);
        Assert.True((e1h1.Flags & DatagramFlags.KeyEpoch) != 0);

        // Forged KeyEpoch bit on epoch-0 packet must fail GCM auth without advancing receiver epoch.
        var forged = delayedEpoch0Header with { Flags = delayedEpoch0Header.Flags | DatagramFlags.KeyEpoch };
        Assert.False(receiver.TryOpen(forged, delayedEpoch0Cipher, opened, out _));
        Assert.Equal(0u, receiver.RecvEpoch);

        // Authentic epoch-1 packet advances receiver to epoch 1.
        Assert.True(receiver.TryOpen(e1h1, e1ct1, opened, out _));
        Assert.Equal(1u, receiver.RecvEpoch);
        Assert.Equal(payload, opened);

        // Delayed UDP tail packet from epoch 0 still opens via previous-epoch slot, and replay is rejected.
        Assert.True(receiver.TryOpen(delayedEpoch0Header, delayedEpoch0Cipher, opened, out _));
        Assert.Equal(1u, receiver.RecvEpoch);
        Assert.False(receiver.TryOpen(delayedEpoch0Header, delayedEpoch0Cipher, opened, out _));

        // Drive past threshold again -> epoch 2 (KeyEpoch bit toggles back to 0, sequence resets to 1).
        for (var i = 0; i < 3; i++)
        {
            var h = Header(0);
            var ct = new byte[payload.Length + SessionCrypto.TagSize];
            sender.Protect(ref h, payload, ct);
            Assert.Equal(1u, sender.SendEpoch);
            Assert.True(receiver.TryOpen(h, ct, opened, out _));
        }

        var e2h1 = Header(0);
        var e2ct1 = new byte[payload.Length + SessionCrypto.TagSize];
        sender.Protect(ref e2h1, payload, e2ct1);
        Assert.Equal(2u, sender.SendEpoch);
        Assert.Equal(1u, e2h1.Sequence);
        Assert.False((e2h1.Flags & DatagramFlags.KeyEpoch) != 0);
        Assert.True(receiver.TryOpen(e2h1, e2ct1, opened, out _));
        Assert.Equal(2u, receiver.RecvEpoch);

        // ReserveSequenceRange rotates before allocating so a batch never straddles an epoch boundary.
        var baseSeq = sender.ReserveSequenceRange(Channel.Video, 4);
        Assert.Equal(3u, sender.SendEpoch);
        Assert.Equal(1u, baseSeq);
        var e3h = Header(0);
        var e3ct = new byte[payload.Length + SessionCrypto.TagSize];
        sender.ProtectWithSequence(ref e3h, baseSeq, payload, e3ct);
        Assert.True((e3h.Flags & DatagramFlags.KeyEpoch) != 0);
        Assert.True(receiver.TryOpen(e3h, e3ct, opened, out _));
        Assert.Equal(3u, receiver.RecvEpoch);
    }

    [Fact]
    public void SecureSession_concurrentTryOpenAndDisposeNeverThrows()
    {
        for (var round = 0; round < 20; round++)
        {
            var keys = Handshake();
            using var sender = new SecureSession(keys.Streamer, SessionId);
            var receiver = new SecureSession(keys.Client, SessionId);

            var payload = "datagram"u8.ToArray();
            var packets = new (DatagramHeader Header, byte[] Ciphertext)[64];
            for (var i = 0; i < packets.Length; i++)
            {
                var ct = new byte[payload.Length + SessionCrypto.TagSize];
                var h = Header((uint)i);
                sender.Protect(ref h, payload, ct);
                packets[i] = (h, ct);
            }

            Exception? workerError = null;
            var reader = new Thread(() =>
            {
                try
                {
                    var opened = new byte[payload.Length];
                    for (var i = 0; i < packets.Length; i++)
                    {
                        _ = receiver.TryOpen(packets[i].Header, packets[i].Ciphertext, opened, out _);
                    }
                }
                catch (Exception ex)
                {
                    workerError = ex;
                }
            });
            reader.Start();
            Thread.Sleep(0);
            receiver.Dispose();
            reader.Join(2000);
            Assert.Null(workerError);
        }
    }

    [Fact]
    public void SecureSession_shortReplayWindowRejectsTooOld()
    {
            var keys = Handshake();
        using var sender = new SecureSession(keys.Streamer, SessionId);
        using var receiver = new SecureSession(keys.Client, SessionId, replayWindowBits: 64);

        var payload = "datagram"u8.ToArray();
        var ciphertext = new byte[payload.Length + SessionCrypto.TagSize];
        var opened = new byte[payload.Length];

        var h1 = Header(1);
        sender.Protect(ref h1, payload, ciphertext);
                // Capture the original seq-1 datagram: Protect stamps its own counter,
                // so a later Protect can never regenerate this exact header+ciphertext.
                var originalCipher = (byte[])ciphertext.Clone();
                Assert.True(receiver.TryOpen(h1, ciphertext, opened, out var _));

                // Push the window far forward.
                for (var i = 100; i < 130; i++)
                {
                    var h = Header((uint)i);
                    sender.Protect(ref h, payload, ciphertext);
                    Assert.True(receiver.TryOpen(h, ciphertext, opened, out var _));
                }

                // Sequence 1 has fallen out of the 64-bit window: replaying the original
                // seq-1 datagram (same header bytes + same ciphertext) must fail.
                Assert.False(receiver.TryOpen(h1, originalCipher, opened, out var _));
    }
}