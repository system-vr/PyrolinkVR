using PyrolinkVR.Codec;

namespace PyrolinkVR.Encode;

/// <summary>
/// Adapts the native <see cref="CodecEncoder"/> to <see cref="IFrameCodec"/>. Kept
/// as its own type so nothing in the pipeline needs a using for the codec binding,
/// and so a Vulkan zero-copy encoder can be substituted cleanly.
/// </summary>
/// <remarks>
/// <para>
/// One encoder <em>per distinct view size</em>, because a native encoder is created at
/// a fixed extent. The pipeline codes four views with two distinct sizes (focus and
/// peripheral), so two encoders serve a frame.
/// </para>
/// <para>
/// Rectangle coding uses the pinned codec's own support rather than a fork: the encoder
/// is created at the view's extent and the source planes are described with the
/// <em>canvas</em> stride. Verified pixel-identical to coding a copied-out crop.
/// </para>
/// </remarks>
public sealed class NativeFrameCodec : IFrameCodec
{
    private readonly CodecDevice _device;
    private readonly Dictionary<(int Width, int Height), CodecEncoder> _encoders = new();
    private bool _disposed;

    private NativeFrameCodec(CodecDevice device) => _device = device;

    /// <summary>
    /// Creates the adapter. The codec must have been built; this throws if the native
    /// library is missing, which is the caller's cue to skip or fail loudly rather than
    /// stream nothing.
    /// </summary>
    public static NativeFrameCodec Create(int canvasWidth, int canvasHeight)
    {
        // The canvas extent is not needed: encoders are created per view size on demand.
        _ = canvasWidth;
        _ = canvasHeight;
        return new NativeFrameCodec(CodecDevice.CreateDefault());
    }

    /// <summary>True when the native library is present and loadable.</summary>
    public static bool IsAvailable => CodecDevice.TryUseBuildTreeOutput();

    /// <summary>How many native encoders have been created (one per distinct view size).</summary>
    public int EncoderCount => _encoders.Count;

    public CodecEncodeResult EncodeView(
        ReadOnlySpan<byte> canvasLuma,
        ReadOnlySpan<byte> canvasCbCr,
        int canvasWidth,
        int canvasHeight,
        int viewWidth,
        int viewHeight,
        int offsetX,
        int offsetY,
        int maximumBytes,
        int packetBoundary)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var key = (viewWidth, viewHeight);
        if (!_encoders.TryGetValue(key, out var encoder))
        {
            encoder = CodecEncoder.Create(_device, viewWidth, viewHeight);
            _encoders[key] = encoder;
        }

        // The codec's packet boundaries are wire-relevant: the decoder rejects a
        // re-chunked bitstream, so they travel with the bytes rather than being
        // re-derived downstream.
        var frame = viewWidth == canvasWidth && viewHeight == canvasHeight
            ? encoder.Encode(canvasLuma, canvasCbCr, maximumBytes, packetBoundary)
            : encoder.EncodeWindow(
                canvasLuma, canvasCbCr, canvasWidth, offsetX, offsetY, maximumBytes, packetBoundary);

        return new CodecEncodeResult(frame.TotalBytes, frame.Bytes, frame.Packets);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var encoder in _encoders.Values) encoder.Dispose();
        _encoders.Clear();
        _device.Dispose();
    }
}

/// <summary>
/// Adapts the native decoder for the loopback's receive end. Separate from the encoder
/// because decode lives on the headset in the real system and the two have different
/// lifetimes there; keeping them apart here stops the loopback from quietly assuming
/// one object serves both.
/// </summary>
public sealed class NativeFrameDecoder : IDisposable
{
    private readonly CodecDevice _device;
    private readonly CodecDecoder _decoder;
    private bool _disposed;

    private NativeFrameDecoder(CodecDevice device, CodecDecoder decoder, int width, int height)
    {
        _device = device;
        _decoder = decoder;
        Width = width;
        Height = height;
    }

    public int Width { get; }
    public int Height { get; }

    public static NativeFrameDecoder Create(int width, int height)
    {
        var device = CodecDevice.CreateDefault();
        try
        {
            return new NativeFrameDecoder(device, CodecDecoder.Create(device, width, height), width, height);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    public static bool IsAvailable => CodecDevice.TryUseBuildTreeOutput();

    /// <summary>
    /// Pushes one codec packet, in order. Packets must be whole codec packets: a
    /// re-chunked stream throws.
    /// </summary>
    public void PushPacket(ReadOnlySpan<byte> packet) => _decoder.PushPacket(packet);

    public bool IsFrameReady => _decoder.IsFrameReady();

    /// <summary>Decodes into separate planes; the caller converts to the display format.</summary>
    /// <remarks>
    /// Arrays rather than spans, deliberately: the native call pins these buffers and
    /// writes the pixels into them, so anything that copies first (a <c>span.ToArray()</c>)
    /// decodes into a temporary that is immediately discarded and the caller's buffer
    /// stays zero. A span parameter hides that mistake; an array parameter makes it
    /// impossible.
    /// </remarks>
    public void Decode(byte[] luma, byte[] cb, byte[] cr)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(luma);
        ArgumentNullException.ThrowIfNull(cb);
        ArgumentNullException.ThrowIfNull(cr);
        _decoder.Decode(luma, cb, cr);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _decoder.Dispose();
        _device.Dispose();
    }
}