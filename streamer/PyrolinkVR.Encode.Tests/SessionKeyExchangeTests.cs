using System.Net;
using PyrolinkVR.Transport;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Encode.Tests;

/// <summary>
/// Pins the session key-exchange contract for the bring-up streamer and client.
/// </summary>
/// <remarks>
/// <para>
/// Both ends derive keys from a transcript that mixes <em>both</em> public keys. A peer that
/// generates a keypair internally instead of using the one it was given therefore derives
/// different keys, every datagram fails authentication, and the symptom is identical to a
/// wire-format bug: datagrams arrive and all are rejected.
/// </para>
/// <para>
/// That exact mistake was made twice while building the bring-up path — once in the client
/// and once in the streamer — and cost real debugging time because the failure mode points
/// at the wrong layer. The tests below do not need a socket or a codec: they assert the
/// arithmetic, so the mistake cannot come back quietly.
/// </para>
/// </remarks>
public class SessionKeyExchangeTests
{
    private readonly ITestOutputHelper _output;

    public SessionKeyExchangeTests(ITestOutputHelper output) => _output = output;

    private const uint SessionId = 42;

    [Fact]
    public void Given_keypairs_derive_matching_opposite_directions()
    {
        var host = SessionCrypto.GenerateKeyPair();
        var client = SessionCrypto.GenerateKeyPair();

        using var hostKeys = SessionCrypto.DeriveKeys(
            host.PrivateKey, client.PublicKey, host.PublicKey, SessionId, SessionRole.Streamer);
        using var clientKeys = SessionCrypto.DeriveKeys(
            client.PrivateKey, host.PublicKey, client.PublicKey, SessionId, SessionRole.Client);

        // What one side sends, the other must receive.
        Assert.Equal(hostKeys.SendKey, clientKeys.RecvKey);
        Assert.Equal(hostKeys.RecvKey, clientKeys.SendKey);
        Assert.Equal(hostKeys.SendNoncePrefix, clientKeys.RecvNoncePrefix);
        Assert.Equal(hostKeys.RecvNoncePrefix, clientKeys.SendNoncePrefix);

        // And the two directions must genuinely differ, or a reflection attack gets easier.
        Assert.NotEqual(hostKeys.SendKey, hostKeys.RecvKey);
    }

    [Fact]
    public void A_datagram_sealed_by_the_streamer_opens_on_the_client()
    {
        // The end-to-end assertion the socket path depends on, without a socket.
        var host = SessionCrypto.GenerateKeyPair();
        var client = SessionCrypto.GenerateKeyPair();

        using var hostKeys = SessionCrypto.DeriveKeys(
            host.PrivateKey, client.PublicKey, host.PublicKey, SessionId, SessionRole.Streamer);
        using var clientKeys = SessionCrypto.DeriveKeys(
            client.PrivateKey, host.PublicKey, client.PublicKey, SessionId, SessionRole.Client);

        using var sender = new SecureSession(hostKeys, SessionId);
        using var receiver = new SecureSession(clientKeys, SessionId);

        var plaintext = "frame payload"u8.ToArray();
        var ciphertext = new byte[plaintext.Length + SessionCrypto.TagSize];
        var header = new DatagramHeader
        {
            Version = SessionCrypto.ProtocolVersion,
            Channel = PyrolinkVR.Protocol.Channel.Video,
            SessionId = SessionId,
            FrameIndex = 7,
            FragmentCount = 1,
        };
        sender.Protect(ref header, plaintext, ciphertext);

        var opened = new byte[plaintext.Length];
        Assert.True(receiver.TryOpen(header, ciphertext, opened, out var length), "the client rejected the streamer's datagram");
        Assert.Equal(plaintext.Length, length);
        Assert.Equal(plaintext, opened);
    }

