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

    private static void TryKillProcess(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static bool RunAdbSyncDiscardOutput(string executable, string arguments, int timeoutMs)
    {
        Process? p = null;
        try
        {
            p = new Process
            {
                StartInfo = new ProcessStartInfo(executable, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            };
            p.OutputDataReceived += static (_, _) => { };
            p.ErrorDataReceived += static (_, _) => { };
            if (!p.Start()) return false;
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(timeoutMs))
            {
                TryKillProcess(p);
                return false;
            }
            return p.ExitCode == 0;
        }
        catch
        {
            TryKillProcess(p);
            return false;
        }
        finally
        {
            p?.Dispose();
        }
    }

    private static bool TryProbeAdb(string candidate) =>
        RunAdbSyncDiscardOutput(candidate, "version", 1500);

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

    /// <summary>
    /// Returns true only for physically USB-attached ADB device serials, skipping wireless ADB
    /// endpoints (<c>IP:port</c>, mDNS <c>_adb-tls-connect</c>/<c>_adb-tls-pairing</c>, <c>.local</c>)
    /// and Android emulators so Direct USB tunneling never opens over Wi-Fi.
    /// </summary>
    internal static bool IsUsbTransportSerial(string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial))
            return false;

        var s = serial.Trim();
        // IP:port (IPv4/IPv6/hostname TCP ADB) or mDNS wireless debugging service endpoints.
        if (s.Contains(':', StringComparison.Ordinal))
            return false;
        if (s.Contains("_adb-tls-connect", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("_adb-tls-pairing", StringComparison.OrdinalIgnoreCase) ||
            s.EndsWith("._tcp", StringComparison.OrdinalIgnoreCase) ||
            s.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return false;
        if (s.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    internal static HashSet<string> ParseUsbDeviceSerials(string? stdout)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(stdout)) return result;

        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 ||
                line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith('*'))
                continue;
            var parts = line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 &&
                string.Equals(parts[1], "device", StringComparison.Ordinal) &&
                IsUsbTransportSerial(parts[0]))
            {
                result.Add(parts[0]);
            }
        }
        return result;
    }

    private async Task<HashSet<string>> ListConnectedSerialsAsync(CancellationToken ct)
    {
        if (_adbPath is null) return new HashSet<string>(StringComparer.Ordinal);

        var (ok, stdout) = await RunAdbWithOutputAsync("devices", ct);
        if (!ok || string.IsNullOrEmpty(stdout)) return new HashSet<string>(StringComparer.Ordinal);

        return ParseUsbDeviceSerials(stdout);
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

        Process? proc = null;
        try
        {
            proc = new Process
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
            TryKillProcess(proc);
            return (false, string.Empty);
        }
        catch
        {
            TryKillProcess(proc);
            return (false, string.Empty);
        }
        finally
        {
            proc?.Dispose();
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
                RunAdbSyncDiscardOutput(_adbPath, $"-s {serial} reverse --remove tcp:{_port}", 800);
                int ctrlPort = _port + ControlPortOffset;
                RunAdbSyncDiscardOutput(_adbPath, $"-s {serial} reverse --remove tcp:{ctrlPort}", 800);
            }
        }

        _cts.Dispose();
    }
}
