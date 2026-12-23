namespace PyrolinkVR.Codec;

/// <summary>
/// Codec decoder. Not thread-safe, matching the native API.
/// </summary>
/// <remarks>
/// Packets are pushed one at a time; <see cref="IsFrameReady"/> reports when the codec
/// considers the current frame complete. Decoding a partial frame is allowed and is how
/// the streamer trades a little blur for latency when packets are lost — missing
/// wavelet weights are treated as zero — so callers must decide whether to wait.
///
/// Output is YUV420P, three separate planes.
/// </remarks>
public sealed class CodecDecoder : IDisposable
{
    private nint _handle;
    private bool _disposed;

    private CodecDecoder(nint handle, int width, int height, PyrowaveChromaSubsampling chroma)
    {
        _handle = handle;
        Width = width;
        Height = height;
        Chroma = chroma;
    }

    public int Width { get; }

    public int Height { get; }

    public PyrowaveChromaSubsampling Chroma { get; }

    public int LumaPlaneSize => Width * Height;

    public int ChromaPlaneSize => Chroma == PyrowaveChromaSubsampling.Chroma444
        ? Width * Height
        : (Width / 2) * (Height / 2);

    /// <summary>
    /// Creates a decoder for frames of the given luma dimensions. Set
    /// <paramref name="fragmentPath"/> only on mobile-class GPUs; upstream notes it is
    /// not recommended for desktop chips.
    /// </summary>
    public static CodecDecoder Create(
        CodecDevice device,
        int width,
        int height,
        PyrowaveChromaSubsampling chroma = PyrowaveChromaSubsampling.Chroma420,
        bool fragmentPath = false,
        PyrowaveWavelet wavelet = PyrowaveWavelet.Cdf97)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 2);
        if (chroma == PyrowaveChromaSubsampling.Chroma420 && ((width & 1) != 0 || (height & 1) != 0))
            throw new ArgumentException("4:2:0 requires even dimensions", nameof(width));

        var info = new NativeDecoderCreateInfo
        {
            Device = device.Handle,
            Width = width,
            Height = height,
            Chroma = chroma,
            FragmentPath = fragmentPath ? (byte)1 : (byte)0,
            Wavelet = wavelet,
        };

        NativeCheck.ThrowIfFailed(NativeMethods.DecoderCreate(in info, out var handle), "pyrowave_decoder_create");
        return new CodecDecoder(handle, width, height, chroma);
    }

    /// <summary>
    /// Selects the CDF 5/3 wavelet profile mode (0 = off, 1 = scalar R8 planes, 2 = R8 luma + dual RG8 chroma for 4:2:0).
    /// </summary>
    public void SetWaveletProfile(int mode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        NativeCheck.ThrowIfFailed(NativeMethods.DecoderSetWaveletProfile(_handle, mode), "pyrowave_decoder_set_wavelet_profile");
    }

    /// <summary>
    /// Selects LogQuant + Compact1 (128-way parallel packing) on this decoder instance.
    /// </summary>
    public void SetLogQuantCompact1(bool enable)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        NativeMethods.DecoderSetLogQuantCompact1(_handle, enable);
    }

    /// <summary>
    /// Marks the normalized UV rectangle covered by the focus view on a peripheral decoder so
    /// CDF 5/3 iDWT workgroups inside the opaque core (and peripheral HAM lens corners) can early-out.
    /// Pass all zeros to disable.
    /// </summary>
    public void SetOpaqueCoreUv(float minX, float minY, float maxX, float maxY)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        NativeMethods.DecoderSetOpaqueCoreUv(_handle, minX, minY, maxX, maxY);
    }

    /// <summary>Pushes one packet of the current frame.</summary>
    public unsafe void PushPacket(ReadOnlySpan<byte> packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (packet.IsEmpty)
            throw new ArgumentException("packet must not be empty", nameof(packet));

        fixed (byte* ptr = packet)
        {
            NativeCheck.ThrowIfFailed(
                NativeMethods.DecoderPushPacket(_handle, ptr, (nuint)packet.Length), "pyrowave_decoder_push_packet");
        }
    }

    /// <summary>
    /// Whether the current frame is complete.
    /// </summary>
    /// <param name="allowPartialFrame">
    /// When true, reports ready once enough packets have arrived to produce a usable
    /// (slightly blurred) image, which is what low-latency streaming wants.
    /// </param>
    public bool IsFrameReady(bool allowPartialFrame = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return NativeMethods.DecoderDecodeIsReady(_handle, allowPartialFrame ? (byte)1 : (byte)0) != 0;
    }

    /// <summary>
    /// Decodes the current frame into caller-supplied YUV420P planes. Planes must be at
    /// least <see cref="LumaPlaneSize"/> and <see cref="ChromaPlaneSize"/> respectively.
    /// </summary>
    public unsafe void Decode(byte[] luma, byte[] cb, byte[] cr)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(luma);
        ArgumentNullException.ThrowIfNull(cb);
        ArgumentNullException.ThrowIfNull(cr);

        if (luma.Length < LumaPlaneSize)
            throw new ArgumentException($"luma must be at least {LumaPlaneSize} bytes", nameof(luma));
        if (cb.Length < ChromaPlaneSize)
            throw new ArgumentException($"cb must be at least {ChromaPlaneSize} bytes", nameof(cb));
        if (cr.Length < ChromaPlaneSize)
            throw new ArgumentException($"cr must be at least {ChromaPlaneSize} bytes", nameof(cr));

        fixed (byte* lumaPtr = luma)
        fixed (byte* cbPtr = cb)
        fixed (byte* crPtr = cr)
        {
            var is444 = Chroma == PyrowaveChromaSubsampling.Chroma444;
            var chromaStride = is444 ? Width : Width / 2;
            var format = is444 ? PyrowaveCpuBufferFormat.Yuv444p : PyrowaveCpuBufferFormat.Yuv420p;

            var buffer = new NativeCpuBuffer
            {
                Data0 = (nint)lumaPtr,
                Data1 = (nint)cbPtr,
                Data2 = (nint)crPtr,
                RowStride0 = (nuint)Width,
                RowStride1 = (nuint)chromaStride,
                RowStride2 = (nuint)chromaStride,
                PlaneSize0 = (nuint)LumaPlaneSize,
                PlaneSize1 = (nuint)ChromaPlaneSize,
                PlaneSize2 = (nuint)ChromaPlaneSize,
                Width = Width,
                Height = Height,
                Format = format,
            };

            NativeCheck.ThrowIfFailed(
                NativeMethods.DecoderDecodeCpuBufferSynchronous(_handle, in buffer),
                "pyrowave_decoder_decode_cpu_buffer_synchronous");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        NativeMethods.DecoderDestroy(_handle);
        _handle = 0;
    }
}