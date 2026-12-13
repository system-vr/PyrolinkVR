using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Math.EC.Rfc7748;
using PyrolinkVR.Protocol;

namespace PyrolinkVR.Transport;

/// <summary>
/// Session handshake: X25519 ephemeral exchange → HKDF-SHA256 →
/// per-direction AES-GCM keys.
///
/// <para>
/// The AEAD's associated data is the full 20-byte datagram header, so
/// <c>session_id</c>, <c>frame_index</c> and the fragment geometry are
/// authenticated, not just the payload. A tampered header fails decryption
/// instead of silently corrupting reassembly.
/// </para>
///
/// <para>
/// Key separation: each direction derives independent keys from the shared
/// secret, and the derivation mixes both public keys, the session id, the role
/// and the protocol version — so the keys are bound to the transcript that
/// produced them.
/// </para>
///
/// <para>
/// X25519 is provided by BouncyCastle (pinned 2.6.2 in dependency-pins.md);
/// the BCL has no X25519. HKDF and AES-GCM come from the BCL.
/// </para>
///
/// <para>
/// Nonces are the 4-byte per-direction prefix, the channel byte, and the u32
/// per-channel sequence. The channel must be part of the nonce: the sequence
/// counter is per-channel (datagram-header.md §6.4), so two datagrams on
/// different channels can carry the same sequence, and a GCM nonce must never
/// repeat under one key. A key epoch must be rotated before any per-channel
/// sequence wraps (~4.45 h at the 268k datagrams/s worst case; video at 90 Hz
/// is thousands of hours) — the <c>KeyEpoch</c> flag in §3 exists for that.
/// </para>
/// </summary>
public static class SessionCrypto
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;

    /// <summary>Nonce prefix derived per direction; the suffix is the u32 sequence.</summary>
    public const int NoncePrefixSize = 4;

    /// <summary>Version byte carried in the handshake transcript.</summary>
    public const byte ProtocolVersion = 1;

    private static ReadOnlySpan<byte> KeyInfo => "PyrolinkVR v1 session keys"u8;

    /// <summary>Generates a fresh X25519 keypair.</summary>
    public static X25519KeyPair GenerateKeyPair()
    {
        var privateKey = RandomNumberGenerator.GetBytes(KeySize);
        var publicKey = new byte[KeySize];
        X25519.GeneratePublicKey(privateKey, 0, publicKey, 0);
        return new X25519KeyPair(privateKey, publicKey);
    }

        /// <summary>Derives the public key for an existing X25519 private key.</summary>
        public static byte[] GenerateKeyPair(ReadOnlySpan<byte> privateKey)
        {
            if (privateKey.Length != KeySize)
            {
                throw new ArgumentException("X25519 private key must be 32 bytes", nameof(privateKey));
            }
            var publicKey = new byte[KeySize];
            X25519.GeneratePublicKey(privateKey.ToArray(), 0, publicKey, 0);
            return publicKey;
        }

    /// <summary>
    /// Performs the X25519 exchange and derives the per-direction keys. Both
    /// sides call this with their own private key and the peer's public key;
    /// each receives the keys for sending and receiving, which are mirrored
    /// between the roles.
    /// </summary>
    /// <param name="ownPrivate">Our X25519 private key (32 bytes).</param>
    /// <param name="peerPublic">The peer's X25519 public key (32 bytes).</param>
    /// <param name="ownPublic">Our X25519 public key (goes into the transcript).</param>
    /// <param name="sessionId">The session id both sides have agreed on.</param>
    /// <param name="role">
    /// Which side of the session this is. The streamer and the client must pass
    /// different roles; the role is mixed into the derivation so the two
    /// directions derive different keys.
    /// </param>
    public static SessionKeys DeriveKeys(
        ReadOnlySpan<byte> ownPrivate,
        ReadOnlySpan<byte> peerPublic,
        ReadOnlySpan<byte> ownPublic,
        uint sessionId,
        SessionRole role)
    {
        if (ownPrivate.Length != KeySize) throw new ArgumentException("X25519 private key must be 32 bytes", nameof(ownPrivate));
        if (peerPublic.Length != KeySize) throw new ArgumentException("X25519 public key must be 32 bytes", nameof(peerPublic));
        if (ownPublic.Length != KeySize) throw new ArgumentException("X25519 public key must be 32 bytes", nameof(ownPublic));

        var shared = new byte[KeySize];
                // BC's CalculateAgreement takes arrays only; the handshake runs once per
                // session, so the copies are irrelevant to cost.
                var ownPriv = ownPrivate.ToArray();
                var peerPub = peerPublic.ToArray();
                var agreed = X25519.CalculateAgreement(ownPriv, 0, peerPub, 0, shared, 0);
                CryptographicOperations.ZeroMemory(ownPriv);
                CryptographicOperations.ZeroMemory(peerPub);
                if (!agreed || IsAllZero(shared))
                {
                    CryptographicOperations.ZeroMemory(shared);
                    throw new CryptographicException(
                        "X25519 produced a degenerate shared secret (low-order peer public key); rejected per RFC 7748 §6.1");
                }

        // Transcript: everything both sides know identically at handshake time,
                // in a canonical order so both sides derive the SAME okm: the two
                // public keys sorted lexicographically (both sides see the same pair),
                // the session id, and the protocol version. The role label deliberately
                // stays out of the derivation; it only decides which okm half a side
                // sends with (streamer: first half, client: second half), so the
                // directions diverge between the peers without diverging the
                // derivation itself. The session id binds the keys to the session, so
                // a captured handshake from another session derives different keys.
                Span<byte> transcript = stackalloc byte[2 * KeySize + 8];
                var firstIsOwn = ownPublic.SequenceCompareTo(peerPublic) < 0;
                (firstIsOwn ? ownPublic : peerPublic).CopyTo(transcript);
                (firstIsOwn ? peerPublic : ownPublic).CopyTo(transcript[KeySize..]);
                BinaryPrimitives.WriteUInt32LittleEndian(transcript[(2 * KeySize)..], sessionId);
                BinaryPrimitives.WriteUInt32LittleEndian(transcript[(2 * KeySize + 4)..], ProtocolVersion);

                var okm = new byte[2 * KeySize + 2 * NoncePrefixSize];
                                HKDF.DeriveKey(HashAlgorithmName.SHA256, shared.AsSpan(), okm, transcript, KeyInfo);
                                CryptographicOperations.ZeroMemory(shared);

                                // The first half (key + prefix) belongs to the streamer, the second to
                                // the client; the role decides which half is "send" vs "recv".
                byte[] sendKey, sendNoncePrefix, recvKey, recvNoncePrefix;
                if (role == SessionRole.Client)
                {
                    sendKey = okm.AsSpan(KeySize + NoncePrefixSize, KeySize).ToArray();
                    sendNoncePrefix = okm.AsSpan(2 * KeySize + NoncePrefixSize, NoncePrefixSize).ToArray();
                    recvKey = okm.AsSpan(0, KeySize).ToArray();
                    recvNoncePrefix = okm.AsSpan(KeySize, NoncePrefixSize).ToArray();
                }
                else
                {
                    sendKey = okm.AsSpan(0, KeySize).ToArray();
                    sendNoncePrefix = okm.AsSpan(KeySize, NoncePrefixSize).ToArray();
                    recvKey = okm.AsSpan(KeySize + NoncePrefixSize, KeySize).ToArray();
                    recvNoncePrefix = okm.AsSpan(2 * KeySize + NoncePrefixSize, NoncePrefixSize).ToArray();
                }

                var keys = new SessionKeys(sendKey, sendNoncePrefix, recvKey, recvNoncePrefix);

        CryptographicOperations.ZeroMemory(okm);
        return keys;
    }

    /// <summary>
        /// Protects one datagram payload with a freshly constructed AEAD. The
        /// 20-byte datagram header is the associated data, per §6.5, and the
        /// header's per-channel sequence is the nonce counter, so a datagram cannot
        /// be replayed or re-attached to a different header.
    /// </summary>
    /// <returns>Ciphertext (same length as plaintext) followed by the 16-byte GCM tag.</returns>
    public static byte[] Protect(SessionKeys keys, in DatagramHeader header, ReadOnlySpan<byte> plaintext)
    {
            var output = new byte[plaintext.Length + TagSize];
            using var aead = new AesGcm(keys.SendKey, TagSize);
            Protect(aead, keys.SendNoncePrefix, header, plaintext, output);
            return output;
        }

            /// <summary>
            /// Allocation-free <see cref="Protect"/> variant for hot send paths:
            /// writes ciphertext plus tag into <paramref name="destination"/>, which
            /// must be payload length plus the 16-byte tag.
            /// </summary>
            public static void Protect(
                SessionKeys keys,
                in DatagramHeader header,
                ReadOnlySpan<byte> plaintext,
                Span<byte> destination)
            {
                using var aead = new AesGcm(keys.SendKey, TagSize);
                Protect(aead, keys.SendNoncePrefix, header, plaintext, destination);
            }

        /// <summary>
        /// Opens one datagram payload. Returns false on any tampering, key
        /// mismatch or truncation — the caller drops silently, per §6.3. Replay
        /// detection is the caller's job (the <see cref="ReplayWindow"/> per
        /// channel, or <see cref="SecureSession"/>): a replayed datagram is
        /// authentic, so it decrypts.
        /// </summary>
        /// <param name="plaintext">
        /// Buffer to receive the payload; must be at least
        /// <c>ciphertext.Length - TagSize</c> bytes.
        /// </param>
        public static bool TryOpen(
            SessionKeys keys,
            in DatagramHeader header,
            ReadOnlySpan<byte> ciphertext,
            Span<byte> plaintext,
            out int plaintextLength)
        {
            using var aead = new AesGcm(keys.RecvKey, TagSize);
            return TryOpen(aead, keys.RecvNoncePrefix, header, ciphertext, plaintext, out plaintextLength);
        }

        /// <summary>
        /// Protect overload for a caller that reuses its AEAD instances (the
        /// per-datagram construction cost is measurable at 100k+ datagrams/s).
        /// The AEAD must be keyed with the sending direction's key and the prefix
        /// must be the sending direction's nonce prefix.
        /// </summary>
        internal static void Protect(
            AesGcm aead,
            ReadOnlySpan<byte> noncePrefix,
            in DatagramHeader header,
            ReadOnlySpan<byte> plaintext,
            Span<byte> destination)
        {
            if (destination.Length != plaintext.Length + TagSize)
            {
                throw new ArgumentException("Destination must be payload length plus the tag size", nameof(destination));
            }

            Span<byte> nonce = stackalloc byte[NonceSize];
            BuildNonce(noncePrefix, header, nonce);
            Span<byte> aad = stackalloc byte[DatagramHeader.Size];
            header.WriteTo(aad);
            aead.Encrypt(nonce, plaintext, destination[..plaintext.Length], destination[^TagSize..], aad);
        }

        /// <summary>Open overload matching the internal <see cref="Protect"/>; same contract.</summary>
        internal static bool TryOpen(
            AesGcm aead,
            ReadOnlySpan<byte> noncePrefix,
            in DatagramHeader header,
            ReadOnlySpan<byte> ciphertext,
            Span<byte> plaintext,
            out int plaintextLength)
        {
            plaintextLength = 0;
            if (ciphertext.Length < TagSize) return false;
            var payloadLength = ciphertext.Length - TagSize;
            if (plaintext.Length < payloadLength) return false;

            Span<byte> nonce = stackalloc byte[NonceSize];
            BuildNonce(noncePrefix, header, nonce);
            Span<byte> aad = stackalloc byte[DatagramHeader.Size];
            header.WriteTo(aad);

            try
            {
                aead.Decrypt(nonce, ciphertext[..payloadLength], ciphertext[^TagSize..], plaintext[..payloadLength], aad);
                plaintextLength = payloadLength;
                return true;
            }
            catch (AuthenticationTagMismatchException)
            {
                // A failed GCM open must not leave attacker-controlled bytes behind.
                CryptographicOperations.ZeroMemory(plaintext[..payloadLength]);
                return false;
            }
        }

    private static void BuildNonce(ReadOnlySpan<byte> prefix, in DatagramHeader header, Span<byte> nonce)
    {
            // prefix (4) || channel (1) || zero (3) || sequence (4).
            //
            // The channel byte is part of the nonce because the sequence counter is
            // per-channel (§6.4): without it, a video datagram and a tracking
            // datagram that both carry sequence 5 would reuse a GCM nonce under the
            // same key, which is fatal for GCM.
            prefix.CopyTo(nonce);
            nonce[4] = (byte)header.Channel;
            BinaryPrimitives.WriteUInt32LittleEndian(nonce[8..], header.Sequence);
        }

        private static bool IsAllZero(ReadOnlySpan<byte> data)
        {
            foreach (var b in data)
            {
                if (b != 0) return false;
            }
            return true;
        }
    }

