using System.Reflection;
using Avalonia;
using PyrolinkVR.Codec;
using PyrolinkVR.Encode;
using PyrolinkVR.Platform;

namespace PyrolinkVR.Streamer.Gui;

/// <summary>How the streamer presents itself.</summary>
public enum StreamerMode
{
    /// <summary>Resident in the notification area, no window. The default.</summary>
    Tray,

    /// <summary>A normal window, no tray icon.</summary>
    Window,

    /// <summary>No window and no tray icon; for a service or a scripted run.</summary>
    Console,
}

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Handled before the single-instance guard: asking a running instance to quit is the
        // one thing a second launch is allowed to do, and it must not be refused by the guard
        // it is trying to release.
        if (args.Any(a => a is "--quit" or "--stop"))
            return RequestQuit();

        // Installer Finish-page hook: persists the user's update-notification opt-in
        // atomically via GlobalStreamerSettingsStore before the streamer launches.
        if (args.Any(a => a is "--enable-update-notifications" or "--disable-update-notifications"))
        {
            bool enable = args.Any(a => a == "--enable-update-notifications");
            return SetUpdateNotifications(enable);
        }

        // Installer native USB Headset wizard page hooks: run headless with zero console window.
        if (args.Any(a => a is "--usb-probe" or "--usb-install"))
        {
            bool install = args.Any(a => a == "--usb-install");
            return RunUsbHeadsetCommand(args, install);
        }

        var mode = ParseMode(args, out var modeError);
        if (modeError is not null)
        {
            Console.Error.WriteLine($"error: {modeError}");
            Console.Error.WriteLine("       --tray (default), --window, --console, --quit");
            return 1;
        }

        // The tray app is the normal way to run the streamer and it holds the discovery and
        // handshake ports for as long as it is resident. Taking the guard here, before
        // Avalonia starts, means a second launch fails with a message instead of a window
        // that looks fine and never accepts a connection.
        //
        // It is taken before the log is opened as well: the log file is held exclusively by
        // the running instance, so a refused launch would otherwise report a log-open failure
        // that has nothing to do with why it was refused.
        using var guard = SingleInstanceGuard.Acquire();
        if (!guard.IsAcquired)
        {
            var message = $"{SingleInstanceGuard.DescribeOwner(guard)}.";
            Console.Error.WriteLine($"error: {message}");
            if (mode != StreamerMode.Console)
                ShowAlreadyRunning(message);
            return 3;
        }

        // Tray and console modes have no console to write to, so the log is the only record
        // of the run. Window mode keeps the console mirror because it is usually launched
        // from a terminal during development.
        using var consoleLog = mode == StreamerMode.Window
            ? ConsoleLog.Start()
            : ConsoleLog.StartFileOnly();

        // Logged before Avalonia starts so a bug report from a tray-only run says which
        // build and which mode is actually running.
        Console.WriteLine($"PyrolinkVR {InstallSettings.Describe()}; mode: {mode}");

        if (mode == StreamerMode.Console)
            return RunHeadlessWorker();

        return BuildAvaloniaApp(mode).StartWithClassicDesktopLifetime(args);
    }

    private static int RunHeadlessWorker()
    {
        if (!CodecDevice.TryUseBuildTreeOutput())
            Console.Error.WriteLine($"warning: {CodecDevice.MissingLibraryMessage}");

        using var session = new HostSessionService();
        session.SetLogLevel(new GlobalStreamerSettingsStore().Load().LogLevel);
        session.LogMessage += Console.WriteLine;
        using var cts = new CancellationTokenSource();

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        using var shutdown = ShutdownSignal.Listen(() =>
        {
            Console.WriteLine("shutdown requested; stopping headless streamer");
            cts.Cancel();
        });

        return session.RunBlocking(App.BuildHeadlessConfig(), cts.Token);
    }

    private static StreamerMode ParseMode(string[] args, out string? error)
    {
        error = null;
        // Installed shortcuts honour the user's saved Mode (tray/window); portable archives with
        // no recorded install open directly in Window mode unless overridden on the CLI.
        var mode = (!InstallSettings.IsInstalled || InstallSettings.Mode == StartupMode.Window)
            ? StreamerMode.Window
            : StreamerMode.Tray;
        var seen = false;

        foreach (var arg in args)
        {
            var parsed = arg switch
            {
                "--tray" or "--minimized" or "--background" => StreamerMode.Tray,
                "--window" or "--show" => StreamerMode.Window,
                "--console" or "--headless" => StreamerMode.Console,
                _ => (StreamerMode?)null,
            };

            if (parsed is null)
                continue;
            if (seen && parsed != mode)
            {
                error = "only one of --tray, --window or --console may be given";
                return mode;
            }
            mode = parsed.Value;
            seen = true;
        }

        return mode;
    }

    /// <summary>
    /// Asks a running instance to quit, for the installer and for scripts.
    /// </summary>
    /// <remarks>
    /// A tray app has no window, so <c>taskkill</c> without <c>/F</c> has nothing to close and
    /// the process survives. This is the only way to stop it without a forced kill, which
    /// would cut off a connected headset and skip the session's teardown.
    /// </remarks>
    /// <returns>
    /// 0 when a running instance was asked to quit, 4 when nothing was running. The installer
    /// treats 4 as success: there is nothing to stop.
    /// </returns>
    private static int RequestQuit()
    {
        if (ShutdownSignal.Request())
        {
            Console.WriteLine("asked the running PyrolinkVR to quit");
            return 0;
        }

        // Deliberately not falling through to a normal start. A build that predates --quit
        // would otherwise hit the single-instance guard and show a modal dialog, which hangs
        // the installer that called this. Reporting "not running" is always safe: the caller
        // then decides whether to force the process down.
        Console.WriteLine("PyrolinkVR is not running");
        return 4;
    }

    private static int SetUpdateNotifications(bool enabled)
    {
        try
        {
            new GlobalStreamerSettingsStore().Update(s => s with { CheckForUpdates = enabled });
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: failed to update notification setting: {ex.Message}");
            return 1;
        }
    }

    private static int RunUsbHeadsetCommand(string[] args, bool install)
    {
        var statusFile = GetArgValue(args, "--status-file");
        var verArg = GetArgValue(args, "--version");
        var targetVersion = ReleaseUpdateChecker.TryParseReleaseTag(verArg, out var parsedVer)
            ? parsedVer
            : (Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0));

        try
        {
            var result = install
                ? UsbHeadsetCliRunner.RunInstallAsync(targetVersion, statusFile).GetAwaiter().GetResult()
                : UsbHeadsetCliRunner.RunProbeAsync(targetVersion, statusFile).GetAwaiter().GetResult();
            return result.State == UsbHeadsetCliRunner.StateDoneErr ? 1 : 0;
        }
        catch (Exception ex)
        {
            UsbHeadsetCliRunner.WriteStatusFile(
                statusFile,
                new UsbWizardStatus(UsbHeadsetCliRunner.StateDoneErr, 0, "USB headset operation failed", ex.Message));
            return 1;
        }
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        var prefix = flag + "=";
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1];
            if (args[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return args[i][prefix.Length..];
        }
        return null;
    }

    /// <summary>
    /// Tells the user why the second launch did nothing.
    /// </summary>
    /// <remarks>
    /// A tray-resident app that silently refuses to start looks like a broken shortcut, so
    /// the refusal is shown as a dialog. It is deliberately not a tray balloon: the whole
    /// point is that the user cannot find the existing icon.
    /// </remarks>
    private static void ShowAlreadyRunning(string message)
    {
        try
        {
            AppBuilder.Configure(() => new App(StreamerMode.Window, message))
                .UsePlatformDetect()
                .LogToTrace()
                .StartWithClassicDesktopLifetime(["--window"]);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            // No display (a service, a bare ssh session). The stderr message above is all
            // that can be delivered, and it has already been written.
        }
    }

    public static AppBuilder BuildAvaloniaApp(StreamerMode mode) =>
        AppBuilder.Configure(() => new App(mode))
            .UsePlatformDetect()
            .LogToTrace();
}
