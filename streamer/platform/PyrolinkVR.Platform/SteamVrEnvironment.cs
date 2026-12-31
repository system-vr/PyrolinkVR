using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace PyrolinkVR.Platform;

/// <summary>
/// Runtime inspection of registered OpenVR external drivers in <c>openvrpaths.vrpath</c>.
/// </summary>
public readonly record struct OpenVrDriverState(
    bool TargetRegistered,
    IReadOnlyList<string> StalePyrolinkPaths);

/// <summary>
/// Result of verifying or repairing PyrolinkVR's SteamVR driver registration at runtime.
/// </summary>
public readonly record struct SteamVrDriverRegistrationResult(
    bool IsRegistered,
    bool NewlyRegistered,
    string? Note);

/// <summary>
/// Read-only diagnostic descriptor for an enabled Windows OpenXR implicit API layer.
/// </summary>
public readonly record struct OpenXrApiLayerInfo(
    string ManifestPath,
    string Scope,
    bool IsKnownConflict);

/// <summary>
/// Read-only classification of Windows' active OpenXR runtime (<c>ActiveRuntime</c>).
/// </summary>
public readonly record struct OpenXrRuntimeStatus(
    string? ActiveRuntimePath,
    bool IsSteamVr,
    string FriendlyName);

/// <summary>
/// Discovers the bundled SteamVR driver, registers it with OpenVR (<c>vrpathreg</c>) when
/// needed, launches SteamVR across native/Flatpak Linux and Windows setups, and extracts
/// actionable diagnostics from SteamVR logs when startup fails.
/// </summary>
public static class SteamVrEnvironment
{
    private const string SteamVrAppId = "250820";
    private const string OpenXrRootKeyPath = @"SOFTWARE\Khronos\OpenXR\1";
    private const string OpenXrImplicitLayersKeyPath = @"SOFTWARE\Khronos\OpenXR\1\ApiLayers\Implicit";

