namespace PyrolinkVR.Codec;

/// <summary>One packet produced by <see cref="CodecEncoder.Encode"/>.</summary>
/// <param name="Offset">Byte offset into <see cref="EncodedFrame.Bytes"/>.</param>
/// <param name="Size">Packet length in bytes.</param>
public readonly record struct CodecPacket(int Offset, int Size);

/// <summary>
/// A single encoded frame: the concatenated bitstream plus the packet boundaries the
/// codec chose.
/// </summary>
/// <remarks>
/// The codec decides where packet boundaries fall, so the transport layer must send the
/// codec's own packets rather than re-slicing the bitstream. <see cref="Bytes"/> is
/// exactly the encoded payload, already trimmed to its real length — it is not padded
/// up to the rate-control cap.
/// </remarks>
public sealed class EncodedFrame
{
    public EncodedFrame(byte[] bytes, CodecPacket[] packets)
    {
        Bytes = bytes;
        Packets = packets;
    }

    public byte[] Bytes { get; }

    public CodecPacket[] Packets { get; }

    public int TotalBytes => Bytes.Length;
}

/// <summary>
/// Codec encoder. Not thread-safe, matching the native API: one instance per pipeline
/// stage.
/// </summary>
/// <remarks>
/// Input is NV12 (packed luma followed by interleaved CbCr), which is what the capture
/// path produces after colour conversion. The rate control is a hard per-frame cap:
/// the native side rounds the requested size down to a multiple of four and searches
/// quantisation until the frame fits, so <see cref="EncodedFrame.TotalBytes"/> never
/// exceeds the requested maximum.
/// </remarks>
public sealed class CodecEncoder : IDisposable
{
    private nint _handle;
    private bool _disposed;
    // Reused packetisation scratch; grown on demand, never shrunk. See Packetize.
    private NativePacket[] _packetScratch = [];
    private byte[] _bitstreamScratch = [];

    private CodecEncoder(nint handle, int width, int height)
    {
        _handle = handle;
        Width = width;
        Height = height;
    }

    public int Width { get; }

