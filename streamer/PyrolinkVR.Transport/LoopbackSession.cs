namespace PyrolinkVR.Transport;

/// <summary>
/// An in-memory pair of session endpoints joined by a <see cref="LinkSimulator"/>.
///
/// <para>
/// In-memory session loopback harness: real <see cref="SessionCrypto"/>, real
/// <see cref="SecureSession"/> replay windows, real <see cref="DatagramCodec"/>
/// framing, real <see cref="MultiViewFrameAssembler"/> reassembly — with only the
/// socket replaced by a function call. That is deliberate: a harness that stubs
/// out the crypto or the framing would not catch the bugs this layer actually
/// has, and every one of the integration bugs so far (nonce reuse across
/// channels, replay-window desync, MTU padding) would have slipped past a stubbed
/// harness.
/// </para>
///
/// <para>
/// What it does not do: threads, timing, or congestion. Delivery is immediate and
/// synchronous, so a test is deterministic and finishes in microseconds. Timing
/// and queueing behaviour belong to the ABR tests, which drive
/// <see cref="RateController"/> directly.
/// </para>
/// </summary>
public sealed class LoopbackSession : IDisposable
{
    private readonly SecureSession _sender;
    private readonly SecureSession _receiver;
    private readonly DatagramCodec _sendCodec;
    private readonly DatagramCodec _recvCodec;
    private readonly LinkSimulator _link;
    private bool _disposed;

    private LoopbackSession(
        SecureSession sender,
        SecureSession receiver,
        DatagramCodec sendCodec,
        DatagramCodec recvCodec,
        LinkSimulator link)
    {
        _sender = sender;
        _receiver = receiver;
        _sendCodec = sendCodec;
        _recvCodec = recvCodec;
        _link = link;
    }

    /// <summary>
    /// Creates a handshaked pair. The handshake is the real one — X25519, HKDF,
    /// per-direction keys — so the loopback exercises exactly the code path a
    /// socket would.
    /// </summary>
    public static LoopbackSession Create(
        uint sessionId,
        LinkSimulator? link = null,
        int payloadSize = DatagramCodec.DefaultPayloadSize,
        int replayWindowBits = ReplayWindow.DefaultSizeBits)
    {
        var senderPrivate = System.Security.Cryptography.RandomNumberGenerator.GetBytes(SessionCrypto.KeySize);
        var receiverPrivate = System.Security.Cryptography.RandomNumberGenerator.GetBytes(SessionCrypto.KeySize);
        var senderPublic = SessionCrypto.GenerateKeyPair(senderPrivate);
        var receiverPublic = SessionCrypto.GenerateKeyPair(receiverPrivate);

        var sender = new SecureSession(
            SessionCrypto.DeriveKeys(senderPrivate, receiverPublic, senderPublic, sessionId, SessionRole.Streamer),
            sessionId,
            replayWindowBits);
        var receiver = new SecureSession(
            SessionCrypto.DeriveKeys(receiverPrivate, senderPublic, receiverPublic, sessionId, SessionRole.Client),
            sessionId,
            replayWindowBits);

        return new LoopbackSession(
            sender,
            receiver,
            new DatagramCodec(sender, payloadSize),
            new DatagramCodec(receiver, payloadSize),
            link ?? new LinkSimulator());
    }

    public SessionRole SenderRole => SessionRole.Streamer;
    public int PayloadSize => _sendCodec.PayloadSize;
    public LinkSimulator Link => _link;

    /// <summary>
    /// Fragments, encrypts and transmits one view. Returns the bytes actually put
    /// on the wire (not the plaintext size), which is what the rate controller
    /// needs.
    /// </summary>
    public WireResult SendView(
        ReadOnlySpan<byte> view,
        Protocol.Channel channel,
        uint frameIndex,
        byte viewIndex)
            => SendView(view, channel, frameIndex, viewIndex, assembler: null);

        private WireResult SendView(
            ReadOnlySpan<byte> view,
            Protocol.Channel channel,
            uint frameIndex,
            byte viewIndex,
            MultiViewFrameAssembler? assembler)
        {
            ThrowIfDisposed();

            var buffer = new byte[_sendCodec.FragmentedSize(view.Length)];
            var count = _sendCodec.Fragments(view, channel, frameIndex, viewIndex, buffer);
            var delivered = Deliver(buffer, count, view.Length, channel, frameIndex, viewIndex, assembler);
            return new WireResult(buffer.Length, count, delivered);
        }

