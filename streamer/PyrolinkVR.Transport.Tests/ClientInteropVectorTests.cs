using System.Buffers.Binary;
using PyrolinkVR.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Transport.Tests;

/// <summary>
/// Emits known-answer vectors for the native (C++) client transport to verify against.
/// The client must reproduce SessionCrypto byte for byte; a derivation mismatch is
/// silently fatal on the stream, so it is pinned here rather than discovered on-device.
/// Run with PYROLINKVR_EMIT_VECTORS=&lt;path&gt; to write the vector file; otherwise the test
/// only asserts the vectors are internally consistent.
/// </summary>
public class ClientInteropVectorTests
{
    private readonly ITestOutputHelper _output;
    public ClientInteropVectorTests(ITestOutputHelper output) => _output = output;

    // RFC 7748 §6.1 fixed keys, so the shared secret is a known constant.
    private const string AlicePrivate = "77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a";
    private const string AlicePublic = "8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a";
    private const string BobPrivate = "5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb";
    private const string BobPublic = "de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f";

    private static byte[] Hex(string s) => Convert.FromHexString(s);
    private static string ToHex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    [Fact]
    public void Emit_client_transport_vectors()
    {
        const uint sessionId = 1;
        var alicePriv = Hex(AlicePrivate);
        var alicePub = Hex(AlicePublic);
        var bobPriv = Hex(BobPrivate);
        var bobPub = Hex(BobPublic);

        // The client is Bob; the streamer is Alice. Derive both sides.
        var streamer = SessionCrypto.DeriveKeys(alicePriv, bobPub, alicePub, sessionId, SessionRole.Streamer);
        var client = SessionCrypto.DeriveKeys(bobPriv, alicePub, bobPub, sessionId, SessionRole.Client);

        // Keys must mirror.
        Assert.Equal(streamer.SendKey, client.RecvKey);
        Assert.Equal(streamer.RecvKey, client.SendKey);

        // A datagram the streamer protects and the client must open.
        var header = new DatagramHeader
        {
            Version = 1,
            Channel = Channel.Video,
            Flags = DatagramFlags.Fragment,
            SessionId = sessionId,
            Sequence = 42,
            FrameIndex = 7,
            FragmentIndex = 0,
            FragmentCount = 1,
            ViewIndex = 0,
        };
        var plaintext = "PyrolinkVR client interop vector payload"u8.ToArray();
        var ciphertext = new byte[plaintext.Length + SessionCrypto.TagSize];
        SessionCrypto.Protect(streamer, header, plaintext, ciphertext);

        var headerBytes = new byte[DatagramHeader.Size];
        header.WriteTo(headerBytes);

        // Sanity: the client side opens it.
        var opened = new byte[plaintext.Length];
        Assert.True(SessionCrypto.TryOpen(client, header, ciphertext, opened, out var len));
        Assert.Equal(plaintext, opened);

        var lines = new[]
        {
            "# PyrolinkVR client transport known-answer vectors (hex, little-endian fields).",
            $"session_id {sessionId}",
            $"streamer_private {ToHex(alicePriv)}",
            $"streamer_public {ToHex(alicePub)}",
            $"client_private {ToHex(bobPriv)}",
            $"client_public {ToHex(bobPub)}",
            $"client_send_key {ToHex(client.SendKey)}",
            $"client_send_nonce_prefix {ToHex(client.SendNoncePrefix)}",
            $"client_recv_key {ToHex(client.RecvKey)}",
            $"client_recv_nonce_prefix {ToHex(client.RecvNoncePrefix)}",
            $"header {ToHex(headerBytes)}",
            $"plaintext {ToHex(plaintext)}",
            $"ciphertext {ToHex(ciphertext)}",
        };

        var path = Environment.GetEnvironmentVariable("PYROLINKVR_EMIT_VECTORS");
        if (!string.IsNullOrEmpty(path))
        {
            File.WriteAllLines(path, lines);
            _output.WriteLine($"wrote vectors to {path}");
        }
        else
        {
            foreach (var l in lines) _output.WriteLine(l);
        }
    }
}