    /// <summary>
    /// Classifies an OpenXR ActiveRuntime JSON path (e.g. steamxr_win64.json vs oculus_openxr_64.json / vdxr).
    /// </summary>
    public static OpenXrRuntimeStatus ClassifyOpenXrRuntime(string? activeRuntimePath)
    {
        if (string.IsNullOrWhiteSpace(activeRuntimePath))
            return new OpenXrRuntimeStatus(null, IsSteamVr: false, FriendlyName: "None / Unset");

        string normalized = activeRuntimePath.Trim();
        if (normalized.Contains("steamxr", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("SteamVR", StringComparison.OrdinalIgnoreCase))
        {
            return new OpenXrRuntimeStatus(normalized, IsSteamVr: true, FriendlyName: "SteamVR");
        }

        if (normalized.Contains("oculus", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("meta", StringComparison.OrdinalIgnoreCase))
        {
            return new OpenXrRuntimeStatus(normalized, IsSteamVr: false, FriendlyName: "Meta / Oculus Link");
        }

        if (normalized.Contains("vdxr", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("VirtualDesktop", StringComparison.OrdinalIgnoreCase))
        {
            return new OpenXrRuntimeStatus(normalized, IsSteamVr: false, FriendlyName: "Virtual Desktop (VDXR)");
        }

        if (normalized.Contains("MixedReality", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("WindowsMixedReality", StringComparison.OrdinalIgnoreCase))
        {
            return new OpenXrRuntimeStatus(normalized, IsSteamVr: false, FriendlyName: "Windows Mixed Reality");
        }

        return new OpenXrRuntimeStatus(normalized, IsSteamVr: false, FriendlyName: Path.GetFileName(normalized));
    }

    /// <summary>
    /// Reads Windows HKLM\SOFTWARE\Khronos\OpenXR\1\ActiveRuntime (read-only).
    /// Returns null on non-Windows platforms.
    /// </summary>
    public static OpenXrRuntimeStatus? ReadWindowsOpenXrActiveRuntime()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(OpenXrRootKeyPath, writable: false);
            string? value = key?.GetValue("ActiveRuntime") as string;
            return ClassifyOpenXrRuntime(value);
        }
        catch
        {
            return new OpenXrRuntimeStatus(null, IsSteamVr: false, FriendlyName: "Unknown (registry read failed)");
        }
    }

    /// <summary>
    /// Read-only enumeration of enabled Windows OpenXR implicit API layers from HKLM and HKCU.
    /// Never mutates the registry or disables user layers.
    /// </summary>
    public static IReadOnlyList<OpenXrApiLayerInfo> EnumerateEnabledOpenXrApiLayers()
    {
        if (!OperatingSystem.IsWindows())
            return Array.Empty<OpenXrApiLayerInfo>();

        var results = new List<OpenXrApiLayerInfo>();
        ReadOpenXrLayerKey(Registry.LocalMachine, "HKLM", results);
        ReadOpenXrLayerKey(Registry.CurrentUser, "HKCU", results);
        return results;
    }

    [SupportedOSPlatform("windows")]
    private static void ReadOpenXrLayerKey(
        RegistryKey root,
        string scope,
        List<OpenXrApiLayerInfo> output)
    {
        try
        {
            using var key = root.OpenSubKey(OpenXrImplicitLayersKeyPath, writable: false);
            if (key is null) return;

            foreach (var valueName in key.GetValueNames())
            {
                if (string.IsNullOrWhiteSpace(valueName)) continue;
                // Per the OpenXR Loader specification: DWORD 0 = enabled, non-zero = disabled.
                var val = key.GetValue(valueName);
                if (val is int dword && dword != 0) continue;

                output.Add(new OpenXrApiLayerInfo(
                    valueName,
                    scope,
                    IsKnownConflictingOpenXrLayer(valueName)));
            }
        }
        catch
        {
            // Diagnostic only — never fail session startup on registry read errors.
        }
    }

    internal static bool IsKnownConflictingOpenXrLayer(string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath))
            return false;

        return manifestPath.Contains("OpenXR-Toolkit", StringComparison.OrdinalIgnoreCase)
            || manifestPath.Contains("XR_APILAYER_NOVENDOR_toolkit", StringComparison.OrdinalIgnoreCase)
            || manifestPath.Contains("QuadViews", StringComparison.OrdinalIgnoreCase)
            || manifestPath.Contains("Quad-Views", StringComparison.OrdinalIgnoreCase)
            || manifestPath.Contains("quad_views", StringComparison.OrdinalIgnoreCase)
            || manifestPath.Contains("eye_trackers", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Locates the bundled PyrolinkVR SteamVR driver package directory, or null if absent.
    /// </summary>
    public static string? FindBundledDriverDirectory()
    {
        var baseDir = AppContext.BaseDirectory;
        var binaryRel = OperatingSystem.IsLinux()
            ? Path.Combine("bin", "linux64", "driver_pyrolinkvr.so")
            : Path.Combine("bin", "win64", "driver_pyrolinkvr.dll");

        var candidates = new List<string>
        {
            Path.Combine(baseDir, "driver", "pyrolinkvr"),
            Path.Combine(baseDir, "vrdriver", "pyrolinkvr"),
        };

        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
            candidates.Add(Path.Combine(dir.FullName, "streamer", "vrbridge", "pkg", "pyrolinkvr"));

        foreach (var cand in candidates)
        {
            var manifest = Path.Combine(cand, "driver.vrdrivermanifest");
            var bin = Path.Combine(cand, binaryRel);
            if (File.Exists(manifest) && File.Exists(bin))
                return Path.GetFullPath(cand);
        }

        return null;
    }

    /// <summary>
    /// Candidate OpenVR configuration directories (host <c>XDG_CONFIG_HOME</c> plus Flatpak
    /// Steam sandboxes on Linux, or <c>%LOCALAPPDATA%\openvr</c> on Windows).
    /// </summary>
    public static IReadOnlyList<string> GetOpenVrConfigDirectories()
    {
        var dirs = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local))
                dirs.Add(Path.Combine(local, "openvr"));
            return dirs;
        }

