using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Protocol.Tests;

/// <summary>
/// Schema conformance: C# round-trips the schema samples and each
/// language verifies the other's bytes. C++-side samples are produced by
/// protocol\cpp\conformance\out\conformance.exe (build with
/// scripts\build-conformance.ps1); tests skip with a warning if it is absent.
/// </summary>
public class ProtocolConformanceTests
{
    private static readonly string ExePath = ProcessRunner.FindConformanceExe();

    private static bool ExeAvailable => ExePath.Length > 0;

    private readonly ITestOutputHelper _output;

    public ProtocolConformanceTests(ITestOutputHelper output) => _output = output;

    // ---------- C# self round-trip ----------

    [Fact]
    public void Settings_RoundTripsInCSharp()
    {
        var data = ConformanceSamples.BuildSettingsSample();
        ConformanceSamples.VerifySettingsSample(data);
    }

    [Fact]
    public void PoseFrame_RoundTripsInCSharp()
    {
        var data = ConformanceSamples.BuildPoseFrameSample();
        ConformanceSamples.VerifyPoseFrameSample(data);
    }

    // ---------- Cross-language: C# produce -> C++ verify ----------

    [Fact]
    public void Cpp_Verifies_CSharpSettings()
    {
        if (!RequireExe()) return;
        RunVerify("settings", ConformanceSamples.BuildSettingsSample());
    }

    [Fact]
    public void Cpp_Verifies_CSharpPoseFrame()
    {
        if (!RequireExe()) return;
        RunVerify("poseframe", ConformanceSamples.BuildPoseFrameSample());
    }

    // ---------- Cross-language: C++ produce -> C# verify ----------

    [Fact]
    public void CSharp_Verifies_CppSettings()
    {
        if (!RequireExe()) return;
        var path = Produce("settings");
        ConformanceSamples.VerifySettingsSample(File.ReadAllBytes(path));
    }

    [Fact]
    public void CSharp_Verifies_CppPoseFrame()
    {
        if (!RequireExe()) return;
        var path = Produce("poseframe");
        ConformanceSamples.VerifyPoseFrameSample(File.ReadAllBytes(path));
    }

    [Fact]
    public void ControlMessages_RoundTripCrossLanguage()
    {
        var haptic = ConformanceSamples.BuildControlHapticSample();
        ConformanceSamples.VerifyControlHapticSample(haptic);
        var device = ConformanceSamples.BuildControlDeviceSample();
        ConformanceSamples.VerifyControlDeviceSample(device);
        if (!RequireExe()) return;
        RunVerify("haptic", haptic);
        RunVerify("device", device);
        ConformanceSamples.VerifyControlHapticSample(File.ReadAllBytes(Produce("haptic")));
        ConformanceSamples.VerifyControlDeviceSample(File.ReadAllBytes(Produce("device")));
    }

    // ---------- helpers ----------

    /// <returns>true if the C++ harness is available; logs a skip note otherwise</returns>
    private bool RequireExe()
    {
        if (ExeAvailable) return true;
        _output.WriteLine("SKIP: conformance.exe not found; build it with scripts\\build-conformance.ps1");
        return false;
    }

    /// <summary>C#-produced buffer written to disk and verified by the C++ harness.</summary>
    private void RunVerify(string kind, byte[] data)
    {
        var path = TempPath($"cs-{kind}.bin");
        File.WriteAllBytes(path, data);
        try
        {
            var result = ProcessRunner.Run(ExePath, $"verify-{kind} \"{path}\"");
            Assert.Equal(0, result.ExitCode);
            Assert.DoesNotContain("FAIL", result.StdOut);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Asks the C++ harness to produce a sample buffer; returns the file path.</summary>
    private string Produce(string kind)
    {
        var path = TempPath($"cpp-{kind}.bin");
        var result = ProcessRunner.Run(ExePath, $"produce-{kind} \"{path}\"");
        Assert.Equal(0, result.ExitCode);
        return path;
    }

    private static string TempPath(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "pyrolinkvr-conformance");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }
}