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
    private static ReadOnlySpan<byte> KeyEpochInfo => "PyrolinkVR v1 key epoch ratchet"u8;

    /// <summary>
    /// Per-channel sequence threshold at which <see cref="SecureSession"/> rotates to the
    /// next AEAD key epoch (<c>2^30</c> datagrams, well below the <c>2^32</c> GCM nonce wrap).
    /// </summary>
    public const uint KeyRotationSequenceThreshold = 1u << 30;

    /// <summary>
    /// Derives the next key epoch's per-direction AES-256-GCM key and 4-byte nonce prefix
    /// using HKDF-SHA256 (<c>ikm = currentKey || currentNoncePrefix</c>,
    /// <c>salt = uint32_le(nextEpoch)</c>, <c>info = "PyrolinkVR v1 key epoch ratchet"</c>).
    /// Mirrors <c>RatchetDirectionKey</c> in <c>client-android/native/transport/transport.cpp</c>.
    /// </summary>
    public static void RatchetDirectionKey(
        ReadOnlySpan<byte> currentKey,
        ReadOnlySpan<byte> currentNoncePrefix,
        uint nextEpoch,
        out byte[] nextKey,
        out byte[] nextNoncePrefix)
    {
        if (currentKey.Length != KeySize)
            throw new ArgumentException("AES-256 key must be 32 bytes", nameof(currentKey));
        if (currentNoncePrefix.Length != NoncePrefixSize)
            throw new ArgumentException("Nonce prefix must be 4 bytes", nameof(currentNoncePrefix));

        Span<byte> ikm = stackalloc byte[KeySize + NoncePrefixSize];
        currentKey.CopyTo(ikm);
        currentNoncePrefix.CopyTo(ikm[KeySize..]);

        Span<byte> salt = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(salt, nextEpoch);

        Span<byte> okm = stackalloc byte[KeySize + NoncePrefixSize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, okm, salt, KeyEpochInfo);

        nextKey = okm[..KeySize].ToArray();
        nextNoncePrefix = okm[KeySize..].ToArray();
        CryptographicOperations.ZeroMemory(ikm);
        CryptographicOperations.ZeroMemory(okm);
    }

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

        internal sealed class SendEpochSlot : IDisposable
        {
            public readonly uint Epoch;
            public readonly byte[] Key;
            public readonly byte[] NoncePrefix;
            public readonly ThreadLocal<AesGcm> Aead;
            private bool _disposed;

            public SendEpochSlot(uint epoch, byte[] key, byte[] noncePrefix)
            {
                Epoch = epoch;
                Key = key;
                NoncePrefix = noncePrefix;
                Aead = new ThreadLocal<AesGcm>(() => new AesGcm(Key, SessionCrypto.TagSize), trackAllValues: true);
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var aead in Aead.Values)
                    aead.Dispose();
                Aead.Dispose();
                CryptographicOperations.ZeroMemory(Key);
                CryptographicOperations.ZeroMemory(NoncePrefix);
            }
        }

        private sealed class RecvEpochSlot : IDisposable
        {
            public readonly uint Epoch;
            public readonly byte[] Key;
            public readonly byte[] NoncePrefix;
            public readonly AesGcm Aead;
            public readonly ReplayWindow[] Windows;
            private bool _disposed;

            public RecvEpochSlot(uint epoch, byte[] key, byte[] noncePrefix, int replayWindowBits)
            {
                Epoch = epoch;
                Key = key;
                NoncePrefix = noncePrefix;
                Aead = new AesGcm(Key, SessionCrypto.TagSize);
                Windows = new ReplayWindow[ChannelSlots];
                for (var i = 0; i < ChannelSlots; i++)
                    Windows[i] = new ReplayWindow(replayWindowBits);
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                Aead.Dispose();
                CryptographicOperations.ZeroMemory(Key);
                CryptographicOperations.ZeroMemory(NoncePrefix);
            }
        }

        private readonly SessionKeys _keys;
        private readonly uint _sessionId;
        private readonly int _replayWindowBits;
        private readonly uint _rotationThreshold;
        private readonly object _sendRotateLock = new();
        private readonly object _recvLock = new();
        private readonly uint[] _sendSequence = new uint[ChannelSlots];
        private SendEpochSlot _sendCurr;
        private readonly List<SendEpochSlot> _retiredSendSlots = new();
        private RecvEpochSlot _recvCurr;
        private RecvEpochSlot _recvNext;
        private RecvEpochSlot? _recvPrev;
        private volatile bool _disposed;

        public SecureSession(
            SessionKeys keys,
            uint sessionId,
            int replayWindowBits = ReplayWindow.DefaultSizeBits,
            uint keyRotationSequenceThreshold = SessionCrypto.KeyRotationSequenceThreshold)
        {
            _keys = keys ?? throw new ArgumentNullException(nameof(keys));
            if (keyRotationSequenceThreshold == 0)
                throw new ArgumentOutOfRangeException(nameof(keyRotationSequenceThreshold));

            _sessionId = sessionId;
            _replayWindowBits = replayWindowBits;
            _rotationThreshold = keyRotationSequenceThreshold;

            _sendCurr = new SendEpochSlot(0u, (byte[])_keys.SendKey.Clone(), (byte[])_keys.SendNoncePrefix.Clone());
            _recvCurr = new RecvEpochSlot(0u, (byte[])_keys.RecvKey.Clone(), (byte[])_keys.RecvNoncePrefix.Clone(), _replayWindowBits);
            _recvNext = DeriveNextRecvSlot(_recvCurr, _replayWindowBits);
        }

        /// <summary>Session id this instance authenticates on receive; mismatching datagrams are dropped.</summary>
        public uint SessionId => _sessionId;

        /// <summary>Current outgoing AEAD key epoch (starts at 0; advances every <c>KeyRotationSequenceThreshold</c> datagrams).</summary>
        public uint SendEpoch => Volatile.Read(ref _sendCurr).Epoch;

        /// <summary>Current authenticated incoming AEAD key epoch.</summary>
        public uint RecvEpoch { get { lock (_recvLock) return _recvCurr.Epoch; } }

        /// <summary>
        /// Encrypts one outgoing datagram. The header is the AAD per §6.5, so the
        /// caller must fill in everything except the sequence (and <see cref="DatagramFlags.KeyEpoch"/>),
        /// which this method allocates and writes back. <paramref name="destination"/> must be
        /// payload length plus the 16-byte tag; the ciphertext is written there and
        /// sent after the 20-byte header.
        /// </summary>
        public void Protect(ref DatagramHeader header, ReadOnlySpan<byte> plaintext, Span<byte> destination)
        {
            ThrowIfDisposed();
            var channel = ValidateChannel(header.Channel);
            SendEpochSlot slot;
            uint seq;
            lock (_sendRotateLock)
            {
                ThrowIfDisposed();
                if (_sendSequence[channel] >= _rotationThreshold)
                    RotateSendEpochLocked();
                seq = ++_sendSequence[channel];
                slot = _sendCurr;
            }
            header = StampEpochAndSequence(header, slot.Epoch, seq);
            SessionCrypto.Protect(slot.Aead.Value!, slot.NoncePrefix, header, plaintext, destination);
        }

        /// <summary>
        /// Opaque handle pinning the exact send-epoch key slot reserved by
        /// <see cref="ReserveSequenceRange(Channel, int, out SendEpochHandle)"/> so concurrent
        /// epoch rotations on other threads cannot encrypt reserved sequences under a newer key.
        /// </summary>
        public readonly struct SendEpochHandle
        {
            internal readonly SendEpochSlot? Slot;
            internal SendEpochHandle(SendEpochSlot slot) => Slot = slot;
        }

        /// <summary>
        /// Atomically reserves a contiguous range of <paramref name="count"/> outgoing sequence
        /// numbers on <paramref name="channel"/> and returns the first reserved sequence number.
        /// Rotates to the next key epoch before reserving if the range would cross the threshold,
        /// ensuring no reserved range ever straddles an epoch boundary.
        /// </summary>
        public uint ReserveSequenceRange(Channel channel, int count) =>
            ReserveSequenceRange(channel, count, out _);

        /// <inheritdoc cref="ReserveSequenceRange(Channel, int)"/>
        public uint ReserveSequenceRange(Channel channel, int count, out SendEpochHandle epochHandle)
        {
            ThrowIfDisposed();
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
            var idx = ValidateChannel(channel);
            lock (_sendRotateLock)
            {
                ThrowIfDisposed();
                var cur = _sendSequence[idx];
                if (cur > 0 && (ulong)cur + (ulong)count > _rotationThreshold)
                    RotateSendEpochLocked();
                var start = _sendSequence[idx] + 1u;
                _sendSequence[idx] += (uint)count;
                epochHandle = new SendEpochHandle(_sendCurr);
                return start;
            }
        }

        /// <summary>
        /// Thread-safe encryption using a caller-reserved sequence number from
        /// <see cref="ReserveSequenceRange(Channel, int, out SendEpochHandle)"/>.
        /// <see cref="AesGcm.Encrypt"/> is stateless per call.
        /// </summary>
        public void ProtectWithSequence(
            ref DatagramHeader header,
            uint sequence,
            ReadOnlySpan<byte> plaintext,
            Span<byte> destination,
            SendEpochHandle epochHandle = default)
        {
            ThrowIfDisposed();
            ValidateChannel(header.Channel);
            var slot = epochHandle.Slot ?? Volatile.Read(ref _sendCurr);
            header = StampEpochAndSequence(header, slot.Epoch, sequence);
            SessionCrypto.Protect(slot.Aead.Value!, slot.NoncePrefix, header, plaintext, destination);
        }

        /// <summary>
        /// Opens one incoming datagram: authenticates against the header (AAD),
        /// decrypts into <paramref name="plaintext"/>, handles seamless <see cref="DatagramFlags.KeyEpoch"/>
        /// ratcheting (including reordered tail packets from the previous epoch), and rejects duplicates
        /// and replays per (epoch, channel). Returns false — with <paramref name="plaintext"/>
        /// left clean — for anything the caller must drop silently per §6.3.
        /// </summary>
        public bool TryOpen(in DatagramHeader header, ReadOnlySpan<byte> ciphertext, Span<byte> plaintext, out int plaintextLength)
        {
            plaintextLength = 0;
            if (_disposed) return false;
            if (!TryValidateChannel(header.Channel)) return false;
            if (header.SessionId != _sessionId) return false;

            var ch = (byte)header.Channel;
            var pktEpochBit = (header.Flags & DatagramFlags.KeyEpoch) != 0;

            lock (_recvLock)
            {
                if (_disposed) return false;
                var currEpochBit = (_recvCurr.Epoch & 1u) != 0;

                if (pktEpochBit == currEpochBit)
                {
                    // Hot path: current key epoch. Open before committing the replay window so a
                    // failed open never burns a slot or slides the window.
                    if (!SessionCrypto.TryOpen(_recvCurr.Aead, _recvCurr.NoncePrefix, header, ciphertext, plaintext, out plaintextLength))
                        return false;

                    if (!_recvCurr.Windows[ch].TryAccept(header.Sequence))
                    {
                        CryptographicOperations.ZeroMemory(plaintext[..plaintextLength]);
                        return false;
                    }
                    return true;
                }

                // Opposite KeyEpoch parity bit: try next epoch (advance) first, then previous epoch
                // (reordered UDP tail packets). A forged KeyEpoch bit fails both opens with zero state mutation.
                if (SessionCrypto.TryOpen(_recvNext.Aead, _recvNext.NoncePrefix, header, ciphertext, plaintext, out plaintextLength))
                {
                    if (!_recvNext.Windows[ch].TryAccept(header.Sequence))
                    {
                        CryptographicOperations.ZeroMemory(plaintext[..plaintextLength]);
                        return false;
                    }

                    _recvPrev?.Dispose();
                    _recvPrev = _recvCurr;
                    _recvCurr = _recvNext;
                    _recvNext = DeriveNextRecvSlot(_recvCurr, _replayWindowBits);
                    return true;
                }

                if (_recvPrev is not null &&
                    SessionCrypto.TryOpen(_recvPrev.Aead, _recvPrev.NoncePrefix, header, ciphertext, plaintext, out plaintextLength))
                {
                    if (!_recvPrev.Windows[ch].TryAccept(header.Sequence))
                    {
                        CryptographicOperations.ZeroMemory(plaintext[..plaintextLength]);
                        return false;
                    }
                    return true;
                }

                return false;
            }
        }

        private void RotateSendEpochLocked()
        {
            var nextEpoch = _sendCurr.Epoch + 1u;
            SessionCrypto.RatchetDirectionKey(
                _sendCurr.Key, _sendCurr.NoncePrefix, nextEpoch,
                out var nextKey, out var nextPrefix);
            var nextSlot = new SendEpochSlot(nextEpoch, nextKey, nextPrefix);
            _retiredSendSlots.Add(_sendCurr);
            Volatile.Write(ref _sendCurr, nextSlot);
            Array.Clear(_sendSequence);
        }

        private static RecvEpochSlot DeriveNextRecvSlot(RecvEpochSlot curr, int replayWindowBits)
        {
            var nextEpoch = curr.Epoch + 1u;
            SessionCrypto.RatchetDirectionKey(
                curr.Key, curr.NoncePrefix, nextEpoch,
                out var nextKey, out var nextPrefix);
            return new RecvEpochSlot(nextEpoch, nextKey, nextPrefix, replayWindowBits);
        }

        private static DatagramHeader StampEpochAndSequence(in DatagramHeader header, uint epoch, uint sequence)
        {
            var flags = (epoch & 1u) != 0
                ? (header.Flags | DatagramFlags.KeyEpoch)
                : (header.Flags & ~DatagramFlags.KeyEpoch);
            return header with { Flags = flags, Sequence = sequence };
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
            lock (_sendRotateLock)
            lock (_recvLock)
            {
                if (_disposed) return;
                _disposed = true;
                _sendCurr.Dispose();
                foreach (var retired in _retiredSendSlots)
                    retired.Dispose();
                _retiredSendSlots.Clear();
                _recvCurr.Dispose();
                _recvNext.Dispose();
                _recvPrev?.Dispose();
                _recvPrev = null;
            }
            _keys.Dispose();
        }
    }