        var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(xdgConfig))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
                xdgConfig = Path.Combine(home, ".config");
        }
        if (!string.IsNullOrWhiteSpace(xdgConfig))
            dirs.Add(Path.Combine(xdgConfig, "openvr"));

        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userHome))
        {
            var flatpakRoot = Path.Combine(userHome, ".var", "app", "com.valvesoftware.Steam");
            if (Directory.Exists(flatpakRoot))
            {
                dirs.Add(Path.Combine(flatpakRoot, "config", "openvr"));
                dirs.Add(Path.Combine(flatpakRoot, ".config", "openvr"));
            }
        }

        return dirs
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Discovers existing SteamVR runtime directories from <c>openvrpaths.vrpath</c> and
    /// Steam library folders (<c>libraryfolders.vdf</c>).
    /// </summary>
    public static IReadOnlyList<string> FindSteamVrRuntimeDirs()
    {
        var roots = new List<string>();
        foreach (var cfgDir in GetOpenVrConfigDirectories())
        {
            var vrpath = Path.Combine(cfgDir, "openvrpaths.vrpath");
            if (!File.Exists(vrpath)) continue;
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(vrpath));
                if (doc?["runtime"] is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        var val = item?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(val))
                            roots.Add(val);
                    }
                }
            }
            catch
            {
            }
        }

        foreach (var lib in SteamLocator.FindLibraryRoots())
            roots.Add(Path.Combine(lib, "steamapps", "common", "SteamVR"));

        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return roots
            .Where(Directory.Exists)
            .Select(Path.GetFullPath)
            .Distinct(cmp)
            .ToList();
    }

    /// <summary>Locates SteamVR's <c>vrpathreg</c> tool, or null if SteamVR is not installed.</summary>
    public static string? FindVrPathReg()
    {
        foreach (var root in FindSteamVrRuntimeDirs())
        {
            if (OperatingSystem.IsWindows())
            {
                foreach (var arch in new[] { "win64", "win32" })
                {
                    var cand = Path.Combine(root, "bin", arch, "vrpathreg.exe");
                    if (File.Exists(cand)) return cand;
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                foreach (var cand in new[]
                {
                    Path.Combine(root, "bin", "linux64", "vrpathreg.sh"),
                    Path.Combine(root, "bin", "linux64", "vrpathreg"),
                    Path.Combine(root, "bin", "vrpathreg.sh"),
                })
                {
                    if (File.Exists(cand)) return cand;
                }
            }
        }
        return null;
    }

    /// <summary>Locates SteamVR's <c>vrstartup</c> script/executable, or null if absent.</summary>
    public static string? FindVrStartup()
    {
        foreach (var root in FindSteamVrRuntimeDirs())
        {
            if (OperatingSystem.IsWindows())
            {
                var cand = Path.Combine(root, "bin", "win64", "vrstartup.exe");
                if (File.Exists(cand)) return cand;
            }
            else if (OperatingSystem.IsLinux())
            {
                foreach (var cand in new[]
                {
                    Path.Combine(root, "bin", "vrstartup.sh"),
                    Path.Combine(root, "bin", "linux64", "vrstartup"),
                })
                {
                    if (File.Exists(cand)) return cand;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Inspects the JSON contents of <c>openvrpaths.vrpath</c> to determine whether
    /// <paramref name="expectedDriverDir"/> is registered and whether older PyrolinkVR driver
    /// directories are still listed.
    /// </summary>
    public static OpenVrDriverState InspectOpenVrExternalDrivers(string vrpathJson, string expectedDriverDir)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var expected = NormalizeDirPath(expectedDriverDir);
        var registered = false;
        var stale = new List<string>();

        if (string.IsNullOrWhiteSpace(vrpathJson))
            return new OpenVrDriverState(false, stale);

        try
        {
            var root = JsonNode.Parse(vrpathJson);
            if (root?["external_drivers"] is not JsonArray drivers)
                return new OpenVrDriverState(false, stale);

            foreach (var item in drivers)
            {
                var raw = item?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var normalized = NormalizeDirPath(raw);
                if (string.Equals(normalized, expected, cmp))
                {
                    registered = true;
                }
                else if (raw.Contains("pyrolinkvr", StringComparison.OrdinalIgnoreCase))
                {
                    stale.Add(raw);
                }
            }
        }
        catch (JsonException)
        {
        }

        return new OpenVrDriverState(registered, stale);
    }

    /// <summary>
    /// Checks whether the bundled PyrolinkVR SteamVR driver is registered in
    /// <c>openvrpaths.vrpath</c>, and runs <c>vrpathreg</c> to register it (and remove stale
    /// PyrolinkVR entries) when missing.
    /// </summary>
    public static SteamVrDriverRegistrationResult EnsureDriverRegistered()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return new SteamVrDriverRegistrationResult(false, false, null);

        var driverDir = FindBundledDriverDirectory();
        if (driverDir is null)
            return new SteamVrDriverRegistrationResult(false, false,
                "PyrolinkVR SteamVR driver binaries were not found beside the application.");

        var vrpathreg = FindVrPathReg();
        if (vrpathreg is null)
            return new SteamVrDriverRegistrationResult(false, false,
                "SteamVR installation was not found in Steam libraries (install SteamVR from Steam).");

        var cfgDirs = GetOpenVrConfigDirectories();
        var anyRegistered = false;
        var newlyRegistered = false;
        string? lastFailure = null;

        foreach (var cfgDir in cfgDirs)
        {
            var cfgRoot = Path.GetDirectoryName(cfgDir);
            var isPrimary = cfgDirs.Count > 0 && string.Equals(cfgDir, cfgDirs[0], StringComparison.Ordinal);
            if (!isPrimary && (cfgRoot is null || !Directory.Exists(cfgRoot)))
                continue;

            var vrpathFile = Path.Combine(cfgDir, "openvrpaths.vrpath");
            var state = File.Exists(vrpathFile)
                ? InspectOpenVrExternalDrivers(File.ReadAllText(vrpathFile), driverDir)
                : new OpenVrDriverState(false, []);

            if (state.TargetRegistered && state.StalePyrolinkPaths.Count == 0)
            {
                anyRegistered = true;
                continue;
            }

            try
            {
                Directory.CreateDirectory(cfgDir);
                foreach (var oldPath in state.StalePyrolinkPaths)
                    RunVrPathReg(vrpathreg, cfgRoot, ["removedriver", oldPath], out _);

                if (!state.TargetRegistered)
                {
                    if (RunVrPathReg(vrpathreg, cfgRoot, ["adddriver", driverDir], out var err))
                    {
                        anyRegistered = true;
                        newlyRegistered = true;
                    }
                    else
                    {
                        lastFailure = err;
                    }
                }
                else
                {
                    anyRegistered = true;
                }
            }
            catch (Exception ex)
            {
                lastFailure = ex.Message;
            }
        }

        if (OperatingSystem.IsWindows())
            EnsureWindowsOpenXrLayerRegistered(driverDir);
        else if (OperatingSystem.IsLinux())
            EnsureLinuxOpenXrLayerRegistered(driverDir, cfgDirs);

        if (newlyRegistered)
            return new SteamVrDriverRegistrationResult(true, true,
                $"registered PyrolinkVR SteamVR driver ({driverDir})");

        if (!anyRegistered && lastFailure is not null)
            return new SteamVrDriverRegistrationResult(false, false,
                $"could not register SteamVR driver: {lastFailure}");

        return new SteamVrDriverRegistrationResult(anyRegistered, false, null);
    }

    /// <summary>
    /// Attempts to launch SteamVR via Steam URI / native or Flatpak Steam / <c>vrstartup</c>.
    /// </summary>
    public static bool TryLaunchSteamVr(out string? launcherNote, out string? error)
    {
        launcherNote = null;
        error = null;

        if (OperatingSystem.IsLinux())
            return TryLaunchSteamVrLinux(out launcherNote, out error);

        try
        {
            Process.Start(new ProcessStartInfo($"steam://rungameid/{SteamVrAppId}") { UseShellExecute = true });
            launcherNote = "steam://rungameid/250820";
            return true;
        }
        catch (Exception ex)
        {
            var vrstartup = FindVrStartup();
            if (vrstartup is not null)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(vrstartup) { UseShellExecute = false });
                    launcherNote = vrstartup;
                    return true;
                }
                catch (Exception ex2)
                {
                    error = $"{ex.Message}; vrstartup failed: {ex2.Message}";
                    return false;
                }
            }

            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Builds a concise explanation when SteamVR fails to open the PyrolinkVR frame channel,
    /// combining process state, driver registration, and <c>vrserver.txt</c> errors.
    /// </summary>
    public static string DiagnoseVrFailure(string? probeReason)
    {
        var baseReason = string.IsNullOrWhiteSpace(probeReason)
            ? "the PyrolinkVR SteamVR driver is not running"
            : probeReason;

        var steamVrRunning = SteamVrProcessControl.Instance.IsRunning();
        var logHint = ReadLatestVrServerDiagnostic();

        if (OperatingSystem.IsLinux())
        {
            var poseExists = File.Exists("/dev/shm/PyrolinkVR.Pose");
            if (!steamVrRunning)
            {
                return FindVrPathReg() is null
                    ? $"{baseReason} (SteamVR installation was not found in Steam libraries)"
                    : $"{baseReason} (SteamVR process did not start; ensure Steam is signed in and launch SteamVR once)" +
                      (logHint is not null ? $" [{logHint}]" : "");
            }

            if (poseExists)
                return $"{baseReason} (driver loaded in vrserver, waiting for vrcompositor)" +
                       (logHint is not null ? $" [{logHint}]" : "");

            return $"{baseReason} (SteamVR is running without driver_pyrolinkvr.so loaded)" +
                   (logHint is not null ? $" [{logHint}]" : "");
        }

        if (!steamVrRunning && FindVrPathReg() is null)
            return $"{baseReason} (SteamVR installation was not found)";

        return logHint is not null ? $"{baseReason} [{logHint}]" : baseReason;
    }

    /// <summary>
    /// Scans SteamVR's <c>vrserver.txt</c> text for PyrolinkVR driver load or init errors.
    /// </summary>
    public static string? ExtractVrServerDiagnostic(string logText)
    {
        if (string.IsNullOrWhiteSpace(logText)) return null;

        string? lastDriverLine = null;
        foreach (var raw in logText.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (line.Contains("pyrolinkvr", StringComparison.OrdinalIgnoreCase) &&
                (line.Contains("Unable to load", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains("GLIBC", StringComparison.Ordinal) ||
                 line.Contains("GLIBCXX", StringComparison.Ordinal) ||
                 line.Contains("not found", StringComparison.OrdinalIgnoreCase)))
            {
                lastDriverLine = line;
            }
            else if (line.Contains("SteamVR_SafeMode", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("Blocked", StringComparison.OrdinalIgnoreCase) && line.Contains("driver", StringComparison.OrdinalIgnoreCase))
            {
                lastDriverLine = line;
            }
        }

        if (lastDriverLine is null) return null;
        return lastDriverLine.Length > 200 ? lastDriverLine[..200] + "..." : lastDriverLine;
    }

    private static bool TryLaunchSteamVrLinux(out string? launcherNote, out string? error)
    {
        var errors = new List<string>();
        var uri = $"steam://rungameid/{SteamVrAppId}";

        var nativeSteam = FindExecutableInPath("steam") ?? (File.Exists("/usr/bin/steam") ? "/usr/bin/steam" : null);
        if (nativeSteam is not null)
        {
            if (TryStartDetached(nativeSteam, [uri], out var err))
            {
                launcherNote = $"{Path.GetFileName(nativeSteam)} {uri}";
                error = null;
                return true;
            }
            if (err is not null) errors.Add($"steam: {err}");
        }

        var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var flatpakSteamDir = string.IsNullOrWhiteSpace(userHome)
            ? null
            : Path.Combine(userHome, ".var", "app", "com.valvesoftware.Steam");
        var flatpakBin = FindExecutableInPath("flatpak") ?? (File.Exists("/usr/bin/flatpak") ? "/usr/bin/flatpak" : null);
        if (flatpakBin is not null && flatpakSteamDir is not null && Directory.Exists(flatpakSteamDir))
        {
            if (TryStartDetached(flatpakBin, ["run", "com.valvesoftware.Steam", uri], out var err))
            {
                launcherNote = "flatpak run com.valvesoftware.Steam";
                error = null;
                return true;
            }
            if (err is not null) errors.Add($"flatpak: {err}");
        }

        var xdgOpen = FindExecutableInPath("xdg-open");
        if (xdgOpen is not null)
        {
            if (TryStartDetached(xdgOpen, [uri], out var err))
            {
                launcherNote = $"xdg-open {uri}";
                error = null;
                return true;
            }
            if (err is not null) errors.Add($"xdg-open: {err}");
        }

        var vrstartup = FindVrStartup();
        if (vrstartup is not null)
        {
            if (TryStartDetached(vrstartup, [], out var vrErr))
            {
                launcherNote = vrstartup;
                error = null;
                return true;
            }
            if (vrErr is not null)
                errors.Add($"vrstartup: {vrErr}");
        }

        launcherNote = null;
        error = errors.Count > 0 ? string.Join("; ", errors) : "no Steam launcher (steam, flatpak, xdg-open, vrstartup.sh) succeeded";
        return false;
    }

    private static bool TryStartDetached(string fileName, string[] args, out string? error)
    {
        error = null;
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                error = "failed to spawn process";
                return false;
            }

            // Wait briefly: URI forwarders (already-running `steam`, `xdg-open`) exit quickly with
            // 0 on success or non-zero when no handler exists; cold-starting Steam stays running.
            if (proc.WaitForExit(1500))
            {
                var code = proc.ExitCode;
                if (code == 0)
                    return true;

                var stderr = proc.StandardError.ReadToEnd().Trim();
                error = string.IsNullOrEmpty(stderr) ? $"exit code {code}" : $"exit code {code} ({stderr})";
                return false;
            }

            // Still running cleanly in the background; let it keep booting without waiting on exit.
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool RunVrPathReg(string vrpathreg, string? xdgConfigHome, string[] args, out string? error)
    {
        error = null;
        var psi = new ProcessStartInfo(vrpathreg)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(xdgConfigHome))
            psi.Environment["XDG_CONFIG_HOME"] = xdgConfigHome;
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            error = "failed to start vrpathreg";
            return false;
        }
        // Drain both redirected streams concurrently before waiting so a chatty vrpathreg
        // can never fill the OS pipe buffer (~4 KB) and deadlock until the 5 s timeout.
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(5000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            _ = stdoutTask.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
            _ = stderrTask.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
            error = "vrpathreg timed out";
            return false;
        }
        if (proc.ExitCode != 0)
        {
            string stderr = string.Empty;
            string stdout = string.Empty;
            try { if (stderrTask.Wait(500)) stderr = stderrTask.Result.Trim(); } catch { }
            try { if (stdoutTask.Wait(500)) stdout = stdoutTask.Result.Trim(); } catch { }
            error = !string.IsNullOrEmpty(stderr) ? stderr : (!string.IsNullOrEmpty(stdout) ? stdout : $"exit code {proc.ExitCode}");
            return false;
        }
        _ = stdoutTask.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        _ = stderrTask.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        return true;
    }

    /// <summary>
    /// Identifies stale Windows HKCU OpenXR implicit layer value names pointing at older
    /// <c>pyrolinkvr_openxr_layer.json</c> locations that differ from <paramref name="expectedLayerJsonPath"/>.
    /// </summary>
    internal static IReadOnlyList<string> FindStaleWindowsOpenXrLayerValues(
        IEnumerable<string> existingValueNames,
        string expectedLayerJsonPath)
    {
        var stale = new List<string>();
        foreach (var name in existingValueNames)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var isPyrolinkLayer =
                name.Equals("pyrolinkvr_openxr_layer.json", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("\\pyrolinkvr_openxr_layer.json", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("/pyrolinkvr_openxr_layer.json", StringComparison.OrdinalIgnoreCase);
            if (isPyrolinkLayer && !string.Equals(name, expectedLayerJsonPath, StringComparison.OrdinalIgnoreCase))
            {
                stale.Add(name);
            }
        }
        return stale;
    }

    [SupportedOSPlatform("windows")]
    private static void EnsureWindowsOpenXrLayerRegistered(string driverDir)
    {
        try
        {
            var win64Dir = Path.Combine(driverDir, "bin", "win64");
            var layerJson = Path.GetFullPath(Path.Combine(win64Dir, "pyrolinkvr_openxr_layer.json"));
            var layerDll = Path.Combine(win64Dir, "pyrolinkvr_openxr_layer.dll");
            if (!File.Exists(layerJson) || !File.Exists(layerDll)) return;

            using var key = Registry.CurrentUser.CreateSubKey(OpenXrImplicitLayersKeyPath, writable: true);
            if (key is null) return;

            foreach (var stale in FindStaleWindowsOpenXrLayerValues(key.GetValueNames(), layerJson))
            {
                try { key.DeleteValue(stale, throwOnMissingValue: false); } catch { }
            }

            // Preserve an explicit user disable (non-zero DWORD) on the active path;
            // otherwise register as enabled (DWORD 0) so portable ZIP builds work out of the box.
            if (key.GetValue(layerJson) is null)
            {
                key.SetValue(layerJson, 0, RegistryValueKind.DWord);
            }
        }
        catch
        {
            // Best-effort: never fail driver registration if HKCU OpenXR key is locked.
        }
    }

    internal static string BuildLinuxOpenXrLayerManifestJson(string layerSoPath) => $$"""
            {
              "file_format_version": "1.0.0",
              "api_layer": {
                "name": "XR_APILAYER_PYROLINKVR_face_eye",
                "library_path": "{{layerSoPath.Replace("\\", "\\\\").Replace("\"", "\\\"")}}",
                "api_version": "1.0",
                "implementation_version": "1",
                "description": "PyrolinkVR OpenXR Eye & Face Tracking Passthrough Layer",
                "instance_extensions": [
                  { "name": "XR_EXT_eye_gaze_interaction", "extension_version": 2 },
                  { "name": "XR_FB_eye_tracking_social", "extension_version": 1 },
                  { "name": "XR_FB_face_tracking2", "extension_version": 1 },
                  { "name": "XR_FB_face_tracking", "extension_version": 1 },
                  { "name": "XR_HTC_facial_tracking", "extension_version": 3 },
                  { "name": "XR_EXT_hand_tracking", "extension_version": 4 }
                ],
                "disable_environment": "DISABLE_PYROLINKVR_OPENXR_LAYER"
              }
            }
            """;

    private static void EnsureLinuxOpenXrLayerRegistered(string driverDir, IReadOnlyList<string> openVrCfgDirs)
    {
        var layerSo = Path.Combine(driverDir, "bin", "linux64", "libpyrolinkvr_openxr_layer.so");
        if (!File.Exists(layerSo)) return;

        var layerJson = BuildLinuxOpenXrLayerManifestJson(layerSo);

        foreach (var openVrDir in openVrCfgDirs)
        {
            var cfgRoot = Path.GetDirectoryName(openVrDir);
            if (string.IsNullOrWhiteSpace(cfgRoot)) continue;
            var isPrimary = openVrCfgDirs.Count > 0 && string.Equals(openVrDir, openVrCfgDirs[0], StringComparison.Ordinal);
            if (!isPrimary && !Directory.Exists(cfgRoot)) continue;

            try
            {
                var implicitDir = Path.Combine(cfgRoot, "openxr", "1", "api_layers", "implicit.d");
                Directory.CreateDirectory(implicitDir);
                var dest = Path.Combine(implicitDir, "pyrolinkvr_openxr_layer.json");
                if (!File.Exists(dest) || !string.Equals(File.ReadAllText(dest), layerJson, StringComparison.Ordinal))
                    File.WriteAllText(dest, layerJson);
            }
            catch
            {
            }
        }
    }

    private static string? ReadLatestVrServerDiagnostic()
    {
        foreach (var path in FindVrServerLogPaths())
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                const int TailBytes = 16384;
                if (fs.Length > TailBytes)
                    fs.Seek(-TailBytes, SeekOrigin.End);
                using var reader = new StreamReader(fs);
                var diag = ExtractVrServerDiagnostic(reader.ReadToEnd());
                if (diag is not null) return diag;
            }
            catch
            {
            }
        }
        return null;
    }

    /// <summary>
    /// Every <c>vrserver.txt</c> SteamVR may be writing, newest first.
    /// </summary>
    /// <remarks>
    /// SteamVR records its log directory in <c>openvrpaths.vrpath</c>, but that file is
    /// written by the runtime and can be missing or stale, so the Steam library roots are
    /// searched as well. Only paths that exist are returned; the ordering is by write time
    /// because a machine with several Steam libraries has several logs and only the one
    /// being appended to belongs to the run that just ended.
    /// </remarks>
    public static IReadOnlyList<string> FindVrServerLogPaths() =>
        FindVrServerLogs("vrserver.txt");

    /// <summary>
    /// Every <c>vrserver.previous.txt</c> SteamVR may have left behind, newest first.
    /// </summary>
    /// <remarks>
    /// SteamVR rotates the previous run's log to this name. It is not documented and not
    /// always present, so callers must treat an empty result as normal rather than as an
    /// error.
    /// </remarks>
    public static IReadOnlyList<string> FindVrServerPreviousLogPaths() =>
        FindVrServerLogs("vrserver.previous.txt");

    private static IReadOnlyList<string> FindVrServerLogs(string fileName)
    {
        var candidates = new List<string>();
        foreach (var cfgDir in GetOpenVrConfigDirectories())
        {
            var vrpath = Path.Combine(cfgDir, "openvrpaths.vrpath");
            if (!File.Exists(vrpath)) continue;
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(vrpath));
                if (doc?["log"] is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        var dir = item?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(dir))
                            candidates.Add(Path.Combine(dir, fileName));
                    }
                }
            }
            catch
            {
            }
        }

        foreach (var root in SteamLocator.FindRoots())
            candidates.Add(Path.Combine(root, "logs", fileName));

        return candidates
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();
    }

    /// <summary>
    /// Every existing <c>steamvr.vrsettings</c> discovered from <c>openvrpaths.vrpath</c>'s
    /// <c>config</c> array and installed Steam roots (<c>&lt;Steam&gt;/config/steamvr.vrsettings</c>),
    /// ordered newest first.
    /// </summary>
    public static IReadOnlyList<string> FindSteamVrSettingsPaths()
    {
        var candidates = new List<string>();
        foreach (var cfgDir in GetOpenVrConfigDirectories())
        {
            var vrpath = Path.Combine(cfgDir, "openvrpaths.vrpath");
            if (!File.Exists(vrpath)) continue;
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(vrpath));
                if (doc?["config"] is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        var dir = item?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(dir))
                            candidates.Add(Path.Combine(dir, "steamvr.vrsettings"));
                    }
                }
            }
            catch
            {
                // Ignore malformed vrpath; SteamLocator roots below still act as fallback.
            }
        }

        foreach (var root in SteamLocator.FindRoots())
            candidates.Add(Path.Combine(root, "config", "steamvr.vrsettings"));

        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return candidates
            .Where(File.Exists)
            .Select(Path.GetFullPath)
            .Distinct(cmp)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();
    }

    /// <summary>
    /// Parses the timestamp that prefixes every <c>vrserver.txt</c> line.
    /// </summary>
    /// <remarks>
    /// <para>
    /// SteamVR writes <c>Wed Dec 02 2026 12:20:43.887 [Info] - message</c>: an abbreviated
    /// day name, an abbreviated month, a day of month, the year, a time, and a fractional
    /// part after a dot. Older builds put the year after the time instead, so both orders
    /// are accepted. The day of month is space-padded rather than zero-padded, which the
    /// <c>d</c> format specifier handles on its own.
    /// </para>
    /// <para>
    /// The day name is culture-dependent, so the invariant culture is required. The year is
    /// taken as-is rather than inferred: a log that spans New Year would otherwise be
    /// sliced wrongly, and SteamVR does write the year.
    /// </para>
    /// </remarks>
    public static bool TryParseVrServerTimestamp(string? line, out DateTime timestamp)
    {
        timestamp = default;
        if (string.IsNullOrWhiteSpace(line)) return false;

        // The timestamp is a fixed-width prefix; anything shorter cannot hold one.
        const int PrefixLength = 28;
        var text = line.Length > PrefixLength ? line[..PrefixLength] : line;

        return DateTime.TryParseExact(
            text,
            VrServerTimestampFormats,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AllowWhiteSpaces,
            out timestamp);
    }

    private static readonly string[] VrServerTimestampFormats =
    [
        // Current SteamVR: year before the time.
        "ddd MMM d yyyy HH:mm:ss.fff",
        "ddd MMM dd yyyy HH:mm:ss.fff",
        // Older builds: year after the time.
        "ddd MMM d HH:mm:ss yyyy.fff",
        "ddd MMM dd HH:mm:ss yyyy.fff",
    ];

    private static string? FindExecutableInPath(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVar)) return null;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var full = Path.Combine(dir, name);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    private static string NormalizeDirPath(string path)
    {
        var trimmed = path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        try { return Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return trimmed; }
    }
}
