using System.Reflection;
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
    private SteamVrDashboardOverlayService? _dashboardOverlay;
    private ReleaseUpdateMonitor? _updateMonitor;
    private IShutdownListener? _shutdown;

    internal ReleaseUpdateMonitor? UpdateMonitor => _updateMonitor;

    private readonly object _overlayLock = new();
    private HostTelemetrySnapshot? _lastTelemetry;
    private HostSessionStatus _lastStatus = new(HostSessionState.Idle, "Idle");
    private string? _overlayFeedback;
    private long _overlayFeedbackUntilMs;

    public void SetSteamVrDashboardEnabled(bool enabled)
    {
        _dashboardOverlay?.SetEnabled(enabled);
    }

    private DashboardTelemetrySnapshot BuildOverlaySnapshot()
    {
        lock (_overlayLock)
        {
            string? feedback = Environment.TickCount64 <= _overlayFeedbackUntilMs ? _overlayFeedback : null;
            bool streaming = _lastStatus.State == HostSessionState.Streaming;
            var t = _lastTelemetry;
            double cfgMbps = _session?.ConfiguredMbps ?? ((t is not null && t.ConfiguredMbps > 0) ? t.ConfiguredMbps : 450.0);
            var reprojMode = _session?.CurrentMotionReprojectionMode ?? MotionReprojectionMode.Auto;
            bool hudEnabled = _session?.HudOverlayEnabled ?? false;
            return new DashboardTelemetrySnapshot(
                StateText: _lastStatus.State.ToString(),
                IsStreaming: streaming,
                HeadsetName: _lastStatus.HeadsetModel ?? _lastStatus.ClientEndPoint ?? string.Empty,
                BatteryPercent: (t is not null && t.HeadsetBatteryPercent <= 100) ? t.HeadsetBatteryPercent : -1,
                BatteryCharging: t?.HeadsetBatteryCharging ?? false,
                Fps: t?.Fps ?? 0.0,
                MeanMbps: t?.MeanMbps ?? 0.0,
                ConfiguredMbps: cfgMbps,
                ActiveAbrMbps: (t is not null && t.ActiveAbrMbps > 0) ? t.ActiveAbrMbps : cfgMbps,
                EncodeMs: t?.EncodeMs ?? 0.0,
                DriverMs: t is not null ? (t.IsVr ? t.DriverMs : t.CaptureMs) : 0.0,
                UsesGpuEncode: t?.UsesGpuEncode ?? true,
                MotionReprojection: reprojMode,
                HudEnabled: hudEnabled,
                FeedbackMessage: feedback,
                BaseAbrMbps: (t is not null && t.BaseAbrMbps > 0) ? t.BaseAbrMbps : ((t is not null && t.ActiveAbrMbps > 0) ? t.ActiveAbrMbps : cfgMbps));
        }
    }

    private void SetOverlayFeedback(string message, int durationMs = 4000)
    {
        lock (_overlayLock)
        {
            _overlayFeedback = message;
            _overlayFeedbackUntilMs = Environment.TickCount64 + durationMs;
        }
    }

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
        var globalStore = new GlobalStreamerSettingsStore();
        var initialGlobal = globalStore.Load();
        var appVersion = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);
        _updateMonitor = new ReleaseUpdateMonitor(globalStore, appVersion, Console.WriteLine);
        _session.SetLogLevel(initialGlobal.LogLevel);
        _session.SetMotionReprojectionMode(initialGlobal.MotionReprojectionMode);
        _session.SetReprojectionBackend(initialGlobal.ReprojectionBackend);
        var defaultProfile = new HeadsetProfileStore().ResolveByKey(HeadsetProfileStore.DefaultKey).Settings;
        var initialCodec = PyrolinkVR.Video.VideoCodecCatalog.ParseOrDefault(
            !string.IsNullOrWhiteSpace(defaultProfile.VideoCodec) ? defaultProfile.VideoCodec : initialGlobal.VideoCodec);
        var initialWarp = FoveatedGeometry.ParseHardwareWarpMode(
            !string.IsNullOrWhiteSpace(defaultProfile.HardwareWarpMode) ? defaultProfile.HardwareWarpMode : initialGlobal.HardwareWarpMode);
        _session.SetVideoCodec(initialCodec);
        _session.SetHardwareWarpMode(initialWarp);
        _session.SyncInitialLiveState(defaultProfile.BitrateMbps, defaultProfile.HudOverlay, initialGlobal.MotionReprojectionMode);

        _session.TelemetryUpdated += snap =>
        {
            lock (_overlayLock)
            {
                _lastTelemetry = snap;
            }
        };
        _session.StatusChanged += status =>
        {
            lock (_overlayLock) { _lastStatus = status; }
        };

        var overlayRenderer = new SteamVrDashboardRenderer(
            onAdjustBitrate: deltaMbps =>
            {
                int next = Math.Clamp(_session.ConfiguredMbps + deltaMbps, 50, 4000);
                bool ok = _session.SetBitrateMbps(next, out var msg);
                SetOverlayFeedback(ok ? (msg ?? $"Bitrate target set to {next} Mbps") : (msg ?? "Could not change bitrate"));
            },
            onCycleMotionReprojection: () =>
            {
                var next = _session.CurrentMotionReprojectionMode switch
                {
                    MotionReprojectionMode.Off => MotionReprojectionMode.Auto,
                    MotionReprojectionMode.Auto => MotionReprojectionMode.On,
                    _ => MotionReprojectionMode.Off,
                };
                var updated = globalStore.Load() with { MotionReprojectionMode = next };
                globalStore.Save(updated);
                _session.GlobalSettings = updated;
                _session.SetMotionReprojectionMode(next);
                SetOverlayFeedback($"Motion Reprojection: {next}");
            },
            onToggleHud: () =>
            {
                bool next = !_session.HudOverlayEnabled;
                bool ok = _session.SetHudOverlay(next, out var msg);
                SetOverlayFeedback(ok ? (msg ?? (next ? "VR HUD Overlay: ON" : "VR HUD Overlay: OFF")) : (msg ?? "Could not toggle HUD"));
            },
            onExportLogs: () =>
            {
                SetOverlayFeedback("Capturing session log snapshot...");
                _ = Task.Run(() =>
                {
                    try
                    {
                        var bundle = _session.CaptureSessionLogSnapshot();
                        SetOverlayFeedback(bundle is not null
                            ? $"Logs saved: {Path.GetFileName(bundle.Directory)}"
                            : "No active session to snapshot");
                    }
                    catch (Exception ex)
                    {
                        SetOverlayFeedback($"Log snapshot failed: {ex.Message}");
                    }
                });
            },
            onDisconnect: () =>
            {
                if (_session.DisconnectClient())
                    SetOverlayFeedback("Disconnecting stream...");
                else
                    SetOverlayFeedback("No active stream to disconnect");
            });
        _dashboardOverlay = new SteamVrDashboardOverlayService(
            overlayRenderer,
            BuildOverlaySnapshot,
            initialGlobal.ShowInSteamVrDashboard,
            Console.WriteLine);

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
                _tray = new TrayController(_session, startMinimized: true, _updateMonitor);
                _tray.QuitRequested += () => desktop.Shutdown();
                break;
        }

        desktop.ShutdownRequested += (_, e) =>
        {
            e.Cancel = false;
            _updateMonitor?.Dispose();
            _updateMonitor = null;
            _dashboardOverlay?.Dispose();
            _dashboardOverlay = null;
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
            _updateMonitor?.Dispose();
            _updateMonitor = null;
            _dashboardOverlay?.Dispose();
            _dashboardOverlay = null;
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
            ResolvedProfileKey: resolvedProfileKey,
            HasExplicitProfileVideoCodec: !string.IsNullOrWhiteSpace(settings.VideoCodec),
            HasExplicitProfileHardwareWarpMode: !string.IsNullOrWhiteSpace(settings.HardwareWarpMode));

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
