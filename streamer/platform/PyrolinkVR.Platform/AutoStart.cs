using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace PyrolinkVR.Platform;

/// <summary>
/// Starts the streamer when the user logs in.
/// </summary>
/// <remarks>
/// <para>
/// Login, not boot. The streamer needs the interactive session: it captures the desktop,
/// opens WASAPI loopback on the user's default playback device, and launches SteamVR
/// through the <c>steam://</c> protocol handler. None of that exists before a user logs in,
/// and a boot-time service would start, fail to capture, and sit there looking healthy.
/// </para>
/// <para>
/// Windows uses the per-user <c>Run</c> key, which needs no elevation and is visible in
/// Task Manager's Startup tab so the user can disable it the way they expect. Linux uses
/// the XDG autostart directory, which every desktop environment honours.
/// </para>
/// </remarks>
public static class AutoStart
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PyrolinkVR";
    private const string DesktopFileName = "pyrolinkvr.desktop";

    /// <summary>
    /// Whether the streamer is registered to start at login.
    /// </summary>
    public static bool IsEnabled()
    {
        if (OperatingSystem.IsWindows())
            return IsEnabledWindows();
        if (OperatingSystem.IsLinux())
            return File.Exists(DesktopFilePath());
        return false;
    }

    /// <summary>
    /// Registers or unregisters the streamer for login start.
    /// </summary>
    /// <param name="enabled">True to register, false to remove.</param>
    /// <param name="executablePath">
    /// The executable to launch. Defaults to the running process's image.
    /// </param>
    /// <param name="arguments">Arguments to pass, e.g. <c>--tray</c>.</param>
    /// <returns>Null on success, or a message explaining why it failed.</returns>
    public static string? SetEnabled(bool enabled, string? executablePath = null, string? arguments = null)
    {
        executablePath ??= Environment.ProcessPath;
        if (string.IsNullOrEmpty(executablePath))
            return "could not determine the streamer's own path";

        if (OperatingSystem.IsWindows())
            return SetEnabledWindows(enabled, executablePath, arguments);
        if (OperatingSystem.IsLinux())
            return SetEnabledLinux(enabled, executablePath, arguments);
        return "autostart is not implemented on this platform";
    }

    [SupportedOSPlatform("windows")]
    private static bool IsEnabledWindows()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? SetEnabledWindows(bool enabled, string executablePath, string? arguments)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
                return "could not open the per-user Run key";

            if (!enabled)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                return null;
            }

            // Quoted, because the install path contains a space ("...\Programs\PyrolinkVR").
            key.SetValue(ValueName, BuildCommandLine(executablePath, arguments), RegistryValueKind.String);
            return null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return ex.Message;
        }
    }

    private static string DesktopFilePath()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(config))
            config = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(config, "autostart", DesktopFileName);
    }

    private static string? SetEnabledLinux(bool enabled, string executablePath, string? arguments)
    {
        var path = DesktopFilePath();
        try
        {
            if (!enabled)
            {
                if (File.Exists(path))
                    File.Delete(path);
                return null;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Exec= takes a shell-ish command line; quoting the path is required when the
            // install directory contains a space, and the field codes are deliberately absent
            // because this is not a launcher for a document.
            File.WriteAllText(path,
                $"""
                [Desktop Entry]
                Type=Application
                Name=PyrolinkVR Streamer
                Comment=Wireless PCVR streamer
                Exec={BuildCommandLine(executablePath, arguments)}
                Terminal=false
                X-GNOME-Autostart-enabled=true
                """);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// The command line a login start uses, for display in the UI.
    /// </summary>
    /// <remarks>
    /// Shares <see cref="BuildCommandLine"/> with the writers so the UI cannot show a command
    /// line that differs from the one actually registered.
    /// </remarks>
    public static string DescribeCommand(string? executablePath = null, string? arguments = "--tray") =>
        BuildCommandLine(executablePath ?? Environment.ProcessPath ?? "PyrolinkVR", arguments);

    /// <summary>
    /// Builds the quoted command line used by both the Windows Run value and the XDG entry.
    /// </summary>
    /// <remarks>
    /// The install path contains a space (<c>...\Programs\PyrolinkVR</c>), so an unquoted
    /// path would be split into a program that does not exist and arguments that make no
    /// sense.
    /// </remarks>
    private static string BuildCommandLine(string executablePath, string? arguments) =>
        string.IsNullOrWhiteSpace(arguments)
            ? $"\"{executablePath}\""
            : $"\"{executablePath}\" {arguments}";

    /// <summary>Opens the OS page where the user can review startup entries.</summary>
    public static void OpenStartupSettings()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("taskmgr.exe", "/0 /startup")
                {
                    UseShellExecute = true,
                });
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }
}
