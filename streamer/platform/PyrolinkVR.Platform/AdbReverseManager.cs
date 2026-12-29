using System.Diagnostics;

namespace PyrolinkVR.Platform;

/// <summary>
/// Watches for Android headsets attached over USB (via ADB) and automatically maintains
/// an <c>adb -s &lt;serial&gt; reverse tcp:&lt;port&gt; tcp:&lt;port&gt;</c> tunnel so the headset
/// can stream directly over USB 3 without Wi-Fi or a USB-Ethernet dongle.
/// </summary>
public sealed class AdbReverseManager : IDisposable
{
    public const int ControlPortOffset = 1;

    private readonly int _port;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<string> _tunneledSerials = new(StringComparer.Ordinal);
    private readonly object _serialLock = new();
    private readonly Task _loopTask;
    private readonly string? _adbPath;
    private bool _disposed;

    public bool IsAdbAvailable => _adbPath is not null;

    public AdbReverseManager(int port = 40221, Action<string>? log = null)
    {
        _port = port;
        _log = log;
        _adbPath = ResolveAdbPath();
        if (_adbPath is null)
        {
            _log?.Invoke("  usb         adb not found (install Android platform-tools or place adb in tools/ for direct USB streaming)");
            _loopTask = Task.CompletedTask;
        }
        else
        {
            _loopTask = Task.Run(WatchLoopAsync);
        }
    }

    /// <summary>
    /// Resolves the best available <c>adb</c> executable (bundled <c>tools/adb</c>, PATH, or Android SDK).
    /// </summary>
    public static string? FindAdbPath() => ResolveAdbPath();

    private static string? ResolveAdbPath()
    {
        string exe = OperatingSystem.IsWindows() ? "adb.exe" : "adb";

        string bundled = Path.Combine(AppContext.BaseDirectory, "tools", exe);
        if (File.Exists(bundled)) return bundled;

        if (TryProbeAdb(exe)) return exe;

        // Check standard Android SDK platform-tools locations if adb is not on PATH.
        if (OperatingSystem.IsWindows())
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string sdkAdb = Path.Combine(localAppData, "Android", "Sdk", "platform-tools", exe);
            if (File.Exists(sdkAdb)) return sdkAdb;
        }
        else
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string sdkAdb = Path.Combine(home, "Android", "Sdk", "platform-tools", exe);
            if (File.Exists(sdkAdb)) return sdkAdb;
        }

        return null;
    }

    private static bool TryProbeAdb(string candidate)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(candidate, "version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            return p is not null && p.WaitForExit(1500) && p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private async Task WatchLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var current = await ListConnectedSerialsAsync(_cts.Token);

                List<string> toTunnel = [];
                lock (_serialLock)
                {
                    _tunneledSerials.IntersectWith(current);
                    foreach (string serial in current)
                    {
                        if (!_tunneledSerials.Contains(serial))
                            toTunnel.Add(serial);
                    }
                }

                foreach (string serial in toTunnel)
                {
                    bool videoOk = await RunAdbAsync($"-s {serial} reverse tcp:{_port} tcp:{_port}", _cts.Token);
                    int ctrlPort = _port + ControlPortOffset;
                    bool ctrlOk = await RunAdbAsync($"-s {serial} reverse tcp:{ctrlPort} tcp:{ctrlPort}", _cts.Token);
                    if (videoOk)
                    {
                        lock (_serialLock) _tunneledSerials.Add(serial);
                        _log?.Invoke(ctrlOk
                            ? $"  usb         adb reverse tcp:{_port} + control tcp:{ctrlPort} active for device {serial}"
                            : $"  usb         adb reverse tcp:{_port} active for device {serial}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"  usb         adb watcher error: {ex.Message}");
            }

            try { await Task.Delay(3000, _cts.Token); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<HashSet<string>> ListConnectedSerialsAsync(CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (_adbPath is null) return result;

        var (ok, stdout) = await RunAdbWithOutputAsync("devices", ct);
        if (!ok || string.IsNullOrEmpty(stdout)) return result;

        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                continue;
            var parts = line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && string.Equals(parts[1], "device", StringComparison.Ordinal))
            {
                result.Add(parts[0]);
            }
        }
        return result;
    }

    private async Task<bool> RunAdbAsync(string arguments, CancellationToken ct)
    {
        var (ok, _) = await RunAdbWithOutputAsync(arguments, ct);
        return ok;
    }

    private async Task<(bool Ok, string Stdout)> RunAdbWithOutputAsync(string arguments, CancellationToken ct)
    {
        if (_adbPath is null) return (false, string.Empty);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(2000);

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo(_adbPath, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            };
            if (!proc.Start()) return (false, string.Empty);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            string stdout = await stdoutTask;
            _ = await stderrTask;
            return (proc.ExitCode == 0, stdout);
        }
        catch (OperationCanceledException)
        {
            return (false, string.Empty);
        }
        catch
        {
            return (false, string.Empty);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _loopTask.Wait(1000); } catch { }

        if (_adbPath is not null)
        {
            List<string> active;
            lock (_serialLock)
            {
                active = [.. _tunneledSerials];
                _tunneledSerials.Clear();
            }
            foreach (string serial in active)
            {
                try
                {
                    using var p = Process.Start(new ProcessStartInfo(_adbPath, $"-s {serial} reverse --remove tcp:{_port}")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    });
                    p?.WaitForExit(800);
                    int ctrlPort = _port + ControlPortOffset;
                    using var p2 = Process.Start(new ProcessStartInfo(_adbPath, $"-s {serial} reverse --remove tcp:{ctrlPort}")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    });
                    p2?.WaitForExit(800);
                }
                catch { }
            }
        }

        _cts.Dispose();
    }
}
