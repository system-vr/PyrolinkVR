using PyrolinkVR.Codec;
using Xunit.Abstractions;

namespace PyrolinkVR.Encode.Tests;

/// <summary>
/// Guards native-codec tests that create a Vulkan device.
/// </summary>
/// <remarks>
/// The codec DLL can be present without a usable Vulkan device: a headless CI runner has
/// no GPU and no ICD, so <see cref="CodecDevice.CreateForGpuEncoding"/> throws
/// <see cref="PyrowaveResult.ErrorNoVulkan"/>. That is a property of the host, not a
/// regression, so tests log SKIP and return rather than fail — the same convention the
/// codec's own tests already use.
/// </remarks>
internal static class NativeCodecSkip
{
    /// <summary>
    /// True when the native codec is missing or the host has no Vulkan device. Writes the
    /// reason to <paramref name="output"/> so a skipped run says why it skipped.
    /// </summary>
    internal static bool NoGpu(ITestOutputHelper output)
    {
        if (!CodecDevice.TryUseBuildTreeOutput())
        {
            output.WriteLine("SKIP: native codec not built (scripts\\build-codec.ps1)");
            return true;
        }

        try
        {
            CodecDevice.CreateForGpuEncoding().Dispose();
            return false;
        }
        catch (PyrowaveException ex) when (ex.Result == PyrowaveResult.ErrorNoVulkan)
        {
            output.WriteLine($"SKIP: no GPU-capable Vulkan device ({ex.Message})");
            return true;
        }
    }

    /// <summary>
    /// True when the native codec is missing or no default device can be created. Use this
    /// for tests that only need the CPU path: a software Vulkan driver can serve
    /// <see cref="CodecDevice.CreateDefault"/> while refusing GPU encoding.
    /// </summary>
    internal static bool NoDevice(ITestOutputHelper output)
    {
        if (!CodecDevice.TryUseBuildTreeOutput())
        {
            output.WriteLine("SKIP: native codec not built (scripts\\build-codec.ps1)");
            return true;
        }

        try
        {
            CodecDevice.CreateDefault().Dispose();
            return false;
        }
        catch (PyrowaveException ex) when (ex.Result == PyrowaveResult.ErrorNoVulkan)
        {
            output.WriteLine($"SKIP: no Vulkan device ({ex.Message})");
            return true;
        }
    }
}