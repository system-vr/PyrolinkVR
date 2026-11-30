using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using PyrolinkVR.Codec;
using PyrolinkVR.Transport;

namespace PyrolinkVR.Encode;

/// <summary>
/// The smallest end-to-end client: UDP → reassemble → decode, reporting what arrived.
/// </summary>
/// <remarks>
/// <para>
/// This is the counterpart to <see cref="BringUpStreamer"/> and exists so a real frame can
/// be proven to survive the whole path before the headset client is written. It is not the
/// VR client: it decodes to system memory and reports statistics rather than presenting to
/// a headset. What it does prove is the part that is expensive to get wrong — wire format,
/// fragment reassembly, session authentication and codec decode.
/// </para>
/// <para>
/// A client can tell "nothing arrived" from "frames arrived but failed to decode", which
/// is the split that makes debugging a stream tractable.
/// </para>
/// </remarks>
public sealed class BringUpClient : IDisposable
{
    private readonly CodecDevice _device;
    private readonly CodecDecoder _decoder;
    private readonly SecureSession _session;
    private readonly DatagramCodec _wire;
    private readonly UdpClient _socket;
    private readonly byte[] _payloadBuffer = new byte[DatagramHeader.MaxPayloadSize];
    private MultiViewFrameAssembler? _assembler;
    private uint _assemblerFrame = uint.MaxValue;
        private bool _ownsSocket = true;
        private bool _disposed;

