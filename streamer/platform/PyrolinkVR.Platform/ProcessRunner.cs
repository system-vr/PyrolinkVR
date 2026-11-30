using System.Diagnostics;

namespace PyrolinkVR.Platform;

/// <summary>
/// Runs short-lived helper processes and captures their output.
/// </summary>
/// <remarks>
/// <para>
/// The Linux audio and capture backends drive PipeWire through its command-line tools rather
/// than P/Invoking <c>libpipewire-0.3</c>. The library's API is callback- and
/// <c>pw_thread_loop</c>-based, which means a native shim or a large, fragile interop surface;
/// the tools are stable, present wherever PipeWire is, and their raw modes are exactly the
/// PCM16 the wire format already uses.
/// </para>
/// <para>
/// Every method is bounded by a timeout and returns null on failure. A missing tool is a
/// normal condition on a machine without PipeWire, not an exception the caller must catch.
/// </para>
/// </remarks>
internal static class ProcessRunner
{
    /// <summary>
    /// Locates an executable on <c>PATH</c>, returning its full path or null.
    /// </summary>
    /// <remarks>
    /// Checked explicitly rather than relying on the child process failing, because a missing
    /// binary surfaces as a <see cref="System.ComponentModel.Win32Exception"/> from
    /// <see cref="Process.Start()"/> with a message that names the API rather than the tool.
    /// </remarks>
    public static string? FindExecutable(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;

        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate;
            try
            {
                candidate = Path.Combine(dir, name);
            }
            catch (ArgumentException)
            {
                continue; // a malformed PATH entry is not this method's problem
            }

            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// Runs <paramref name="fileName"/> to completion and returns its standard output, or null
    /// when the tool is missing, exits non-zero, or exceeds <paramref name="timeoutMs"/>.
    /// </summary>
    public static string? Run(string fileName, IEnumerable<string> arguments, int timeoutMs = 3000)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null) return null;

            // Read both streams before waiting: a tool that fills the stderr pipe while we
            // block on stdout would deadlock.
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }

            // Drain the async reads so the pipes close even when we discard the text.
            _ = stderr.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
            return process.ExitCode == 0 ? stdout.GetAwaiter().GetResult() : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
