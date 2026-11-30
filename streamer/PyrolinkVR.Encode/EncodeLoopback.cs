using PyrolinkVR.Transport;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode;

/// <summary>What one view's journey through the loop cost and whether it survived.</summary>
/// <param name="View">Which view.</param>
/// <param name="CodedBytes">Bytes the encoder produced.</param>
/// <param name="Packets">Codec packets.</param>
/// <param name="Datagrams">Wire datagrams used.</param>
/// <param name="Received">True when the view reassembled completely.</param>
public readonly record struct ViewLoopResult(
    ViewId View,
    int CodedBytes,
    int Packets,
    int Datagrams,
    bool Received);

/// <summary>One frame's end-to-end result on the PC.</summary>
/// <param name="Views">Per-view journey.</param>
/// <param name="MeanLumaError">
/// Mean absolute luma error of the decoded focus view against its source rectangle;
/// -1 when the frame did not reassemble or no decoder was supplied.
/// </param>
/// <param name="ReceivedAllViews">True when every view survived the link.</param>
public readonly record struct FrameLoopResult(
    IReadOnlyList<ViewLoopResult> Views,
    double MeanLumaError,
    bool ReceivedAllViews,
    FrameEncodeResult Encode);

/// <summary>
/// The desktop-side decode loopback: encode → packetise → transport codec →
/// reassemble → decode → compare against the source. Everything is the real
/// implementation except the socket: fragments travel through
/// <see cref="LinkSimulator"/>, so loss and reordering are deterministic.
/// </summary>
/// <remarks>
/// <para>
/// Validating the full PC-side codec/packet pipeline without a headset: a frame
/// that survives encode, MTU packetisation, AEAD, reassembly and decode on the PC
/// validates the transport and bitstream framing end to end.
/// </para>
/// <para>
/// One codec packet per datagram by construction: the encoder is asked for a packet
/// boundary no larger than the transport payload, so the decoder never receives a
/// re-chunked stream. The transport's fragment layer is still used, because that
/// is what a real datagram carries — it simply maps 1:1.
/// </para>
/// </remarks>
public sealed class EncodeLoopback : IDisposable
{
    private readonly StereoEncodePipeline _pipeline;
        private readonly DatagramCodec _sendWire;
        private readonly DatagramCodec _recvWire;
        private readonly LinkSimulator _link;
        private bool _disposed;

        private EncodeLoopback(
            StereoEncodePipeline pipeline,
            DatagramCodec sendWire,
            DatagramCodec recvWire,
            LinkSimulator link)
        {
            _pipeline = pipeline;
            _sendWire = sendWire;
            _recvWire = recvWire;
            _link = link;
        }

    /// <summary>
    /// Creates a loopback with a real handshaked session pair, exactly as
    /// <see cref="LoopbackSession"/> does, so the AEAD path is exercised rather than
    /// bypassed.
    /// </summary>
    public static EncodeLoopback Create(
        IFrameCodec codec,
        int canvasWidth,
        int canvasHeight,
        long nominalBudgetBytes,
        ViewSplitSettings settings,
        LinkSimulator? link = null,
        uint sessionId = 1)
    {
        var senderPrivate = System.Security.Cryptography.RandomNumberGenerator.GetBytes(SessionCrypto.KeySize);
        var receiverPrivate = System.Security.Cryptography.RandomNumberGenerator.GetBytes(SessionCrypto.KeySize);
        var senderPublic = SessionCrypto.GenerateKeyPair(senderPrivate);
        var receiverPublic = SessionCrypto.GenerateKeyPair(receiverPrivate);

        var sender = new SecureSession(
            SessionCrypto.DeriveKeys(senderPrivate, receiverPublic, senderPublic, sessionId, SessionRole.Streamer),
            sessionId);
        var receiver = new SecureSession(
            SessionCrypto.DeriveKeys(receiverPrivate, senderPublic, receiverPublic, sessionId, SessionRole.Client),
            sessionId);

        var pipeline = new StereoEncodePipeline(
            codec,
            canvasWidth,
            canvasHeight,
            nominalBudgetBytes,
            settings,
            // One codec packet per datagram: the decoder cannot consume a re-chunked
            // stream, so the boundary must be no larger than the transport payload.
            packetBoundary: DatagramHeader.SafePayloadSize);

        // Two codecs, not one: the sender seals with its send key and the receiver opens
// with its own recv key, so a single DatagramCodec cannot do both. Trying to made
// every decoded datagram fail authentication - which is the AEAD working correctly.
        return new EncodeLoopback(
            pipeline,
            new DatagramCodec(sender),
            new DatagramCodec(receiver),
            link ?? new LinkSimulator());
    }

    public StereoEncodePipeline Pipeline => _pipeline;