    /// <summary>Sends one whole message on a non-frame channel (control, tracking, feedback).</summary>
    public WireResult SendMessage(ReadOnlySpan<byte> message, Protocol.Channel channel, uint frameIndex)
    {
        ThrowIfDisposed();

        var buffer = new byte[_sendCodec.DatagramSize];
        var length = _sendCodec.SingleFragmented(message, channel, frameIndex, buffer);
        var delivered = DeliverSingle(buffer.AsSpan(0, length), channel, frameIndex);
        return new WireResult(length, 1, delivered);
    }

        /// <summary>
        /// Sends one whole message and returns what the receiver decoded, or null
        /// when the link lost every copy. Duplicate deliveries are collapsed by the
        /// receiver's replay window (identical bytes, same sequence), so at most one
        /// copy comes back — the reliability layers above see a lossy, deduped pipe,
        /// which is exactly what <see cref="ReliableSendWindow"/> is designed against.
        /// </summary>
        public byte[]? SendAndReceiveMessage(ReadOnlySpan<byte> message, Protocol.Channel channel, uint frameIndex)
        {
            ThrowIfDisposed();

            var buffer = new byte[_sendCodec.DatagramSize];
            var length = _sendCodec.SingleFragmented(message, channel, frameIndex, buffer);
            var survivors = _link.Transmit([buffer.AsSpan(0, length).ToArray()]);
            var payload = new byte[_sendCodec.PayloadSize];

            foreach (var survivor in survivors)
            {
                if (!_recvCodec.TryDecode(survivor, payload, out var header, out var payloadLength)) continue;
                if (header.Channel != channel || header.FrameIndex != frameIndex) continue;
                return payload.AsSpan(0, payloadLength).ToArray();
            }
            return null;
        }

    /// <summary>
    /// Transmits a view and reassembles whatever survives. The assembler is
    /// supplied by the caller so a multi-frame test can hold one across frames;
    /// passing null creates one for this frame.
    /// </summary>
    public ReceivedView? SendAndReceiveView(
        ReadOnlySpan<byte> view,
        Protocol.Channel channel,
        uint frameIndex,
        byte viewIndex,
        MultiViewFrameAssembler? assembler = null)
    {
            assembler ??= new MultiViewFrameAssembler(frameIndex, _sendCodec.PayloadSize);
            var result = SendView(view, channel, frameIndex, viewIndex, assembler);

        if (!assembler.AllSeenViewsComplete) return null;

        var reassembler = assembler.View(viewIndex);
        if (reassembler is null || !reassembler.IsComplete) return null;

        var output = new byte[reassembler.ReceivedBytes];
        if (!reassembler.TryCopyTo(output)) return null;

        return new ReceivedView(output, viewIndex, frameIndex, result);
    }

        private int Deliver(
            byte[] buffer,
            int count,
            int viewLength,
            Protocol.Channel channel,
            uint frameIndex,
            byte viewIndex,
            MultiViewFrameAssembler? assembler)
        {
            var datagrams = new List<ReadOnlyMemory<byte>>(count);
            var cursor = 0;
            for (var i = 0; i < count; i++)
            {
                var length = _sendCodec.DatagramLength(viewLength, i);
                datagrams.Add(new ReadOnlyMemory<byte>(buffer, cursor, length));
                cursor += length;
            }

            var survivors = _link.Transmit(datagrams);
            var delivered = 0;
            var payload = new byte[_sendCodec.PayloadSize];

            foreach (var datagram in survivors)
            {
                if (!_recvCodec.TryDecode(datagram.Span, payload, out var header, out var payloadLength)) continue;
                if (header.Channel != channel || header.FrameIndex != frameIndex || header.ViewIndex != viewIndex) continue;
                delivered++;

                assembler?.Add(header.ViewIndex, header.FragmentCount, header.FragmentIndex, payload.AsSpan(0, payloadLength));
            }
            return delivered;
        }

    private int DeliverSingle(ReadOnlySpan<byte> datagram, Protocol.Channel channel, uint frameIndex)
    {
        var survivors = _link.Transmit(new[] { datagram.ToArray() });
        var delivered = 0;
        var payload = new byte[_sendCodec.PayloadSize];

        foreach (var survivor in survivors)
        {
            if (!_recvCodec.TryDecode(survivor, payload, out var header, out _)) continue;
            if (header.Channel != channel || header.FrameIndex != frameIndex) continue;
            delivered++;
        }
        return delivered;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _sender.Dispose();
        _receiver.Dispose();
        _disposed = true;
    }
}

/// <summary>Wire cost of one send, for rate accounting.</summary>
public readonly record struct WireResult(int WireBytes, int Datagrams, int Delivered);

/// <summary>A view that survived the link and reassembled.</summary>
public readonly record struct ReceivedView(byte[] Data, byte ViewIndex, uint FrameIndex, WireResult Wire);