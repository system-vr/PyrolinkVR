using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PyrolinkVR.Codec;
using PyrolinkVR.Encode;
using PyrolinkVR.Platform;
using PyrolinkVR.Transport;

namespace PyrolinkVR.Streamer.Gui;

/// <summary>
/// Keeps the streamer resident in the notification area and drives the session from there.
/// </summary>
/// <remarks>
/// <para>
/// The streamer has to be running to accept a headset connection, so the default install
/// leaves it running with no window. That makes the tray icon the primary surface: it is
/// the only thing that says whether the streamer is listening, and the only way to quit.
/// </para>
/// <para>
/// The session is owned here rather than by <see cref="MainWindow"/>, because the window is
/// created and destroyed as the user opens and closes it while the session must outlive
/// both. <see cref="MainWindow"/> attaches to the same <see cref="HostSessionService"/>.
/// </para>
/// </remarks>
internal sealed class TrayController : IDisposable
{
    private readonly HostSessionService _session;
    private readonly ReleaseUpdateMonitor? _updateMonitor;
    private readonly TrayIcon _icon;
    private readonly NativeMenu _menu;
    private readonly NativeMenuItem _statusItem;
    private readonly NativeMenuItem _updateItem;
    private readonly NativeMenuItem _toggleItem;
    private readonly NativeMenuItem _autostartItem;
    private readonly NativeMenuItem _modeTrayItem;
    private readonly NativeMenuItem _modeWindowItem;
    private readonly NativeMenuItem _windowItem;
    private readonly NativeMenuItem _collectLogsItem;
    private ReleaseInfo? _availableRelease;
    private MainWindow? _window;
    private bool _stoppingSession;
    private bool _disposed;

    public TrayController(HostSessionService session, bool startMinimized, ReleaseUpdateMonitor? updateMonitor = null)
    {
        _session = session;
        _updateMonitor = updateMonitor;

        _statusItem = new NativeMenuItem("Starting...") { IsEnabled = false };
        _updateItem = new NativeMenuItem("Update available...");
        _updateItem.Click += (_, _) => OpenAvailableRelease();
        _toggleItem = new NativeMenuItem("Stop Broadcast");
        _toggleItem.Click += (_, _) => ToggleSession();
        _autostartItem = new NativeMenuItem("Start at login")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = AutoStart.IsEnabled(),
        };
        _autostartItem.Click += (_, _) => ToggleAutoStart();

        var currentMode = InstallSettings.Mode;
        _modeTrayItem = new NativeMenuItem("System tray (recommended)")
        {
            ToggleType = NativeMenuItemToggleType.Radio,
            IsChecked = currentMode == StartupMode.Tray,
        };
        _modeWindowItem = new NativeMenuItem("Normal window")
        {
            ToggleType = NativeMenuItemToggleType.Radio,
            IsChecked = currentMode == StartupMode.Window,
        };
        _modeTrayItem.Click += (_, _) => ChangeStartupMode(StartupMode.Tray);
        _modeWindowItem.Click += (_, _) => ChangeStartupMode(StartupMode.Window);

        var modeMenuItem = new NativeMenuItem("Startup mode")
        {
            Menu = new NativeMenu
            {
                Items =
                {
                    _modeTrayItem,
                    _modeWindowItem,
                },
            },
        };

        _windowItem = new NativeMenuItem("Open PyrolinkVR");
        _windowItem.Click += (_, _) => ShowWindow();

        _collectLogsItem = new NativeMenuItem("Collect logs...");
        _collectLogsItem.Click += (_, _) => CollectLogs();

        var quitItem = new NativeMenuItem("Quit");
        quitItem.Click += (_, _) => Quit();

        _menu = new NativeMenu
        {
            Items =
            {
                _statusItem,
                new NativeMenuItemSeparator(),
                _windowItem,
                _toggleItem,
                _collectLogsItem,
                _autostartItem,
                modeMenuItem,
                new NativeMenuItemSeparator(),
                quitItem,
            },
        };

        _icon = new TrayIcon
        {
            Icon = LoadIcon(),
            ToolTipText = "PyrolinkVR - starting",
            IsVisible = true,
            Menu = _menu,
        };

        // Left-click opens the window; the menu is the right-click path. This is what every
        // other tray-resident app does, and a left-click that only opened a menu would make
        // the window hard to find.
        _icon.Clicked += (_, _) => ShowWindow();

        _session.StatusChanged += OnStatusChanged;
        _session.PairRequested += OnPairRequested;
        _session.ConfirmSteamVrRestart = ConfirmSteamVrRestartFromTray;
        if (_updateMonitor is not null)
        {
            _updateMonitor.AvailableReleaseChanged += OnAvailableReleaseChanged;
            ApplyAvailableRelease(_updateMonitor.AvailableRelease);
        }
        ApplyStatus(_session.CurrentStatus);