    /// <summary>
    /// Encodes one eye's frame, sends every view through the simulated link, and
    /// reassembles what arrives. <paramref name="decoder"/> is pushed the codec
    /// packets of whichever views arrived whole.
    /// </summary>
    public FrameLoopResult RunFrame(
        ReadOnlySpan<byte> canvasLuma,
        ReadOnlySpan<byte> canvasCbCr,
        uint frameIndex,
        NativeFrameDecoder? decoder = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Each eye's four views are coded from that eye's canvas. The loopback sends
        // one eye; a stereo run calls this once per eye with its own canvas.
        var encoded = _pipeline.EncodeEye(canvasLuma, canvasCbCr, gazeX: 0, gazeY: 0);
        var results = new List<ViewLoopResult>(encoded.Views.Count);
        var received = new List<(ViewEncode View, byte[] Bytes)>(encoded.Views.Count);

        foreach (var view in encoded.Views)
        {
            var (datagrams, arrived) = Transmit(view, frameIndex);

            // Reassemble from the datagrams that survived: fill each fragment slot in
            // order and concatenate. The decoder needs whole codec packets, so a view
            // with any fragment missing cannot be pushed.
            var complete = Reassemble(arrived, out var payload);
            results.Add(new ViewLoopResult(view.View, view.EncodedBytes, view.Packets.Length, datagrams, complete));
            if (complete && payload is not null) received.Add((view, payload));
        }

        // Decode the focus view when it arrived: it is the one whose error is visible.
        var meanError = -1.0;
        if (decoder is not null)
        {
            var focus = received.FirstOrDefault(r => r.View.View == ViewId.FocusLeft);
            if (focus.View.Bitstream is not null)
            {
                foreach (var packet in focus.View.Packets)
                {
                    decoder.PushPacket(focus.Bytes.AsSpan(packet.Offset, packet.Size));
                }

                if (decoder.IsFrameReady)
                {
                                    // The focus view is coded as its own rectangle, so the decoder is
                                    // that view's size and its output *is* the view's pixels — no region
                                    // matching against the canvas is needed any more.
                                    var luma = new byte[decoder.Width * decoder.Height];
                                    var cb = new byte[decoder.Width * decoder.Height / 4];
                                    var cr = new byte[decoder.Width * decoder.Height / 4];
                                    decoder.Decode(luma, cb, cr);
                                    meanError = MeanLumaError(canvasLuma, luma, focus.View);
                                }
            }
        }

        return new FrameLoopResult(results, meanError, received.Count == encoded.Views.Count, encoded);
    }

    /// <summary>Fragments one view to datagrams, sends them through the link, and
        /// returns the surviving datagrams already decoded.</summary>
        /// <remarks>
        /// Each datagram is decrypted exactly once here. Decoding it again during
        /// reassembly would be rejected by the replay window — authentic, but already
        /// seen — so the header and payload travel together rather than being re-derived.
        /// </remarks>
        private (int Datagrams, List<(DatagramHeader Header, byte[] Payload)> Arrived) Transmit(
                ViewEncode view, uint frameIndex)
        {
                var bytes = view.Bitstream;
                var buffer = new byte[_sendWire.FragmentedSize(bytes.Length)];
                var count = _sendWire.Fragments(bytes, Protocol.Channel.Video, frameIndex, ViewIndex(view.View), buffer);

                // Split the back-to-back datagrams into their own arrays: the link simulator
                // works on discrete datagrams.
                var datagrams = new List<byte[]>(count);
                var cursor = 0;
                for (var i = 0; i < count; i++)
                {
                    var length = _sendWire.DatagramLength(bytes.Length, i);
                    datagrams.Add(buffer.AsSpan(cursor, length).ToArray());
                    cursor += length;
                }

                var survivors = _link.Transmit(datagrams);
                var arrived = new List<(DatagramHeader, byte[])>(survivors.Count);
                foreach (var survivor in survivors)
                {
                    // One decryption per datagram, here and never again: the replay window
                    // rejects a second open of the same sequence number.
                    var payload = new byte[_recvWire.PayloadSize];
                    if (!_recvWire.TryDecode(survivor, payload, out var header, out var payloadLength)) continue;
                    arrived.Add((header, payload.AsSpan(0, payloadLength).ToArray()));
                }
                return (count, arrived);
        }

        /// <summary>Reassembles a view's fragments in index order, or reports failure
        /// when any is missing. Payloads are already authenticated and decrypted.</summary>
        private static bool Reassemble(
                List<(DatagramHeader Header, byte[] Payload)> arrived, out byte[]? payload)
        {
                payload = null;
                if (arrived.Count == 0) return false;

                var expected = arrived[0].Header.FragmentCount;
                if (arrived.Count != expected) return false;

                var ordered = arrived.OrderBy(a => a.Header.FragmentIndex).ToArray();
                var written = 0;
                foreach (var item in ordered) written += item.Payload.Length;

                var destination = new byte[written];
                var offset = 0;
                for (var i = 0; i < ordered.Length; i++)
                {
                    if (ordered[i].Header.FragmentIndex != i) return false; // a gap in the middle
                    ordered[i].Payload.CopyTo(destination.AsSpan(offset));
                    offset += ordered[i].Payload.Length;
                }

                payload = destination;
                return true;
        }

    private static byte ViewIndex(ViewId view) => view switch
    {
        ViewId.FocusLeft => 0,
        ViewId.FocusRight => 1,
        ViewId.PeripheralLeft => 2,
        ViewId.PeripheralRight => 3,
        _ => throw new ArgumentOutOfRangeException(nameof(view)),
    };

    /// <summary>Mean absolute luma error between the decoded view and the same rectangle
        /// of the source canvas.</summary>
        /// <remarks>
        /// The view now carries its own origin and extent, so the comparison is a direct
        /// rectangle-to-rectangle one. Before cropping was wired up this had to guess at a
        /// sub-rectangle and could only ever report chance-level agreement.
        /// </remarks>
        private double MeanLumaError(ReadOnlySpan<byte> canvas, ReadOnlySpan<byte> decoded, ViewEncode view)
        {
            var (x0, y0) = (view.OffsetX, view.OffsetY);
            var (sum, count) = (0.0, 0);
            for (var y = 0; y < view.Height; y++)
            {
                for (var x = 0; x < view.Width; x++)
                {
                    var sourceIndex = (y0 + y) * _pipeline.CanvasWidth + (x0 + x);
                    var decodedIndex = y * view.Width + x;
                    if (sourceIndex >= canvas.Length || decodedIndex >= decoded.Length) continue;
                    sum += Math.Abs(canvas[sourceIndex] - decoded[decodedIndex]);
                    count++;
                }
            }
            return count == 0 ? -1 : sum / count;
        }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pipeline.Dispose();
    }
}