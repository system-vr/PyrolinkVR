using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using PyrolinkVR.Encode;
using PyrolinkVR.Platform;

namespace PyrolinkVR.Streamer.Gui;

public sealed partial class App : Application
{
    private readonly StreamerMode _mode;
    private readonly string? _startupError;
    private HostSessionService? _session;
    private TrayController? _tray;
    private IShutdownListener? _shutdown;

    public App()
        : this(StreamerMode.Tray)
    {
    }

    public App(StreamerMode mode, string? startupError = null)
    {
        _mode = mode;
        _startupError = startupError;
    }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (_startupError is not null)
        {
            desktop.MainWindow = AlreadyRunningDialog.Create(_startupError);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        // The session is created here, not by the window, because in tray mode it has to
        // outlive every window the user opens and closes.
        _session = new HostSessionService();
        _session.SetLogLevel(new GlobalStreamerSettingsStore().Load().LogLevel);

        // Logged here rather than in the window: in tray mode the window may never be created,
        // and a run with no diagnostics at all is the one case where the log matters most.
        // Console.Out is redirected to the log file by Program, so this reaches the file in
        // every mode and the terminal in window mode.
        _session.LogMessage += Console.WriteLine;

        // The installer signals this before replacing files. Stopping through the same path
        // as the tray's Quit item means an upgrade tears the session down properly instead
        // of killing a process mid-stream.
        _shutdown = ShutdownSignal.Listen(() =>
        {
            Console.WriteLine("shutdown requested by another process; stopping");
            Dispatcher.UIThread.Post(() => desktop.Shutdown());
        });

        var effectiveMode = _mode;
        if (effectiveMode == StreamerMode.Tray && !TrayHostDetector.IsTrayHostAvailable())
        {
            Console.WriteLine("no StatusNotifier host found on D-Bus; opening window instead of hiding in tray");
            effectiveMode = StreamerMode.Window;
        }

        switch (effectiveMode)
        {
            case StreamerMode.Window:
                desktop.MainWindow = new MainWindow(_session, startSession: _mode != StreamerMode.Window);
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                break;

            case StreamerMode.Console:
                // No window and no icon: the session runs until the process is signalled.
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                desktop.MainWindow = null;
                _session.Start(BuildHeadlessConfig());
                break;

            default:
                // Tray: the icon is the lifetime. Closing the window must not end the process,
                // so shutdown is explicit and only the tray's Quit item triggers it.
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                _tray = new TrayController(_session, startMinimized: true);
                _tray.QuitRequested += () => desktop.Shutdown();
                break;
        }

        desktop.ShutdownRequested += (_, e) =>
        {
            e.Cancel = false;
            _tray?.Dispose();
            _session?.Stop();
        };

        PosixSignalRegistration? sigTerm = null;
        if (!OperatingSystem.IsWindows())
        {
            sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                Dispatcher.UIThread.Post(() => desktop.Shutdown());
            });
        }

        desktop.Exit += (_, _) =>
        {
            sigTerm?.Dispose();
            _shutdown?.Dispose();
            _tray?.Dispose();
            _session?.Dispose();
        };

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// The configuration used when there is no window to read settings from.
    /// </summary>
    /// <remarks>
    /// It comes from the same profile store the window uses, so a headless run honours the
    /// user's saved settings rather than a second set of defaults.
    /// </remarks>
    internal static HostSessionConfig BuildHeadlessConfig(
        Func<HostSessionConfig?>? overrideReload = null,
        Func<ClientDeviceHint?, HostSessionConfig?>? overrideResolve = null)
    {
        var profiles = new HeadsetProfileStore();
        HostSessionConfig BuildForSettings(HeadsetProfileSettings settings, string? resolvedProfileKey = null) => new(
            settings.ToStreamerOptions(),
            System.Net.IPAddress.Any,
            BringUpHandshake.DefaultPort,
            AutoApprovePairing: settings.AutoApprovePairing,
            WaitIndefinitely: true,
            Continuous: true,
            ReloadConfig: () =>
            {
                if (overrideReload?.Invoke() is { } uiCfg) return uiCfg;
                profiles.Reload();
                return BuildForSettings(profiles.ResolveByKey(HeadsetProfileStore.DefaultKey).Settings);
            },
            ResolveConfigForClient: clientDevice =>
            {
                if (overrideResolve?.Invoke(clientDevice) is { } uiCfg) return uiCfg;
                profiles.Reload();
                var resolved = profiles.ResolveForHeadset(clientDevice, out var detectedKey);
                var resolvedKey = detectedKey ?? resolved.ProfileKey;
                Console.WriteLine($"  profile     {resolvedKey} ({HeadsetProfileStore.FormatSourceLabel(resolved.Source)})");
                return BuildForSettings(resolved.Settings, resolvedKey);
            },
            ResolvedProfileKey: resolvedProfileKey);

        return BuildForSettings(profiles.ResolveByKey(HeadsetProfileStore.DefaultKey).Settings);
    }
}

/// <summary>
/// The dialog shown when a second copy of the streamer is launched.
/// </summary>
/// <remarks>
/// A tray-resident app that silently refuses to start looks like a broken shortcut, so the
/// refusal is explained. It is a window rather than a tray balloon because the whole point
/// is that the user cannot find the existing icon.
/// </remarks>
internal static class AlreadyRunningDialog
{
    public static Window Create(string message) => Build(message);

    public static void Show(string message) => Build(message).Show();

    private static Window Build(string message)
    {
        var window = new Window
        {
            Title = "PyrolinkVR is already running",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = Brush.Parse("#0B1220"),
        };

        var ok = new Button
        {
            Content = "OK",
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(20, 6),
        };
        ok.Click += (_, _) => window.Close();

        window.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = "PyrolinkVR is already running",
                    FontSize = 17,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush.Parse("#F0F6FA"),
                },
                new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Brush.Parse("#9FB6CC"),
                },
                new TextBlock
                {
                    Text = "Look for the PyrolinkVR icon in the notification area, "
                         + "next to the clock. Double-click it to open the window.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Brush.Parse("#7EA2C0"),
                },
                ok,
            },
        };

        return window;
    }
}