    private BringUpClient(
        CodecDevice device,
        CodecDecoder decoder,
        SecureSession session,
        UdpClient socket,
        int width,
        int height)
    {
        _device = device;
        _decoder = decoder;
        _session = session;
        _wire = new DatagramCodec(session);
        _socket = socket;
        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>What the last receive window produced.</summary>
    public readonly record struct Stats(
        int Datagrams,
        int Rejected,
        int ViewsCompleted,
        bool DecodedFrame,
        double DecodeMs,
            byte[]? PreviewLuma,
            byte[]? PreviewCb,
            byte[]? PreviewCr);

    /// <summary>
    /// Listens on <paramref name="port"/> for a streamer using the given key material.
    /// </summary>
        /// <param name="ownPrivate">This client's X25519 private key.</param>
        /// <param name="ownPublic">
        /// This client's X25519 public key — the same bytes the streamer was given as its peer
        /// key. Passing the pair in rather than generating it here is not a style choice: a
        /// client that generates its own key inside this method derives keys from a pair the
        /// streamer has never seen, every datagram fails authentication, and the failure looks
        /// exactly like a wire-format bug.
        /// </param>
        /// <param name="sessionHost">The streamer's public key.</param>
        /// <param name="width">Decoded frame width; must match the streamer's canvas.</param>
        /// <param name="height">Decoded frame height.</param>
        public static BringUpClient Create(
            int port,
            ReadOnlySpan<byte> ownPrivate,
            ReadOnlySpan<byte> ownPublic,
            ReadOnlySpan<byte> sessionHost,
            int width,
            int height)
        {
            var socket = new UdpClient(port);
            socket.Client.ReceiveBufferSize = 8 << 20;
            return Create(socket, ownPrivate, ownPublic, sessionHost, width, height);
        }

        /// <summary>
        /// Wraps an <em>existing</em> socket, which must already be bound and be the socket the
        /// streamer replies to.
        /// </summary>
        /// <remarks>
        /// This is the path the networked viewer uses: the handshake socket is already bound to
        /// an ephemeral port that the streamer knows, so reusing it avoids a second port and a
        /// second negotiation. Disposing the client does not dispose a socket it does not own.
        /// </remarks>
        public static BringUpClient Create(
            UdpClient socket,
            ReadOnlySpan<byte> ownPrivate,
            ReadOnlySpan<byte> ownPublic,
            ReadOnlySpan<byte> sessionHost,
            int width,
            int height)
        {
            ArgumentNullException.ThrowIfNull(socket);

            var keys = SessionCrypto.DeriveKeys(ownPrivate, sessionHost, ownPublic, sessionId: 1, SessionRole.Client);
            var session = new SecureSession(keys, sessionId: 1);

            var device = CodecDevice.CreateDefault();
            try
            {
                var decoder = CodecDecoder.Create(device, width, height);
                return new BringUpClient(device, decoder, session, socket, width, height)
                {
                    _ownsSocket = false,
                };
            }
            catch
            {
                device.Dispose();
                session.Dispose();
                throw;
            }
        }

    /// <summary>
    /// Receives and reassembles for up to <paramref name="budgetMs"/>, decoding a frame if
    /// one completes.
    /// </summary>
    public Stats Pump(int budgetMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var datagrams = 0;
        var rejected = 0;
        var completed = 0;
        var deadline = Stopwatch.GetTimestamp() + budgetMs * Stopwatch.Frequency / 1000;
        var decoded = false;
        var decodeMs = 0.0;
        byte[]? preview = null;
                byte[]? previewCb = null;
                byte[]? previewCr = null;

        while (Stopwatch.GetTimestamp() < deadline)
        {
            if (_socket.Available == 0)
            {
                // Nothing queued: yield rather than spin, the streamer is on a frame clock.
                Thread.Sleep(1);
                continue;
            }

            var remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0) break;

            IPEndPoint remote = new(IPAddress.Any, 0);
            var datagram = _socket.Receive(ref remote);
            datagrams++;

            // Decrypt exactly once per datagram. Decoding a second time would be rejected
            // by the replay window as a replay, which is why the header travels alongside
            // the payload rather than being re-read from the wire later.
            if (!_wire.TryDecode(datagram, _payloadBuffer, out var header, out var payloadLength))
            {
                rejected++;
                continue;
            }

            var payload = _payloadBuffer.AsSpan(0, payloadLength);
            if (header.Channel != PyrolinkVR.Protocol.Channel.Video)
                continue;

            if (header.FrameIndex != _assemblerFrame)
            {
                _assemblerFrame = header.FrameIndex;
                _assembler = new MultiViewFrameAssembler(header.FrameIndex, DatagramHeader.SafePayloadSize);
            }

            _assembler ??= new MultiViewFrameAssembler(header.FrameIndex, DatagramHeader.SafePayloadSize);
            _assembler.Add(header.ViewIndex, header.FragmentCount, header.FragmentIndex, payload);

            // The bring-up streamer sends one view per frame; a completed view 0 is a
            // completed frame. Foveated streaming waits on all four.
            var view = _assembler.View(0);
            if (view is null || !view.IsComplete) continue;

            completed++;
            var bitstream = new byte[view.ReceivedBytes];
            if (!view.TryCopyTo(bitstream)) continue;

            var decodeStart = Stopwatch.GetTimestamp();
            foreach (var packet in SliceIntoCodecPackets(bitstream, view.ReceivedBytes))
                _decoder.PushPacket(packet.Span);

            if (_decoder.IsFrameReady())
            {
                var luma = new byte[Width * Height];
                var cb = new byte[Width * Height / 4];
                var cr = new byte[Width * Height / 4];
                _decoder.Decode(luma, cb, cr);
                decoded = true;
                preview = luma;
                                previewCb = cb;
                                previewCr = cr;
                                decodeMs = (Stopwatch.GetTimestamp() - decodeStart) * 1000.0 / Stopwatch.Frequency;
            }

            // One frame per pump keeps the caller's cadence honest.
            _assembler = null;
            break;
        }

        return new Stats(datagrams, rejected, completed, decoded, decodeMs, preview, previewCb, previewCr);
    }

    /// <summary>
    /// Splits a reassembled bitstream back into codec packets.
    /// </summary>
    /// <remarks>
    /// The wire carries the codec's own fragments, so a received "view" is already the
    /// exact bitstream the encoder produced — the codec cut it, and the decoder wants the
    /// same cuts. Fragment boundaries are not codec-packet boundaries though (a codec
    /// packet can span fragments), so the reassembled bytes are pushed as one push per
    /// codec packet as far as this layer can tell. The bring-up streamer fragments at
    /// <see cref="DatagramHeader.SafePayloadSize"/> exactly as the encoder does, so a
    /// single reassembled view is a valid packet sequence; this returns it whole and
    /// relies on the decoder's own packet-derived framing.
    /// </remarks>
    private static IEnumerable<ReadOnlyMemory<byte>> SliceIntoCodecPackets(byte[] bitstream, int length)
    {
        yield return bitstream.AsMemory(0, length);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
                if (_ownsSocket) _socket.Dispose();
        _session.Dispose();
        _decoder.Dispose();
        _device.Dispose();
    }
}