    /// <summary>
    /// Restores uniform spatial RDO weighting across all 8x8 blocks.
    /// </summary>
    public void ClearSpatialRoi()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var roi = new NativeSpatialRoi { Mode = PyrowaveSpatialRoiMode.None };
        NativeMethods.EncoderSetSpatialRoi(_handle, in roi);
    }

    /// <summary>
    /// Configures radial foveal RDO bit allocation centered on normalized UV <paramref name="centerX"/>,
    /// <paramref name="centerY"/> within this encoded view.
    /// </summary>
    public void SetFocusRoi(
        float centerX,
        float centerY,
        float radiusX = 0.55f,
        float radiusY = 0.55f,
        float centerWeight = 1.00f,
        float edgeWeight = 0.28f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var rx = MathF.Max(radiusX, 0.05f);
        var ry = MathF.Max(radiusY, 0.05f);
        var roi = new NativeSpatialRoi
        {
            Mode = PyrowaveSpatialRoiMode.Focus,
            Rect0 = Math.Clamp(centerX, 0.0f, 1.0f),
            Rect1 = Math.Clamp(centerY, 0.0f, 1.0f),
            Rect2 = 1.0f / rx,
            Rect3 = 1.0f / ry,
            Weight0 = MathF.Max(centerWeight, 0.01f),
            Weight1 = MathF.Max(edgeWeight, 0.01f),
        };
        NativeMethods.EncoderSetSpatialRoi(_handle, in roi);
    }

    /// <summary>
    /// Configures a donut-shaped RDO weight field on a peripheral view: suppresses detail bits inside the
    /// opaque covered core of the focus rectangle, boosts the focus-peripheral border zone, and tapers
    /// smoothly toward outer corners. Coarsest LL DC band remains unweighted.
    /// </summary>
    public void SetPeripheralDonutRoi(
        float focusLeft,
        float focusTop,
        float focusRight,
        float focusBottom,
        float coreWeight = 0.04f,
        float borderWeight = 1.00f,
        float outerWeight = 0.20f,
        float outerSpan = 0.24f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var x0 = Math.Clamp(focusLeft, 0.0f, 1.0f);
        var y0 = Math.Clamp(focusTop, 0.0f, 1.0f);
        var x1 = Math.Clamp(focusRight, x0, 1.0f);
        var y1 = Math.Clamp(focusBottom, y0, 1.0f);
        var roi = new NativeSpatialRoi
        {
            Mode = PyrowaveSpatialRoiMode.PeripheralDonut,
            Rect0 = x0,
            Rect1 = y0,
            Rect2 = x1,
            Rect3 = y1,
            Weight0 = MathF.Max(coreWeight, 0.01f),
            Weight1 = MathF.Max(borderWeight, 0.01f),
            Weight2 = MathF.Max(outerWeight, 0.01f),
            Weight3 = MathF.Max(outerSpan, 0.06f),
        };
        NativeMethods.EncoderSetSpatialRoi(_handle, in roi);
    }

    /// <summary>
    /// Configures optional encoder-only efficiency tuning: a visually-lossless RDO bucket floor
    /// (true VBR on simple/medium scenes), level-0 HF subband dead-zone noise suppression, and
    /// outer-periphery HF/chroma RDO attenuation for <see cref="SetPeripheralDonutRoi"/>.
    /// Zero decoder or bitstream changes required.
    /// </summary>
    public void SetEfficiencyTuning(
        uint minRdoBucket = 0,
        float level0HfDeadzone = 0.0f,
        float periphHfOuterScale = 1.0f,
        float periphChromaOuterScale = 1.0f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tuning = new NativeEfficiencyTuning
        {
            MinRdoBucket = Math.Min(minRdoBucket, 127u),
            Level0HfDeadzone = Math.Clamp(level0HfDeadzone, 0.0f, 1.0f),
            PeriphHfOuterScale = MathF.Max(periphHfOuterScale, 0.05f),
            PeriphChromaOuterScale = MathF.Max(periphChromaOuterScale, 0.05f),
        };
        NativeMethods.EncoderSetEfficiencyTuning(_handle, in tuning);
    }

    /// <summary>
    /// Selects full-range YCoCg (<c>true</c>) or BT.709 YCbCr (<c>false</c>, default) on the GPU
    /// scaler path. Must match the color space negotiated with the client during handshake.
    /// </summary>
    public void SetYCoCg(bool enable)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        NativeMethods.EncoderSetYCoCg(_handle, enable);
    }

    /// <summary>
    /// Selects LogQuant + Compact1 (128-way parallel packing) on this encoder instance.
    /// Must match the bitstream version negotiated with the client during handshake.
    /// </summary>
    public void SetLogQuantCompact1(bool enable)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        NativeMethods.EncoderSetLogQuantCompact1(_handle, enable);
    }

    /// <summary>
    /// Enables or disables outer-periphery Conditional Replenishment (32x32 block SAD mask ->
    /// RDO attenuation on static peripheral blocks) on this encoder instance.
    /// Safe no-op if the loaded native library predates the per-instance setter export.
    /// </summary>
    public void SetConditionalReplenishment(bool enable)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            NativeMethods.EncoderSetConditionalReplenishment(_handle, enable);
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    public int Height { get; }

    /// <summary>
    /// Creates an encoder for frames of <paramref name="width"/> by
    /// <paramref name="height"/> luma samples. Dimensions must be even for 4:2:0.
    /// </summary>
    public static CodecEncoder Create(
        CodecDevice device,
        int width,
        int height,
        PyrowaveChromaSubsampling chroma = PyrowaveChromaSubsampling.Chroma420,
        PyrowaveWavelet wavelet = PyrowaveWavelet.Cdf97)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 2);

        var info = new NativeEncoderCreateInfo
        {
            Device = device.Handle,
            Width = width,
            Height = height,
            Chroma = chroma,
            Wavelet = wavelet,
        };

        NativeCheck.ThrowIfFailed(NativeMethods.EncoderCreate(in info, out var handle), "pyrowave_encoder_create");
        return new CodecEncoder(handle, width, height);
    }

    /// <summary>
    /// Pre-compiles Vulkan compute pipelines for this encoder so the first real frame does not
    /// incur a pipeline-compilation stall.
    /// </summary>
    public void Warmup()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        NativeCheck.ThrowIfFailed(NativeMethods.EncoderWarmup(_handle), "pyrowave_encoder_warmup");
    }

    /// <summary>Bytes of luma plane for the configured dimensions.</summary>
    public int LumaPlaneSize => Width * Height;

    /// <summary>Bytes of interleaved CbCr for the configured dimensions.</summary>
    public int ChromaPlaneSize => Width * Height / 2;

    /// <summary>
    /// Encodes a sub-window of a larger frame without copying it out first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the "encode a rectangular view" capability foveated streaming
    /// needs, achieved without a codec fork: the encoder is created at the view's
    /// extent and the source planes are described with the <em>canvas</em> stride
    /// rather than the view's width. The native CPU path honours
    /// <c>row_stride_in_bytes</c>, so a view is a windowed pointer plus a stride.
    /// </para>
    /// <para>
    /// Offsets must be even for 4:2:0 and the window must match this encoder's extent.
    /// </para>
    /// </remarks>
    public unsafe EncodedFrame EncodeWindow(
        ReadOnlySpan<byte> canvasLuma,
        ReadOnlySpan<byte> canvasCbCr,
        int sourceStride,
        int offsetX,
        int offsetY,
        int maximumBitstreamBytes,
        int packetBoundary)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBitstreamBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(packetBoundary);
        if ((offsetX & 1) != 0 || (offsetY & 1) != 0)
            throw new ArgumentException("4:2:0 requires even window offsets", nameof(offsetX));
        if (offsetX < 0 || offsetY < 0)
            throw new ArgumentOutOfRangeException(nameof(offsetX));
        if (offsetX + Width > sourceStride)
            throw new ArgumentOutOfRangeException(nameof(offsetX), "window falls outside the canvas");

        var lumaStart = (long)offsetY * sourceStride + offsetX;
        var lumaRequired = (long)(Height - 1) * sourceStride + Width;
        var chromaStart = (long)(offsetY / 2) * sourceStride + offsetX;
        var chromaRequired = (long)(Height / 2 - 1) * sourceStride + Width;
        if (lumaStart + lumaRequired > canvasLuma.Length)
            throw new ArgumentException("luma window exceeds the canvas", nameof(canvasLuma));
        if (chromaStart + chromaRequired > canvasCbCr.Length)
            throw new ArgumentException("chroma window exceeds the canvas", nameof(canvasCbCr));

        fixed (byte* lumaPtr = canvasLuma[(int)lumaStart..])
        fixed (byte* chromaPtr = canvasCbCr[(int)chromaStart..])
        {
            var buffer = new NativeCpuBuffer
            {
                Data0 = (nint)lumaPtr,
                Data1 = (nint)chromaPtr,
                // The canvas stride, not the view width: that is the whole trick. The
                // C ABI validates `stride * height <= plane_size`, because it uploads the
                // plane as one image of that stride — so the declared plane size has to be
                // the honest remaining span of the canvas, not the view's own size.
                RowStride0 = (nuint)sourceStride,
                RowStride1 = (nuint)sourceStride,
                PlaneSize0 = (nuint)(canvasLuma.Length - (int)lumaStart),
                PlaneSize1 = (nuint)(canvasCbCr.Length - (int)chromaStart),
                Width = Width,
                Height = Height,
                Format = PyrowaveCpuBufferFormat.Nv12,
            };

            var rateControl = new NativeRateControl { MaximumBitstreamSize = (nuint)maximumBitstreamBytes };

            NativeCheck.ThrowIfFailed(
                NativeMethods.EncoderEncodeCpuSynchronous(_handle, in buffer, in rateControl),
                "pyrowave_encoder_encode_cpu_synchronous");

            return Packetize(packetBoundary, maximumBitstreamBytes);
        }
    }

    /// <summary>
    /// Encodes one NV12 frame under a hard bitstream cap and returns it already split
    /// into the codec's packets.
    /// </summary>
    /// <param name="luma">Luma plane, <see cref="LumaPlaneSize"/> bytes.</param>
    /// <param name="interleavedCbCr">Interleaved CbCr, <see cref="ChromaPlaneSize"/> bytes.</param>
    /// <param name="maximumBitstreamBytes">
    /// Hard cap for this frame. The native side rounds it down to a multiple of four.
    /// </param>
    /// <param name="packetBoundary">Maximum packet payload the transport can carry.</param>
    public unsafe EncodedFrame Encode(
        ReadOnlySpan<byte> luma,
        ReadOnlySpan<byte> interleavedCbCr,
        int maximumBitstreamBytes,
        int packetBoundary)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBitstreamBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(packetBoundary);

        if (luma.Length < LumaPlaneSize)
            throw new ArgumentException($"luma must be at least {LumaPlaneSize} bytes, was {luma.Length}", nameof(luma));
        if (interleavedCbCr.Length < ChromaPlaneSize)
            throw new ArgumentException($"interleavedCbCr must be at least {ChromaPlaneSize} bytes, was {interleavedCbCr.Length}", nameof(interleavedCbCr));

        fixed (byte* lumaPtr = luma)
        fixed (byte* chromaPtr = interleavedCbCr)
        {
            var buffer = new NativeCpuBuffer
            {
                Data0 = (nint)lumaPtr,
                Data1 = (nint)chromaPtr,
                RowStride0 = (nuint)Width,
                RowStride1 = (nuint)Width,
                PlaneSize0 = (nuint)LumaPlaneSize,
                PlaneSize1 = (nuint)ChromaPlaneSize,
                Width = Width,
                Height = Height,
                Format = PyrowaveCpuBufferFormat.Nv12,
            };

            var rateControl = new NativeRateControl { MaximumBitstreamSize = (nuint)maximumBitstreamBytes };

            NativeCheck.ThrowIfFailed(
                NativeMethods.EncoderEncodeCpuSynchronous(_handle, in buffer, in rateControl),
                "pyrowave_encoder_encode_cpu_synchronous");

            return Packetize(packetBoundary, maximumBitstreamBytes);
        }
    }

    /// <summary>
    /// Encodes a device-resident NV12 canvas with no per-frame host traffic.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the measured production path: on a high-end desktop GPU it costs 0.500 ms for a
    /// 4K canvas, against ~19.5 ms for the same frame through <see cref="Encode"/>,
    /// because the CPU wrapper re-uploads every plane every frame.
    /// </para>
    /// <para>
    /// Planes are described exactly as the codec header prescribes for NV12 without a
    /// scaler: luma is one <c>R8_UNORM</c> image, and the two chroma planes are views
    /// of a single <c>R8G8_UNORM</c> image with R and G swizzles.
    /// </para>
    /// <para>
    /// <b>The returned frame's cost includes packetisation.</b> That is what a caller
    /// wants — one call, a frame ready to send — but it means this method times
    /// roughly 3 ms above the encode alone at 4K, because <see cref="Packetize"/>
    /// allocates and fills a cap-sized buffer (694 kB at 4K/500 Mbps) every frame.
    /// Timings must say which of the two they measure; <c>codec/gpu-encode-bench</c>
    /// packetises once and outside its timing.
    /// </para>
    /// </remarks>
    /// <param name="canvas">Device-resident NV12 canvas on this encoder's device.</param>
    /// <param name="maximumBitstreamBytes">Hard cap for this frame.</param>
    /// <param name="packetBoundary">Maximum packet payload the transport can carry.</param>
    public unsafe EncodedFrame EncodeGpu(
        GpuCanvas canvas,
        int maximumBitstreamBytes,
        int packetBoundary)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBitstreamBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(packetBoundary);

        if (canvas.Width != Width || canvas.Height != Height)
            throw new ArgumentException(
                $"canvas is {canvas.Width}×{canvas.Height} but this encoder was created for {Width}×{Height}", nameof(canvas));
        if (canvas.IsRgb)
            throw new ArgumentException(
                "EncodeGpu needs an NV12 canvas (GpuCanvas.Upload); for an RGB surface use EncodeGpuView.", nameof(canvas));

        var buffers = new NativeGpuBuffers
        {
            Plane0 = canvas.LumaView,
            Plane1 = canvas.ChromaView(swizzleR: true),
            Plane2 = canvas.ChromaView(swizzleR: false),
        };

        var rateControl = new NativeRateControl { MaximumBitstreamSize = (nuint)maximumBitstreamBytes };

        NativeCheck.ThrowIfFailed(
            NativeMethods.EncoderEncodeGpuSynchronous(_handle, 0, 0, in buffers, in rateControl),
            "pyrowave_encoder_encode_gpu_synchronous");

        return Packetize(packetBoundary, maximumBitstreamBytes);
    }

    /// <summary>
    /// Encodes one rectangle of an RGB canvas, with crop and colour conversion done by
    /// the codec in a single dispatch.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the call that makes foveated streaming genuinely free of capture work: four
    /// views are four <c>crop_rect</c>s on <em>one</em> resident surface, so there is no
    /// per-view image, no copy, and no CPU BT.709 pass. A captured desktop frame arrives
    /// as one RGB(A) surface; this codes any rectangle of it.
    /// </para>
    /// <para>
    /// The encoder must have been created at the rectangle's extent — the native encoder
    /// is fixed-extent, so the view's width and height define it, and the canvas supplies
    /// only the offset. For 4:2:0 the offset must be even.
    /// </para>
    /// <para>
    /// Cost includes packetisation, as with <see cref="EncodeGpu"/>.
    /// </para>
    /// </remarks>
    /// <param name="canvas">Resident RGB canvas, from <see cref="GpuCanvas.UploadRgb"/>.</param>
    /// <param name="offsetX">Left edge in canvas pixels; even for 4:2:0.</param>
    /// <param name="offsetY">Top edge in canvas pixels; even for 4:2:0.</param>
    /// <param name="sourceWidth">
    /// Width of the source rectangle to sample, in canvas pixels. Zero means the encoder's
    /// own width (a pure crop). A larger value makes the codec downscale that rectangle to
    /// the coded extent in the same dispatch, at no extra pass.
    /// </param>
    /// <param name="sourceHeight">Source rectangle height; zero means the encoder's height.</param>
    public unsafe EncodedFrame EncodeGpuView(
        GpuCanvas canvas,
        int offsetX,
        int offsetY,
        int maximumBitstreamBytes,
        int packetBoundary,
        int sourceWidth = 0,
        int sourceHeight = 0,
        GpuExternalFence? acquireFence = null,
        ulong acquireFenceValue = 0,
        bool forceLinearFiltering = false)
    {
        EncodeGpuViewNative(
            canvas, offsetX, offsetY, maximumBitstreamBytes, sourceWidth, sourceHeight,
            acquireFence, acquireFenceValue, forceLinearFiltering);
        return Packetize(packetBoundary, maximumBitstreamBytes);
    }

    /// <summary>
    /// Dispatches asynchronous GPU scaling, colour conversion and wavelet encoding for one
    /// rectangle of an RGB canvas. Pair with <see cref="FinishPacketizeInto"/> so multiple
    /// views can overlap on the GPU before any host fence wait runs.
    /// </summary>
    public void StartEncodeGpuView(
        GpuCanvas canvas,
        int offsetX,
        int offsetY,
        int maximumBitstreamBytes,
        int sourceWidth = 0,
        int sourceHeight = 0,
        GpuExternalFence? acquireFence = null,
        ulong acquireFenceValue = 0,
        bool forceLinearFiltering = false)
        => EncodeGpuViewNative(
            canvas, offsetX, offsetY, maximumBitstreamBytes, sourceWidth, sourceHeight,
            acquireFence, acquireFenceValue, forceLinearFiltering);

    /// <summary>Description of one view in a batched multi-view GPU encode submission.</summary>
    public readonly record struct GpuViewBatchItem(
        CodecEncoder Encoder,
        int OffsetX,
        int OffsetY,
        int MaximumBitstreamBytes,
        int SourceWidth = 0,
        int SourceHeight = 0,
        bool ForceLinearFiltering = false);

    /// <summary>
    /// Records and submits up to 8 scaled GPU views into a single Vulkan command buffer and fence.
    /// </summary>
    public static unsafe void StartEncodeGpuViewBatch(
        GpuCanvas canvas,
        ReadOnlySpan<GpuViewBatchItem> items,
        GpuExternalFence? acquireFence = null,
        ulong acquireFenceValue = 0)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        if (items.IsEmpty || items.Length > 8)
            throw new ArgumentOutOfRangeException(nameof(items), "Batch must contain 1..8 items.");
        if (!canvas.IsRgb)
            throw new ArgumentException("StartEncodeGpuViewBatch needs an RGB canvas.", nameof(canvas));

        var count = items.Length;
        var encHandles = stackalloc nint[8];
        var crops = stackalloc NativeRect2D[8];
        var scalingInfos = stackalloc NativeScaledEncodeInfo[8];
        var rateControls = stackalloc NativeRateControl[8];

        for (var i = 0; i < count; i++)
        {
            var item = items[i];
            ArgumentNullException.ThrowIfNull(item.Encoder);
            ObjectDisposedException.ThrowIf(item.Encoder._disposed, item.Encoder);
            encHandles[i] = item.Encoder._handle;
            BuildScaledEncodeInfo(
                item.Encoder, canvas, item.OffsetX, item.OffsetY,
                item.SourceWidth, item.SourceHeight, item.MaximumBitstreamBytes,
                item.ForceLinearFiltering, &crops[i], out scalingInfos[i], out rateControls[i]);
        }

        var fenceSem = acquireFence?.Semaphore ?? 0;
        int rc;
        if (fenceSem != 0 && acquireFenceValue != 0)
        {
            var acquireOp = new NativeGpuSyncOperation
            {
                Images = 0,
                NumImages = 0,
                Sync = new NativeSyncPoint
                {
                    Semaphore = fenceSem,
                    Value = acquireFenceValue,
                },
            };
            rc = NativeMethods.EncoderEncodeGpuScaledBatchWithAcquire(
                encHandles, in acquireOp, scalingInfos, rateControls, (nuint)count);
        }
        else
        {
            rc = NativeMethods.EncoderEncodeGpuScaledBatch(
                encHandles, 0, scalingInfos, rateControls, (nuint)count);
        }
        NativeCheck.ThrowIfFailed(rc, "pyrowave_encoder_encode_gpu_scaled_batch");
    }

    /// <summary>
    /// Waits for a prior <see cref="StartEncodeGpuView"/> or <see cref="StartEncodeGpuViewBatch"/>
    /// on this encoder, retires its GPU fence on the calling thread, and returns the packet count
    /// needed by <see cref="PacketizePreparedInto"/>. Call this sequentially for views that share
    /// a batch fence before running <see cref="PacketizePreparedInto"/> in parallel across views.
    /// </summary>
    public int WaitAndPreparePacketize(int packetBoundary)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(packetBoundary);

        NativeCheck.ThrowIfFailed(
            NativeMethods.EncoderComputeNumPackets(_handle, (nuint)packetBoundary, out var numPackets),
            "pyrowave_encoder_compute_num_packets");

        if (numPackets == 0)
            throw new PyrowaveException(PyrowaveResult.ErrorGeneric, "encoder computed zero packets for an encoded frame");

        if ((nuint)_packetScratch.Length < numPackets)
            _packetScratch = new NativePacket[(int)numPackets];

        return (int)numPackets;
    }

    /// <summary>
    /// Computes how many leading packets cover the first <paramref name="bands"/> coarse wavelet bands
    /// for the most recently encoded frame (after <see cref="WaitAndPreparePacketize"/>).
    /// Returns 0 if the encoder cannot compute a critical count.
    /// </summary>
    public int ComputeCriticalPackets(int bands, int packetBoundary)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (bands <= 0 || packetBoundary <= 0) return 0;
        var rc = NativeMethods.EncoderComputeNumCriticalPackets(
            _handle, bands, (nuint)packetBoundary, 0, out var numCritical);
        return rc == 0 ? (int)numCritical : 0;
    }

    /// <summary>
    /// Packetizes a view whose GPU fence was already waited and released via
    /// <see cref="WaitAndPreparePacketize"/> into <paramref name="destination"/>.
    /// Safe to run concurrently across distinct <see cref="CodecEncoder"/> instances once
    /// their shared batch fence has been retired.
    /// </summary>
    public unsafe int PacketizePreparedInto(
        int numPackets,
        int maximumBitstreamBytes,
        int packetBoundary,
        byte[] destination,
        int destinationOffset)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(destinationOffset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(numPackets);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBitstreamBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(packetBoundary);
        if (destination.Length - destinationOffset < maximumBitstreamBytes)
            throw new ArgumentException($"destination span needs {maximumBitstreamBytes} bytes from offset {destinationOffset}", nameof(destination));
        if (_packetScratch.Length < numPackets)
            throw new InvalidOperationException(
                $"Packet scratch holds {_packetScratch.Length} entries but {numPackets} were requested. Call WaitAndPreparePacketize first.");

        var (_, total) = PacketizePreparedCore(numPackets, packetBoundary, maximumBitstreamBytes, destination, destinationOffset);
        return total;
    }

    /// <summary>
    /// Waits for a prior <see cref="StartEncodeGpuView"/> on this encoder and packetizes
    /// its bitstream into <paramref name="destination"/> at <paramref name="destinationOffset"/>.
    /// </summary>
    public int FinishPacketizeInto(
        int maximumBitstreamBytes,
        int packetBoundary,
        byte[] destination,
        int destinationOffset)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(destinationOffset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBitstreamBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(packetBoundary);
        if (destination.Length - destinationOffset < maximumBitstreamBytes)
            throw new ArgumentException($"destination span needs {maximumBitstreamBytes} bytes from offset {destinationOffset}", nameof(destination));

        var (_, total) = PacketizeIntoScratch(packetBoundary, maximumBitstreamBytes, destination, destinationOffset);
        return total;
    }

    /// <summary>
    /// Encodes one rectangle of an RGB canvas and writes the packetized bitstream directly
    /// into <paramref name="destination"/> at <paramref name="destinationOffset"/> with zero
    /// managed heap allocations once scratch arrays are warmed.
    /// </summary>
    public unsafe int EncodeGpuViewInto(
        GpuCanvas canvas,
        int offsetX,
        int offsetY,
        int maximumBitstreamBytes,
        int packetBoundary,
        byte[] destination,
        int destinationOffset,
        int sourceWidth = 0,
        int sourceHeight = 0,
        GpuExternalFence? acquireFence = null,
        ulong acquireFenceValue = 0,
        bool forceLinearFiltering = false)
    {
        StartEncodeGpuView(
            canvas, offsetX, offsetY, maximumBitstreamBytes, sourceWidth, sourceHeight,
            acquireFence, acquireFenceValue, forceLinearFiltering);
        return FinishPacketizeInto(maximumBitstreamBytes, packetBoundary, destination, destinationOffset);
    }

    private unsafe void EncodeGpuViewNative(
        GpuCanvas canvas,
        int offsetX,
        int offsetY,
        int maximumBitstreamBytes,
        int sourceWidth,
        int sourceHeight,
        GpuExternalFence? acquireFence = null,
        ulong acquireFenceValue = 0,
        bool forceLinearFiltering = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(canvas);

        if (!canvas.IsRgb)
            throw new ArgumentException(
                "EncodeGpuView needs an RGB canvas (GpuCanvas.UploadRgb); for NV12 planes use EncodeGpu.", nameof(canvas));

        NativeRect2D crop;
        BuildScaledEncodeInfo(
            this, canvas, offsetX, offsetY, sourceWidth, sourceHeight,
            maximumBitstreamBytes, forceLinearFiltering, &crop, out var scalingInfo, out var rateControl);
        var fenceSem = acquireFence?.Semaphore ?? 0;
        int rc;
        if (fenceSem != 0 && acquireFenceValue != 0)
        {
            var acquireOp = new NativeGpuSyncOperation
            {
                Images = 0,
                NumImages = 0,
                Sync = new NativeSyncPoint
                {
                    Semaphore = fenceSem,
                    Value = acquireFenceValue,
                },
            };
            rc = NativeMethods.EncoderEncodeGpuScaledSynchronousWithAcquire(_handle, in acquireOp, 0, in scalingInfo, in rateControl);
        }
        else
        {
            rc = NativeMethods.EncoderEncodeGpuScaledSynchronous(_handle, 0, 0, in scalingInfo, in rateControl);
        }

        NativeCheck.ThrowIfFailed(rc, "pyrowave_encoder_encode_gpu_scaled_synchronous");
    }

    private static unsafe void BuildScaledEncodeInfo(
        CodecEncoder encoder,
        GpuCanvas canvas,
        int offsetX,
        int offsetY,
        int sourceWidth,
        int sourceHeight,
        int maximumBitstreamBytes,
        bool forceLinearFiltering,
        NativeRect2D* cropSlot,
        out NativeScaledEncodeInfo scalingInfo,
        out NativeRateControl rateControl)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBitstreamBytes);
        if ((offsetX & 1) != 0 || (offsetY & 1) != 0)
            throw new ArgumentException("4:2:0 requires even view offsets", nameof(offsetX));

        var sampleWidth = sourceWidth > 0 ? sourceWidth : encoder.Width;
        var sampleHeight = sourceHeight > 0 ? sourceHeight : encoder.Height;
        if ((sampleWidth & 1) != 0 || (sampleHeight & 1) != 0)
            throw new ArgumentException("4:2:0 requires an even source extent", nameof(sourceWidth));
        if (offsetX < 0 || offsetY < 0 ||
            offsetX + sampleWidth > canvas.Width || offsetY + sampleHeight > canvas.Height)
            throw new ArgumentOutOfRangeException(nameof(offsetX), "view falls outside the canvas");

        *cropSlot = new NativeRect2D
        {
            OffsetX = offsetX,
            OffsetY = offsetY,
            Width = (uint)sampleWidth,
            Height = (uint)sampleHeight,
        };
        scalingInfo = new NativeScaledEncodeInfo
        {
            View = canvas.RgbView,
            InputColorSpace = Vulkan.VK_COLOR_SPACE_SRGB_NONLINEAR,
            OutputColorSpace = Vulkan.VK_COLOR_SPACE_SRGB_NONLINEAR,
            IntermediatePlaneFormat = Vulkan.VK_FORMAT_R8_UNORM,
            YcbcrChromaMidpoint = 128.0f / 255.0f,
            // Default to Granite's 8-tap Hann-windowed sinc scaler (with staged >2x downscale
            // in codec/patches/encoder/batch-and-ring-pipeline.patch) so downscaled peripheral
            // views do not alias; callers may set forceLinearFiltering under GPU saturation.
            ForceLinearFiltering = forceLinearFiltering ? (byte)1 : (byte)0,
            // Skip Granite scaler.comp's ungated 4x4 Bayer dither on 1:1 native crops from
            // 8-bit BGRA8: resampling is identity, and ungated Bayer dither lifts pure (0,0,0)
            // black to Y=1 / Cb=Cr=129 (visible as a faint Focus-box glow on micro-OLED).
            SkipDither = (sampleWidth == encoder.Width && sampleHeight == encoder.Height) ? (byte)1 : (byte)0,
            CropRect = (nint)cropSlot,
        };
        rateControl = new NativeRateControl { MaximumBitstreamSize = (nuint)maximumBitstreamBytes };
    }

    private unsafe (int OutPackets, int TotalBytes) PacketizeIntoScratch(
        int packetBoundary,
        int maximumBitstreamBytes,
        byte[] destination,
        int destinationOffset)
    {
        var numPackets = WaitAndPreparePacketize(packetBoundary);
        return PacketizePreparedCore(numPackets, packetBoundary, maximumBitstreamBytes, destination, destinationOffset);
    }

    private unsafe (int OutPackets, int TotalBytes) PacketizePreparedCore(
        int numPackets,
        int packetBoundary,
        int maximumBitstreamBytes,
        byte[] destination,
        int destinationOffset)
    {
        var packets = _packetScratch;
        fixed (NativePacket* packetPtr = packets)
        fixed (byte* dstBase = destination)
        {
            NativeCheck.ThrowIfFailed(
                NativeMethods.EncoderPacketize(
                    _handle, packetPtr, (nuint)packetBoundary, out var outPackets,
                    dstBase + destinationOffset, (nuint)(destination.Length - destinationOffset)),
                "pyrowave_encoder_packetize");

            if ((int)outPackets > numPackets)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, "pyrowave_encoder_packetize returned more packets than reserved");

            long total = 0;
            for (var i = 0; i < (int)outPackets; i++)
                total += (int)packets[i].Size;

            if (total > maximumBitstreamBytes)
                throw new PyrowaveException(PyrowaveResult.ErrorGeneric, "encoded frame exceeded the requested bitstream cap");

            return ((int)outPackets, (int)total);
        }
    }

    private EncodedFrame Packetize(int packetBoundary, int maximumBitstreamBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(packetBoundary);
        if (_bitstreamScratch.Length < maximumBitstreamBytes)
            _bitstreamScratch = new byte[maximumBitstreamBytes];

        var (outPackets, total) = PacketizeIntoScratch(packetBoundary, maximumBitstreamBytes, _bitstreamScratch, 0);
        var result = new CodecPacket[outPackets];
        for (var i = 0; i < outPackets; i++)
            result[i] = new CodecPacket((int)_packetScratch[i].Offset, (int)_packetScratch[i].Size);

        // The codec writes packets contiguously from offset 0, so the payload is a
        // prefix of the scratch buffer. Trim it so callers never see the padding.
        var bytes = new byte[total];
        Array.Copy(_bitstreamScratch, bytes, total);
        return new EncodedFrame(bytes, result);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        NativeMethods.EncoderDestroy(_handle);
        _handle = 0;
    }
}