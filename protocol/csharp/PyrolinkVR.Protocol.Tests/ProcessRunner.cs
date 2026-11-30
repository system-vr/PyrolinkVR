using System.Diagnostics;
using System.Text;

namespace PyrolinkVR.Protocol.Tests;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// Runs the C++ conformance harness executable and captures output/exit code.
/// The exe is expected at protocol\cpp\conformance\out\conformance.exe; build
/// it with scripts\build-conformance.ps1 first.
/// </summary>
public static class ProcessRunner
{
    public static string FindConformanceExe()
    {
        // Walk up from the test run directory to the repo root, then into
        // protocol\cpp\conformance\out.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "protocol", "cpp", "conformance", "out", "conformance.exe")))
        {
            dir = dir.Parent;
        }
        if (dir == null) return string.Empty;
        return Path.Combine(dir.FullName, "protocol", "cpp", "conformance", "out", "conformance.exe");
    }

    public static ProcessResult Run(string exePath, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(30000);
        return new ProcessResult(p.ExitCode, stdout, stderr);
    }
}