        // The session is started here, not by the window, because the tray is the lifetime
        // and the window may never be opened at all.
        StartSession();

        if (!startMinimized)
            ShowWindow();
    }

    /// <summary>
    /// Starts the session using the user's saved profile.
    /// </summary>
    /// <remarks>
    /// The profile is read here rather than in the window so a tray-only run honours the
    /// settings the user last saved, instead of the compiled-in defaults.
    /// </remarks>
    private void StartSession()
    {
        if (_session.IsRunning)
            return;

        if (!CodecDevice.TryUseBuildTreeOutput())
        {
            _statusItem.Header = "Codec missing";
            _icon.ToolTipText = Truncate($"PyrolinkVR - {CodecDevice.MissingLibraryMessage}", 127);
            return;
        }

        if (_window?.CurrentSessionConfig is { } uiCfg)
        {
            _session.Start(uiCfg);
            return;
        }

        _session.Start(App.BuildHeadlessConfig(
            overrideReload: () => _window?.CurrentSessionConfig,
            overrideResolve: dev => _window?.ResolveConfigForConnectedClient(dev)));
    }

    /// <summary>Raised when the user asks to quit, after the session has been stopped.</summary>
    public event Action? QuitRequested;

    private static WindowIcon LoadIcon()
    {
        using var stream = AssetLoader.Open(new Uri("avares://PyrolinkVR/Assets/pyrolinkvr_logo_256.png"));
        return new WindowIcon(new Bitmap(stream));
    }

    private void OnStatusChanged(HostSessionStatus status) =>
        Dispatcher.UIThread.Post(() => ApplyStatus(status));

    private void OnPairRequested(DiscoveryPayload req) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            var hadWindow = _window is not null;
            ShowWindow();
            if (!hadWindow)
                _window?.ShowPairingRequest(req);
        });

    private bool ConfirmSteamVrRestartFromTray(string reason)
    {
        if (_disposed) return false;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (_disposed)
                {
                    tcs.TrySetResult(false);
                    return;
                }
                ShowWindow();
                if (_window is null)
                {
                    tcs.TrySetResult(false);
                    return;
                }
                tcs.TrySetResult(await _window.ConfirmSteamVrRestartAsync(reason));
            }
            catch
            {
                tcs.TrySetResult(false);
            }
        });
        return tcs.Task.GetAwaiter().GetResult();
    }

    private void ApplyStatus(HostSessionStatus status)
    {
        if (_disposed)
            return;

        var (summary, tooltip) = status.State switch
        {
            HostSessionState.WaitingForHeadset => ("Waiting for headset", "PyrolinkVR - waiting for headset"),
            HostSessionState.AwaitingPairing => ("Awaiting pairing approval", "PyrolinkVR - awaiting pairing approval"),
            HostSessionState.PreparingSteamVr => ("Preparing SteamVR...", "PyrolinkVR - preparing SteamVR"),
            HostSessionState.Streaming => (
                string.IsNullOrEmpty(status.HeadsetModel) ? "Streaming" : $"Streaming to {status.HeadsetModel}",
                string.IsNullOrEmpty(status.HeadsetModel)
                    ? "PyrolinkVR - streaming"
                    : $"PyrolinkVR - streaming to {status.HeadsetModel}"),
            HostSessionState.Faulted => ($"Error: {status.Summary}", $"PyrolinkVR - error: {status.Summary}"),
            HostSessionState.Stopping => ("Stopping...", "PyrolinkVR - stopping"),
            _ => ("Idle", "PyrolinkVR - idle"),
        };

        _statusItem.Header = summary;
        var fullTooltip = _availableRelease is not null
            ? $"{tooltip} · Update {_availableRelease.TagName} available"
            : tooltip;
        _icon.ToolTipText = Truncate(fullTooltip, 127);
        _toggleItem.Header = _session.IsRunning ? "Stop Broadcast" : "Start Broadcast";
    }

    /// <summary>
    /// The notification-area tooltip is capped by the shell; a long error message would be
    /// silently cut mid-word, so it is trimmed here with an ellipsis instead.
    /// </summary>
    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..(max - 1)] + "\u2026";

    private async void ToggleSession()
    {
        if (_disposed || _stoppingSession)
            return;

        if (_session.IsRunning)
        {
            _stoppingSession = true;
            _toggleItem.IsEnabled = false;
            try
            {
                await Task.Run(() => _session.Stop());
            }
            catch (Exception ex)
            {
                _window?.ReportTrayError($"Could not stop broadcast cleanly: {ex.Message}");
            }
            finally
            {
                _stoppingSession = false;
                if (!_disposed)
                {
                    _toggleItem.IsEnabled = true;
                    ApplyStatus(_session.CurrentStatus);
                }
            }
            return;
        }

        StartSession();
    }

    /// <summary>
    /// Writes a bundle for the session in progress and opens the folder, so a user who
    /// notices a problem can grab the logs without hunting through the window.
    /// </summary>
    /// <remarks>
    /// Runs off the UI thread: the capture blocks while the headset sends its log, and the
    /// tray menu must stay responsive even when the headset has stopped answering.
    /// </remarks>
    private async void CollectLogs()
    {
        if (_collectingLogs) return;
        _collectingLogs = true;
        _collectLogsItem.Header = "Collecting logs...";
        _collectLogsItem.IsEnabled = false;
        try
        {
            var bundle = await Task.Run(() => _session.CaptureSessionLogSnapshot());
            if (bundle is null)
            {
                _window?.ReportTrayError(
                    "No session is being recorded. Logs are collected while a headset is connected.");
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = bundle.Directory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _window?.ReportTrayError($"Could not collect logs: {ex.Message}");
        }
        finally
        {
            _collectingLogs = false;
            _collectLogsItem.Header = "Collect logs...";
            _collectLogsItem.IsEnabled = true;
        }
    }

    private bool _collectingLogs;

    private void ToggleAutoStart()
    {
        var enable = !AutoStart.IsEnabled();
        // The argument follows the installed mode, not a hard-coded --tray: a user who chose
        // "normal application window" at install time should get a window at login.
        var error = AutoStart.SetEnabled(enable, arguments: InstallSettings.ModeArgument);
        if (error is not null)
        {
            _autostartItem.IsChecked = AutoStart.IsEnabled();
            _window?.ReportTrayError($"Could not change the login start setting: {error}");
            return;
        }
        _autostartItem.IsChecked = enable;
    }

    private void ChangeStartupMode(StartupMode nextMode)
    {
        var error = InstallSettings.SetMode(nextMode);
        if (error is not null)
        {
            _window?.ReportTrayError($"Could not save startup mode: {error}");
            return;
        }

        _modeTrayItem.IsChecked = nextMode == StartupMode.Tray;
        _modeWindowItem.IsChecked = nextMode == StartupMode.Window;

        if (AutoStart.IsEnabled())
        {
            var autoErr = AutoStart.SetEnabled(true, arguments: InstallSettings.ModeArgumentFor(nextMode));
            if (autoErr is not null)
                _window?.ReportTrayError($"Updated startup mode, but failed to refresh login entry: {autoErr}");
        }
    }

    /// <summary>Shows the window, creating it on first use.</summary>
    public void ShowWindow()
    {
        if (_disposed)
            return;

        if (_window is null)
        {
            _window = new MainWindow(_session);
            _window.Closed += (_, _) => _window = null;
            _window.Show();
            return;
        }

        if (!_window.IsVisible)
            _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void OnAvailableReleaseChanged(ReleaseInfo? release) =>
        Dispatcher.UIThread.Post(() => ApplyAvailableRelease(release));

    private void ApplyAvailableRelease(ReleaseInfo? release)
    {
        if (_disposed)
            return;

        _availableRelease = release;
        var hasItem = _menu.Items.Contains(_updateItem);
        if (release is not null)
        {
            _updateItem.Header = OperatingSystem.IsWindows()
                ? $"Update available: {release.TagName} (Install...)"
                : $"Update available: {release.TagName} (GitHub)";
            if (!hasItem)
                _menu.Items.Insert(1, _updateItem);
        }
        else if (hasItem)
        {
            _menu.Items.Remove(_updateItem);
        }

        ApplyStatus(_session.CurrentStatus);
    }

    private void OpenAvailableRelease()
    {
        if (OperatingSystem.IsWindows())
        {
            ShowWindow();
            return;
        }

        var url = _availableRelease?.ReleaseUrl;
        if (!ReleaseUpdateChecker.IsAllowedReleaseUrl(url))
            url = ReleaseUpdateChecker.ReleasesPageUrl;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _window?.ReportTrayError($"Could not open GitHub Releases page: {ex.Message}");
        }
    }

    private async void Quit()
    {
        if (_stoppingSession)
            return;
        _stoppingSession = true;
        _toggleItem.IsEnabled = false;
        try
        {
            await Task.Run(() => _session.Stop());
        }
        catch
        {
            // Best-effort teardown on app quit; always proceed to exit.
        }
        finally
        {
            _stoppingSession = false;
        }
        QuitRequested?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _session.StatusChanged -= OnStatusChanged;
        _session.PairRequested -= OnPairRequested;
        if (_session.ConfirmSteamVrRestart == ConfirmSteamVrRestartFromTray)
            _session.ConfirmSteamVrRestart = null;
        if (_updateMonitor is not null)
            _updateMonitor.AvailableReleaseChanged -= OnAvailableReleaseChanged;
        _icon.IsVisible = false;
        _icon.Dispose();
    }
}