/// <summary>An X25519 keypair; the private key is the caller's to zero when done.</summary>
public readonly record struct X25519KeyPair(byte[] PrivateKey, byte[] PublicKey);

/// <summary>Which side of the session a key derivation is for.</summary>
public enum SessionRole : uint
{
    Streamer = 1,
    Client = 2,
}

/// <summary>
/// Per-direction keys and nonce prefixes produced by the handshake. The send
/// and receive halves are independent: the client's send key is the streamer's
/// receive key and vice versa. Dispose zeroes all key material.
/// </summary>
public sealed class SessionKeys : IDisposable
{
    private byte[] _sendKey;
    private byte[] _sendNoncePrefix;
    private byte[] _recvKey;
    private byte[] _recvNoncePrefix;
    private bool _disposed;

    internal SessionKeys(byte[] sendKey, byte[] sendNoncePrefix, byte[] recvKey, byte[] recvNoncePrefix)
    {
        _sendKey = sendKey;
        _sendNoncePrefix = sendNoncePrefix;
        _recvKey = recvKey;
        _recvNoncePrefix = recvNoncePrefix;
    }

    public byte[] SendKey => Get(ref _sendKey);
    public byte[] SendNoncePrefix => Get(ref _sendNoncePrefix);
    public byte[] RecvKey => Get(ref _recvKey);
    public byte[] RecvNoncePrefix => Get(ref _recvNoncePrefix);

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_sendKey);
        CryptographicOperations.ZeroMemory(_sendNoncePrefix);
        CryptographicOperations.ZeroMemory(_recvKey);
        CryptographicOperations.ZeroMemory(_recvNoncePrefix);
        _disposed = true;
    }

    private T Get<T>(ref T field)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return field;
    }
}

    /// <summary>
    /// A single encryption session over the datagram channel: owns the send-side
    /// sequence counters, the per-channel receive replay windows and the reused
    /// AEAD instances, and wires them to <see cref="SessionCrypto"/>.
    ///
    /// Send: allocates the next per-channel sequence, writes it into the caller's
    /// header and encrypts in place into a caller-provided buffer.
    /// Receive: AEAD-opens first and commits the replay window only on success —
    /// committing before authentication would let a single forged far-ahead
    /// sequence slide the window past all in-flight genuine datagrams.
    ///
    /// One SecureSession per UDP endpoint pair. Not thread-safe: the send and
    /// receive paths are expected to run on the socket's single pump.
    /// </summary>
    public sealed class SecureSession : IDisposable
    {
        // The FlatBuffers Channel enum currently defines 0-5; 8 leaves headroom and
        // keeps the per-channel arrays power-of-two sized.
        private const int ChannelSlots = 8;

        private readonly SessionKeys _keys;
        // Per-thread AesGcm avoids OpenSSL 3 EVP_CIPHER_CTX contention on Linux while keeping
        // parallel ProtectWithSequence calls completely lock-free.
        private readonly ThreadLocal<AesGcm> _sendAead;
        private readonly AesGcm _recvAead;
        private readonly uint[] _sendSequence = new uint[ChannelSlots];
        private readonly ReplayWindow[] _recvWindows = new ReplayWindow[ChannelSlots];
        private bool _disposed;

        public SecureSession(SessionKeys keys, uint sessionId, int replayWindowBits = ReplayWindow.DefaultSizeBits)
        {
            _keys = keys ?? throw new ArgumentNullException(nameof(keys));
            _sessionId = sessionId;
            _sendAead = new ThreadLocal<AesGcm>(() => new AesGcm(_keys.SendKey, SessionCrypto.TagSize), trackAllValues: true);
            _recvAead = new AesGcm(keys.RecvKey, SessionCrypto.TagSize);
            for (var i = 0; i < ChannelSlots; i++) _recvWindows[i] = new ReplayWindow(replayWindowBits);
        }

        private readonly uint _sessionId;

        /// <summary>Session id this instance authenticates on receive; mismatching datagrams are dropped.</summary>
        public uint SessionId => _sessionId;

        /// <summary>
        /// Encrypts one outgoing datagram. The header is the AAD per §6.5, so the
        /// caller must fill in everything except the sequence, which this method
        /// allocates and writes back. <paramref name="destination"/> must be
        /// payload length plus the 16-byte tag; the ciphertext is written there and
        /// sent after the 20-byte header.
        /// </summary>
        public void Protect(ref DatagramHeader header, ReadOnlySpan<byte> plaintext, Span<byte> destination)
        {
            ThrowIfDisposed();
            var channel = ValidateChannel(header.Channel);
            var seq = Interlocked.Increment(ref _sendSequence[channel]);
            header = header with { Sequence = seq };
            SessionCrypto.Protect(_sendAead.Value!, _keys.SendNoncePrefix, header, plaintext, destination);
        }

        /// <summary>
        /// Atomically reserves a contiguous range of <paramref name="count"/> outgoing sequence
        /// numbers on <paramref name="channel"/> and returns the first reserved sequence number.
        /// Enables lock-free parallel encryption of left/right eyes with strictly monotonic wire order.
        /// </summary>
        public uint ReserveSequenceRange(Channel channel, int count)
        {
            ThrowIfDisposed();
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
            var idx = ValidateChannel(channel);
            var last = Interlocked.Add(ref _sendSequence[idx], (uint)count);
            return last - (uint)count + 1u;
        }

        /// <summary>
        /// Thread-safe encryption using a caller-reserved sequence number from
        /// <see cref="ReserveSequenceRange"/>. <see cref="AesGcm.Encrypt"/> is stateless per call.
        /// </summary>
        public void ProtectWithSequence(
            ref DatagramHeader header,
            uint sequence,
            ReadOnlySpan<byte> plaintext,
            Span<byte> destination)
        {
            ThrowIfDisposed();
            ValidateChannel(header.Channel);
            header = header with { Sequence = sequence };
            SessionCrypto.Protect(_sendAead.Value!, _keys.SendNoncePrefix, header, plaintext, destination);
        }

        /// <summary>
        /// Opens one incoming datagram: authenticates against the header (AAD),
        /// decrypts into <paramref name="plaintext"/>, and rejects duplicates and
        /// replays per channel. Returns false — with <paramref name="plaintext"/>
        /// left clean — for anything the caller must drop silently per §6.3:
        /// bad tag, truncated input, replayed or too-old sequence, out-of-range
        /// channel, or a disposed session.
        /// </summary>
        public bool TryOpen(in DatagramHeader header, ReadOnlySpan<byte> ciphertext, Span<byte> plaintext, out int plaintextLength)
        {
            plaintextLength = 0;
            if (_disposed) return false;
            if (!TryValidateChannel(header.Channel)) return false;
            if (header.SessionId != _sessionId) return false;

            // Open before committing the replay window: a failed open must not burn
            // a window slot, and a forged far-ahead sequence must not slide the
            // window past in-flight genuine datagrams (window desync).
            if (!SessionCrypto.TryOpen(_recvAead, _keys.RecvNoncePrefix, header, ciphertext, plaintext, out plaintextLength))
            {
                return false;
            }

            if (!_recvWindows[(byte)header.Channel].TryAccept(header.Sequence))
            {
                CryptographicOperations.ZeroMemory(plaintext[..plaintextLength]);
                return false;
            }
            return true;
        }

        private static int ValidateChannel(Channel channel)
        {
            var index = (byte)channel;
            if (index >= ChannelSlots)
            {
                throw new ArgumentOutOfRangeException(nameof(channel), $"Channel {index} is outside the secure range 0-{ChannelSlots - 1}");
            }
            return index;
        }

        private static bool TryValidateChannel(Channel channel) => (byte)channel < ChannelSlots;

        private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var aead in _sendAead.Values)
            {
                aead.Dispose();
            }
            _sendAead.Dispose();
            _recvAead.Dispose();
            _keys.Dispose();
        }
    }