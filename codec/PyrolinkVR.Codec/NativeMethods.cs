using System.Runtime.InteropServices;

namespace PyrolinkVR.Codec;

/// <summary>
/// P/Invoke surface for the vendored codec's C ABI (<c>codec/vendor/pyrowave.h</c>).
/// </summary>
/// <remarks>
/// The library name is the DLL stem without the platform suffix, so .NET's probing
/// finds <c>libpyrowave-shared-0.dll</c> next to a host executable. Building the
/// codec is <c>scripts\build-codec.ps1</c>.
///
/// Both the CPU staging path and the GPU-resident, scaled, and batched multi-view encode
/// paths are bound here.
///
/// Every entry point returns <see cref="PyrowaveResult"/> as a bare <c>int</c>;
/// negative values are errors.
/// </remarks>
internal static unsafe partial class NativeMethods
{
    internal const string LibraryName = "libpyrowave-shared-0";

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_create_default_device")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int CreateDefaultDevice(out nint device);

    /// <summary>
    /// Creates a codec device with a caller-specified compute-queue priority.
    /// </summary>
    /// <remarks>
    /// The GPU path needs this rather than <c>create_default_device</c>: it is the only
    /// entry point that lets us ask for a compute queue we can also submit our own
    /// upload work to, and the harness proved a hand-rolled Vulkan device makes
    /// <c>pyrowave_encoder_create</c> fail even on the CPU path. The codec must build
    /// the device; we only borrow its handles.
    /// </remarks>
    [LibraryImport(LibraryName, EntryPoint = "pyrowave_create_device_by_compat2")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int CreateDeviceByCompat2(
        uint vendorId, uint deviceId, nint deviceUuid, nint driverUuid, nint deviceLuid, int globalPriority, out nint device);

    /// <summary>
    /// Retrieves the VkInstance/VkPhysicalDevice/VkDevice the codec created, so we can
    /// allocate images on the same device it encodes with.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = "pyrowave_device_get_vk_device_handles")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void DeviceGetVkDeviceHandles(nint device, out nint vkInstance, out nint vkPhysicalDevice, out nint vkDevice);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_device_set_queue_type")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int DeviceSetQueueType(nint device, uint queueFlags);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_device_get_global_priority")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int DeviceGetGlobalPriority(nint device);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_device_supports_logquant_compact1")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool DeviceSupportsLogQuantCompact1(nint device);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_device_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void DeviceDestroy(nint device);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_create")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int EncoderCreate(in NativeEncoderCreateInfo info, out nint encoder);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void EncoderDestroy(nint encoder);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_set_spatial_roi")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void EncoderSetSpatialRoi(nint encoder, in NativeSpatialRoi roi);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_warmup")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int EncoderWarmup(nint encoder);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_set_efficiency_tuning")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void EncoderSetEfficiencyTuning(nint encoder, in NativeEfficiencyTuning tuning);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_set_ycocg")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void EncoderSetYCoCg(nint encoder, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_set_logquant_compact1")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void EncoderSetLogQuantCompact1(nint encoder, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_set_conditional_replenishment")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void EncoderSetConditionalReplenishment(nint encoder, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_encode_cpu_synchronous")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int EncoderEncodeCpuSynchronous(nint encoder, in NativeCpuBuffer buffers, in NativeRateControl rateControl);

    /// <summary>
    /// GPU-resident encode: the measured, production path. Unlike the CPU wrapper this
    /// does not copy any plane across PCIe, so its cost is the encode kernel alone
    /// (0.500 ms for 4K on a high-end desktop GPU versus 19.46 ms through the wrapper).
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_encode_gpu_synchronous")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int EncoderEncodeGpuSynchronous(nint encoder, nint acquire, nint release, in NativeGpuBuffers buffers, in NativeRateControl rateControl);

    /// <summary>
    /// GPU encode of a sub-rectangle of a larger image, with scaling and colour
    /// conversion. This is what makes foveated streaming free: a view is a <c>crop_rect</c>
    /// on the canvas image rather than a copy, so four views cost four encodes and no
    /// memory movement.
    /// </summary>
    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_encode_gpu_scaled_synchronous")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int EncoderEncodeGpuScaledSynchronous(nint encoder, nint acquire, nint release, in NativeScaledEncodeInfo scalingInfo, in NativeRateControl rateControl);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_encode_gpu_scaled_synchronous")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int EncoderEncodeGpuScaledSynchronousWithAcquire(
        nint encoder, in NativeGpuSyncOperation acquire, nint release, in NativeScaledEncodeInfo scalingInfo, in NativeRateControl rateControl);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_encode_gpu_scaled_batch")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int EncoderEncodeGpuScaledBatch(
        nint* encoders, nint acquire, NativeScaledEncodeInfo* scalingInfos, NativeRateControl* rateControls, nuint count);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_encode_gpu_scaled_batch")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int EncoderEncodeGpuScaledBatchWithAcquire(
        nint* encoders, in NativeGpuSyncOperation acquire, NativeScaledEncodeInfo* scalingInfos, NativeRateControl* rateControls, nuint count);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_compute_num_packets")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int EncoderComputeNumPackets(nint encoder, nuint packetBoundary, out nuint numPackets);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_compute_num_critical_packets")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int EncoderComputeNumCriticalPackets(
        nint encoder, int bands, nuint packetBoundary, nuint paddingSize, out nuint numPackets);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_encoder_packetize")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int EncoderPacketize(
        nint encoder, NativePacket* packets, nuint packetBoundary, out nuint outPackets, byte* bitstream, nuint size);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_decoder_create")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int DecoderCreate(in NativeDecoderCreateInfo info, out nint decoder);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_decoder_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void DecoderDestroy(nint decoder);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_decoder_push_packet")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int DecoderPushPacket(nint decoder, byte* data, nuint size);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_decoder_decode_is_ready")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial byte DecoderDecodeIsReady(nint decoder, byte allowPartialFrame);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_decoder_decode_cpu_buffer_synchronous")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int DecoderDecodeCpuBufferSynchronous(nint decoder, in NativeCpuBuffer buffers);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_decoder_set_wavelet_profile")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial int DecoderSetWaveletProfile(nint decoder, int mode);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_decoder_set_logquant_compact1")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void DecoderSetLogQuantCompact1(nint decoder, [MarshalAs(UnmanagedType.I1)] bool enable);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_decoder_set_opaque_core_uv")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void DecoderSetOpaqueCoreUv(nint decoder, float minX, float minY, float maxX, float maxY);

    [UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    internal delegate void MessageCallback(nint userdata, nint message);

    [LibraryImport(LibraryName, EntryPoint = "pyrowave_device_report_performance_stats")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    internal static partial void DeviceReportPerformanceStats(nint device, nint cb, nint userdata, byte reset);
}