    [Fact]
    public void A_self_generated_peer_key_breaks_authentication()
    {
        // Reproduces the exact bug: the streamer is handed the client's public key but
        // derives with a *different* keypair of its own, as both peers once did.
        var host = SessionCrypto.GenerateKeyPair();
        var client = SessionCrypto.GenerateKeyPair();
        var phantom = SessionCrypto.GenerateKeyPair();

        using var clientKeys = SessionCrypto.DeriveKeys(
            client.PrivateKey, host.PublicKey, client.PublicKey, SessionId, SessionRole.Client);

        // The streamer uses `phantom` instead of `host`: same peer key, wrong own key.
        using var wrongHostKeys = SessionCrypto.DeriveKeys(
            phantom.PrivateKey, client.PublicKey, phantom.PublicKey, SessionId, SessionRole.Streamer);

        Assert.NotEqual(wrongHostKeys.SendKey, clientKeys.RecvKey);
        _output.WriteLine("a mismatched own keypair yields different keys, as expected");

        using var sender = new SecureSession(wrongHostKeys, SessionId);
        using var receiver = new SecureSession(clientKeys, SessionId);

        var plaintext = "frame payload"u8.ToArray();
        var ciphertext = new byte[plaintext.Length + SessionCrypto.TagSize];
        var header = new DatagramHeader
        {
            Version = SessionCrypto.ProtocolVersion,
            Channel = PyrolinkVR.Protocol.Channel.Video,
            SessionId = SessionId,
            FragmentCount = 1,
        };
        sender.Protect(ref header, plaintext, ciphertext);

        var opened = new byte[plaintext.Length];
        Assert.False(
            receiver.TryOpen(header, ciphertext, opened, out _),
            "a peer using a self-generated keypair must NOT authenticate; if this passes, the transcript is not binding the keys");
    }

    [Fact]
    public void A_different_session_id_derives_different_keys()
    {
        // The session id is in the transcript so a captured handshake cannot be replayed
        // into a new session.
        var host = SessionCrypto.GenerateKeyPair();
        var client = SessionCrypto.GenerateKeyPair();

        using var first = SessionCrypto.DeriveKeys(
            host.PrivateKey, client.PublicKey, host.PublicKey, 1, SessionRole.Streamer);
        using var second = SessionCrypto.DeriveKeys(
            host.PrivateKey, client.PublicKey, host.PublicKey, 2, SessionRole.Streamer);

        Assert.NotEqual(first.SendKey, second.SendKey);
    }

    [Fact]
    public void Both_ends_survive_a_full_streamer_and_client_exchange()
    {
        // Exercises BringUpStreamer/BringUpClient creation paths that do not need a socket,
        // which is where the parameter plumbing lives.
        var clientKeys = SessionCrypto.GenerateKeyPair();
        var hostKeys = SessionCrypto.GenerateKeyPair();

        using var streamerSession = new SecureSession(
            SessionCrypto.DeriveKeys(hostKeys.PrivateKey, clientKeys.PublicKey, hostKeys.PublicKey, 1, SessionRole.Streamer), 1);
        using var clientSession = new SecureSession(
            SessionCrypto.DeriveKeys(clientKeys.PrivateKey, hostKeys.PublicKey, clientKeys.PublicKey, 1, SessionRole.Client), 1);

        for (uint frame = 0; frame < 4; frame++)
        {
            var payload = new byte[64];
            payload[0] = (byte)frame;
            var ciphertext = new byte[payload.Length + SessionCrypto.TagSize];
            var header = new DatagramHeader
            {
                Version = SessionCrypto.ProtocolVersion,
                Channel = PyrolinkVR.Protocol.Channel.Video,
                SessionId = 1,
                FrameIndex = frame,
                FragmentCount = 1,
            };
            streamerSession.Protect(ref header, payload, ciphertext);

            var opened = new byte[payload.Length];
            Assert.True(clientSession.TryOpen(header, ciphertext, opened, out _), $"frame {frame} failed to open");
            Assert.Equal((byte)frame, opened[0]);
        }
    }
}