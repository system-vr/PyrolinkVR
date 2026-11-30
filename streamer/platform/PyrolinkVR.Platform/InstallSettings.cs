using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace PyrolinkVR.Platform;

/// <summary>How the installed streamer presents itself.</summary>
public enum StartupMode
{
    /// <summary>Resident in the notification area with no window. The installer's default.</summary>
    Tray,

    /// <summary>A normal application window.</summary>
    Window,
}

/// <summary>
/// What the installer recorded about this installation.
/// </summary>
/// <remarks>
/// <para>
/// The installer and the app have to agree on two things that neither can derive on its own:
/// which startup mode the user chose, and where the app was installed. Without this the app
/// would fall back to a compiled-in default and quietly disagree with the shortcut the
/// installer created — a user who picked "normal application window" would get a tray icon
/// on the next login, because <see cref="AutoStart"/> used to hard-code <c>--tray</c>.
/// </para>
/// <para>
/// Windows reads <c>HKCU\Software\PyrolinkVR</c>, which the installer writes and the
/// uninstaller deletes. Linux reads per-user <c>$XDG_CONFIG_HOME/pyrolinkvr/install.json</c>
/// with fallback to <c>/etc/pyrolinkvr/install.json</c> written by the <c>.deb</c> package.
/// </para>
/// </remarks>
public static class InstallSettings
{
    /// <summary>The registry key the installer writes.</summary>
    public const string RegistryKeyPath = @"Software\PyrolinkVR";

    /// <summary>Value holding <see cref="StartupMode"/> as <c>tray</c> or <c>window</c>.</summary>
    public const string ModeValueName = "Mode";

    /// <summary>Value holding the install directory.</summary>
    public const string InstallDirValueName = "InstallDir";

    /// <summary>Value holding the installed product version.</summary>
    public const string VersionValueName = "Version";

    /// <summary>The file the installer writes describing what it installed.</summary>
    public const string ManifestFileName = "bundle-manifest.json";

    /// <summary>
    /// The startup mode the user chose at install time, or <see cref="StartupMode.Tray"/>.
    /// </summary>
    public static StartupMode Mode => ParseMode(ReadValue(ModeValueName));

    /// <summary>The install directory, or null when this is not an installed copy.</summary>
    public static string? InstallDirectory
    {
        get
        {
            var value = ReadValue(InstallDirValueName);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    /// <summary>The installed product version, or null when this is not an installed copy.</summary>
    public static string? InstalledVersion => ReadValue(VersionValueName);

    /// <summary>Whether the installer recorded an installation for this user.</summary>
    public static bool IsInstalled => InstallDirectory is not null;

    /// <summary>Full path to the manifest the installer wrote, whether or not it exists.</summary>
    public static string ManifestPath =>
        Path.Combine(InstallDirectory ?? AppContext.BaseDirectory, ManifestFileName);

    /// <summary>The command-line argument that selects <see cref="Mode"/>.</summary>
    public static string ModeArgument => ModeArgumentFor(Mode);

    /// <summary>The command-line argument that selects <paramref name="mode"/>.</summary>
    /// <remarks>
    /// These strings are also written into the autostart entry and the Start menu shortcut, so
    /// they are part of the installed contract: changing one silently changes what every
    /// existing install launches. <c>--service</c> is the installer's spelling and
    /// <c>--console</c> is the older CLI spelling; the app accepts both.
    /// </remarks>
    public static string ModeArgumentFor(StartupMode mode) => mode switch
    {
        StartupMode.Window => "--window",
        _ => "--tray",
    };

    /// <summary>
    /// Reads a mode name, falling back to <see cref="StartupMode.Tray"/> for anything
    /// unrecognised.
    /// </summary>
    /// <remarks>
    /// A missing or corrupt value must not stop the streamer from starting: the tray is the
    /// mode that always works, and a wrong mode is recoverable from the tray menu.
    /// </remarks>
    public static StartupMode ParseMode(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "window" or "application" or "app" => StartupMode.Window,
        _ => StartupMode.Tray,
    };

    /// <summary>
    /// Updates the persisted startup mode for the current user (<see cref="ModeValueName"/>).
    /// </summary>
    /// <returns>Null on success, or an error string if the setting could not be written.</returns>
    public static string? SetMode(StartupMode mode, string? linuxConfigPath = null)
    {
        var value = mode == StartupMode.Window ? "window" : "tray";
        if (OperatingSystem.IsWindows())
            return WriteValueWindows(ModeValueName, value);
        return WriteLinuxConfig(value, linuxConfigPath ?? LinuxUserConfigPath());
    }

    private static string? ReadValue(string name)
    {
        if (OperatingSystem.IsWindows())
            return ReadValueWindows(name);
        return ReadLinuxValue(name);
    }

    [SupportedOSPlatform("windows")]
    private static string? WriteValueWindows(string name, string value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath, writable: true);
            if (key is null)
                return "could not open HKCU\\Software\\PyrolinkVR";
            key.SetValue(name, value, RegistryValueKind.String);
            return null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException
                                      or UnauthorizedAccessException
                                      or IOException)
        {
            return ex.Message;
        }
    }

    internal static string LinuxUserConfigPath()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(config))
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(config, "pyrolinkvr", "install.json");
    }

    internal const string LinuxSystemConfigPath = "/etc/pyrolinkvr/install.json";

    private static string? ReadLinuxValue(string name)
    {
        var val = ReadJsonProperty(LinuxUserConfigPath(), name);
        return val ?? ReadJsonProperty(LinuxSystemConfigPath, name);
    }

    internal static string? ReadJsonProperty(string path, string name)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String)
                {
                    return prop.Value.GetString();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return null;
    }

    internal static string? WriteLinuxConfig(string mode, string path)
    {
        try
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(path))
            {
                try
                {
                    using var existing = JsonDocument.Parse(File.ReadAllText(path));
                    foreach (var p in existing.RootElement.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { } s)
                            dict[p.Name] = s;
                    }
                }
                catch { }
            }
            dict[ModeValueName] = mode;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }));
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadValueWindows(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, writable: false);
            return key?.GetValue(name) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException
                                      or UnauthorizedAccessException
                                      or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Formats a version for display, tolerating a value that is not a version at all.
    /// </summary>
    public static string DescribeVersion(string? version) =>
        string.IsNullOrWhiteSpace(version) ? "unknown" : version.Trim();

    /// <summary>
    /// The one-line summary logged at startup so a bug report says what was installed.
    /// </summary>
    public static string Describe()
    {
        if (!IsInstalled)
            return "not installed (running from a build tree)";

        var version = DescribeVersion(InstalledVersion);
        var mode = Mode.ToString().ToLower(CultureInfo.InvariantCulture);
        return $"installed {version} in {InstallDirectory} (mode: {mode})";
    }
}
