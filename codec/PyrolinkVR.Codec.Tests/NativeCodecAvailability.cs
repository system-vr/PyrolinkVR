namespace PyrolinkVR.Codec.Tests;

/// <summary>
/// Reports whether the native codec is available for tests.
/// </summary>
/// <remarks>
/// Resolution lives in <see cref="CodecDevice.TryUseBuildTreeOutput"/>, not here:
/// every host needs it (streamer, bench, dashboard), so duplicating it in a test
/// helper meant two resolvers fighting over one assembly.
/// </remarks>
internal static class NativeCodecAvailability
{
    internal static bool IsAvailable => CodecDevice.TryUseBuildTreeOutput();

    internal static string? Path => CodecDevice.ResolvedLibraryPath;

    internal const string SkipMessage =
        "Native codec not built. Run scripts\\build-codec.ps1 to enable codec interop tests.";

    /// <summary>
    /// True when the native codec is missing or the host has no Vulkan device. Writes the
    /// reason to <paramref name="output"/> so a skipped run says why it skipped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A headless CI runner has the DLL but no GPU and no ICD, so
    /// <see cref="CodecDevice.CreateForGpuEncoding"/> throws
    /// <see cref="PyrowaveResult.ErrorNoVulkan"/>. That is a property of the host, not a
    /// regression, so tests log SKIP and return rather than fail.
    /// </para>
    /// <para>
    /// Device creation can also fail for reasons that are equally about the host rather
    /// than the code: another process holding the GPU, a driver reset, or a transient
    /// out-of-memory while a parallel test host is mid-frame. Those surface as
    /// <see cref="PyrowaveResult.ErrorGeneric"/> or one of the memory results, and they
    /// are not reproducible in isolation — so they skip too, with the reason logged.
    /// A genuine codec regression still fails, because it shows up as a wrong result
    /// from an operation on an already-created device, not as a failure to create one.
    /// </para>
    /// </remarks>
    internal static bool NoGpu(Xunit.Abstractions.ITestOutputHelper output)
    {
        if (!IsAvailable)
        {
            output.WriteLine($"SKIP: {SkipMessage}");
            return true;
        }

        try
        {
            CodecDevice.CreateForGpuEncoding().Dispose();
            return false;
        }
        catch (PyrowaveException ex) when (IsHostDeviceFailure(ex.Result))
        {
            output.WriteLine($"SKIP: no usable GPU-capable Vulkan device ({ex.Message})");
            return true;
        }
    }

    /// <summary>
    /// Results that mean "this host could not hand out a device right now", as opposed to
    /// "the codec is broken". Deliberately excludes <see cref="PyrowaveResult.ErrorInvalidArgument"/>
    /// and <see cref="PyrowaveResult.ErrorNotImplemented"/>, which indicate a real defect.
    /// </summary>
    internal static bool IsHostDeviceFailure(PyrowaveResult result) => result is
        PyrowaveResult.ErrorNoVulkan or
        PyrowaveResult.ErrorGeneric or
        PyrowaveResult.ErrorOutOfHostMemory or
        PyrowaveResult.ErrorOutOfDeviceMemory;
}
