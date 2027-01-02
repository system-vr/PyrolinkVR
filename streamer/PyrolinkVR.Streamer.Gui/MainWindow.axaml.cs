using System.Globalization;
using System.Net;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PyrolinkVR.Codec;
using PyrolinkVR.Encode;
using PyrolinkVR.Platform;
using PyrolinkVR.Protocol;
using PyrolinkVR.Transport;
using PyrolinkVR.Video;

namespace PyrolinkVR.Streamer.Gui;

internal sealed record ComboChoice(string? Id, string Label)
{
    public override string ToString() => Label;
}

internal sealed record GameChoice(int AppId, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One row in the session bundle list on the Logs tab.</summary>
internal sealed record BundleRow(SessionLogBundle Bundle, string KindGlyph, string DisplayName, string SizeText)
{
    public Avalonia.Media.IBrush HealthDotBrush => Bundle.Health?.Overall switch
    {
        HealthSeverity.Critical => Avalonia.Media.SolidColorBrush.Parse("#EF4444"),
        HealthSeverity.Warning => Avalonia.Media.SolidColorBrush.Parse("#F59E0B"),
        HealthSeverity.Info => Avalonia.Media.SolidColorBrush.Parse("#38BDF8"),
        HealthSeverity.Ok => Avalonia.Media.SolidColorBrush.Parse("#22C55E"),
        _ => Avalonia.Media.SolidColorBrush.Parse("#64748B"),
    };

    public string HealthDigest => Bundle.Health is null
        ? string.Empty
        : (Bundle.Health.Summary?.ToCompactDigest(Bundle.Health.Overall, Bundle.Health.Findings.Count)
           ?? (Bundle.Health.Findings.Count == 0 ? "Smooth" : $"{Bundle.Health.Findings.Count} issue(s)"));

    public string HealthTooltip => Bundle.Health?.ToManifestSummary() ?? "No health data";

    public override string ToString() => DisplayName;
}

internal sealed record BundleFindingLineVm(string Text, Avalonia.Media.IBrush Foreground);

public sealed partial class MainWindow : Window
{
    private const string AutoProfileSelectionKey = "__auto__";

    private readonly HostSessionService _session;
    private readonly bool _ownsSession;
    private readonly HeadsetProfileStore _profiles = new();
    private readonly GlobalStreamerSettingsStore _globalSettings = new();
    private readonly object _profileUiLock = new();
    private DiscoveryPayload? _pendingPairRequest;
    private volatile HostSessionConfig? _latestSessionConfig;
    private string _selectedProfileKey = AutoProfileSelectionKey;
    private string? _detectedHeadsetKey;
    private ResolvedHeadsetProfile? _loadedProfile;
    private bool _initializing;
    private bool _applyingProfile;
    private readonly LiveTuningTracker _liveTuning = new();
    private int _connectedEyeWidth;
    private int _connectedEyeHeight;
    private PyrolinkVR.Protocol.ControllerFamily _connectedControllerFamily = PyrolinkVR.Protocol.ControllerFamily.Generic;
    private int _connectedTargetFps;
    private int _activePeriphWidth;
    private int _activePeriphHeight;
    private int _activeFocusWidth;
    private int _activeFocusHeight;
    private FocusResolutionStatus _latestFocusStatus;
    private readonly bool[] _codecSupported = [true, true];
    private bool _codecAvailabilityProbed;
    private FocusQualityStatus _latestFocusQualityStatus;
    private PeripheralQualityStatus _latestPeriphQualityStatus;
    private bool _activeFoveatedStreaming;
    private ReleaseUpdateMonitor? _updateMonitor;
    private ReleaseInfo? _availableRelease;
    private bool _checkingUpdatesNow;
    private bool _installingUpdate;
    private CancellationTokenSource? _usbWatchCts;
    private UsbHeadsetDevice? _usbHeadsetDevice;
    private string? _dismissedUsbSerial;
    private bool _installingUsbApk;

    public MainWindow()
        : this(new HostSessionService(), ownsSession: true, startSession: true)
    {
    }

    /// <summary>
    /// Creates the window over a session owned by someone else, typically the tray icon.
    /// </summary>
    /// <param name="session">The session to display and control.</param>
    /// <remarks>
    /// The session outlives the window in tray mode: closing the window must leave the
    /// streamer listening, so the window must not dispose it. It also must not start it,
    /// because the tray already did.
    /// </remarks>
    public MainWindow(HostSessionService session, bool startSession = false)
        : this(session, ownsSession: false, startSession: startSession)
    {
    }

    private MainWindow(HostSessionService session, bool ownsSession, bool startSession)
    {
        _session = session;
        _ownsSession = ownsSession;
        _initializing = true;
        InitializeComponent();
        _session.HealthChanged += OnSessionHealthChanged;
        if (VoidHandColorCombo is not null)
        {
            VoidHandColorCombo.ItemsSource = VoidHandColorItems;
            VoidHandColorCombo.SelectedIndex = 1; // StealthCarbon
        }
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        if (ver is not null)
            VersionBadgeText.Text = $"LINK v{ver.Major}.{ver.Minor:00}";
        CodecDevice.TryUseBuildTreeOutput();

        _session.StatusChanged += OnSessionStatusChanged;
        _session.TelemetryUpdated += OnSessionTelemetryUpdated;
        _session.LiveStateChanged += OnSessionLiveStateChanged;
        _session.LogMessage += OnSessionLogMessage;
        _session.PairRequested += OnSessionPairRequested;
        _session.ConfirmSteamVrRestart ??= ConfirmSteamVrRestart;

        var micMeterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        micMeterTimer.Tick += (_, _) => UpdateMicLevelMeter();
        micMeterTimer.Start();
        Closed += (_, _) => micMeterTimer.Stop();

        PopulateAudioAndGameChoices();
        RefreshProfileCombo(AutoProfileSelectionKey);
        ApplyProfileSettingsToUi(_profiles.ResolveByKey(HeadsetProfileStore.DefaultKey), keepSelection: true);
        SyncControlsFromLiveSessionIfRunning();
        var savedGlobal = _globalSettings.Load();
        var savedCodec = NormalizeUiVideoCodec(
            PyrolinkVR.Video.VideoCodecCatalog.ParseOrDefault(savedGlobal.VideoCodec, PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave));
        if (_ownsSession)
        {
            _session.SetLogLevel(savedGlobal.LogLevel);
            _session.SetMotionReprojectionMode(savedGlobal.MotionReprojectionMode);
            _session.SetReprojectionBackend(savedGlobal.ReprojectionBackend);
            _session.SetVideoCodec(savedCodec);
        }
        LogLevelCombo.SelectedIndex = _session.LogLevel == StreamerLogLevel.Debug ? 1 : 0;
        MotionReprojectionModeCombo.SelectedIndex = (int)savedGlobal.MotionReprojectionMode;
        ReprojectionBackendCombo.SelectedIndex = Math.Clamp((int)savedGlobal.ReprojectionBackend, 0, 3);
        UpdateReprojectionMethodUi(savedGlobal.ReprojectionBackend);
        var activeCodec = _session.VideoCodec;
        SyncVideoCodecComboSelection(activeCodec);
        UpdateVideoCodecUi(activeCodec);
        RefreshVideoCodecAvailabilityAsync();
            LoadGlobalSettingsIntoControls();
        UpdateLabels();
        WireStandbyConfigHandlers();
        _initializing = false;

        if (Avalonia.Application.Current is App currentApp && currentApp.UpdateMonitor is { } updateMonitor)
        {
            _updateMonitor = updateMonitor;
            _updateMonitor.AvailableReleaseChanged += OnAvailableReleaseChanged;
            ApplyAvailableRelease(_updateMonitor.AvailableRelease);
        }

        Closing += OnWindowClosing;
        Closed += OnWindowClosed;

        StartUsbHeadsetWatcher();

        // Start LAN auto-broadcasting and handshake standby immediately when opened on the PC.
        if (startSession)
            StartSession();
        else if (_session.IsRunning)
            ApplySessionStatus(_session.CurrentStatus);
    }

    /// <summary>
    /// Hides the window instead of closing it when the streamer is tray-resident.
    /// </summary>
    /// <remarks>
    /// The streamer has to keep listening after the window is dismissed, so closing the
    /// window is a hide, not a shutdown. Quitting is the tray menu's job, and it is the only
    /// path that stops the session.
    /// </remarks>
    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        var desktop = Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime;

        // Never block OS shutdown/logout or explicit app termination; cancelling Close on
        // OSShutdown causes Wayland/X11 compositors (e.g. KDE Plasma) to abort shutdown.
        if (_ownsSession || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
        {
            if (e.CloseReason == WindowCloseReason.OSShutdown && desktop is not null)
                Dispatcher.UIThread.Post(() => desktop.Shutdown());
            return;
        }

        // Only hide to tray when running in explicit tray-lifetime mode (a tray icon exists).
        if (desktop is not null && desktop.ShutdownMode != ShutdownMode.OnExplicitShutdown)
            return;

        e.Cancel = true;
        Hide();
    }

    private void OnSessionLiveStateChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_initializing) return;
            _applyingProfile = true;
            try
            {
                int mbps = _session.ConfiguredMbps;
                if (Math.Abs(MbpsSlider.Value - mbps) >= 0.5)
                    MbpsSlider.Value = mbps;
                bool hud = _session.HudOverlayEnabled;
                if (HudOverlayToggle.IsChecked != hud)
                    HudOverlayToggle.IsChecked = hud;
                int reprojIdx = _session.CurrentMotionReprojectionMode switch
                {
                    MotionReprojectionMode.Off => 0,
                    MotionReprojectionMode.On => 2,
                    _ => 1,
                };
                if (MotionReprojectionModeCombo.SelectedIndex != reprojIdx)
                    MotionReprojectionModeCombo.SelectedIndex = reprojIdx;
                SyncVideoCodecComboSelection(_session.VideoCodec);
                UpdateVideoCodecUi(_session.VideoCodec);
                ApplyAudioOutputModeUi(_session.AudioOutputMode);
                UpdateLabels();
            }
            finally
            {
                _applyingProfile = false;
            }
            RefreshLatestSessionConfig();
            UpdateProfileBadge();
            UpdateSmoothToggleForWiredState();
        });
    }

    private void OnSessionHealthChanged(SessionHealthReport report) =>
        Dispatcher.UIThread.Post(() => ApplyHealthReport(report));

    private void OnSessionStatusChanged(HostSessionStatus status) =>
        Dispatcher.UIThread.Post(() => ApplySessionStatus(status));

    private void OnSessionTelemetryUpdated(HostTelemetrySnapshot snap) =>
        Dispatcher.UIThread.Post(() => ApplyTelemetry(snap));

    private void OnSessionLogMessage(string line) =>
        Dispatcher.UIThread.Post(() => AppendLog(line));

    private void OnSessionPairRequested(DiscoveryPayload req) =>
        Dispatcher.UIThread.Post(() => ShowPairingRequest(req));

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _session.HealthChanged -= OnSessionHealthChanged;
        _session.StatusChanged -= OnSessionStatusChanged;
        _session.TelemetryUpdated -= OnSessionTelemetryUpdated;
        _session.LiveStateChanged -= OnSessionLiveStateChanged;
        _session.LogMessage -= OnSessionLogMessage;
        _session.PairRequested -= OnSessionPairRequested;
        if (_session.ConfirmSteamVrRestart == ConfirmSteamVrRestart)
            _session.ConfirmSteamVrRestart = null;
        if (_updateMonitor is not null)
            _updateMonitor.AvailableReleaseChanged -= OnAvailableReleaseChanged;
        try { _usbWatchCts?.Cancel(); } catch { }
        try { _usbWatchCts?.Dispose(); } catch { }
        _usbWatchCts = null;
        if (_ownsSession)
            _session.Dispose();
    }

    /// <summary>Surfaces a tray-side failure in the window's log.</summary>
    internal void ReportTrayError(string message) => LogLine($"  error       {message}");

    /// <summary>
    /// Asks the user before the streamer restarts SteamVR.
    /// </summary>
    /// <remarks>
    /// Called from the session's worker thread, so it posts to the UI thread and awaits the
    /// modal dialog asynchronously without blocking the Avalonia Dispatcher loop. If the main
    /// window is hidden in tray mode it is brought forward first so the dialog is visible.
    /// </remarks>
    private bool ConfirmSteamVrRestart(string reason)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            var frame = new Avalonia.Threading.DispatcherFrame();
            var result = false;
            _ = AskUserAsync(reason).ContinueWith(t =>
            {
                result = t.IsCompletedSuccessfully && t.Result;
                frame.Continue = false;
            }, TaskScheduler.Default);
            Dispatcher.UIThread.PushFrame(frame);
            return result;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                tcs.TrySetResult(await AskUserAsync(reason));
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task.GetAwaiter().GetResult();
    }

    internal Task<bool> ConfirmSteamVrRestartAsync(string reason) => AskUserAsync(reason);

    private async Task<bool> AskUserAsync(string reason)
    {
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();

        var result = false;
        var dialog = new Window
        {
            Title = "Restart SteamVR?",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#0B1220"),
        };

        var restart = new Button { Content = "Restart SteamVR", Padding = new Thickness(16, 6), IsDefault = true };
        var skip = new Button { Content = "Keep it running (8s)", Padding = new Thickness(16, 6), IsCancel = true };
        restart.Click += (_, _) => { result = true; dialog.Close(); };
        skip.Click += (_, _) => { result = false; dialog.Close(); };

        // Never block the session thread indefinitely while the user is wearing the headset:
        // default to "Keep it running" after 8 seconds so the stream can resume immediately.
        var remainSec = 8;
        var autoClose = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        autoClose.Tick += (_, _) =>
        {
            remainSec--;
            if (remainSec <= 0)
            {
                autoClose.Stop();
                result = false;
                dialog.Close();
            }
            else
            {
                skip.Content = $"Keep it running ({remainSec}s)";
            }
        };
        dialog.Closed += (_, _) => autoClose.Stop();
        autoClose.Start();

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = "Restart SteamVR?",
                    FontSize = 17,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush.Parse("#F0F6FA"),
                },
                new TextBlock
                {
                    Text = reason,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Brush.Parse("#9FB6CC"),
                },
                new TextBlock
                {
                    Text = "Restarting closes whatever is currently running in SteamVR. "
                         + "Keeping it running may leave the headset image distorted.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Brush.Parse("#7EA2C0"),
                },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { skip, restart },
                },
            },
        };

        await dialog.ShowDialog(this);
        return result;
    }

    private void WireStandbyConfigHandlers()
    {
        void Refresh()
        {
            if (_initializing || _applyingProfile) return;
            RefreshLatestSessionConfig();
            ApplyControlLockState();
            UpdateProfileBadge();
        }
        void RestartIfAutoApproveChanged()
        {
            if (_initializing || _applyingProfile) return;
            Refresh();
            if (_session.CurrentStatus.State == HostSessionState.WaitingForHeadset)
            {
                _session.Stop();
                StartSession(clearLog: false);
            }
        }

        void OnAudioSelectionChanged(bool isMicSink)
        {
            Refresh();
            if (_initializing || _applyingProfile || !_session.IsRunning) return;
            var id = ((isMicSink ? MicTargetCombo : AudioOutputCombo).SelectedItem as ComboChoice)?.Id;
            var matched = isMicSink
                ? _liveTuning.TryCreateMicTargetCommand(id, out var cmd)
                : _liveTuning.TryCreateAudioOutputCommand(id, out cmd);
            if (matched)
            {
                _session.ApplyLiveCommand(cmd, out var summary);
                if (!string.IsNullOrWhiteSpace(summary))
                    AppendLog(summary);
            }
        }

        FoveatedStreamingToggle.IsCheckedChanged += (_, _) => Refresh();
        AudioOutputCombo.SelectionChanged += (_, _) => OnAudioSelectionChanged(isMicSink: false);
        MicTargetCombo.SelectionChanged += (_, _) => OnAudioSelectionChanged(isMicSink: true);
        AutoApproveToggle.IsCheckedChanged += (_, _) => RestartIfAutoApproveChanged();
    }

    private void PopulateAudioAndGameChoices()
    {
        var endpoints = AudioBackendFactory.ListOutputDevices();

        var outChoices = new List<ComboChoice> { new(null, "Default Playback Device") };
        foreach (var ep in endpoints)
        {
            var tag = ep.IsDefault ? " (Default)" : string.Empty;
            outChoices.Add(new ComboChoice(ep.Id, ep.Name + tag));
        }
        AudioOutputCombo.ItemsSource = outChoices;
        AudioOutputCombo.SelectedIndex = 0;

        var micChoices = new List<ComboChoice> { new(null, "Disabled (No Virtual Mic Sink)") };
        foreach (var ep in endpoints)
        {
            var tag = ep.IsVirtualMicSink ? " [Virtual Mic]" : string.Empty;
            micChoices.Add(new ComboChoice(ep.Id, ep.Name + tag));
        }
        MicTargetCombo.ItemsSource = micChoices;
        MicTargetCombo.SelectedIndex = 0;

        var games = SteamGameLibrary.DiscoverInstalledGames();
        var gameChoices = new List<GameChoice>();
        foreach (var g in games)
            gameChoices.Add(new GameChoice(g.AppId, $"{g.Name} ({g.AppId})"));
        if (gameChoices.Count == 0)
            gameChoices.Add(new GameChoice(0, "No Steam apps discovered"));
        GameCombo.ItemsSource = gameChoices;
        GameCombo.SelectedIndex = 0;
        LaunchGameButton.IsEnabled = games.Count > 0;
    }

    private void OnSliderChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        UpdateLabels();
        if (_initializing || _applyingProfile) return;
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        if (!_session.IsRunning) return;
        if (ReferenceEquals(sender, MbpsSlider))
        {
            if (_liveTuning.TryCreateBitrateCommand(MbpsSlider.Value, out _))
                _session.SetBitrateMbps((int)Math.Round(MbpsSlider.Value), out _);
        }
        else if (ReferenceEquals(sender, PeriphSlider) && PeriphRow.IsEnabled)
        {
            if (_liveTuning.TryCreatePeripheralCommand(PeriphSlider.Value, out var cmd))
                _session.ApplyLiveCommand(cmd, out _);
        }
        else if (ReferenceEquals(sender, FocusMultSlider) && FocusMultRow.IsEnabled)
        {
            if (_liveTuning.TryCreateFocusMultCommand(FocusMultSlider.Value, out var cmd))
                _session.ApplyLiveCommand(cmd, out _);
        }
        else if (ReferenceEquals(sender, FocusXSlider) && FocusXRow.IsEnabled)
        {
            if (_liveTuning.TryCreateFocusXCommand(FocusXSlider.Value, out var cmd))
                _session.ApplyLiveCommand(cmd, out _);
        }
        else if (ReferenceEquals(sender, FocusYSlider) && FocusYRow.IsEnabled)
        {
            if (_liveTuning.TryCreateFocusYCommand(FocusYSlider.Value, out var cmd))
                _session.ApplyLiveCommand(cmd, out _);
        }
        else if (ReferenceEquals(sender, FocusQualitySlider) && FocusQualityRow.IsEnabled)
        {
            if (_liveTuning.TryCreateFocusQualityCommand(FocusQualitySlider.Value, out var cmd))
                _session.ApplyLiveCommand(cmd, out _);
        }
        else if (ReferenceEquals(sender, HapticsSlider) && HapticsRow.IsEnabled)
        {
            if (_liveTuning.TryCreateHapticsCommand(HapticsSlider.Value, out var cmd))
                _session.ApplyLiveCommand(cmd, out _);
        }
        else if (ReferenceEquals(sender, MicGainSlider) && MicGainRow.IsEnabled)
        {
            if (_liveTuning.TryCreateMicGainCommand(MicGainSlider.Value, out var cmd))
                _session.ApplyLiveCommand(cmd, out _);
        }
    }

    private HandTrackingMode SelectedHandTrackingMode() => (HandTrackingCombo?.SelectedIndex ?? 0) switch
    {
        1 => HandTrackingMode.ControllerFingers,
        2 => HandTrackingMode.HandsAndControllers,
        3 => HandTrackingMode.LighthouseCameraFingers,
        _ => HandTrackingMode.Off,
    };

    private static int HandTrackingModeToIndex(HandTrackingMode mode) =>
        HeadsetProfileSettings.SanitizeHandTrackingMode(mode) switch
        {
            HandTrackingMode.ControllerFingers => 1,
            HandTrackingMode.HandsAndControllers => 2,
            HandTrackingMode.LighthouseCameraFingers => 3,
            _ => 0,
        };

    private sealed record VoidHandColorItem(VoidHandColor Value, string Name, Avalonia.Media.IBrush SwatchBrush);

    private static readonly VoidHandColorItem[] VoidHandColorItems =
    {
        new(VoidHandColor.ClassicWhite,  "Classic White",  Avalonia.Media.SolidColorBrush.Parse("#E2E6EC")),
        new(VoidHandColor.StealthCarbon, "Stealth Carbon", Avalonia.Media.SolidColorBrush.Parse("#2B3038")),
        new(VoidHandColor.CyberpunkCyan, "Cyberpunk Cyan", Avalonia.Media.SolidColorBrush.Parse("#1FB8D8")),
        new(VoidHandColor.AmberGold,     "Amber Gold",     Avalonia.Media.SolidColorBrush.Parse("#D9942A")),
        new(VoidHandColor.Crimson,       "Crimson",        Avalonia.Media.SolidColorBrush.Parse("#C4252B")),
        new(VoidHandColor.Emerald,       "Emerald",        Avalonia.Media.SolidColorBrush.Parse("#1FA35C")),
        new(VoidHandColor.LightSkin,     "Light Skin",     Avalonia.Media.SolidColorBrush.Parse("#E0B49B")),
        new(VoidHandColor.MediumSkin,    "Medium Skin",    Avalonia.Media.SolidColorBrush.Parse("#B07B5B")),
        new(VoidHandColor.DeepSkin,      "Deep Skin",      Avalonia.Media.SolidColorBrush.Parse("#6B422E")),
    };

    private sealed record HealthFindingRowVm(
        string Code,
        string Title,
        string Detail,
        string? Recommendation,
        bool HasRecommendation,
        string? ActionId,
        string? ActionLabel,
        bool HasAction,
        Avalonia.Media.IBrush AccentBrush);

    private void OnHealthPillClick(object? sender, RoutedEventArgs e)
    {
        if (HealthDrawer is not null)
            HealthDrawer.IsVisible = !HealthDrawer.IsVisible;
    }

    private void OnHealthDismissClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string code })
            _session.DismissHealthFinding(code);
    }

    private void OnHealthActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string actionId }) return;
        if (actionId == "lower_bitrate_15pct" && MbpsSlider is not null)
        {
            MbpsSlider.Value = Math.Max(MbpsSlider.Minimum, Math.Round(MbpsSlider.Value * 0.85));
        }
        else if (actionId == "open_logs_tab")
        {
            if (HealthDrawer is not null) HealthDrawer.IsVisible = false;
            SelectTab("logs");
        }
        else if (actionId == "restart_steamvr")
        {
            if (HealthDrawer is not null) HealthDrawer.IsVisible = false;
            _session.RequestSteamVrRestart();
        }
    }

    private void ApplyHealthReport(SessionHealthReport report)
    {
        if (HealthPillButton is not null)
        {
            HealthPillButton.BorderBrush = report.Overall switch
            {
                HealthSeverity.Critical => Avalonia.Media.SolidColorBrush.Parse("#EF4444"),
                HealthSeverity.Warning => Avalonia.Media.SolidColorBrush.Parse("#F59E0B"),
                HealthSeverity.Info => Avalonia.Media.SolidColorBrush.Parse("#38BDF8"),
                _ => Avalonia.Media.SolidColorBrush.Parse("#1E293B"),
            };
        }
        if (HealthPillDot is not null)
        {
            HealthPillDot.Fill = report.Overall switch
            {
                HealthSeverity.Critical => Avalonia.Media.SolidColorBrush.Parse("#EF4444"),
                HealthSeverity.Warning => Avalonia.Media.SolidColorBrush.Parse("#F59E0B"),
                HealthSeverity.Info => Avalonia.Media.SolidColorBrush.Parse("#38BDF8"),
                _ => Avalonia.Media.SolidColorBrush.Parse("#22C55E"),
            };
        }
        if (HealthPillText is not null)
        {
            HealthPillText.Text = report.Findings.Count == 0
                ? "Health: OK"
                : $"Health: {report.Findings.Count} {report.Overall}";
        }
        if (HealthDrawerEmptyText is not null)
            HealthDrawerEmptyText.IsVisible = report.Findings.Count == 0;
        if (HealthFindingsList is not null)
        {
            HealthFindingsList.ItemsSource = report.Findings.Select(f => new HealthFindingRowVm(
                f.Code,
                f.Title,
                f.Detail,
                f.Recommendation,
                !string.IsNullOrWhiteSpace(f.Recommendation),
                f.ActionId,
                f.ActionLabel,
                !string.IsNullOrWhiteSpace(f.ActionId) && !string.IsNullOrWhiteSpace(f.ActionLabel),
                f.Severity switch
                {
                    HealthSeverity.Critical => Avalonia.Media.SolidColorBrush.Parse("#EF4444"),
                    HealthSeverity.Warning => Avalonia.Media.SolidColorBrush.Parse("#F59E0B"),
                    HealthSeverity.Info => Avalonia.Media.SolidColorBrush.Parse("#38BDF8"),
                    _ => Avalonia.Media.SolidColorBrush.Parse("#22C55E"),
                })).ToArray();
        }
    }

    private void OnVoidHandColorChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (VoidHandColorCombo is null || _initializing || _applyingProfile) return;
        if (VoidHandColorCombo.SelectedItem is not VoidHandColorItem item) return;
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        if (_session.IsRunning && _liveTuning.TryCreateVoidHandColorCommand(item.Value, out var cmd))
        {
            _session.ApplyLiveCommand(cmd, out _);
        }
    }

    private void OnHandTrackingModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (HandTrackingCombo is null || _initializing || _applyingProfile) return;
        var mode = SelectedHandTrackingMode();
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        WriteHandTrackingDriverConfig(mode);
        if (HandTrackingRestartBanner is not null)
        {
            var streamingActive = _session.CurrentStatus.State is HostSessionState.PreparingSteamVr or HostSessionState.Streaming;
            HandTrackingRestartBanner.IsVisible = _session.IsRunning && streamingActive &&
                mode is HandTrackingMode.HandsAndControllers or HandTrackingMode.LighthouseCameraFingers;
        }
        if (_session.IsRunning && HandTrackingRow.IsEnabled)
        {
            if (_liveTuning.TryCreateHandTrackingCommand(mode, out var cmd))
                _session.ApplyLiveCommand(cmd, out _);
        }
    }

    private StreamerLogLevel SelectedLogLevel =>
        LogLevelCombo?.SelectedIndex == 1 ? StreamerLogLevel.Debug : StreamerLogLevel.Info;

    private void OnHudOverlayChanged(object? sender, RoutedEventArgs e)
    {
        if (HudOverlayToggle is null || _initializing || _applyingProfile) return;
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        var on = HudOverlayToggle.IsChecked == true;
        _session.SetHudOverlay(on, out _);
    }

    private void OnSharpnessOptionChanged(object? sender, RoutedEventArgs e)
    {
        if (CompositorFilterToggle is null || ClientLumaSharpenToggle is null || _initializing || _applyingProfile) return;
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        if (!_session.IsRunning) return;
        var comp = CompositorFilterToggle.IsChecked == true ? "on" : "off";
        var luma = ClientLumaSharpenToggle.IsChecked == true ? "on" : "off";
        _session.ApplyLiveCommand($"sharpness {comp} {luma}", out _);
    }

    private void OnSmoothJitterBufferChanged(object? sender, RoutedEventArgs e)
    {
        if (SmoothJitterBufferToggle is null || _initializing || _applyingProfile) return;
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        if (!_session.IsRunning) return;
        var on = SmoothJitterBufferToggle.IsChecked == true;
        _session.ApplyLiveCommand(on ? "smooth on" : "smooth off", out _);
    }

    private void OnMotionBitrateChanged(object? sender, RoutedEventArgs e)
    {
        if (MotionBitrateToggle is null || _initializing || _applyingProfile) return;
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        if (!_session.IsRunning) return;
        var on = MotionBitrateToggle.IsChecked == true;
        _session.ApplyLiveCommand(on ? "motion on" : "motion off", out _);
    }

    private void OnAdaptiveBitrateChanged(object? sender, RoutedEventArgs e)
    {
        if (AdaptiveBitrateToggle is null || _initializing || _applyingProfile) return;
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        ApplyControlLockState();
        if (!_session.IsRunning) return;
        var on = AdaptiveBitrateToggle.IsChecked == true;
        _session.ApplyLiveCommand(on ? "abr on" : "abr off", out _);
    }

    private void OnDynamicPeriphChanged(object? sender, RoutedEventArgs e)
    {
        if (DynamicPeriphToggle is null || _initializing || _applyingProfile) return;
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        if (!_session.IsRunning) return;
        var on = DynamicPeriphToggle.IsChecked == true;
        _session.ApplyLiveCommand(on ? "dynperiph on" : "dynperiph off", out _);
    }

    private void OnGpuGovernorChanged(object? sender, RoutedEventArgs e)
    {
        if (GpuGovernorToggle is null || _initializing || _applyingProfile) return;
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        if (!_session.IsRunning) return;
        var on = GpuGovernorToggle.IsChecked == true;
        _session.ApplyLiveCommand(on ? "gpugov on" : "gpugov off", out _);
    }

    private void OnConditionalReplenishmentChanged(object? sender, RoutedEventArgs e)
    {
        if (ConditionalReplenishmentToggle is null || _initializing || _applyingProfile) return;
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        if (!_session.IsRunning) return;
        var on = ConditionalReplenishmentToggle.IsChecked == true;
        _session.ApplyLiveCommand(on ? "cr on" : "cr off", out _);
    }

    private void OnChroma444Changed(object? sender, RoutedEventArgs e)
    {
        if (Chroma444Toggle is null || _initializing || _applyingProfile) return;
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        if (!_session.IsRunning) return;
        var on = Chroma444Toggle.IsChecked == true;
        _session.ApplyLiveCommand(on ? "chroma444 on" : "chroma444 off", out _);
    }

    private void OnFocusCdf97Changed(object? sender, RoutedEventArgs e)
    {
        if (FocusCdf97Toggle is null || _initializing || _applyingProfile) return;
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        if (!_session.IsRunning) return;
        var on = FocusCdf97Toggle.IsChecked == true;
        _session.ApplyLiveCommand(on ? "focuscdf97 on" : "focuscdf97 off", out _);
    }

    private void OnLogLevelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (LogLevelCombo is null || _initializing) return;
        var level = SelectedLogLevel;
        UpdateGlobalSettings(s => s with { LogLevel = level });
        _session.SetLogLevel(level);
    }

    private void OnMotionReprojectionModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (MotionReprojectionModeCombo is null || _initializing || _applyingProfile) return;
        var mode = MotionReprojectionModeCombo.SelectedIndex switch
        {
            0 => MotionReprojectionMode.Off,
            2 => MotionReprojectionMode.On,
            _ => MotionReprojectionMode.Auto,
        };
        UpdateGlobalSettings(s => s with { MotionReprojectionMode = mode });
        _session.SetMotionReprojectionMode(mode);
    }

    private static PyrolinkVR.Video.VideoCodecId NormalizeUiVideoCodec(PyrolinkVR.Video.VideoCodecId codec) => codec switch
    {
        PyrolinkVR.Video.VideoCodecId.PyroWave => PyrolinkVR.Video.VideoCodecId.PyroWave,
        _ => PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave,
    };

    private static int VideoCodecToIndex(PyrolinkVR.Video.VideoCodecId codec) =>
        NormalizeUiVideoCodec(codec) == PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave ? 1 : 0;

    private ComboBoxItem? GetVideoCodecItem(PyrolinkVR.Video.VideoCodecId codec) =>
        NormalizeUiVideoCodec(codec) == PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave
            ? VideoCodecHybridItem
            : VideoCodecPyroWaveItem;

    private void SyncVideoCodecComboSelection(PyrolinkVR.Video.VideoCodecId codec)
    {
        if (VideoCodecCombo is null) return;
        var normalized = NormalizeUiVideoCodec(codec);
        var targetCodec = (normalized != PyrolinkVR.Video.VideoCodecId.PyroWave &&
                           _codecAvailabilityProbed &&
                           !_codecSupported[VideoCodecToIndex(normalized)])
            ? PyrolinkVR.Video.VideoCodecId.PyroWave
            : normalized;
        var targetIdx = VideoCodecToIndex(targetCodec);
        var prevApplying = _applyingProfile;
        _applyingProfile = true;
        try
        {
            var targetItem = GetVideoCodecItem(targetCodec);
            if (targetItem is not null && !ReferenceEquals(VideoCodecCombo.SelectedItem, targetItem))
                VideoCodecCombo.SelectedItem = targetItem;
            if (VideoCodecCombo.SelectedIndex != targetIdx)
                VideoCodecCombo.SelectedIndex = targetIdx;
        }
        finally
        {
            _applyingProfile = prevApplying;
        }
    }

    private void ApplyCodecItemAvailability(ComboBoxItem? item, string baseLabel, bool supported, string supportedTooltip)
    {
        if (item is null) return;
        item.IsEnabled = supported;
        item.Content = supported ? baseLabel : $"{baseLabel} (Unsupported)";
        ToolTip.SetShowOnDisabled(item, true);
        ToolTip.SetTip(item, supported
            ? supportedTooltip
            : $"{baseLabel} hardware encoding is not supported by this PC's GPU.");
    }

    private void RefreshVideoCodecAvailabilityAsync()
    {
        _ = Task.Run(() =>
        {
            bool hybridOk = PyrolinkVR.Encode.Codecs.VideoEncoderFactory.IsSupportedOnThisMachine(PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave);
            Dispatcher.UIThread.Post(() => ApplyVideoCodecAvailability(hybridOk));
        });
    }

    private void ApplyVideoCodecAvailability(bool hybridOk)
    {
        _codecSupported[0] = true;
        _codecSupported[1] = hybridOk;
        _codecAvailabilityProbed = true;

        ApplyCodecItemAvailability(VideoCodecHybridItem, "Hybrid (Default)", hybridOk,
            "Parallel Hybrid Foveated mode: 10-bit HEVC periphery (View 0) + intra-frame PyroWave focus (Views 2 & 3).");

        var activeCodec = NormalizeUiVideoCodec(_session.VideoCodec);
        if (activeCodec != PyrolinkVR.Video.VideoCodecId.PyroWave && !hybridOk)
        {
            _session.SetVideoCodec(PyrolinkVR.Video.VideoCodecId.PyroWave);
            activeCodec = _session.VideoCodec;
        }
        SyncVideoCodecComboSelection(activeCodec);
        UpdateVideoCodecUi(activeCodec);
    }

    private void OnVideoCodecChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (VideoCodecCombo is null || _initializing || _applyingProfile) return;
        var codec = VideoCodecCombo.SelectedIndex == 1
            ? PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave
            : PyrolinkVR.Video.VideoCodecId.PyroWave;
        if (codec != PyrolinkVR.Video.VideoCodecId.PyroWave &&
            _codecAvailabilityProbed &&
            !_codecSupported[VideoCodecToIndex(codec)])
        {
            SyncVideoCodecComboSelection(_session.VideoCodec);
            return;
        }
        _session.SetVideoCodec(codec);
        var effectiveCodec = _session.VideoCodec;
        if (effectiveCodec != codec)
        {
            if (codec != PyrolinkVR.Video.VideoCodecId.PyroWave)
            {
                var idx = VideoCodecToIndex(codec);
                _codecSupported[idx] = false;
                var baseLabel = PyrolinkVR.Video.VideoCodecCatalog.GetCapabilities(codec).DisplayName;
                ApplyCodecItemAvailability(GetVideoCodecItem(codec), baseLabel, supported: false, string.Empty);
            }
            SyncVideoCodecComboSelection(effectiveCodec);
            return;
        }
        var configStr = PyrolinkVR.Video.VideoCodecCatalog.ToConfigString(effectiveCodec);
        UpdateGlobalSettings(s => s with { VideoCodec = configStr });
        UpdateVideoCodecUi(effectiveCodec);
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
    }

    private void UpdateVideoCodecUi(PyrolinkVR.Video.VideoCodecId codec)
    {
        var isPyroWave = codec == PyrolinkVR.Video.VideoCodecId.PyroWave;
        var hasPyroWaveFocus = isPyroWave || codec == PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave;
        if (Chroma444Row is not null)
        {
            Chroma444Row.IsEnabled = hasPyroWaveFocus;
            Chroma444Row.Opacity = hasPyroWaveFocus ? 1.0 : 0.45;
        }
        if (FocusCdf97Row is not null)
        {
            FocusCdf97Row.IsEnabled = hasPyroWaveFocus;
            FocusCdf97Row.Opacity = hasPyroWaveFocus ? 1.0 : 0.45;
        }
        if (ConditionalReplenishmentRow is not null)
        {
            ConditionalReplenishmentRow.IsEnabled = hasPyroWaveFocus;
            ConditionalReplenishmentRow.Opacity = hasPyroWaveFocus ? 1.0 : 0.45;
        }
        if (DynamicPeriphRow is not null)
        {
            DynamicPeriphRow.IsEnabled = isPyroWave;
            DynamicPeriphRow.Opacity = isPyroWave ? 1.0 : 0.45;
        }
        if (FocusQualityRow is not null)
        {
            FocusQualityRow.IsEnabled = hasPyroWaveFocus;
            FocusQualityRow.Opacity = hasPyroWaveFocus ? 1.0 : 0.45;
        }
        if (VideoCodecHintText is not null)
        {
            VideoCodecHintText.Text = NormalizeUiVideoCodec(codec) == PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave
                ? "Parallel Hybrid (default): 10-bit HEVC periphery + intra-frame PyroWave focus; switches live."
                : "PyroWave: pure intra-frame GPU wavelet codec with progressive loss resilience; switches live.";
        }
        if (!_initializing)
        {
            ApplyControlLockState();
            UpdateFoveatedResolutionBadge();
        }
    }

    private void OnReprojectionBackendChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ReprojectionBackendCombo is null || _initializing) return;
        var backend = ReprojectionBackendCombo.SelectedIndex switch
        {
            1 => ReprojectionBackend.OpenXrSpaceWarp,
            2 => ReprojectionBackend.OpticalFlow,
            3 => ReprojectionBackend.HalfRateLock,
            _ => ReprojectionBackend.Auto,
        };
        UpdateGlobalSettings(s => s with { ReprojectionBackend = backend });
        _session.SetReprojectionBackend(backend);
        UpdateReprojectionMethodUi(backend);
    }

    private void UpdateReprojectionMethodUi(ReprojectionBackend backend)
    {
        if (MotionReprojectionMethodHint is not null)
        {
            MotionReprojectionMethodHint.Text = backend switch
            {
                ReprojectionBackend.OpenXrSpaceWarp => "Method: OpenXR SpaceWarp (Headset)",
                ReprojectionBackend.OpticalFlow => "Method: Optical Flow (Headset)",
                ReprojectionBackend.HalfRateLock => "Method: Half-Rate Lock (ATW Only)",
                _ => "Method: Auto (configure in Advanced > Reprojection Backend)",
            };
        }
    }

    /// <summary>
    /// Applies a change to the persisted global settings and pushes the result into the
    /// session, so the collector picks up the new options on the next session.
    /// </summary>
    /// <remarks>
    /// Read-modify-write rather than saving a fresh record: the settings file holds several
    /// independent options, and saving a record built from one control would reset the rest
    /// to their defaults.
    /// </remarks>
    private void UpdateGlobalSettings(Func<GlobalStreamerSettings, GlobalStreamerSettings> change)
    {
        var updated = _globalSettings.Update(change);
        _session.GlobalSettings = updated;
        UpdateAdvancedModifiedIndicator();
    }

    private void OnCollectSessionLogsChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        UpdateGlobalSettings(s => s with { AutoCollectSessionLogs = CollectSessionLogsToggle.IsChecked == true });
    }

    private void OnSteamVrDashboardTrayChanged(object? sender, RoutedEventArgs e)
    {
        if (SteamVrDashboardTrayToggle is null || _initializing) return;
        bool enabled = SteamVrDashboardTrayToggle.IsChecked == true;
        UpdateGlobalSettings(s => s with { ShowInSteamVrDashboard = enabled });
        if (Avalonia.Application.Current is App app)
            app.SetSteamVrDashboardEnabled(enabled);
    }

    private void OnAvailableReleaseChanged(ReleaseInfo? release) =>
        Dispatcher.UIThread.Post(() => ApplyAvailableRelease(release));

    private void ApplyAvailableRelease(ReleaseInfo? release)
    {
        _availableRelease = release;
        if (UpdateBanner is null || UpdateTitleText is null || UpdateSubText is null)
            return;

        if (release is null)
        {
            UpdateBanner.IsVisible = false;
            if (UpdateInstallButton is not null)
                UpdateInstallButton.IsVisible = false;
        }
        else
        {
            UpdateTitleText.Text = $"PyrolinkVR {release.TagName} Available";
            bool canSelfUpdate = OperatingSystem.IsWindows();
            if (UpdateInstallButton is not null)
            {
                UpdateInstallButton.IsVisible = canSelfUpdate;
                UpdateInstallButton.IsEnabled = !_installingUpdate;
                UpdateInstallButton.Content = _installingUpdate ? "Downloading..." : "Download & Install";
            }
            UpdateSubText.Text = canSelfUpdate
                ? "Downloads the official Windows installer from GitHub, verifies SHA-256, and restarts automatically."
                : "A newer stable release is published on GitHub Releases (opens in your browser).";
            UpdateBanner.IsVisible = true;
        }
        UpdateCheckHintText(_globalSettings.Load());
    }

    private void OnCheckUpdatesChanged(object? sender, RoutedEventArgs e)
    {
        if (CheckUpdatesToggle is null || _initializing) return;
        bool enabled = CheckUpdatesToggle.IsChecked == true;
        UpdateGlobalSettings(s => s with { CheckForUpdates = enabled });
        _updateMonitor?.OnCheckForUpdatesChanged(enabled);
        UpdateCheckHintText(_globalSettings.Load());
    }

    private async void OnCheckUpdatesNowClick(object? sender, RoutedEventArgs e)
    {
        if (_checkingUpdatesNow || CheckUpdatesNowButton is null)
            return;

        _checkingUpdatesNow = true;
        CheckUpdatesNowButton.IsEnabled = false;
        CheckUpdatesNowButton.Content = "Checking...";
        if (CheckUpdatesHintText is not null)
            CheckUpdatesHintText.Text = "Checking GitHub Releases...";

        try
        {
            ReleaseCheckResult result;
            if (_updateMonitor is not null)
            {
                result = await _updateMonitor.CheckNowAsync();
            }
            else
            {
                var ver = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);
                result = await ReleaseUpdateChecker.CheckLatestAsync(ver);
                if (result.Status == ReleaseCheckStatus.UpdateAvailable && result.Latest is not null)
                    ApplyAvailableRelease(result.Latest);
            }

            if (CheckUpdatesHintText is not null)
            {
                CheckUpdatesHintText.Text = result.Status switch
                {
                    ReleaseCheckStatus.UpdateAvailable when result.Latest is not null =>
                        $"Update available: {result.Latest.TagName} (see banner above).",
                    ReleaseCheckStatus.UpToDate =>
                        "Up to date — you are running the latest stable release.",
                    ReleaseCheckStatus.NotModified =>
                        "Up to date (unchanged since last check).",
                    ReleaseCheckStatus.Failed =>
                        $"Could not reach GitHub Releases ({result.ErrorMessage ?? "network error"}).",
                    _ => "Opt-in weekly check against GitHub Releases (never auto-downloads).",
                };
            }
        }
        finally
        {
            _checkingUpdatesNow = false;
            CheckUpdatesNowButton.IsEnabled = true;
            CheckUpdatesNowButton.Content = "Check Now";
        }
    }

    private void OnOpenUpdateReleaseClick(object? sender, RoutedEventArgs e)
    {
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
            LogLine($"  update      could not open release page: {ex.Message}");
        }
    }

    private async void OnInstallUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_installingUpdate || !OperatingSystem.IsWindows())
            return;

        var release = _availableRelease;
        if (release is null)
            return;

        _installingUpdate = true;
        if (UpdateInstallButton is not null)
        {
            UpdateInstallButton.IsEnabled = false;
            UpdateInstallButton.Content = "Preparing...";
        }
        if (UpdateDismissButton is not null)
            UpdateDismissButton.IsEnabled = false;

        try
        {
            var currentVer = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);
            // Cached releases restored from global-settings.json don't persist asset URLs; resolve them on demand.
            if (!release.CanSelfUpdateWindows)
            {
                if (UpdateSubText is not null)
                    UpdateSubText.Text = $"Resolving verified download for {release.TagName}...";
                var fetched = await ReleaseUpdateChecker.FetchReleaseByTagAsync(release.TagName, currentVer);
                if (fetched.Latest is { CanSelfUpdateWindows: true } resolved)
                    release = resolved;
            }

            if (!release.CanSelfUpdateWindows)
            {
                if (UpdateSubText is not null)
                    UpdateSubText.Text = "This release does not publish a verified Windows setup asset; use Release Page instead.";
                LogLine($"  update      {release.TagName} has no verified Windows setup + SHA256SUMS.txt asset");
                return;
            }

            var destPath = Path.Combine(AppPaths.UpdatesDirectory, release.WindowsSetupName!);
            var progress = new Progress<double>(pct =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    var whole = (int)Math.Round(pct * 100.0);
                    if (UpdateInstallButton is not null)
                        UpdateInstallButton.Content = whole >= 99 ? "Verifying..." : $"Downloading {whole}%";
                    if (UpdateSubText is not null)
                        UpdateSubText.Text = whole >= 99
                            ? $"Verifying SHA-256 checksum for {release.WindowsSetupName}..."
                            : $"Downloading {release.WindowsSetupName} ({whole}%)...";
                });
            });

            LogLine($"  update      downloading {release.WindowsSetupName} ({release.TagName})...");
            var verifiedPath = await ReleaseAssetDownloader.DownloadAndVerifyAssetAsync(
                release.WindowsSetupUrl!,
                release.WindowsSetupName!,
                release.ChecksumsUrl!,
                destPath,
                progress);

            if (UpdateSubText is not null)
                UpdateSubText.Text = "Verified SHA-256. Stopping streamer and launching installer...";
            if (UpdateInstallButton is not null)
                UpdateInstallButton.Content = "Installing...";

            _session.Stop();
            ReleaseAssetDownloader.LaunchWindowsInstallerUpdate(verifiedPath, LogLine);

            if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
        }
        catch (Exception ex)
        {
            LogLine($"  update      download/install failed: {ex.Message}");
            if (UpdateSubText is not null)
                UpdateSubText.Text = $"Update failed: {ex.Message}";
        }
        finally
        {
            _installingUpdate = false;
            if (UpdateInstallButton is not null)
            {
                UpdateInstallButton.IsEnabled = true;
                UpdateInstallButton.Content = "Download & Install";
            }
            if (UpdateDismissButton is not null)
                UpdateDismissButton.IsEnabled = true;
        }
    }

    private void OnDismissUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_updateMonitor is not null)
        {
            _updateMonitor.DismissAvailableRelease();
        }
        else if (_availableRelease is not null)
        {
            var tag = _availableRelease.TagName;
            UpdateGlobalSettings(s => s with { DismissedUpdateTag = tag });
            ApplyAvailableRelease(null);
        }
    }

    private void StartUsbHeadsetWatcher()
    {
        if (!AdbHeadsetInstaller.IsAdbAvailable)
            return;

        _usbWatchCts = new CancellationTokenSource();
        var ct = _usbWatchCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var devices = await AdbHeadsetInstaller.ListDevicesAsync(ct).ConfigureAwait(false);
                    var preferred = devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Ready && d.IsAndroid)
                        ?? devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Ready && d.IsSteamFrameLinux)
                        ?? devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Unauthorized);
                    Dispatcher.UIThread.Post(() => ApplyUsbHeadsetState(preferred));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                }

                try { await Task.Delay(5000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }, ct);
    }

    private void ApplyUsbHeadsetState(UsbHeadsetDevice? device)
    {
        _usbHeadsetDevice = device;
        if (_installingUsbApk)
            return;

        var hostVer = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);
        var hostVerText = $"{hostVer.Major}.{hostVer.Minor}";

        if (device is null)
        {
            _dismissedUsbSerial = null;
            if (UsbHeadsetBanner is not null) UsbHeadsetBanner.IsVisible = false;
            if (UsbHeadsetStatusText is not null)
                UsbHeadsetStatusText.Text = "Android headsets only (not Linux / SteamOS). Connect via USB to install or update the APK.";
            if (UsbHeadsetSettingsButton is not null)
                UsbHeadsetSettingsButton.Content = "Install / Update via USB";
            return;
        }

        if (device.AuthState == UsbDeviceAuthState.Unauthorized)
        {
            if (UsbHeadsetStatusText is not null)
                UsbHeadsetStatusText.Text = $"{device.DisplayName} detected — put on headset and accept 'Allow USB debugging'.";
            if (UsbHeadsetBanner is not null && !string.Equals(_dismissedUsbSerial, device.Serial, StringComparison.Ordinal))
            {
                if (UsbHeadsetTitleText is not null)
                    UsbHeadsetTitleText.Text = "USB Headset Needs Authorization";
                if (UsbHeadsetSubText is not null)
                    UsbHeadsetSubText.Text = "Put on your headset and click 'Always allow USB debugging' to install or stream over USB.";
                if (UsbHeadsetInstallButton is not null)
                    UsbHeadsetInstallButton.IsVisible = false;
                UsbHeadsetBanner.IsVisible = true;
            }
            return;
        }

        if (device.IsSteamFrameLinux)
        {
            if (UsbHeadsetBanner is not null) UsbHeadsetBanner.IsVisible = false;
            if (UsbHeadsetStatusText is not null)
                UsbHeadsetStatusText.Text = $"{device.DisplayName} detected (SteamOS) — extract pyrolinkvr-{hostVerText}-steamframe-arm64.zip on the headset and run install-steamframe.sh.";
            if (UsbHeadsetSettingsButton is not null)
                UsbHeadsetSettingsButton.Content = "Android APK Only";
            return;
        }

        if (!device.IsAndroid)
        {
            if (UsbHeadsetBanner is not null) UsbHeadsetBanner.IsVisible = false;
            if (UsbHeadsetStatusText is not null)
                UsbHeadsetStatusText.Text = $"{device.DisplayName} is not an Android headset — connect an Android VR headset to sideload the APK.";
            if (UsbHeadsetSettingsButton is not null)
                UsbHeadsetSettingsButton.Content = "Install / Update via USB";
            return;
        }

        bool needsAction = AdbHeadsetInstaller.NeedsInstallOrUpdate(device, hostVer);
        if (UsbHeadsetStatusText is not null)
        {
            UsbHeadsetStatusText.Text = !device.IsClientInstalled
                ? $"{device.DisplayName} connected via USB — headset app not installed."
                : (needsAction
                    ? $"{device.DisplayName} connected — headset app v{device.InstalledVersionName ?? "?"} → v{hostVerText} available."
                    : $"{device.DisplayName} connected — headset app v{device.InstalledVersionName ?? hostVerText} is up to date.");
        }
        if (UsbHeadsetSettingsButton is not null)
            UsbHeadsetSettingsButton.Content = !device.IsClientInstalled ? "Install on Headset" : (needsAction ? $"Update to v{hostVerText}" : "Reinstall via USB");

        if (UsbHeadsetBanner is not null)
        {
            if (needsAction && !string.Equals(_dismissedUsbSerial, device.Serial, StringComparison.Ordinal))
            {
                if (UsbHeadsetTitleText is not null)
                    UsbHeadsetTitleText.Text = !device.IsClientInstalled
                        ? $"{device.DisplayName} Connected via USB"
                        : $"Headset App Update Ready ({device.DisplayName})";
                if (UsbHeadsetSubText is not null)
                    UsbHeadsetSubText.Text = !device.IsClientInstalled
                        ? $"PyrolinkVR is not installed on this headset yet. Install v{hostVerText} over USB in one click."
                        : $"Headset has v{device.InstalledVersionName ?? "?"}, PC streamer is v{hostVerText}. Update over USB in one click.";
                if (UsbHeadsetInstallButton is not null)
                {
                    UsbHeadsetInstallButton.Content = !device.IsClientInstalled ? "Install on Headset" : "Update Headset";
                    UsbHeadsetInstallButton.IsVisible = true;
                    UsbHeadsetInstallButton.IsEnabled = true;
                }
                UsbHeadsetBanner.IsVisible = true;
            }
            else
            {
                UsbHeadsetBanner.IsVisible = false;
            }
        }
    }

    private void OnDismissUsbHeadsetClick(object? sender, RoutedEventArgs e)
    {
        _dismissedUsbSerial = _usbHeadsetDevice?.Serial;
        if (UsbHeadsetBanner is not null)
            UsbHeadsetBanner.IsVisible = false;
    }

    private async void OnInstallUsbHeadsetClick(object? sender, RoutedEventArgs e)
    {
        if (_installingUsbApk)
            return;

        _installingUsbApk = true;
        if (UsbHeadsetInstallButton is not null)
        {
            UsbHeadsetInstallButton.IsEnabled = false;
            UsbHeadsetInstallButton.Content = "Preparing...";
        }
        if (UsbHeadsetSettingsButton is not null)
        {
            UsbHeadsetSettingsButton.IsEnabled = false;
            UsbHeadsetSettingsButton.Content = "Installing...";
        }

        void SetUsbStatus(string msg)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (UsbHeadsetSubText is not null) UsbHeadsetSubText.Text = msg;
                if (UsbHeadsetStatusText is not null) UsbHeadsetStatusText.Text = msg;
            });
        }

        try
        {
            var devices = await AdbHeadsetInstaller.ListDevicesAsync();
            var device = devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Ready && d.IsAndroid);
            if (device is null)
            {
                var hostVerHint = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);
                var steamFrame = devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Ready && d.IsSteamFrameLinux);
                if (steamFrame is not null)
                {
                    SetUsbStatus($"{steamFrame.DisplayName} runs SteamOS Linux — extract pyrolinkvr-{hostVerHint.Major}.{hostVerHint.Minor}-steamframe-arm64.zip on the headset and run install-steamframe.sh.");
                    return;
                }
                var unauth = devices.FirstOrDefault(d => d.AuthState == UsbDeviceAuthState.Unauthorized);
                SetUsbStatus(unauth is not null
                    ? "Put on your headset and click 'Always allow USB debugging', then try again."
                    : "No Android headset detected over USB (not for Linux / SteamOS). Connect an Android VR headset with Developer Mode enabled and try again.");
                return;
            }

            var hostVer = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);
            var normHostVer = ReleaseUpdateChecker.NormalizeVersion(hostVer);
            var verStr = $"{normHostVer.Major}.{normHostVer.Minor}";
            bool needsUpgrade = AdbHeadsetInstaller.NeedsInstallOrUpdate(device, normHostVer);
            var apkPath = AdbHeadsetInstaller.TryFindLocalApk(preferredVersion: verStr);

            if (apkPath is null)
            {
                SetUsbStatus($"Locating verified v{verStr} headset APK on GitHub Releases...");
                var tagResult = await ReleaseUpdateChecker.FetchReleaseByTagAsync($"v{verStr}", normHostVer);
                var release = tagResult.Latest;
                string? olderLatestTag = null;
                if (release is not { HasVerifiedAndroidApk: true })
                {
                    var latestRes = await ReleaseUpdateChecker.CheckLatestAsync(normHostVer);
                    var latest = latestRes.Latest;
                    if (latest is { HasVerifiedAndroidApk: true })
                    {
                        if (ReleaseUpdateChecker.NormalizeVersion(latest.ParsedVersion) >= normHostVer)
                            release = latest;
                        else
                            olderLatestTag = latest.TagName;
                    }
                }
                if (release is not { HasVerifiedAndroidApk: true })
                {
                    var msg = olderLatestTag is not null
                        ? $"No verified v{verStr} headset APK is published on GitHub Releases yet (latest published is {olderLatestTag})."
                        : $"No local or GitHub Release APK found for v{verStr}.";
                    LogLine($"  usb         {msg}");
                    SetUsbStatus(msg);
                    return;
                }

                var destApk = Path.Combine(AppPaths.UpdatesDirectory, release.AndroidApkName!);
                var progress = new Progress<double>(pct =>
                {
                    var whole = (int)Math.Round(pct * 100.0);
                    SetUsbStatus(whole >= 99
                        ? $"Verifying SHA-256 for {release.AndroidApkName}..."
                        : $"Downloading {release.AndroidApkName} ({whole}%)...");
                });
                apkPath = await ReleaseAssetDownloader.DownloadAndVerifyAssetAsync(
                    release.AndroidApkUrl!,
                    release.AndroidApkName!,
                    release.ChecksumsUrl!,
                    destApk,
                    progress);
            }

            SetUsbStatus($"Installing {Path.GetFileName(apkPath)} onto {device.DisplayName}...");
            var res = await AdbHeadsetInstaller.InstallApkAsync(
                device.Serial, apkPath, launchAfterInstall: false, log: LogLine, allowDowngrade: !needsUpgrade);
            SetUsbStatus(res.Message);

            if (res.Success)
            {
                UsbHeadsetDevice? refreshed = null;
                bool verified = false;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    refreshed = (await AdbHeadsetInstaller.ListDevicesAsync())
                        .FirstOrDefault(d => string.Equals(d.Serial, device.Serial, StringComparison.Ordinal));
                    if (refreshed is { AuthState: UsbDeviceAuthState.Ready, IsAndroid: true } &&
                        !AdbHeadsetInstaller.NeedsInstallOrUpdate(refreshed, normHostVer))
                    {
                        verified = true;
                        break;
                    }
                    if (attempt < 2)
                        await Task.Delay(1000);
                }
                if (!verified)
                {
                    if (refreshed is { AuthState: UsbDeviceAuthState.Ready, IsAndroid: true })
                    {
                        var mismatchMsg = $"Installed {Path.GetFileName(apkPath)}, but headset still reports v{refreshed.InstalledVersionName ?? "?"} (code {refreshed.InstalledVersionCode}) instead of v{verStr}. Close PyrolinkVR on the headset and retry.";
                        LogLine($"  usb         WARN: {mismatchMsg}");
                        _usbHeadsetDevice = refreshed;
                        SetUsbStatus(mismatchMsg);
                        return;
                    }
                    var offlineMsg = $"Installed {Path.GetFileName(apkPath)}, but could not verify the updated headset version (USB connection blipped). Close PyrolinkVR on the headset and reconnect USB to verify.";
                    LogLine($"  usb         WARN: {offlineMsg}");
                    _usbHeadsetDevice = refreshed;
                    SetUsbStatus(offlineMsg);
                    return;
                }
                _installingUsbApk = false;
                ApplyUsbHeadsetState(refreshed);
                return;
            }
        }
        catch (Exception ex)
        {
            LogLine($"  usb         headset APK install failed: {ex.Message}");
            SetUsbStatus($"Headset install failed: {ex.Message}");
        }
        finally
        {
            _installingUsbApk = false;
            if (UsbHeadsetInstallButton is not null)
                UsbHeadsetInstallButton.IsEnabled = true;
            if (UsbHeadsetSettingsButton is not null)
                UsbHeadsetSettingsButton.IsEnabled = true;
        }
    }

    private void UpdateCheckHintText(GlobalStreamerSettings settings)
    {
        if (CheckUpdatesHintText is null || _checkingUpdatesNow)
            return;

        if (_availableRelease is not null)
        {
            CheckUpdatesHintText.Text = $"Update available: {_availableRelease.TagName} (see banner above).";
        }
        else if (settings.LastUpdateCheckUtc is { } lastUtc)
        {
            var local = lastUtc.ToLocalTime();
            CheckUpdatesHintText.Text = settings.CheckForUpdates
                ? $"Checks weekly · Last checked {local:yyyy-MM-dd HH:mm}."
                : $"Off · Last checked {local:yyyy-MM-dd HH:mm}.";
        }
        else
        {
            CheckUpdatesHintText.Text = "Opt-in weekly check against GitHub Releases (never auto-downloads).";
        }
    }

    private void OnRedactSessionLogsChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        UpdateGlobalSettings(s => s with { RedactSessionLogs = RedactSessionLogsToggle.IsChecked == true });
    }

    private void OnAutoZipSessionLogsChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        UpdateGlobalSettings(s => s with { AutoZipSessionLogs = AutoZipSessionLogsToggle.IsChecked == true });
    }

    private void OnSessionLogRetentionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || SessionLogRetentionCombo is null) return;
        var count = SessionLogRetentionCombo.SelectedIndex switch
        {
            0 => 10,
            2 => 50,
            3 => 100,
            _ => 20,
        };
        UpdateGlobalSettings(s => s with { SessionLogRetentionCount = count });
    }

    private void OnClientLogSizeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || ClientLogSizeCombo is null) return;
        var kb = ClientLogSizeCombo.SelectedIndex switch
        {
            0 => 256,
            2 => 1024,
            _ => 512,
        };
        UpdateGlobalSettings(s => s with { ClientLogMaxKb = kb });
    }

    /// <summary>Reflects the persisted settings into the controls without re-saving them.</summary>
    private void LoadGlobalSettingsIntoControls()
    {
        var settings = _globalSettings.Load();
        _session.GlobalSettings = settings;
        CollectSessionLogsToggle.IsChecked = settings.AutoCollectSessionLogs;
        RedactSessionLogsToggle.IsChecked = settings.RedactSessionLogs;
        AutoZipSessionLogsToggle.IsChecked = settings.AutoZipSessionLogs;
        SteamVrDashboardTrayToggle.IsChecked = settings.ShowInSteamVrDashboard;
        if (CheckUpdatesToggle is not null)
            CheckUpdatesToggle.IsChecked = settings.CheckForUpdates;
        UpdateCheckHintText(settings);
        SessionLogRetentionCombo.SelectedIndex = settings.SessionLogRetentionCount switch
        {
            <= 10 => 0,
            <= 20 => 1,
            <= 50 => 2,
            _ => 3,
        };
        ClientLogSizeCombo.SelectedIndex = settings.ClientLogMaxKb switch
        {
            <= 256 => 0,
            <= 512 => 1,
            _ => 2,
        };
        UpdateAdvancedModifiedIndicator();
    }

    private static string FormatHapticsLabel(int percent) =>
        percent <= 0 ? "Off" : $"{percent}%";

    private void UpdateLabels()
    {
        if (MbpsLabel is null) return;
        MbpsLabel.Text = $"{(int)MbpsSlider.Value} Mbps";
        var fps = (int)FpsSlider.Value;
        FpsLabel.Text = fps <= 0 ? "Auto" : $"{fps} Hz";
        PeriphLabel.Text = PeriphSlider.Value.ToString("0.00", CultureInfo.InvariantCulture);
        FocusMultLabel.Text = $"{FocusMultSlider.Value:0.00}×";
        FocusXLabel.Text = FocusXSlider.Value.ToString("0.00", CultureInfo.InvariantCulture);
        FocusYLabel.Text = FocusYSlider.Value.ToString("0.00", CultureInfo.InvariantCulture);
        if (FocusQualityLabel is not null && FocusQualitySlider is not null)
            FocusQualityLabel.Text = FormatFocusQualityLabel(FocusQualitySlider.Value);
        if (HapticsLabel is not null)
            HapticsLabel.Text = FormatHapticsLabel((int)Math.Round(HapticsSlider.Value));
        if (MicGainLabel is not null)
        {
            var g = (int)Math.Round(MicGainSlider.Value);
            MicGainLabel.Text = $"{g:+#;-#;0} dB";
        }
        UpdateFoveatedResolutionBadge();
    }

    private static string FormatFocusQualityLabel(double sliderValue)
    {
        var db = FoveatedGeometry.SanitizeFocusQualityCeilingDb(sliderValue);
        if (FoveatedGeometry.IsUncappedFocusQuality(db))
            return "Max · Uncapped";
        var tier = db >= 55.0 ? "Near-Lossless"
            : db >= 50.0 ? "High"
            : db >= 45.0 ? "Balanced"
            : "Periph Boost";
        return string.Create(CultureInfo.InvariantCulture, $"{db:0.0} dB · {tier}");
    }

    private void UpdateMicLevelMeter()
    {
        if (MicLevelBar is null || MicLevelLabel is null) return;
        if (!_session.IsRunning)
        {
            MicLevelBar.Value = -60;
            MicLevelLabel.Text = "-- dB";
            return;
        }
        var stats = _session.GetMicStats();
        if (stats.UniqueRx == 0 && stats.RedundantRecovered == 0)
        {
            MicLevelBar.Value = -60;
            MicLevelLabel.Text = "-- dB";
            return;
        }
        var dbfs = Math.Clamp(stats.PeakDbfs, -60.0f, 0.0f);
        MicLevelBar.Value = dbfs;
        MicLevelLabel.Text = $"{dbfs:F0} dB";
    }

    private void UpdateFoveatedResolutionBadge()
    {
        if (FoveatedResBadgeText is null) return;
        if (_connectedEyeWidth <= 0 || _connectedEyeHeight <= 0)
        {
            FoveatedResBadgeText.Text = "Periph --  ·  Focus --";
            FoveatedResBadgeText.Foreground = Brush.Parse("#7EA2C0");
            FoveatedResBadge.BorderBrush = Brush.Parse("#194262");
            return;
        }
        var split = ViewSplitSettings.Default with
        {
            PeripheralScale = PeriphSlider.Value,
            FocusMultiplier = FocusMultSlider.Value,
            FocusSectionX = FocusXSlider.Value,
            FocusSectionY = FocusYSlider.Value,
        };
        var isHwInterFrame = PyrolinkVR.Video.VideoCodecCatalog.GetCapabilities(_session.VideoCodec).IsInterFrame;
        if (isHwInterFrame)
        {
            var codedStereoW = _activePeriphWidth > 0 ? _activePeriphWidth : FoveatedGeometry.ComputeSingleStreamWarpedStereoExtent(_connectedEyeWidth, _connectedEyeHeight).StereoW;
            var codedStereoH = _activePeriphHeight > 0 ? _activePeriphHeight : FoveatedGeometry.ComputeSingleStreamWarpedStereoExtent(_connectedEyeWidth, _connectedEyeHeight).StereoH;
            var hwWarp = FoveatedGeometry.ResolveSingleStreamWarpFromSplit(
                _connectedEyeWidth, _connectedEyeHeight, codedStereoW, codedStereoH, split,
                foveatedEnabled: FoveatedStreamingToggle.IsChecked == true);

            FocusMultLabel.Text = FocusResolutionStatus.FormatFocusMultiplierReadout(hwWarp.FocusStatus);
            FoveatedResBadgeText.Text = hwWarp.IsUnwarped
                ? $"Stream {codedStereoW}×{codedStereoH}  ·  Unwarped (1:1)"
                : $"Stream {codedStereoW}×{codedStereoH}  ·  Focus {hwWarp.CodedFoveaW}×{hwWarp.CodedFoveaH} ({hwWarp.WarpRatioText})";
            FoveatedResBadgeText.Foreground = Brush.Parse("#22D3EE");
            FoveatedResBadge.BorderBrush = Brush.Parse("#0E7490");

            if (FocusCapBadge is not null && FocusCapBadgeText is not null)
            {
                var hwCapBadge = FocusResolutionStatus.FormatFocusCapBadge(hwWarp.FocusStatus);
                if (hwCapBadge is not null)
                {
                    FocusCapBadgeText.Text = hwCapBadge;
                    Avalonia.Controls.ToolTip.SetTip(FocusCapBadge, FocusResolutionStatus.FormatFocusCapTooltip(hwWarp.FocusStatus));
                    FocusCapBadge.IsVisible = true;
                }
                else
                {
                    FocusCapBadge.IsVisible = false;
                }
            }
            if (PeriphQualityStatusBadge is not null && PeriphQualityStatusBadgeText is not null)
            {
                if (hwWarp.PeriphClampedToMin)
                {
                    PeriphQualityStatusBadge.Background = Brush.Parse("#2B2111");
                    PeriphQualityStatusBadge.BorderBrush = Brush.Parse("#B45309");
                    PeriphQualityStatusBadgeText.Foreground = Brush.Parse("#FBBF24");
                    PeriphQualityStatusBadgeText.Text = "Clamped to 0.10× (HW warp min)";
                    Avalonia.Controls.ToolTip.SetTip(PeriphQualityStatusBadge,
                        "Single-stream hardware foveation warp clamps peripheral density to a minimum of 0.10× (10:1) to prevent extreme peripheral aliasing. Your slider value is preserved.");
                    PeriphQualityStatusBadge.IsVisible = true;
                }
                else if (hwWarp.IsUnwarped)
                {
                    PeriphQualityStatusBadge.Background = Brush.Parse("#071B26");
                    PeriphQualityStatusBadge.BorderBrush = Brush.Parse("#0E7490");
                    PeriphQualityStatusBadgeText.Foreground = Brush.Parse("#38BDF8");
                    PeriphQualityStatusBadgeText.Text = "Unwarped (1:1)";
                    Avalonia.Controls.ToolTip.SetTip(PeriphQualityStatusBadge,
                        "Peripheral density matches center density (1:1 uniform downscale, zero geometric warp).");
                    PeriphQualityStatusBadge.IsVisible = true;
                }
                else
                {
                    PeriphQualityStatusBadge.IsVisible = false;
                }
            }
            if (FocusQualityStatusBadge is not null) FocusQualityStatusBadge.IsVisible = false;
            UpdateTelemetryQualityCard();
            return;
        }

        if (!_activeFoveatedStreaming || _activePeriphWidth <= 0)
        {
            FoveatedResBadgeText.Text = $"Full Frame {_connectedEyeWidth * 2}×{_connectedEyeHeight}";
            FoveatedResBadgeText.Foreground = Brush.Parse("#A5F3FC");
            FoveatedResBadge.BorderBrush = Brush.Parse("#0E7490");
            return;
        }

        // Reflect slider focus/periph changes immediately while streaming rather than waiting for the 1 Hz telemetry tick.
        int livePeriphW, livePeriphH;
        if (_session.VideoCodec == PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave)
        {
            var (hybridStereoW, hybridStereoH) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(
                _connectedEyeWidth, _connectedEyeHeight, split.PeripheralScale,
                _connectedControllerFamily, _connectedTargetFps > 0 ? _connectedTargetFps : 90);
            livePeriphW = hybridStereoW / 2;
            livePeriphH = hybridStereoH;
        }
        else
        {
            (livePeriphW, livePeriphH) = FoveatedGeometry.ComputePeriphCodedExtent(_connectedEyeWidth, _connectedEyeHeight, split);
        }
        var gpuGovCap = _latestFocusStatus.CapReason == FocusCapReason.HeadsetGpuGovernor
            ? _latestFocusStatus.EffectiveMultiplier
            : double.PositiveInfinity;
        var liveStatus = FocusResolutionStatus.Resolve(
            canvasEyeW: _connectedEyeWidth,
            canvasEyeH: _connectedEyeHeight,
            settledGameEyeW: _latestFocusStatus.ActiveGameEyeW,
            settledGameEyeH: _latestFocusStatus.ActiveGameEyeH,
            requestedSplit: split,
            gpuGovernorMultCap: gpuGovCap,
            runtimeMaxFocusW: _latestFocusStatus.RuntimeMaxFocusW,
            runtimeMaxFocusH: _latestFocusStatus.RuntimeMaxFocusH);
        var periphW = livePeriphW > 0 ? livePeriphW : _activePeriphWidth;
        var periphH = livePeriphH > 0 ? livePeriphH : _activePeriphHeight;
        var focusW = liveStatus.EffectiveFocusW > 0 ? liveStatus.EffectiveFocusW : _activeFocusWidth;
        var focusH = liveStatus.EffectiveFocusH > 0 ? liveStatus.EffectiveFocusH : _activeFocusHeight;

        FocusMultLabel.Text = FocusResolutionStatus.FormatFocusMultiplierReadout(liveStatus);
        FoveatedResBadgeText.Text = $"Periph {periphW}×{periphH}  ·  Focus {focusW}×{focusH}";
        FoveatedResBadgeText.Foreground = Brush.Parse("#22D3EE");
        FoveatedResBadge.BorderBrush = Brush.Parse("#0E7490");

        if (FocusCapBadge is not null && FocusCapBadgeText is not null)
        {
            var capBadge = FocusResolutionStatus.FormatFocusCapBadge(liveStatus);
            if (capBadge is not null)
            {
                FocusCapBadgeText.Text = capBadge;
                Avalonia.Controls.ToolTip.SetTip(FocusCapBadge, FocusResolutionStatus.FormatFocusCapTooltip(liveStatus));
                FocusCapBadge.IsVisible = true;
            }
            else
            {
                FocusCapBadge.IsVisible = false;
            }
        }
        UpdateFocusQualityStatusBadge();
        UpdatePeriphQualityStatusBadge();
        UpdateTelemetryQualityCard();
    }

    private void UpdateFocusQualityStatusBadge()
    {
        if (FocusQualityStatusBadge is null || FocusQualityStatusBadgeText is null) return;
        if (!_activeFoveatedStreaming || _latestFocusQualityStatus.State == FocusQualityMeetState.Unknown)
        {
            FocusQualityStatusBadge.IsVisible = false;
            return;
        }
        var targetDb = FocusQualitySlider is not null
            ? FoveatedGeometry.SanitizeFocusQualityCeilingDb(FocusQualitySlider.Value)
            : _latestFocusQualityStatus.TargetCeilingDb;
        var liveQual = FocusQualityStatus.Evaluate(
            _latestFocusQualityStatus.EstimatedPsnrDb, targetDb, _latestFocusQualityStatus.FocusCapUtil);
        var badgeText = FocusQualityStatus.FormatBadgeText(liveQual);
        if (badgeText is null)
        {
            FocusQualityStatusBadge.IsVisible = false;
            return;
        }
        var (bgHex, borderHex, fgHex) = liveQual.State switch
        {
            FocusQualityMeetState.BitrateLimited => ("#2B2111", "#B45309", "#FBBF24"),
            FocusQualityMeetState.TargetMetReclaiming => ("#06281E", "#059669", "#34D399"),
            FocusQualityMeetState.TargetMet => ("#06281E", "#0D9488", "#2DD4BF"),
            _ => ("#071B26", "#0E7490", "#38BDF8"),
        };
        FocusQualityStatusBadge.Background = Brush.Parse(bgHex);
        FocusQualityStatusBadge.BorderBrush = Brush.Parse(borderHex);
        FocusQualityStatusBadgeText.Foreground = Brush.Parse(fgHex);
        FocusQualityStatusBadgeText.Text = badgeText;
        Avalonia.Controls.ToolTip.SetTip(FocusQualityStatusBadge, FocusQualityStatus.FormatTooltip(liveQual));
        FocusQualityStatusBadge.IsVisible = true;
    }

    private void UpdatePeriphQualityStatusBadge()
    {
        if (PeriphQualityStatusBadge is null || PeriphQualityStatusBadgeText is null) return;
        if (!_activeFoveatedStreaming || _latestPeriphQualityStatus.State == PeripheralQualityState.Unknown)
        {
            PeriphQualityStatusBadge.IsVisible = false;
            return;
        }
        var badgeText = PeripheralQualityStatus.FormatBadgeText(_latestPeriphQualityStatus);
        if (badgeText is null)
        {
            PeriphQualityStatusBadge.IsVisible = false;
            return;
        }
        var (bgHex, borderHex, fgHex) = _latestPeriphQualityStatus.State switch
        {
            PeripheralQualityState.High => ("#06281E", "#059669", "#34D399"),
            PeripheralQualityState.Balanced => ("#06281E", "#0D9488", "#2DD4BF"),
            PeripheralQualityState.Compressed => ("#2B2111", "#B45309", "#FBBF24"),
            _ => ("#071B26", "#0E7490", "#38BDF8"),
        };
        PeriphQualityStatusBadge.Background = Brush.Parse(bgHex);
        PeriphQualityStatusBadge.BorderBrush = Brush.Parse(borderHex);
        PeriphQualityStatusBadgeText.Foreground = Brush.Parse(fgHex);
        PeriphQualityStatusBadgeText.Text = badgeText;
        Avalonia.Controls.ToolTip.SetTip(PeriphQualityStatusBadge, PeripheralQualityStatus.FormatTooltip(_latestPeriphQualityStatus));
        PeriphQualityStatusBadge.IsVisible = true;
    }

    private void UpdateTelemetryQualityCard()
    {
        if (StatQualityCard is null || StatQualityEmpty is null || StatQualityValues is null ||
            StatFocusDb is null || StatPeriphDb is null)
            return;

        bool hasFocus = _activeFoveatedStreaming && _latestFocusQualityStatus.State != FocusQualityMeetState.Unknown;
        bool hasPeriph = _activeFoveatedStreaming && _latestPeriphQualityStatus.State != PeripheralQualityState.Unknown;
        if (!hasFocus && !hasPeriph)
        {
            StatQualityEmpty.IsVisible = true;
            StatQualityValues.IsVisible = false;
            StatQualityCard.BorderBrush = Brush.Parse("#0E7490");
            Avalonia.Controls.ToolTip.SetTip(StatQualityCard, "Live Focus (F) and Peripheral (P) quantization quality in dB (PSNR estimate).");
            return;
        }

        int worstSeverity = 0; // 0=green, 1=teal, 2=amber, 3=red
        var tipLines = new List<string>(2);

        if (hasFocus)
        {
            var targetDb = FocusQualitySlider is not null
                ? FoveatedGeometry.SanitizeFocusQualityCeilingDb(FocusQualitySlider.Value)
                : _latestFocusQualityStatus.TargetCeilingDb;
            var liveQual = FocusQualityStatus.Evaluate(
                _latestFocusQualityStatus.EstimatedPsnrDb, targetDb, _latestFocusQualityStatus.FocusCapUtil);
            StatFocusDb.Text = $"F {liveQual.EstimatedPsnrDb:F1}";
            var (fgHex, sev) = liveQual.EstimatedPsnrDb < 42.0
                ? ("#F87171", 3)
                : (liveQual.State == FocusQualityMeetState.BitrateLimited || liveQual.EstimatedPsnrDb < 47.0)
                    ? ("#FBBF24", 2)
                    : (liveQual.State is FocusQualityMeetState.TargetMetReclaiming or FocusQualityMeetState.TargetMet || liveQual.EstimatedPsnrDb >= 52.0)
                        ? ("#34D399", 0)
                        : ("#2DD4BF", 1);
            StatFocusDb.Foreground = Brush.Parse(fgHex);
            worstSeverity = Math.Max(worstSeverity, sev);
            var tip = FocusQualityStatus.FormatTooltip(liveQual);
            if (!string.IsNullOrEmpty(tip)) tipLines.Add($"Focus: {tip}");
        }
        else
        {
            StatFocusDb.Text = "F --";
            StatFocusDb.Foreground = Brush.Parse("#7EA2C0");
        }

        if (hasPeriph)
        {
            var periph = _latestPeriphQualityStatus;
            StatPeriphDb.Text = $"P {periph.EstimatedPsnrDb:F1}";
            var (fgHex, sev) = periph.EstimatedPsnrDb < 36.0
                ? ("#F87171", 3)
                : periph.State == PeripheralQualityState.Compressed
                    ? ("#FBBF24", 2)
                    : periph.State == PeripheralQualityState.High
                        ? ("#34D399", 0)
                        : ("#2DD4BF", 1);
            StatPeriphDb.Foreground = Brush.Parse(fgHex);
            worstSeverity = Math.Max(worstSeverity, sev);
            var tip = PeripheralQualityStatus.FormatTooltip(periph);
            if (!string.IsNullOrEmpty(tip)) tipLines.Add($"Peripheral: {tip}");
        }
        else
        {
            StatPeriphDb.Text = "P --";
            StatPeriphDb.Foreground = Brush.Parse("#7EA2C0");
        }

        StatQualityCard.BorderBrush = Brush.Parse(worstSeverity switch
        {
            3 => "#DC2626",
            2 => "#B45309",
            1 => "#0D9488",
            _ => "#059669",
        });
        Avalonia.Controls.ToolTip.SetTip(
            StatQualityCard,
            tipLines.Count > 0 ? string.Join("\n", tipLines) : "Live Focus (F) and Peripheral (P) quantization quality in dB.");
        StatQualityEmpty.IsVisible = false;
        StatQualityValues.IsVisible = true;
    }

    private bool _isStopping;

    private async void OnStartStopClick(object? sender, RoutedEventArgs e)
    {
        if (_session.IsRunning)
        {
            if (_isStopping) return;
            _isStopping = true;
            try
            {
                await Task.Run(() => _session.Stop());
            }
            catch (Exception ex)
            {
                LogLine($"  session     stop error: {ex.Message}");
            }
            finally
            {
                ClearConnectedResolutionState();
                SetRunningState(false, "Idle");
                _isStopping = false;
            }
            return;
        }
        StartSession();
    }

    private void StartSession(bool clearLog = true)
    {
        if (!CodecDevice.TryUseBuildTreeOutput())
        {
            LogLine(CodecDevice.MissingLibraryMessage);
            SetRunningState(false, "Codec Missing");
            return;
        }

        if (clearLog) LogBox.Text = string.Empty;
        var uiSettings = CaptureUiSettings();
        ResetLiveSentTracking(uiSettings);
        var config = RefreshLatestSessionConfig();
        _session.Start(config);

        SetRunningState(true, "Broadcasting // Waiting for headset...", streamingActive: false);
    }

    private void ResetLiveSentTracking(HeadsetProfileSettings settings) => _liveTuning.Reset(settings);

    private HostSessionConfig RefreshLatestSessionConfig()
    {
        var cfg = BuildSessionConfig(CaptureUiSettings(), ActiveProfileTargetKey);
        _latestSessionConfig = cfg;
        return cfg;
    }

    private HostSessionConfig BuildSessionConfig(HeadsetProfileSettings settings, string? resolvedProfileKey = null)
    {
        return new HostSessionConfig(
            settings.ToStreamerOptions(),
            IPAddress.Any,
            BringUpHandshake.DefaultPort,
            AutoApprovePairing: settings.AutoApprovePairing,
            WaitIndefinitely: true,
            Continuous: true,
            ReloadConfig: () => _latestSessionConfig ?? BuildSessionConfig(HeadsetProfileSettings.Default),
            ResolveConfigForClient: ResolveConfigForConnectedClient,
            ResolvedProfileKey: resolvedProfileKey,
            HasExplicitProfileVideoCodec: !string.IsNullOrWhiteSpace(settings.VideoCodec),
            HasExplicitProfileHardwareWarpMode: !string.IsNullOrWhiteSpace(settings.HardwareWarpMode));
    }

    internal HostSessionConfig? CurrentSessionConfig => _latestSessionConfig;

    internal HostSessionConfig ResolveConfigForConnectedClient(ClientDeviceHint? clientDevice)
    {
        string selectedKey;
        lock (_profileUiLock)
            selectedKey = _selectedProfileKey;

        if (!string.Equals(selectedKey, AutoProfileSelectionKey, StringComparison.Ordinal))
        {
            // User explicitly selected a manual/custom profile in the UI.
            var manualCfg = _latestSessionConfig ?? BuildSessionConfig(_profiles.ResolveByKey(selectedKey).Settings, selectedKey);
            return manualCfg with { ResolvedProfileKey = selectedKey };
        }

        var resolved = _profiles.ResolveForHeadset(clientDevice, out var detectedKey);
        var profileLabel = detectedKey ?? resolved.ProfileKey;
        if (_session.IsCodecSwitchReconnectPending && _latestSessionConfig is { } liveCfg)
        {
            string? activeDetected;
            lock (_profileUiLock)
                activeDetected = _detectedHeadsetKey;
            if (string.IsNullOrEmpty(activeDetected) ||
                string.Equals(activeDetected, profileLabel, StringComparison.Ordinal))
            {
                LogLine($"  profile     {profileLabel} (preserving live session settings across codec switch)");
                return liveCfg with { ResolvedProfileKey = profileLabel };
            }
        }
        LogLine($"  profile     {profileLabel} ({HeadsetProfileStore.FormatSourceLabel(resolved.Source)})");

        Dispatcher.UIThread.Post(() =>
        {
            lock (_profileUiLock)
                _detectedHeadsetKey = profileLabel;
            ApplyProfileSettingsToUi(resolved, keepSelection: true);
        });

        var cfg = new HostSessionConfig(
            resolved.Settings.ToStreamerOptions(),
            IPAddress.Any,
            BringUpHandshake.DefaultPort,
            AutoApprovePairing: resolved.Settings.AutoApprovePairing,
            WaitIndefinitely: true,
            Continuous: true,
            ReloadConfig: () => _latestSessionConfig ?? BuildSessionConfig(HeadsetProfileSettings.Default),
            ResolveConfigForClient: ResolveConfigForConnectedClient,
            ResolvedProfileKey: profileLabel,
            HasExplicitProfileVideoCodec: !string.IsNullOrWhiteSpace(resolved.Settings.VideoCodec),
            HasExplicitProfileHardwareWarpMode: !string.IsNullOrWhiteSpace(resolved.Settings.HardwareWarpMode));
        _latestSessionConfig = cfg;
        return cfg;
    }

    private void ApplySessionStatus(HostSessionStatus status)
    {
        if (!string.IsNullOrEmpty(status.HeadsetModel))
        {
            var ctrl = string.IsNullOrEmpty(status.ControllerFamily) ? "" : $" · Controllers: {status.ControllerFamily}";
            var ip = string.IsNullOrEmpty(status.InteractionProfile) ? "" : $" ({status.InteractionProfile})";
            HeadsetInfoText.Text = $"{status.HeadsetModel}{ctrl}{ip}";
        }

        if (status.State != HostSessionState.AwaitingPairing && PairingBanner.IsVisible)
        {
            _pendingPairRequest = null;
            PairingBanner.IsVisible = false;
        }

        switch (status.State)
        {
            case HostSessionState.WaitingForHeadset:
                ClearConnectedResolutionState();
                if (!_session.IsCodecSwitchReconnectPending)
                {
                    lock (_profileUiLock)
                    {
                        if (_selectedProfileKey == AutoProfileSelectionKey && _detectedHeadsetKey is not null)
                        {
                            _detectedHeadsetKey = null;
                            ApplyProfileSettingsToUi(
                                _profiles.ResolveByKey(HeadsetProfileStore.DefaultKey),
                                keepSelection: true);
                        }
                    }
                }
                SetRunningState(true, "Broadcasting // Waiting for headset...", streamingActive: false);
                StatusDot.Fill = Brush.Parse("#4CAF50");
                break;
            case HostSessionState.AwaitingPairing:
                SetRunningState(true, status.Summary, streamingActive: false);
                StatusDot.Fill = Brush.Parse("#F59E0B");
                break;
            case HostSessionState.PreparingSteamVr:
                EnsureProfileHydratedForSession(status.ResolvedProfileKey);
                SetRunningState(true, "Preparing SteamVR...", streamingActive: true);
                StatusDot.Fill = Brush.Parse("#FBBF24");
                break;
            case HostSessionState.Streaming:
                EnsureProfileHydratedForSession(status.ResolvedProfileKey);
                _connectedEyeWidth = status.CodedWidth > 0 ? (status.CodedWidth / 2) & ~1 : 0;
                _connectedEyeHeight = status.CodedHeight & ~1;
                _connectedControllerFamily = ParseControllerFamily(status.ControllerFamily);
                _connectedTargetFps = status.TargetFps;
                _activeFoveatedStreaming = status.FoveatedPeriphWidth > 0 && status.FoveatedPeriphHeight > 0;
                _activePeriphWidth = status.FoveatedPeriphWidth;
                _activePeriphHeight = status.FoveatedPeriphHeight;
                _activeFocusWidth = status.FoveatedFocusWidth;
                _activeFocusHeight = status.FoveatedFocusHeight;
                _latestFocusStatus = status.FocusStatus;
                var transportLabel = status.IsUsbTransport
                    ? "Streaming · USB"
                    : status.IsEthernetTransport
                        ? "Streaming · Ethernet"
                        : "Streaming · Wi-Fi";
                SetRunningState(true, transportLabel, streamingActive: true);
                StatusDot.Fill = Brush.Parse("#29B6F6");
                UpdateFoveatedResolutionBadge();
                break;
            case HostSessionState.Recovering:
                ClearConnectedResolutionState();
                SetRunningState(true, status.Summary, streamingActive: false);
                StatusDot.Fill = Brush.Parse("#F59E0B");
                break;
            case HostSessionState.Stopped:
            case HostSessionState.Idle:
                ClearConnectedResolutionState();
                SetRunningState(false, "Idle");
                break;
            case HostSessionState.Faulted:
                ClearConnectedResolutionState();
                SetRunningState(false, status.Summary);
                StatusDot.Fill = Brush.Parse("#EF4444");
                break;
        }
    }

    private static PyrolinkVR.Protocol.ControllerFamily ParseControllerFamily(string? name) =>
        string.Equals(name, "PicoNeo3", StringComparison.OrdinalIgnoreCase)
            ? PyrolinkVR.Protocol.ControllerFamily.Pico3
            : Enum.TryParse<PyrolinkVR.Protocol.ControllerFamily>(name, ignoreCase: true, out var fam)
                ? fam
                : PyrolinkVR.Protocol.ControllerFamily.Generic;

    private void ClearConnectedResolutionState()
    {
        _connectedEyeWidth = 0;
        _connectedEyeHeight = 0;
        _connectedControllerFamily = PyrolinkVR.Protocol.ControllerFamily.Generic;
        _connectedTargetFps = 0;
        _activeFoveatedStreaming = false;
        _activePeriphWidth = 0;
        _activePeriphHeight = 0;
        _activeFocusWidth = 0;
        _activeFocusHeight = 0;
        _latestFocusStatus = default;
        _latestFocusQualityStatus = default;
        _latestPeriphQualityStatus = default;
        if (FocusCapBadge is not null) FocusCapBadge.IsVisible = false;
        if (FocusQualityStatusBadge is not null) FocusQualityStatusBadge.IsVisible = false;
        if (PeriphQualityStatusBadge is not null) PeriphQualityStatusBadge.IsVisible = false;
        UpdateTelemetryQualityCard();
        UpdateFoveatedResolutionBadge();
    }

    private void ApplyTelemetry(HostTelemetrySnapshot snap)
    {
        StatFps.Text = $"{snap.Fps:F1} fps";

        double baseAbrMbps = snap.BaseAbrMbps > 0.0 ? snap.BaseAbrMbps : snap.ActiveAbrMbps;
        bool abrThrottled = baseAbrMbps < snap.ConfiguredMbps - 5.0;
        bool motionTrimmed = !abrThrottled && snap.ActiveAbrMbps < snap.ConfiguredMbps - 5.0;
        StatMbps.Text = abrThrottled
            ? $"{snap.MeanMbps:F0} Mbps (ABR {snap.ActiveAbrMbps:F0})"
            : motionTrimmed
                ? $"{snap.MeanMbps:F0} Mbps (Motion {snap.ActiveAbrMbps:F0})"
                : $"{snap.MeanMbps:F0} Mbps";
        StatMbps.Foreground = Brush.Parse(abrThrottled ? "#FBBF24" : "#E879F9");
        if (StatBitrateCard is not null)
            StatBitrateCard.BorderBrush = Brush.Parse(abrThrottled ? "#B45309" : "#6B21A8");

        StatEnc.Text = snap.UsesGpuEncode ? $"{snap.EncodeMs:F1} ms" : $"{snap.EncodeMs:F1} ms [CPU]";
        var (encFg, encBorder) = !snap.UsesGpuEncode
            ? ("#FBBF24", "#B45309")
            : snap.EncodeMs > 6.0
                ? ("#F87171", "#DC2626")
                : snap.EncodeMs >= 3.5
                    ? ("#FBBF24", "#B45309")
                    : ("#34D399", "#059669");
        StatEnc.Foreground = Brush.Parse(encFg);
        if (StatEncodeCard is not null)
            StatEncodeCard.BorderBrush = Brush.Parse(encBorder);

        double waitMs = snap.IsVr ? snap.DriverMs : snap.CaptureMs;
        double frameBudgetMs = snap.Fps > 1.0 ? 1000.0 / snap.Fps : 11.1;
        StatDriver.Text = $"{waitMs:F1} ms";
        var (drvFg, drvBorder) = waitMs > frameBudgetMs * 0.95
            ? ("#F87171", "#DC2626")
            : waitMs > frameBudgetMs * 0.80
                ? ("#FBBF24", "#B45309")
                : ("#F0F6FA", "#6B21A8");
        StatDriver.Foreground = Brush.Parse(drvFg);
        if (StatDriverCard is not null)
            StatDriverCard.BorderBrush = Brush.Parse(drvBorder);
        if (snap.FoveatedPeriphWidth > 0 && snap.FoveatedFocusWidth > 0)
        {
            _activeFoveatedStreaming = true;
            _activePeriphWidth = snap.FoveatedPeriphWidth;
            _activePeriphHeight = snap.FoveatedPeriphHeight;
            _activeFocusWidth = snap.FoveatedFocusWidth;
            _activeFocusHeight = snap.FoveatedFocusHeight;
            _latestFocusStatus = snap.FocusStatus;
            _latestFocusQualityStatus = snap.FocusQuality;
            _latestPeriphQualityStatus = snap.PeripheralQuality;
            UpdateLabels();
        }
        if (snap.HeadsetBatteryPercent <= 100 && !string.IsNullOrEmpty(_baseStatusText))
        {
            var chg = snap.HeadsetBatteryCharging ? " ⚡" : "";
            StatusText.Text = $"{_baseStatusText}  ·  Headset {snap.HeadsetBatteryPercent}%{chg}";
        }
    }

    internal void ShowPairingRequest(DiscoveryPayload req)
    {
        _pendingPairRequest = req;
        var fp = PairingStore.FormatFingerprintHex(req.DeviceId);
        PairingTitleText.Text = $"Pairing Request: {req.Name}";
        PairingSubText.Text = $"Fingerprint: {fp} — Allow this headset to connect?";
        PairingBanner.IsVisible = true;
    }

    private void OnApprovePairingClick(object? sender, RoutedEventArgs e)
    {
        if (_pendingPairRequest is { } req)
        {
            _session.ApprovePairing(req.DeviceId, req.Name);
            LogLine($"  pairing     approved {req.Name} ({PairingStore.FormatFingerprintHex(req.DeviceId)})");
        }
        _pendingPairRequest = null;
        PairingBanner.IsVisible = false;
    }

    private void OnDeclinePairingClick(object? sender, RoutedEventArgs e)
    {
        if (_pendingPairRequest is { } req)
        {
            _session.DeclinePairing(req.DeviceId);
            LogLine($"  pairing     declined {req.Name}");
        }
        _pendingPairRequest = null;
        PairingBanner.IsVisible = false;
    }

    private void OnLaunchGameClick(object? sender, RoutedEventArgs e)
    {
        if (GameCombo.SelectedItem is GameChoice g && g.AppId > 0)
        {
            if (SteamGameLibrary.LaunchGame(g.AppId, out var err))
                LogLine($"  steam       launching {g.Label}");
            else
                LogLine($"  steam       launch failed: {err}");
        }
    }

    private async void OnCopyLogClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var clipboard = GetTopLevel(this)?.Clipboard;
            if (clipboard is null) return;
            await clipboard.SetTextAsync(LogBox.Text ?? string.Empty);
            CopyLogButton.Content = "Copied";
            await Task.Delay(1200);
            CopyLogButton.Content = "Copy";
        }
        catch { }
    }

    private void OnTabClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
            SelectTab(tag);
    }

    private void SelectTab(string tag)
    {
        SettingsTabPanel.IsVisible = tag == "settings";
        AudioSystemTabPanel.IsVisible = tag == "audio";
        AdvancedTabPanel.IsVisible = tag == "advanced";
        LogsTabPanel.IsVisible = tag == "logs";
        if (tag == "advanced") SyncVideoCodecComboSelection(_session.VideoCodec);
        if (tag == "logs") RefreshBundleList();

        var tabs = new[]
        {
            (SettingsTabButton, tag == "settings"),
            (AudioSystemTabButton, tag == "audio"),
            (AdvancedTabButton, tag == "advanced"),
            (LogsTabButton, tag == "logs"),
        };
        foreach (var (btn, active) in tabs)
        {
            btn.Background = Brush.Parse(active ? "#0B354C" : "Transparent");
            btn.BorderBrush = Brush.Parse(active ? "#00E5FF" : "Transparent");
            btn.Foreground = Brush.Parse(active ? "#ECFEFF" : "#7EA2C0");
        }
    }

    private void OnClearLogClick(object? sender, RoutedEventArgs e) => LogBox.Text = string.Empty;

    private void OnOpenLogFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dir = AppPaths.LogDirectory;
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            LogLine($"  logs        could not open log folder: {ex.Message}");
        }
    }

    // --- session log bundles ---------------------------------------------------------

    private IReadOnlyList<SessionLogBundle> _bundles = [];

    private SessionLogBundle? SelectedBundle =>
        (SessionBundleList.SelectedItem as BundleRow)?.Bundle;

    private void OnRefreshBundlesClick(object? sender, RoutedEventArgs e) => RefreshBundleList();

    /// <summary>
    /// Re-reads the bundle directory. Cheap enough to call on every tab switch: it is a
    /// directory listing plus one small JSON read per bundle.
    /// </summary>
    private void RefreshBundleList()
    {
        var previous = SelectedBundle?.Directory;
        try
        {
            _bundles = _session.SessionLogs.ListBundles();
        }
        catch (Exception ex)
        {
            LogLine($"  logs        could not list session bundles: {ex.Message}");
            _bundles = [];
        }

        var rows = new List<BundleRow>(_bundles.Count);
        foreach (var bundle in _bundles)
        {
            var name = Path.GetFileName(bundle.Directory);
            var size = DirectorySizeText(bundle.Directory);
            rows.Add(new BundleRow(
                bundle,
                bundle.IsSnapshot ? "SNAP" : "END",
                name,
                size));
        }

        SessionBundleList.ItemsSource = rows;
        SessionBundleCountText.Text = rows.Count == 1 ? "1 saved" : $"{rows.Count} saved";
        SessionBundleEmptyText.IsVisible = rows.Count == 0;
        if (previous is not null)
        {
            var match = rows.FirstOrDefault(r =>
                string.Equals(r.Bundle.Directory, previous, StringComparison.OrdinalIgnoreCase));
            if (match is not null) SessionBundleList.SelectedItem = match;
        }
        if (SessionBundleList.SelectedItem is null && rows.Count > 0)
            SessionBundleList.SelectedItem = rows[0];

        UpdateBundleButtons();
        UpdateSelectedBundleHealth(SelectedBundle);
    }

    private static string DirectorySizeText(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return "--";
            var bytes = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Sum(f => new FileInfo(f).Length);
            return bytes >= 1024 * 1024
                ? $"{bytes / (1024.0 * 1024.0):0.0} MB"
                : $"{Math.Max(1, bytes / 1024)} KB";
        }
        catch
        {
            return "--";
        }
    }

    private bool _preparingSupportReport;

    private void UpdateBundleButtons()
    {
        var hasSelection = SelectedBundle is not null;
        var canReport = !_preparingSupportReport && (hasSelection || _session.IsRunning);
        if (ReportIssueButton is not null) ReportIssueButton.IsEnabled = canReport;
        if (ShareSupportButton is not null) ShareSupportButton.IsEnabled = canReport;
        OpenBundleButton.IsEnabled = hasSelection;
        ZipBundleButton.IsEnabled = hasSelection;
        CopyBundleButton.IsEnabled = hasSelection;
        SnapshotLogsButton.IsEnabled = _session.IsRunning && !_preparingSupportReport;
    }

    private void OnSessionBundleSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateBundleButtons();
        UpdateSelectedBundleHealth(SelectedBundle);
    }

    private static Avalonia.Media.IBrush GetHealthBrush(HealthSeverity severity) => severity switch
    {
        HealthSeverity.Critical => Avalonia.Media.SolidColorBrush.Parse("#EF4444"),
        HealthSeverity.Warning => Avalonia.Media.SolidColorBrush.Parse("#F59E0B"),
        HealthSeverity.Info => Avalonia.Media.SolidColorBrush.Parse("#38BDF8"),
        _ => Avalonia.Media.SolidColorBrush.Parse("#22C55E"),
    };

    private void UpdateSelectedBundleHealth(SessionLogBundle? bundle)
    {
        if (SelectedBundleHealthCard is null) return;
        if (bundle is null)
        {
            SelectedBundleHealthCard.IsVisible = false;
            return;
        }

        if (bundle.Health is not null)
        {
            RenderSelectedBundleHealth(bundle, bundle.Health);
            return;
        }

        // Legacy bundle written before persisted session.json health summaries: analyze on demand.
        SelectedBundleHealthCard.IsVisible = true;
        SelectedBundleHealthDot.Fill = Avalonia.Media.SolidColorBrush.Parse("#64748B");
        SelectedBundleHealthHeader.Text = Path.GetFileName(bundle.Directory);
        SelectedBundleHealthStatus.Text = "Analyzing...";
        SelectedBundleHealthStatus.Foreground = Avalonia.Media.SolidColorBrush.Parse("#94A3B8");
        SelectedBundleMetricsLine.IsVisible = false;
        SelectedBundleFindingsList.ItemsSource = Array.Empty<BundleFindingLineVm>();

        var dir = bundle.Directory;
        var target = bundle;
        _ = Task.Run(() => SessionBundleHealthAnalyzer.AnalyzeDirectory(dir)).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            var analyzed = t.Result;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (string.Equals(SelectedBundle?.Directory, dir, StringComparison.OrdinalIgnoreCase))
                    RenderSelectedBundleHealth(target, analyzed);
            });
        }, TaskScheduler.Default);
    }

    private void RenderSelectedBundleHealth(SessionLogBundle bundle, SessionHealthReport report)
    {
        SelectedBundleHealthCard.IsVisible = true;
        var overallBrush = GetHealthBrush(report.Overall);
        SelectedBundleHealthDot.Fill = overallBrush;

        var headset = !string.IsNullOrWhiteSpace(report.Summary?.HeadsetName)
            ? report.Summary.HeadsetName
            : Path.GetFileName(bundle.Directory);
        SelectedBundleHealthHeader.Text = report.Summary is { RefreshHz: > 0 } summary
            ? $"{headset} ({summary.RefreshHz} Hz)"
            : headset;
        SelectedBundleHealthStatus.Text = report.Findings.Count == 0
            ? "Smooth"
            : $"{report.Overall} ({report.Findings.Count})";
        SelectedBundleHealthStatus.Foreground = overallBrush;

        var metricsLine = report.Summary?.ToMetricsLine() ?? string.Empty;
        SelectedBundleMetricsLine.Text = metricsLine;
        SelectedBundleMetricsLine.IsVisible = !string.IsNullOrWhiteSpace(metricsLine);

        SelectedBundleFindingsList.ItemsSource = report.Findings.Count == 0
            ? new[]
            {
                new BundleFindingLineVm(
                    "No issues detected in this session.",
                    Avalonia.Media.SolidColorBrush.Parse("#22C55E"))
            }
            : report.Findings.Select(f => new BundleFindingLineVm(
                string.IsNullOrWhiteSpace(f.Recommendation)
                    ? $"[{f.Severity}] {f.Title}: {f.Detail}"
                    : $"[{f.Severity}] {f.Title}: {f.Detail} — {f.Recommendation}",
                GetHealthBrush(f.Severity))).ToArray();
    }

    private async void OnCaptureSnapshotClick(object? sender, RoutedEventArgs e)
    {
        // The capture blocks while the headset sends its log, so it must not run on the UI
        // thread: the window would freeze for the whole timeout on an unresponsive headset.
        SnapshotLogsButton.IsEnabled = false;
        SnapshotLogsButton.Content = "Capturing...";
        try
        {
            var bundle = await Task.Run(() => _session.CaptureSessionLogSnapshot());
            if (bundle is null)
            {
                LogLine("  logs        no session is being recorded, so there is nothing to snapshot");
            }
            else
            {
                LogLine($"  logs        snapshot written to {bundle.Directory}");
                RefreshBundleList();
                SelectBundle(bundle.Directory);
            }
        }
        catch (Exception ex)
        {
            LogLine($"  logs        snapshot failed: {ex.Message}");
        }
        finally
        {
            SnapshotLogsButton.Content = "Capture Now";
            UpdateBundleButtons();
        }
    }

    private void SelectBundle(string directory)
    {
        if (SessionBundleList.ItemsSource is not IEnumerable<BundleRow> rows) return;
        var match = rows.FirstOrDefault(r =>
            string.Equals(r.Bundle.Directory, directory, StringComparison.OrdinalIgnoreCase));
        if (match is not null) SessionBundleList.SelectedItem = match;
    }

    private void OnOpenBundleClick(object? sender, RoutedEventArgs e)
    {
        var bundle = SelectedBundle;
        if (bundle is null) return;
        try
        {
            Directory.CreateDirectory(bundle.Directory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = bundle.Directory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            LogLine($"  logs        could not open bundle: {ex.Message}");
        }
    }

    private void OnZipBundleClick(object? sender, RoutedEventArgs e)
    {
        var bundle = SelectedBundle;
        if (bundle is null) return;
        try
        {
            var zip = _session.SessionLogs.ZipBundle(bundle);
            if (zip is null)
            {
                LogLine("  logs        could not write the zip");
                return;
            }
            LogLine($"  logs        wrote {zip}");
            RefreshBundleList();
            SupportReportBuilder.RevealFileInFileManager(zip);
        }
        catch (Exception ex)
        {
            LogLine($"  logs        could not write the zip: {ex.Message}");
        }
    }

    private void OnReportIssueClick(object? sender, RoutedEventArgs e) =>
        _ = PrepareSupportReportAsync(openGitHubForm: true);

    private void OnShareSupportClick(object? sender, RoutedEventArgs e) =>
        _ = PrepareSupportReportAsync(openGitHubForm: false);

    private async Task PrepareSupportReportAsync(bool openGitHubForm)
    {
        if (_preparingSupportReport)
            return;

        _preparingSupportReport = true;
        UpdateBundleButtons();
        if (ReportIssueButton is not null && openGitHubForm)
            ReportIssueButton.Content = "Preparing...";
        if (ShareSupportButton is not null && !openGitHubForm)
            ShareSupportButton.Content = "Preparing...";

        try
        {
            var bundle = SelectedBundle;
            if (bundle is null && _session.IsRunning)
            {
                bundle = await Task.Run(() => _session.CaptureSessionLogSnapshot());
                if (bundle is not null)
                {
                    RefreshBundleList();
                    SelectBundle(bundle.Directory);
                }
            }
            else if (bundle is null)
            {
                bundle = _session.SessionLogs.ListBundles().FirstOrDefault();
                if (bundle is not null)
                {
                    RefreshBundleList();
                    SelectBundle(bundle.Directory);
                }
            }

            string? zipPath = null;
            SessionHealthReport? health = bundle?.Health;
            if (bundle is not null)
            {
                var targetBundle = bundle;
                zipPath = await Task.Run(() => _session.SessionLogs.ZipBundle(targetBundle));
                if (health is null)
                    health = await Task.Run(() => SessionBundleHealthAnalyzer.AnalyzeDirectory(targetBundle.Directory));
                RefreshBundleList();
                SelectBundle(targetBundle.Directory);
            }

            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            var verStr = ver is not null ? $"{ver.Major}.{ver.Minor}" : null;
            var summaryMd = SupportReportBuilder.BuildClipboardSummary(bundle, health, verStr, zipPath: zipPath);

            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
                await clipboard.SetTextAsync(summaryMd);

            if (!string.IsNullOrWhiteSpace(zipPath))
                SupportReportBuilder.RevealFileInFileManager(zipPath);

            if (openGitHubForm)
            {
                var url = SupportReportBuilder.BuildGitHubIssueUrl(bundle, health, verStr, zipPath: zipPath);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true,
                });
                LogLine(zipPath is not null
                    ? $"  support     opened pre-filled GitHub issue, copied diagnostics, and highlighted {Path.GetFileName(zipPath)}"
                    : "  support     opened pre-filled GitHub issue and copied diagnostics to clipboard");
            }
            else
            {
                LogLine(zipPath is not null
                    ? $"  support     copied diagnostics to clipboard and highlighted {Path.GetFileName(zipPath)} — paste & attach in Discord/GitHub"
                    : "  support     copied diagnostics summary to clipboard");
            }

            if (BundlePrivacyHintText is not null)
            {
                BundlePrivacyHintText.Text = zipPath is not null
                    ? $"Ready! Summary copied to clipboard and {Path.GetFileName(zipPath)} is highlighted in your file manager — just paste and drop the .zip."
                    : "Summary copied to clipboard (no saved session bundle found yet).";
            }
        }
        catch (Exception ex)
        {
            LogLine($"  support     could not prepare support bundle: {ex.Message}");
        }
        finally
        {
            _preparingSupportReport = false;
            if (ReportIssueButton is not null) ReportIssueButton.Content = "Report Issue";
            if (ShareSupportButton is not null) ShareSupportButton.Content = "Share / Copy";
            UpdateBundleButtons();
        }
    }

    private async void OnCopyBundleSummaryClick(object? sender, RoutedEventArgs e)
    {
        var bundle = SelectedBundle;
        if (bundle is null) return;
        try
        {
            var manifest = Path.Combine(bundle.Directory, SessionLogCollector.ManifestFileName);
            var text = File.Exists(manifest)
                ? await File.ReadAllTextAsync(manifest)
                : $"session {bundle.SessionId}\n{bundle.Directory}";
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null) await clipboard.SetTextAsync(text);
            LogLine("  logs        bundle summary copied to the clipboard");
        }
        catch (Exception ex)
        {
            LogLine($"  logs        could not copy the summary: {ex.Message}");
        }
    }

    private string _baseStatusText = string.Empty;

    private void SetRunningState(bool running, string status, bool streamingActive = false)
    {
        StartStopButton.Content = running ? (streamingActive ? "Stop Streamer" : "Stop Broadcast") : "Start Streamer";
        StartStopButton.Background = Brush.Parse(running ? "#BE185D" : "#0891B2");
        _baseStatusText = status;
        StatusText.Text = status;
        StatusDot.Fill = Brush.Parse(running ? "#22D3EE" : "#64748B");

        ApplyControlLockState(running, streamingActive);
        UpdateBundleButtons();

        if (!running || !streamingActive)
        {
            StatFps.Text = "-- fps";
            StatMbps.Text = "-- Mbps";
            StatMbps.Foreground = Brush.Parse("#E879F9");
            if (StatBitrateCard is not null) StatBitrateCard.BorderBrush = Brush.Parse("#6B21A8");
            StatEnc.Text = "-- ms";
            StatEnc.Foreground = Brush.Parse("#F0F6FA");
            if (StatEncodeCard is not null) StatEncodeCard.BorderBrush = Brush.Parse("#0E7490");
            StatDriver.Text = "-- ms";
            StatDriver.Foreground = Brush.Parse("#F0F6FA");
            if (StatDriverCard is not null) StatDriverCard.BorderBrush = Brush.Parse("#6B21A8");
            UpdateTelemetryQualityCard();
            if (!running) PairingBanner.IsVisible = false;
        }
    }

    private void EnsureProfileHydratedForSession(string? resolvedProfileKey)
    {
        if (string.IsNullOrEmpty(resolvedProfileKey))
            return;

        lock (_profileUiLock)
        {
            if (_selectedProfileKey != AutoProfileSelectionKey ||
                string.Equals(_detectedHeadsetKey, resolvedProfileKey, StringComparison.Ordinal))
            {
                return;
            }
            _detectedHeadsetKey = resolvedProfileKey;
        }

        _profiles.Reload();
        var resolved = _profiles.ResolveByKey(resolvedProfileKey);
        if (_session.LogLevel == StreamerLogLevel.Debug)
            LogLine($"  debug ui    hydrated profile '{resolvedProfileKey}' ({HeadsetProfileStore.FormatSourceLabel(resolved.Source)}) on attach");
        ApplyProfileSettingsToUi(resolved, keepSelection: true);
        SyncControlsFromLiveSessionIfRunning();
    }

    private void SyncControlsFromLiveSessionIfRunning()
    {
        if (!_session.IsRunning)
            return;

        bool prev = _applyingProfile;
        _applyingProfile = true;
        try
        {
            if (HudOverlayToggle.IsChecked != _session.HudOverlayEnabled)
                HudOverlayToggle.IsChecked = _session.HudOverlayEnabled;

            int liveMbps = _session.ConfiguredMbps;
            if (liveMbps > 0 && Math.Abs(MbpsSlider.Value - liveMbps) >= 0.5)
                MbpsSlider.Value = liveMbps;

            int reprojIdx = _session.CurrentMotionReprojectionMode switch
            {
                MotionReprojectionMode.Off => 0,
                MotionReprojectionMode.On => 2,
                _ => 1,
            };
            if (MotionReprojectionModeCombo.SelectedIndex != reprojIdx)
                MotionReprojectionModeCombo.SelectedIndex = reprojIdx;

            SyncVideoCodecComboSelection(_session.VideoCodec);
            UpdateVideoCodecUi(_session.VideoCodec);

            UpdateLabels();
        }
        finally
        {
            _applyingProfile = prev;
        }

        RefreshLatestSessionConfig();
        UpdateProfileBadge();
        UpdateSmoothToggleForWiredState();
    }

    private bool? _savedProfileSmoothBeforeWired;
    private const string SmoothJitterBufferDefaultTooltip =
        "Smooth: allows an adaptive +1-frame Wi-Fi jitter buffer to absorb wireless hiccups for ~0% stutters (+11-12.5 ms latency when active). Low Lat: disables buffering for lowest latency at the cost of occasional Wi-Fi repeats. Locked to Low Lat on wired USB/Ethernet. Applies live.";
    private AudioOutputMode _selectedAudioOutputMode = AudioOutputMode.HeadsetAndPc;

    private void ApplyAudioOutputModeUi(AudioOutputMode mode)
    {
        _selectedAudioOutputMode = mode;
        if (AudioModeHeadsetOnlyBtn is not null)
            AudioModeHeadsetOnlyBtn.IsChecked = mode == AudioOutputMode.HeadsetOnly;
        if (AudioModeBothBtn is not null)
            AudioModeBothBtn.IsChecked = mode == AudioOutputMode.HeadsetAndPc;
        if (AudioModePcOnlyBtn is not null)
            AudioModePcOnlyBtn.IsChecked = mode == AudioOutputMode.PcOnly;

        if (AudioSourceLabel is null || AudioOutputCombo is null)
            return;

        switch (mode)
        {
            case AudioOutputMode.PcOnly:
                AudioSourceLabel.Text = "Audio Source";
                AudioOutputCombo.IsEnabled = false;
                AudioOutputCombo.Opacity = 0.55;
                ToolTip.SetTip(AudioOutputCombo, "Audio streaming is off in PC Only mode.");
                break;
            case AudioOutputMode.HeadsetOnly:
                AudioSourceLabel.Text = "Mute PC Device";
                AudioOutputCombo.IsEnabled = true;
                AudioOutputCombo.Opacity = 1.0;
                ToolTip.SetTip(AudioOutputCombo, "Captures all apps and mutes this PC playback device while streaming.");
                break;
            default:
                AudioSourceLabel.Text = "Audio Source";
                AudioOutputCombo.IsEnabled = true;
                AudioOutputCombo.Opacity = 1.0;
                ToolTip.SetTip(AudioOutputCombo, "Select which PC playback device to mirror to the headset.");
                break;
        }
    }

    private void OnAudioOutputModeButtonClick(object? sender, RoutedEventArgs e)
    {
        var mode = AudioOutputModeCodec.Parse((sender as Control)?.Tag as string);
        ApplyAudioOutputModeUi(mode);
        if (_initializing || _applyingProfile) return;
        _session.SetAudioOutputMode(mode);
        RefreshLatestSessionConfig();
        UpdateProfileBadge();
    }

    private void UpdateSmoothToggleForWiredState()
    {
        if (SmoothJitterBufferRow is null || SmoothJitterBufferToggle is null)
            return;

        bool isWired = _session.IsRunning &&
                       (_session.CurrentStatus.ClientEndPoint?.StartsWith("USB (", StringComparison.OrdinalIgnoreCase) == true);
        if (isWired)
        {
            if (_savedProfileSmoothBeforeWired is null)
                _savedProfileSmoothBeforeWired = SmoothJitterBufferToggle.IsChecked ?? false;

            bool prev = _applyingProfile;
            _applyingProfile = true;
            try
            {
                if (SmoothJitterBufferToggle.IsChecked != false)
                    SmoothJitterBufferToggle.IsChecked = false;
            }
            finally
            {
                _applyingProfile = prev;
            }
            SmoothJitterBufferRow.IsEnabled = false;
            ToolTip.SetTip(SmoothJitterBufferRow, "Wired connections lock to Low Latency (0-frame jitter buffer).");
        }
        else
        {
            SmoothJitterBufferRow.IsEnabled = !IsAutoWaitingLocked();
            ToolTip.SetTip(SmoothJitterBufferRow, SmoothJitterBufferDefaultTooltip);
            if (_savedProfileSmoothBeforeWired is bool saved)
            {
                _savedProfileSmoothBeforeWired = null;
                bool prev = _applyingProfile;
                _applyingProfile = true;
                try
                {
                    if (SmoothJitterBufferToggle.IsChecked != saved)
                        SmoothJitterBufferToggle.IsChecked = saved;
                }
                finally
                {
                    _applyingProfile = prev;
                }
            }
        }
    }

    private bool IsAutoWaitingLocked()
    {
        if (_session.CurrentStatus.State is HostSessionState.PreparingSteamVr or HostSessionState.Streaming)
            return false;
        lock (_profileUiLock)
            return _selectedProfileKey == AutoProfileSelectionKey && string.IsNullOrEmpty(_detectedHeadsetKey);
    }

    private void ApplyControlLockState(bool? runningOverride = null, bool? streamingOverride = null)
    {
        var running = runningOverride ?? _session.IsRunning;
        var streamingActive = streamingOverride ??
            (_session.CurrentStatus.State is HostSessionState.PreparingSteamVr or HostSessionState.Streaming);
        var autoWaiting = IsAutoWaitingLocked();
        var editableSettings = (!running || !streamingActive) && !autoWaiting;
        var canLiveTune = !autoWaiting && (editableSettings || (running && streamingActive));

        var isPyroWave = _session.VideoCodec == PyrolinkVR.Video.VideoCodecId.PyroWave;
        var isHybrid = _session.VideoCodec == PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave;
        var hasPyroWaveFocus = isPyroWave || isHybrid;
        var isVrFoveated = isHybrid || FoveatedStreamingToggle.IsChecked == true;
        VrModeRow.IsVisible = false;
        VrModeRow.IsEnabled = false;
        FoveatedStreamingRow.IsEnabled = editableSettings && !isHybrid;
        ToolTip.SetTip(FoveatedStreamingRow, isHybrid
            ? "Hybrid mode always uses foveated streaming (HEVC periphery + PyroWave focus)."
            : null);
        Chroma444Row.IsEnabled = hasPyroWaveFocus && !autoWaiting && (editableSettings || isVrFoveated);
        FocusCdf97Row.IsEnabled = hasPyroWaveFocus && !autoWaiting && (editableSettings || isVrFoveated);
        CompositorFilterRow.IsEnabled = !autoWaiting;
        ClientLumaSharpenRow.IsEnabled = !autoWaiting;
        var isWiredStreaming = running && streamingActive &&
                               (_session.CurrentStatus.ClientEndPoint?.StartsWith("USB (", StringComparison.OrdinalIgnoreCase) == true);
        if (isWiredStreaming)
        {
            if (_savedProfileSmoothBeforeWired is null)
                _savedProfileSmoothBeforeWired = SmoothJitterBufferToggle.IsChecked ?? false;
            bool prev = _applyingProfile;
            _applyingProfile = true;
            try
            {
                if (SmoothJitterBufferToggle.IsChecked != false)
                    SmoothJitterBufferToggle.IsChecked = false;
            }
            finally
            {
                _applyingProfile = prev;
            }
            SmoothJitterBufferRow.IsEnabled = false;
            ToolTip.SetTip(SmoothJitterBufferRow, "Wired connections lock to Low Latency (0-frame jitter buffer).");
        }
        else
        {
            SmoothJitterBufferRow.IsEnabled = !autoWaiting;
            ToolTip.SetTip(SmoothJitterBufferRow, SmoothJitterBufferDefaultTooltip);
            if (_savedProfileSmoothBeforeWired is bool saved)
            {
                _savedProfileSmoothBeforeWired = null;
                bool prev = _applyingProfile;
                _applyingProfile = true;
                try
                {
                    if (SmoothJitterBufferToggle.IsChecked != saved)
                        SmoothJitterBufferToggle.IsChecked = saved;
                }
                finally
                {
                    _applyingProfile = prev;
                }
            }
        }
        AdaptiveBitrateRow.IsEnabled = !autoWaiting;
        MotionBitrateRow.IsEnabled = !autoWaiting && AdaptiveBitrateToggle.IsChecked == true;
        DynamicPeriphRow.IsEnabled = isPyroWave && !autoWaiting && (editableSettings || isVrFoveated);
        GpuGovernorRow.IsEnabled = !autoWaiting && (editableSettings || isVrFoveated);
        ConditionalReplenishmentRow.IsEnabled = hasPyroWaveFocus && !autoWaiting && (editableSettings || isVrFoveated);
        HudOverlayRow.IsEnabled = !autoWaiting;
        MbpsRow.IsEnabled = canLiveTune;
        FpsRow.IsEnabled = editableSettings;
        PeriphRow.IsEnabled = !autoWaiting && (editableSettings || isVrFoveated);
        FocusMultRow.IsEnabled = !autoWaiting && (editableSettings || isVrFoveated);
        FocusXRow.IsEnabled = !autoWaiting && (editableSettings || isVrFoveated);
        FocusYRow.IsEnabled = !autoWaiting && (editableSettings || isVrFoveated);
        if (FocusQualityRow is not null)
            FocusQualityRow.IsEnabled = hasPyroWaveFocus && !autoWaiting && (editableSettings || isVrFoveated);
        AudioOutputRow.IsEnabled = canLiveTune;
        MicTargetRow.IsEnabled = canLiveTune;
        MicGainRow.IsEnabled = canLiveTune;
        HapticsRow.IsEnabled = canLiveTune;
        HandTrackingRow.IsEnabled = !autoWaiting;
        if (VoidHandColorRow is not null)
            VoidHandColorRow.IsEnabled = !autoWaiting;
        AutoApproveRow.IsEnabled = editableSettings;
        LogLevelRow.IsEnabled = true;

        var canSelectProfile = !running || !streamingActive;
        ProfileCombo.IsEnabled = canSelectProfile;
        NewProfileToggleButton.IsEnabled = canSelectProfile;
        SaveProfileButton.IsEnabled = !autoWaiting && (editableSettings || _loadedProfile is not null);
        if (autoWaiting)
            ResetProfileButton.IsEnabled = false;
        else
            UpdateProfileBadge();
    }

    private void LogLine(string line)
    {
        Console.WriteLine(line);
        AppendLog(line);
    }

    private void AppendLog(string line)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AppendLog(line));
            return;
        }
        var text = LogBox.Text ?? string.Empty;
        if (text.Length > 24_000)
            text = text[^12_000..];
        LogBox.Text = text + line + Environment.NewLine;
        LogBox.CaretIndex = LogBox.Text.Length;
    }

    private string ActiveProfileTargetKey
    {
        get
        {
            lock (_profileUiLock)
            {
                if (_selectedProfileKey != AutoProfileSelectionKey)
                    return _selectedProfileKey;
                return string.IsNullOrEmpty(_detectedHeadsetKey)
                    ? HeadsetProfileStore.DefaultKey
                    : _detectedHeadsetKey;
            }
        }
    }

    private void RefreshProfileCombo(string selectKey)
    {
        _applyingProfile = true;
        try
        {
            var items = new List<ComboChoice>
            {
                new(AutoProfileSelectionKey, "Auto (Detect on Connect)")
            };
            foreach (var key in _profiles.GetProfileKeys())
            {
                var suffix = _profiles.HasCustomOverride(key)
                    ? (_profiles.HasDistributedDefault(key) ? " [Custom]" : " [User]")
                    : (_profiles.HasDistributedDefault(key) ? " [Default]" : string.Empty);
                items.Add(new ComboChoice(key, key + suffix));
            }
            ProfileCombo.ItemsSource = items;
            var idx = items.FindIndex(c => string.Equals(c.Id, selectKey, StringComparison.OrdinalIgnoreCase));
            ProfileCombo.SelectedIndex = idx >= 0 ? idx : 0;
            lock (_profileUiLock)
                _selectedProfileKey = (ProfileCombo.SelectedItem as ComboChoice)?.Id ?? AutoProfileSelectionKey;
        }
        finally
        {
            _applyingProfile = false;
        }
    }

    private void OnProfileComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _applyingProfile) return;
        var chosen = (ProfileCombo.SelectedItem as ComboChoice)?.Id ?? AutoProfileSelectionKey;
        lock (_profileUiLock)
        {
            _selectedProfileKey = chosen;
            if (chosen != AutoProfileSelectionKey)
                _detectedHeadsetKey = null;
        }
        var target = chosen == AutoProfileSelectionKey ? HeadsetProfileStore.DefaultKey : chosen;
        ApplyProfileSettingsToUi(_profiles.ResolveByKey(target), keepSelection: true, pushLiveUpdates: true);
        RefreshLatestSessionConfig();
    }

    private void OnSaveProfileClick(object? sender, RoutedEventArgs e)
    {
        var targetKey = ActiveProfileTargetKey;
        var current = CaptureUiSettings();
        _profiles.SaveCustomProfile(targetKey, current);
        LogLine($"  profile     saved custom override for '{targetKey}'");

        var nextSelection = _selectedProfileKey == AutoProfileSelectionKey && _detectedHeadsetKey is null
            ? targetKey
            : _selectedProfileKey;
        RefreshProfileCombo(nextSelection);
        ApplyProfileSettingsToUi(_profiles.ResolveByKey(targetKey), keepSelection: true);
        RefreshLatestSessionConfig();
    }

    private void OnNewProfileToggleClick(object? sender, RoutedEventArgs e)
    {
        NewProfileBar.IsVisible = !NewProfileBar.IsVisible;
        if (NewProfileBar.IsVisible)
        {
            NewProfileNameBox.Text = string.Empty;
            NewProfileNameBox.Focus();
        }
    }

    private void OnCreateProfileClick(object? sender, RoutedEventArgs e)
    {
        var name = (NewProfileNameBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(name)) return;
        _profiles.SaveCustomProfile(name, CaptureUiSettings());
        NewProfileBar.IsVisible = false;
        LogLine($"  profile     created custom profile '{name}'");

        lock (_profileUiLock)
            _detectedHeadsetKey = null;
        RefreshProfileCombo(name);
        ApplyProfileSettingsToUi(_profiles.ResolveByKey(name), keepSelection: true);
        RefreshLatestSessionConfig();
    }

    private void OnCancelNewProfileClick(object? sender, RoutedEventArgs e)
    {
        NewProfileBar.IsVisible = false;
    }

    private void OnResetProfileClick(object? sender, RoutedEventArgs e)
    {
        var targetKey = ActiveProfileTargetKey;
        if (_profiles.ResetCustomProfile(targetKey))
        {
            var hadDefault = _profiles.HasDistributedDefault(targetKey);
            LogLine(hadDefault
                ? $"  profile     reset '{targetKey}' to distributed default"
                : $"  profile     deleted custom profile '{targetKey}'");

            var selectAfter = hadDefault ? _selectedProfileKey : AutoProfileSelectionKey;
            var loadAfter = hadDefault ? targetKey : HeadsetProfileStore.DefaultKey;
            RefreshProfileCombo(selectAfter);
            ApplyProfileSettingsToUi(_profiles.ResolveByKey(loadAfter), keepSelection: true, pushLiveUpdates: true);
            RefreshLatestSessionConfig();
            return;
        }

        if (_loadedProfile is not null)
        {
            LogLine($"  profile     reverted unsaved changes for '{targetKey}'");
            ApplyProfileSettingsToUi(_loadedProfile, keepSelection: true, pushLiveUpdates: true);
            RefreshLatestSessionConfig();
        }
    }

    private void ApplyProfileSettingsToUi(
        ResolvedHeadsetProfile profile,
        bool keepSelection,
        bool pushLiveUpdates = false)
    {
        var previous = pushLiveUpdates && _session.IsRunning ? CaptureUiSettings() : null;
        _applyingProfile = true;
        try
        {
            _loadedProfile = profile;
            var s = profile.Settings;
            VrModeToggle.IsChecked = true;
            FoveatedStreamingToggle.IsChecked = s.FoveatedStreaming;
            Chroma444Toggle.IsChecked = s.Chroma444;
            FocusCdf97Toggle.IsChecked = s.FocusCdf97;
            CompositorFilterToggle.IsChecked = s.CompositorFilter;
            ClientLumaSharpenToggle.IsChecked = s.ClientLumaSharpen;
            SmoothJitterBufferToggle.IsChecked = s.SmoothJitterBuffer;
            AdaptiveBitrateToggle.IsChecked = s.AdaptiveBitrate;
            MotionBitrateToggle.IsChecked = s.MotionBitrateScaling;
            DynamicPeriphToggle.IsChecked = s.DynamicPeripheralScale;
            GpuGovernorToggle.IsChecked = s.HeadsetGpuGovernor;
            ConditionalReplenishmentToggle.IsChecked = s.ConditionalReplenishment;
            HudOverlayToggle.IsChecked = s.HudOverlay;
            ApplyAudioOutputModeUi(s.AudioOutputMode);
            MbpsSlider.Value = Math.Clamp(s.BitrateMbps, MbpsSlider.Minimum, MbpsSlider.Maximum);
            FpsSlider.Value = Math.Clamp(s.TargetFps, FpsSlider.Minimum, FpsSlider.Maximum);
            PeriphSlider.Value = Math.Clamp(s.PeripheralMultiplier, PeriphSlider.Minimum, PeriphSlider.Maximum);
            FocusMultSlider.Value = Math.Clamp(s.FocusMultiplier, FocusMultSlider.Minimum, FocusMultSlider.Maximum);
            FocusXSlider.Value = Math.Clamp(s.HorizontalFocusSection, FocusXSlider.Minimum, FocusXSlider.Maximum);
            FocusYSlider.Value = Math.Clamp(s.VerticalFocusSection, FocusYSlider.Minimum, FocusYSlider.Maximum);
            if (FocusQualitySlider is not null)
                FocusQualitySlider.Value = Math.Clamp(FoveatedGeometry.SanitizeFocusQualityCeilingDb(s.FocusQualityCeilingDb), FocusQualitySlider.Minimum, FocusQualitySlider.Maximum);
            MicGainSlider.Value = Math.Clamp(s.MicGainDb, MicGainSlider.Minimum, MicGainSlider.Maximum);
            HapticsSlider.Value = Math.Clamp(s.HapticsStrengthPercent, HapticsSlider.Minimum, HapticsSlider.Maximum);
            var sanitizedHandMode = HeadsetProfileSettings.SanitizeHandTrackingMode(s.HandTrackingMode);
            HandTrackingCombo.SelectedIndex = HandTrackingModeToIndex(sanitizedHandMode);
            if (VoidHandColorCombo is not null)
            {
                var targetColor = HeadsetProfileSettings.SanitizeVoidHandColor(s.VoidHandColor);
                var colorIdx = Array.FindIndex(VoidHandColorItems, item => item.Value == targetColor);
                VoidHandColorCombo.SelectedIndex = colorIdx >= 0 ? colorIdx : 1;
            }
            AutoApproveToggle.IsChecked = s.AutoApprovePairing;
            var resolvedGlobal = _session.GlobalSettings ?? _globalSettings.Load();
            var profCodec = NormalizeUiVideoCodec(!string.IsNullOrWhiteSpace(s.VideoCodec)
                ? PyrolinkVR.Video.VideoCodecCatalog.ParseOrDefault(s.VideoCodec, PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave)
                : PyrolinkVR.Video.VideoCodecCatalog.ParseOrDefault(resolvedGlobal.VideoCodec, PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave));
            if (profCodec != PyrolinkVR.Video.VideoCodecId.PyroWave &&
                _codecAvailabilityProbed &&
                !_codecSupported[VideoCodecToIndex(profCodec)])
            {
                profCodec = PyrolinkVR.Video.VideoCodecId.PyroWave;
            }
            SyncVideoCodecComboSelection(profCodec);
            UpdateVideoCodecUi(profCodec);

            if (AudioOutputCombo.ItemsSource is List<ComboChoice> outs)
            {
                var idx = string.IsNullOrEmpty(s.AudioOutputDeviceId)
                    ? 0
                    : outs.FindIndex(c => c.Id == s.AudioOutputDeviceId);
                AudioOutputCombo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            if (MicTargetCombo.ItemsSource is List<ComboChoice> mics)
            {
                var idx = string.IsNullOrEmpty(s.MicTargetDeviceId)
                    ? 0
                    : mics.FindIndex(c => c.Id == s.MicTargetDeviceId);
                MicTargetCombo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            if (!keepSelection)
                RefreshProfileCombo(profile.ProfileKey);
            UpdateLabels();
        }
        finally
        {
            _applyingProfile = false;
        }
        RefreshLatestSessionConfig();
        if (pushLiveUpdates && _session.IsRunning && previous is not null)
        {
            PushLiveProfileDeltas(previous, profile.Settings);
        }
        else
        {
            ResetLiveSentTracking(profile.Settings);
        }
        UpdateProfileBadge();
        ApplyControlLockState();
    }

    private void PushLiveProfileDeltas(HeadsetProfileSettings previous, HeadsetProfileSettings next)
    {
        if (_liveTuning.TryCreateBitrateCommand(next.BitrateMbps, out _))
            _session.SetBitrateMbps(next.BitrateMbps, out _);

        if (PeriphRow.IsEnabled && _liveTuning.TryCreatePeripheralCommand(next.PeripheralMultiplier, out var periphCmd))
            _session.ApplyLiveCommand(periphCmd, out _);
        if (FocusMultRow.IsEnabled && _liveTuning.TryCreateFocusMultCommand(next.FocusMultiplier, out var focusMultCmd))
            _session.ApplyLiveCommand(focusMultCmd, out _);
        if (FocusXRow.IsEnabled && _liveTuning.TryCreateFocusXCommand(next.HorizontalFocusSection, out var focusXCmd))
            _session.ApplyLiveCommand(focusXCmd, out _);
        if (FocusYRow.IsEnabled && _liveTuning.TryCreateFocusYCommand(next.VerticalFocusSection, out var focusYCmd))
            _session.ApplyLiveCommand(focusYCmd, out _);
        if (FocusQualityRow is not null && FocusQualityRow.IsEnabled && _liveTuning.TryCreateFocusQualityCommand(next.FocusQualityCeilingDb, out var focusQualCmd))
            _session.ApplyLiveCommand(focusQualCmd, out _);

        if (_liveTuning.TryCreateAudioOutputCommand(next.AudioOutputDeviceId, out var audioOutCmd))
            _session.ApplyLiveCommand(audioOutCmd, out _);
        if (_liveTuning.TryCreateMicTargetCommand(next.MicTargetDeviceId, out var micCmd))
        {
            _session.ApplyLiveCommand(micCmd, out var micSummary);
            if (!string.IsNullOrWhiteSpace(micSummary)) AppendLog(micSummary);
        }
        if (_liveTuning.TryCreateMicGainCommand(next.MicGainDb, out var micGainCmd))
            _session.ApplyLiveCommand(micGainCmd, out _);
        if (_liveTuning.TryCreateHapticsCommand(next.HapticsStrengthPercent, out var hapticsCmd))
            _session.ApplyLiveCommand(hapticsCmd, out _);
        if (_liveTuning.TryCreateHandTrackingCommand(next.HandTrackingMode, out var handCmd))
            _session.ApplyLiveCommand(handCmd, out _);
        if (_liveTuning.TryCreateVoidHandColorCommand(next.VoidHandColor, out var colorCmd))
            _session.ApplyLiveCommand(colorCmd, out _);

        if (previous.HudOverlay != next.HudOverlay)
            _session.SetHudOverlay(next.HudOverlay, out _);
        if (previous.CompositorFilter != next.CompositorFilter ||
            previous.ClientLumaSharpen != next.ClientLumaSharpen)
        {
            var comp = next.CompositorFilter ? "on" : "off";
            var luma = next.ClientLumaSharpen ? "on" : "off";
            _session.ApplyLiveCommand($"sharpness {comp} {luma}", out _);
        }
        if (previous.SmoothJitterBuffer != next.SmoothJitterBuffer)
            _session.ApplyLiveCommand(next.SmoothJitterBuffer ? "smooth on" : "smooth off", out _);
        if (previous.AdaptiveBitrate != next.AdaptiveBitrate)
            _session.ApplyLiveCommand(next.AdaptiveBitrate ? "abr on" : "abr off", out _);
        if (previous.MotionBitrateScaling != next.MotionBitrateScaling)
            _session.ApplyLiveCommand(next.MotionBitrateScaling ? "motion on" : "motion off", out _);
        if (previous.DynamicPeripheralScale != next.DynamicPeripheralScale)
            _session.ApplyLiveCommand(next.DynamicPeripheralScale ? "dynperiph on" : "dynperiph off", out _);
        if (previous.HeadsetGpuGovernor != next.HeadsetGpuGovernor)
            _session.ApplyLiveCommand(next.HeadsetGpuGovernor ? "gpugov on" : "gpugov off", out _);
        if (previous.ConditionalReplenishment != next.ConditionalReplenishment)
            _session.ApplyLiveCommand(next.ConditionalReplenishment ? "cr on" : "cr off", out _);
        if (previous.Chroma444 != next.Chroma444)
            _session.ApplyLiveCommand(next.Chroma444 ? "chroma444 on" : "chroma444 off", out _);
        if (previous.FocusCdf97 != next.FocusCdf97)
            _session.ApplyLiveCommand(next.FocusCdf97 ? "focuscdf97 on" : "focuscdf97 off", out _);
        var prevWarp = FoveatedGeometry.ParseHardwareWarpMode(previous.HardwareWarpMode);
        var nextWarp = FoveatedGeometry.ParseHardwareWarpMode(next.HardwareWarpMode);
        if (prevWarp != nextWarp)
            _session.SetHardwareWarpMode(nextWarp);
        var prevCodec = NormalizeUiVideoCodec(
            PyrolinkVR.Video.VideoCodecCatalog.ParseOrDefault(previous.VideoCodec, PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave));
        var nextCodec = NormalizeUiVideoCodec(
            PyrolinkVR.Video.VideoCodecCatalog.ParseOrDefault(next.VideoCodec, PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave));
        if (prevCodec != nextCodec)
            _session.SetVideoCodec(nextCodec);
    }

    private void UpdateProfileBadge()
    {
        if (ProfileBadgeText is null || _loadedProfile is null) return;
        var current = CaptureUiSettings();
        var dirty = !current.ValueEquals(_loadedProfile.Settings);
        var targetKey = ActiveProfileTargetKey;
        var isAutoWaiting = IsAutoWaitingLocked();

        string label;
        string borderHex;
        string textHex;
        if (isAutoWaiting)
        {
            label = "Auto · Select profile to edit";
            borderHex = "#194262";
            textHex = "#7EA2C0";
        }
        else if (dirty)
        {
            label = $"{targetKey} · Modified *";
            borderHex = "#F59E0B";
            textHex = "#FDE68A";
        }
        else
        {
            (label, borderHex, textHex) = _loadedProfile.Source switch
            {
                HeadsetProfileSource.CustomOverride => ($"{_loadedProfile.ProfileKey} · Custom", "#D946EF", "#F5D0FE"),
                HeadsetProfileSource.CustomProfile => ($"{_loadedProfile.ProfileKey} · User", "#D946EF", "#F5D0FE"),
                HeadsetProfileSource.DistributedDefault => ($"{_loadedProfile.ProfileKey} · Default", "#00E5FF", "#A5F3FC"),
                _ => ($"{_loadedProfile.ProfileKey}", "#194262", "#94A3B8"),
            };
        }

        ProfileBadgeText.Text = label;
        ProfileBadgeText.Foreground = Brush.Parse(textHex);
        ProfileBadge.BorderBrush = Brush.Parse(borderHex);

        var hasCustom = _profiles.HasCustomOverride(targetKey);
        var hasDefault = _profiles.HasDistributedDefault(targetKey);
        ResetProfileButton.Content = hasDefault || !hasCustom ? "Reset Default" : "Delete";
        ResetProfileButton.IsEnabled = !isAutoWaiting && (hasCustom || dirty);
        UpdateAdvancedModifiedIndicator();
    }

    private void UpdateAdvancedModifiedIndicator()
    {
        if (AdvancedModifiedDot is null || AdvancedModifiedText is null ||
            AdvancedModifiedBadge is null || ResetAdvancedButton is null)
            return;

        var defProfile = _profiles.GetDistributedDefault(ActiveProfileTargetKey);
        var defGlobal = new GlobalStreamerSettings();
        var curGlobal = _session.GlobalSettings ?? _globalSettings.Load();
        bool effectiveSmooth = _savedProfileSmoothBeforeWired ?? (SmoothJitterBufferToggle.IsChecked == true);
        double curFocusDb = FocusQualitySlider is not null
            ? FoveatedGeometry.SanitizeFocusQualityCeilingDb(FocusQualitySlider.Value)
            : defProfile.FocusQualityCeilingDb;

        bool profileAdvancedDiff =
            (Chroma444Toggle.IsChecked == true) != defProfile.Chroma444 ||
            (FocusCdf97Toggle.IsChecked == true) != defProfile.FocusCdf97 ||
            (CompositorFilterToggle.IsChecked == true) != defProfile.CompositorFilter ||
            effectiveSmooth != defProfile.SmoothJitterBuffer ||
            (AdaptiveBitrateToggle.IsChecked == true) != defProfile.AdaptiveBitrate ||
            (MotionBitrateToggle.IsChecked == true) != defProfile.MotionBitrateScaling ||
            (DynamicPeriphToggle.IsChecked == true) != defProfile.DynamicPeripheralScale ||
            (GpuGovernorToggle.IsChecked == true) != defProfile.HeadsetGpuGovernor ||
            (ConditionalReplenishmentToggle.IsChecked == true) != defProfile.ConditionalReplenishment ||
            Math.Abs(curFocusDb - defProfile.FocusQualityCeilingDb) > 0.05 ||
            (AutoApproveToggle.IsChecked == true) != defProfile.AutoApprovePairing;

        bool globalAdvancedDiff =
            !string.Equals(curGlobal.VideoCodec, defGlobal.VideoCodec, StringComparison.OrdinalIgnoreCase) ||
            curGlobal.ReprojectionBackend != defGlobal.ReprojectionBackend ||
            curGlobal.ShowInSteamVrDashboard != defGlobal.ShowInSteamVrDashboard ||
            curGlobal.CheckForUpdates != defGlobal.CheckForUpdates ||
            curGlobal.LogLevel != defGlobal.LogLevel ||
            curGlobal.AutoCollectSessionLogs != defGlobal.AutoCollectSessionLogs ||
            curGlobal.RedactSessionLogs != defGlobal.RedactSessionLogs ||
            curGlobal.AutoZipSessionLogs != defGlobal.AutoZipSessionLogs ||
            curGlobal.SessionLogRetentionCount != defGlobal.SessionLogRetentionCount ||
            curGlobal.ClientLogMaxKb != defGlobal.ClientLogMaxKb;

        bool modified = profileAdvancedDiff || globalAdvancedDiff;
        AdvancedModifiedDot.IsVisible = modified;
        AdvancedModifiedText.Text = modified ? "Modified" : "Defaults";
        AdvancedModifiedText.Foreground = Brush.Parse(modified ? "#FDE68A" : "#7EA2C0");
        AdvancedModifiedBadge.BorderBrush = Brush.Parse(modified ? "#F59E0B" : "#194262");
        ResetAdvancedButton.IsEnabled = modified && !IsAutoWaitingLocked();
    }

    private void OnResetAdvancedClick(object? sender, RoutedEventArgs e)
    {
        if (IsAutoWaitingLocked()) return;

        var previous = _session.IsRunning ? CaptureUiSettings() : null;
        var defProfile = _profiles.GetDistributedDefault(ActiveProfileTargetKey);
        var defGlobal = new GlobalStreamerSettings();

        _applyingProfile = true;
        _initializing = true;
        try
        {
            Chroma444Toggle.IsChecked = defProfile.Chroma444;
            FocusCdf97Toggle.IsChecked = defProfile.FocusCdf97;
            CompositorFilterToggle.IsChecked = defProfile.CompositorFilter;
            if (_savedProfileSmoothBeforeWired is not null)
                _savedProfileSmoothBeforeWired = defProfile.SmoothJitterBuffer;
            else
                SmoothJitterBufferToggle.IsChecked = defProfile.SmoothJitterBuffer;
            AdaptiveBitrateToggle.IsChecked = defProfile.AdaptiveBitrate;
            MotionBitrateToggle.IsChecked = defProfile.MotionBitrateScaling;
            DynamicPeriphToggle.IsChecked = defProfile.DynamicPeripheralScale;
            GpuGovernorToggle.IsChecked = defProfile.HeadsetGpuGovernor;
            ConditionalReplenishmentToggle.IsChecked = defProfile.ConditionalReplenishment;
            if (FocusQualitySlider is not null)
                FocusQualitySlider.Value = Math.Clamp(defProfile.FocusQualityCeilingDb, FocusQualitySlider.Minimum, FocusQualitySlider.Maximum);
            AutoApproveToggle.IsChecked = defProfile.AutoApprovePairing;

            var resetCodec = NormalizeUiVideoCodec(
                !string.IsNullOrWhiteSpace(defProfile.VideoCodec)
                    ? PyrolinkVR.Video.VideoCodecCatalog.ParseOrDefault(defProfile.VideoCodec, PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave)
                    : PyrolinkVR.Video.VideoCodecCatalog.ParseOrDefault(defGlobal.VideoCodec, PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave));
            if (resetCodec != PyrolinkVR.Video.VideoCodecId.PyroWave && _codecAvailabilityProbed && !_codecSupported[VideoCodecToIndex(resetCodec)])
                resetCodec = PyrolinkVR.Video.VideoCodecId.PyroWave;
            SyncVideoCodecComboSelection(resetCodec);
            UpdateVideoCodecUi(resetCodec);
            ReprojectionBackendCombo.SelectedIndex = (int)defGlobal.ReprojectionBackend;
            UpdateReprojectionMethodUi(defGlobal.ReprojectionBackend);
            SteamVrDashboardTrayToggle.IsChecked = defGlobal.ShowInSteamVrDashboard;
            if (CheckUpdatesToggle is not null)
                CheckUpdatesToggle.IsChecked = defGlobal.CheckForUpdates;
            LogLevelCombo.SelectedIndex = defGlobal.LogLevel == StreamerLogLevel.Debug ? 1 : 0;
            CollectSessionLogsToggle.IsChecked = defGlobal.AutoCollectSessionLogs;
            RedactSessionLogsToggle.IsChecked = defGlobal.RedactSessionLogs;
            AutoZipSessionLogsToggle.IsChecked = defGlobal.AutoZipSessionLogs;
            SessionLogRetentionCombo.SelectedIndex = defGlobal.SessionLogRetentionCount switch
            {
                <= 10 => 0,
                <= 20 => 1,
                <= 50 => 2,
                _ => 3,
            };
            ClientLogSizeCombo.SelectedIndex = defGlobal.ClientLogMaxKb switch
            {
                <= 256 => 0,
                <= 512 => 1,
                _ => 2,
            };
            UpdateLabels();
        }
        finally
        {
            _applyingProfile = false;
            _initializing = false;
        }

        UpdateGlobalSettings(s => s with
        {
            VideoCodec = defGlobal.VideoCodec,
            HardwareWarpMode = defGlobal.HardwareWarpMode,
            ReprojectionBackend = defGlobal.ReprojectionBackend,
            ShowInSteamVrDashboard = defGlobal.ShowInSteamVrDashboard,
            CheckForUpdates = defGlobal.CheckForUpdates,
            LogLevel = defGlobal.LogLevel,
            AutoCollectSessionLogs = defGlobal.AutoCollectSessionLogs,
            RedactSessionLogs = defGlobal.RedactSessionLogs,
            AutoZipSessionLogs = defGlobal.AutoZipSessionLogs,
            SessionLogRetentionCount = defGlobal.SessionLogRetentionCount,
            ClientLogMaxKb = defGlobal.ClientLogMaxKb,
        });
        var targetResetCodec = NormalizeUiVideoCodec(
            !string.IsNullOrWhiteSpace(defProfile.VideoCodec)
                ? PyrolinkVR.Video.VideoCodecCatalog.ParseOrDefault(defProfile.VideoCodec, PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave)
                : PyrolinkVR.Video.VideoCodecCatalog.ParseOrDefault(defGlobal.VideoCodec, PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave));
        _session.SetVideoCodec(targetResetCodec);
        _session.SetHardwareWarpMode(HardwareFoveationWarpMode.Full);
        _session.SetReprojectionBackend(defGlobal.ReprojectionBackend);
        _session.SetLogLevel(defGlobal.LogLevel);
        if (Avalonia.Application.Current is App app)
        {
            app.SetSteamVrDashboardEnabled(defGlobal.ShowInSteamVrDashboard);
            app.UpdateMonitor?.OnCheckForUpdatesChanged(defGlobal.CheckForUpdates);
        }
        UpdateCheckHintText(_globalSettings.Load());

        RefreshLatestSessionConfig();
        if (_session.IsRunning && previous is not null)
            PushLiveProfileDeltas(previous, CaptureUiSettings());

        UpdateProfileBadge();
        ApplyControlLockState();
    }

    private static void WriteHandTrackingDriverConfig(HandTrackingMode mode)
    {
        try
        {
            var dir = AppPaths.StateDirectory;
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, "hand_tracking.cfg"),
                ((int)HeadsetProfileSettings.SanitizeHandTrackingMode(mode)).ToString(CultureInfo.InvariantCulture));
        }
        catch
        {
        }
    }

    private HeadsetProfileSettings CaptureUiSettings() => new()
    {
        VrMode = true,
        BitrateMbps = (int)Math.Round(MbpsSlider.Value),
        TargetFps = (int)Math.Round(FpsSlider.Value),
        FoveatedStreaming = FoveatedStreamingToggle.IsChecked == true,
        Chroma444 = Chroma444Toggle.IsChecked == true,
        FocusCdf97 = FocusCdf97Toggle.IsChecked == true,
        CompositorFilter = CompositorFilterToggle.IsChecked == true,
        ClientLumaSharpen = ClientLumaSharpenToggle.IsChecked == true,
        SmoothJitterBuffer = SmoothJitterBufferToggle.IsChecked == true,
        AdaptiveBitrate = AdaptiveBitrateToggle.IsChecked == true,
        MotionBitrateScaling = MotionBitrateToggle.IsChecked == true,
        DynamicPeripheralScale = DynamicPeriphToggle.IsChecked == true,
        HeadsetGpuGovernor = GpuGovernorToggle.IsChecked == true,
        ConditionalReplenishment = ConditionalReplenishmentToggle.IsChecked == true,
        HudOverlay = HudOverlayToggle.IsChecked == true,
        PeripheralMultiplier = Math.Round(PeriphSlider.Value, 2),
        FocusMultiplier = Math.Round(FocusMultSlider.Value, 2),
        HorizontalFocusSection = Math.Round(FocusXSlider.Value, 2),
        VerticalFocusSection = Math.Round(FocusYSlider.Value, 2),
        FocusQualityCeilingDb = FocusQualitySlider is not null
            ? FoveatedGeometry.SanitizeFocusQualityCeilingDb(FocusQualitySlider.Value)
            : FoveatedGeometry.DefaultFocusQualityCeilingDb,
        AudioOutputDeviceId = (AudioOutputCombo.SelectedItem as ComboChoice)?.Id,
        AudioOutputMode = _selectedAudioOutputMode,
        MicTargetDeviceId = (MicTargetCombo.SelectedItem as ComboChoice)?.Id,
        MicGainDb = (int)Math.Round(MicGainSlider.Value),
        HapticsStrengthPercent = (int)Math.Round(HapticsSlider.Value),
        HandTrackingMode = SelectedHandTrackingMode(),
        VoidHandColor = (VoidHandColorCombo?.SelectedItem as VoidHandColorItem)?.Value ?? VoidHandColor.StealthCarbon,
        AutoApprovePairing = AutoApproveToggle.IsChecked == true,
        VideoCodec = PyrolinkVR.Video.VideoCodecCatalog.ToConfigString(
            (VideoCodecCombo?.SelectedIndex ?? 1) == 1
                ? PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave
                : PyrolinkVR.Video.VideoCodecId.PyroWave),
    };
}
