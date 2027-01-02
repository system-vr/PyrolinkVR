using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using PyrolinkVR.Codec;
using PyrolinkVR.Encode.Codecs;
using PyrolinkVR.Platform;
using PyrolinkVR.Protocol;
using PyrolinkVR.Transport;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode;

public sealed record HostSessionConfig(
    StreamerOptions StreamerOptions,
    IPAddress BindAddress,
    int HandshakePort = BringUpHandshake.DefaultPort,
    int Seconds = 0,
    bool AutoApprovePairing = false,
    string? StateDirectory = null,
    bool WaitIndefinitely = false,
    bool Continuous = false,
    Func<HostSessionConfig>? ReloadConfig = null,
    Func<ClientDeviceHint?, HostSessionConfig>? ResolveConfigForClient = null,
    string? ResolvedProfileKey = null,
    bool HasExplicitProfileVideoCodec = false,
    bool HasExplicitProfileHardwareWarpMode = false,
    bool WriteStatusFile = true);

public enum HostSessionState
{
    Idle,
    WaitingForHeadset,
    AwaitingPairing,
    PreparingSteamVr,
    Streaming,
    Recovering,
    Stopping,
    Stopped,
    Faulted,
}

public sealed record HostSessionStatus(
    HostSessionState State,
    string Summary,
    string? ClientEndPoint = null,
    string? HeadsetModel = null,
    string? ControllerFamily = null,
    string? InteractionProfile = null,
    int CodedWidth = 0,
    int CodedHeight = 0,
    int TargetFps = 0,
    int FoveatedPeriphWidth = 0,
    int FoveatedPeriphHeight = 0,
    int FoveatedFocusWidth = 0,
    int FoveatedFocusHeight = 0,
    string? ResolvedProfileKey = null,
    FocusResolutionStatus FocusStatus = default,
    bool IsUsbTransport = false,
    bool IsEthernetTransport = false);

public sealed record HostTelemetrySnapshot(
    double Fps,
    double MeanMbps,
    double ActiveAbrMbps,
    int ConfiguredMbps,
    double CaptureMs,
    double ConvertMs,
    double EncodeMs,
    double SendMs,
    double GameMs,
    double DriverMs,
    double HandoffMs,
    long Frames,
    long SkippedDriverFramesDelta,
    double PoseForwardMeanMs,
    double PoseForwardMaxMs,
    double PosesPerSec,
    long RejectedFragments,
    bool HasPose,
    ulong PoseId,
    float PoseX,
    float PoseY,
    float PoseZ,
    long TrackingDatagramsSeen,
    long TrackingDatagramsRejected,
    bool Idle,
    double ElapsedSeconds,
    bool UsesGpuEncode,
    bool IsVr,
    int FoveatedPeriphWidth = 0,
    int FoveatedPeriphHeight = 0,
    int FoveatedFocusWidth = 0,
    int FoveatedFocusHeight = 0,
    byte HeadsetBatteryPercent = 255,
    bool HeadsetBatteryCharging = false,
    FocusResolutionStatus FocusStatus = default,
    bool IsUsbTransport = false,
    FocusQualityStatus FocusQuality = default,
    PeripheralQualityStatus PeripheralQuality = default,
    double BaseAbrMbps = 0.0);

/// <summary>
/// Headless host streaming orchestrator shared by both the CLI and the Avalonia GUI.
/// Manages LAN discovery/pairing, headset optics &amp; device-profile pre-sync, SteamVR lifecycle,
/// reconnects, live settings commands, and structured telemetry without stdout parsing.
/// </summary>
public sealed class HostSessionService : IDisposable
{
    private readonly object _stateLock = new();
    private readonly object _logLock = new();
    private readonly object _statusFileLock = new();
    private string? _statusFilePath;
    private bool _statusFirstFrameSent;
    private long _lastStatusHeartbeatTick;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _activeClientCts;
    private Task<int>? _runTask;
    private BringUpStreamer? _activeStreamer;
    private DiscoveryResponder? _activeDiscovery;
    private SessionLogCollector? _logCollector;
    private volatile StreamerLogLevel _logLevel = StreamerLogLevel.Info;
    private int _configuredMbps = 450;
    private readonly HashSet<string> _loggedLimiterAlertCodes = new(StringComparer.Ordinal);
    private bool _hudOverlayEnabled;
    private bool _disposed;

    public StreamerLogLevel LogLevel => _logLevel;
    public int ConfiguredMbps => Volatile.Read(ref _configuredMbps);
    public bool HudOverlayEnabled => Volatile.Read(ref _hudOverlayEnabled);
    public MotionReprojectionMode CurrentMotionReprojectionMode => _reprojectionMode;

    /// <summary>
    /// Settings that govern session log collection. Read when a session starts, so a change
    /// takes effect on the next session rather than mid-bundle.
    /// </summary>
    public GlobalStreamerSettings GlobalSettings
    {
        get => _globalSettings;
        set
        {
            _globalSettings = value ?? GlobalStreamerSettings.Default;
            // Options are only read when a bundle is written, so they can be swapped in
            // place. Rebuilding the collector would drop the active session id and the
            // session in progress would never get its bundle.
            lock (_logLock) _logCollector?.UpdateOptions(CreateOptions(_globalSettings));
        }
    }

    private GlobalStreamerSettings _globalSettings = GlobalStreamerSettings.Default;

    /// <summary>
    /// The collector that writes one folder of logs per streaming session.
    /// </summary>
    /// <remarks>
    /// Exposed so the UI can list, open and zip bundles without knowing where they live.
    /// Safe to call at any time: the collector is created on first use and its directory is
    /// fixed, so listing works even before the first session has run.
    /// </remarks>
    public SessionLogCollector SessionLogs
    {
        get
        {
            lock (_logLock)
                return _logCollector ??= CreateCollector(_globalSettings);
        }
    }

    /// <summary>
    /// Writes a bundle for the session in progress without ending it.
    /// </summary>
    /// <returns>The bundle, or null when no session is being recorded.</returns>
    /// <remarks>
    /// <para>
    /// The user asks for this when something is going wrong right now, so it must not
    /// disturb the stream: the collector only reads files and writes a folder.
    /// </para>
    /// <para>
    /// Blocks for up to <see cref="SnapshotClientLogTimeout"/> while the headset sends its
    /// log, so callers on a UI thread should run it on a background task.
    /// </para>
    /// </remarks>
    public SessionLogBundle? CaptureSessionLogSnapshot()
    {
        SessionLogCollector collector;
        lock (_logLock)
        {
            if (_logCollector is null) return null;
            collector = _logCollector;
        }
        if (collector.ActiveSessionId is null) return null;

        var (text, note) = CaptureClientLog(SnapshotClientLogTimeout);
        var bundle = collector.CaptureSnapshot(
            clientLogText: text,
            clientLogNote: note,
            liveHealthFindings: _health.GetSessionHistoryFindings());
        if (bundle is not null)
            EmitLog($"  logs        snapshot {bundle.Directory}");
        return bundle;
    }

    /// <summary>How long a mid-session snapshot waits for the headset's log.</summary>
    private static readonly TimeSpan SnapshotClientLogTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long the end of a session waits for the headset's log.</summary>
    private static readonly TimeSpan FinalClientLogTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Pulls the headset's log from the live stream, if there is one.
    /// </summary>
    /// <returns>The log text and the note to record when it is missing.</returns>
    /// <remarks>
    /// Must run while the streamer is still alive: the client handles <c>BYE</c> first and
    /// returns, so a request sent after teardown begins is never read.
    /// </remarks>
    private (string? Text, string Note) CaptureClientLog(TimeSpan timeout)
    {
        BringUpStreamer? streamer;
        lock (_stateLock) streamer = _activeStreamer;
        if (streamer is null) return (null, ClientLogUnavailableNote);

        try
        {
            var text = streamer.RequestClientLog(timeout);
            if (text is not null) return (text, string.Empty);
            return (null, streamer.ClientLogFailure ?? ClientLogUnavailableNote);
        }
        catch (Exception ex)
        {
            return (null, $"the headset's log could not be read ({ex.Message})");
        }
    }

    private const string ClientLogUnavailableNote =
        "the headset did not send its log (client log transfer needs a matching client build)";

    private static SessionLogCollectorOptions CreateOptions(GlobalStreamerSettings settings) =>
        settings.ToCollectorOptions(StreamerVersion);

    private static SessionLogCollector CreateCollector(GlobalStreamerSettings settings) =>
        new(CreateOptions(settings));

    /// <summary>The streamer's own version, recorded in each bundle's <c>session.json</c>.</summary>
    public static string? StreamerVersion { get; } =
        typeof(HostSessionService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(HostSessionService).Assembly.GetName().Version?.ToString();

    private void BeginSessionLogs()
    {
        // The marker is written even when auto-collection is off. It costs one line in
        // streamer.log, and without it a manual "Capture Now" would have no session
        // boundary to slice from and would produce an empty bundle.
        try
        {
            var collector = SessionLogs;
            var id = collector.BeginSession();
            if (_globalSettings.AutoCollectSessionLogs)
                EmitLog($"  logs        session {id} -> {Path.Combine(collector.SessionsDirectory, id)}");
        }
        catch (Exception ex)
        {
            // A session that cannot be recorded must still stream.
            EmitLog($"  logs        could not start session log collection: {ex.Message}");
        }
    }

    private void EndSessionLogs()
    {
        SessionLogCollector collector;
        lock (_logLock)
        {
            if (_logCollector is null) return;
            collector = _logCollector;
        }
        if (collector.ActiveSessionId is null) return;

        var isCodecRestart = _skipFinalLogOnCodecRestart;
        _skipFinalLogOnCodecRestart = false;
        var isClientBye = _skipFinalLogOnClientBye;
        _skipFinalLogOnClientBye = false;

        // With auto-collection off the marker is still written, so the session has to be
        // closed out; only the bundle is skipped.
        if (!_globalSettings.AutoCollectSessionLogs)
        {
            collector.AbandonSession();
            return;
        }

        try
        {
            // Skip the 3 s client-log pull when restarting for a codec switch or after a
            // client-initiated BYE (the headset has already closed its socket) so the host
            // re-opens the handshake socket and returns to waiting_for_headset immediately.
            if (isCodecRestart || isClientBye)
            {
                var skipNote = isCodecRestart
                    ? "skipped client log capture during codec-switch reconnect"
                    : "headset disconnected cleanly (BYE); skipped client log pull for instant standby";
                var findings = _health.GetSessionHistoryFindings();
                _ = collector.EndSessionBackground(
                    clientLogText: null,
                    clientLogNote: skipNote,
                    liveHealthFindings: findings).ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result is { } bgBundle)
                        EmitLog($"  logs        session bundle {bgBundle.Directory}");
                    else if (t.IsFaulted && t.Exception is { } bgEx)
                        EmitLog($"  logs        could not write the session log bundle: {bgEx.GetBaseException().Message}");
                }, TaskScheduler.Default);
                return;
            }
            var (text, note) = CaptureClientLog(FinalClientLogTimeout);
            var bundle = collector.EndSession(clientLogText: text, clientLogNote: note, liveHealthFindings: _health.GetSessionHistoryFindings());
            if (bundle is not null)
                EmitLog($"  logs        session bundle {bundle.Directory}");
        }
        catch (Exception ex)
        {
            EmitLog($"  logs        could not write the session log bundle: {ex.Message}");
        }
    }

    private MotionReprojectionMode _reprojectionMode = MotionReprojectionMode.Auto;
    private ReprojectionBackend _reprojectionBackend = ReprojectionBackend.Auto;
    private PyrolinkVR.Video.VideoCodecId _videoCodec = OperatingSystem.IsWindows()
        ? PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave
        : PyrolinkVR.Video.VideoCodecId.PyroWave;
    private HardwareFoveationWarpMode _hardwareWarpMode = HardwareFoveationWarpMode.Full;
    private volatile bool _codecReconnectPending;
    private volatile bool _preserveLiveCodecOnNextConnect;
    private volatile bool _skipFinalLogOnCodecRestart;
    private volatile bool _skipFinalLogOnClientBye;
    private bool? _liveAbrOverride;
    private bool? _liveMotionOverride;
    private int? _liveBitrateOverrideMbps;

    /// <summary>True while a host-initiated clean codec-switch reconnect is in progress.</summary>
    public bool IsCodecSwitchReconnectPending => _preserveLiveCodecOnNextConnect || _codecReconnectPending;

    /// <summary>
    /// Updates the motion reprojection cadence lock mode for both future sessions and any active stream.
    /// </summary>
    public void SetMotionReprojectionMode(MotionReprojectionMode mode)
    {
        var changed = _reprojectionMode != mode;
        _reprojectionMode = mode;
        BringUpStreamer? s;
        lock (_stateLock) s = _activeStreamer;
        if (s is not null)
        {
            s.SetMotionReprojectionMode(mode);
            if (changed) EmitLog($"  reproj mode {mode}");
        }
        else if (changed)
        {
            EmitLog($"  reproj mode {mode}");
        }
        if (changed) LiveStateChanged?.Invoke();
    }

    /// <summary>
    /// Synchronizes the session's live-control snapshot (bitrate, HUD, motion reprojection)
    /// without issuing live encoder commands, e.g. when a new stream starts or a profile loads.
    /// </summary>
    public void SyncInitialLiveState(int targetMbps, bool hudOverlay, MotionReprojectionMode reprojMode)
    {
        Volatile.Write(ref _configuredMbps, Math.Clamp(targetMbps, 50, 4000));
        Volatile.Write(ref _hudOverlayEnabled, hudOverlay);
        _reprojectionMode = reprojMode;
        LiveStateChanged?.Invoke();
    }

    /// <summary>
    /// Updates the target bitrate (Mbps) for the active stream (or stores it for the next stream)
    /// and notifies all live-state observers (desktop UI and SteamVR dashboard overlay).
    /// </summary>
    public bool SetBitrateMbps(int targetMbps, out string? message)
    {
        int clamped = Math.Clamp(targetMbps, 50, 4000);
        Volatile.Write(ref _configuredMbps, clamped);
        lock (_stateLock) _liveBitrateOverrideMbps = clamped;
        BringUpStreamer? s;
        lock (_stateLock) s = _activeStreamer;
        bool ok;
        if (s is not null)
        {
            ok = s.ApplyLiveCommand($"mbps {clamped}", out message);
            if (ok && message is not null) EmitLog($"  {message}");
        }
        else
        {
            message = $"Target bitrate set to {clamped} Mbps";
            ok = true;
        }
        LiveStateChanged?.Invoke();
        return ok;
    }

    /// <summary>
    /// Toggles the headset VR HUD overlay for the active stream (or stores it for the next stream)
    /// and notifies all live-state observers.
    /// </summary>
    private void OnStreamerClientHudStateChanged(bool enabled)
    {
        if (Volatile.Read(ref _hudOverlayEnabled) == enabled)
            return;
        Volatile.Write(ref _hudOverlayEnabled, enabled);
        LiveStateChanged?.Invoke();
    }

    public AudioOutputMode AudioOutputMode { get; private set; } = AudioOutputMode.HeadsetAndPc;

    public void SetAudioOutputMode(AudioOutputMode mode)
    {
        AudioOutputMode = mode;
        BringUpStreamer? s;
        lock (_stateLock) s = _activeStreamer;
        s?.SetAudioOutputMode(mode);
        LiveStateChanged?.Invoke();
    }

    public bool SetHudOverlay(bool enabled, out string? message)
    {
        Volatile.Write(ref _hudOverlayEnabled, enabled);
        BringUpStreamer? s;
        lock (_stateLock) s = _activeStreamer;
        bool ok;
        if (s is not null)
        {
            ok = s.ApplyLiveCommand(enabled ? "hud on" : "hud off", out message);
            if (ok && message is not null) EmitLog($"  {message}");
        }
        else
        {
            message = enabled ? "VR HUD Overlay: ON" : "VR HUD Overlay: OFF";
            ok = true;
        }
        LiveStateChanged?.Invoke();
        return ok;
    }

    /// <summary>
    /// Disconnects only the currently connected headset stream so the host returns to
    /// standby listening instead of stopping the entire host service.
    /// </summary>
    public bool DisconnectClient()
    {
        CancellationTokenSource? clientCts;
        lock (_stateLock) clientCts = _activeClientCts;
        if (clientCts is null) return false;
        try
        {
            clientCts.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Currently selected video codec (PyroWave default, or hardware H.264 / HEVC / AV1).
    /// </summary>
    public PyrolinkVR.Video.VideoCodecId VideoCodec => _videoCodec;
    public HardwareFoveationWarpMode HardwareWarpMode => _hardwareWarpMode;

    /// <summary>
    /// Switches the hardware single-stream foveation warp mode live (no reconnect required).
    /// </summary>
    public void SetHardwareWarpMode(HardwareFoveationWarpMode mode)
    {
        var changed = _hardwareWarpMode != mode;
        _hardwareWarpMode = mode;
        BringUpStreamer? s;
        lock (_stateLock) s = _activeStreamer;
        if (s is not null)
        {
            s.SetHardwareWarpModeLive(mode);
            if (changed) EmitLog($"  hwcodec     foveation warp -> {mode} (applied live)");
        }
        else if (changed)
        {
            EmitLog($"  hwcodec     foveation warp -> {mode}");
        }
        LiveStateChanged?.Invoke();
    }

    /// <summary>
    /// Switches the video codec for future sessions and triggers a fast, clean headset
    /// reconnect when a stream is currently active (avoids mid-stream decoder teardown churn).
    /// </summary>
    public void SetVideoCodec(PyrolinkVR.Video.VideoCodecId codecId)
    {
        if (codecId != PyrolinkVR.Video.VideoCodecId.PyroWave &&
            !VideoEncoderFactory.IsSupportedOnThisMachine(codecId))
        {
            if (_videoCodec == codecId)
                _videoCodec = PyrolinkVR.Video.VideoCodecId.PyroWave;
            EmitLog($"  codec       {PyrolinkVR.Video.VideoCodecCatalog.GetCapabilities(codecId).DisplayName} is not supported by this GPU; keeping {PyrolinkVR.Video.VideoCodecCatalog.GetCapabilities(_videoCodec).DisplayName}");
            LiveStateChanged?.Invoke();
            return;
        }
        var changed = _videoCodec != codecId;
        if (!changed)
        {
            LiveStateChanged?.Invoke();
            return;
        }
        _videoCodec = codecId;
        BringUpStreamer? s;
        CancellationTokenSource? clientCts;
        lock (_stateLock)
        {
            s = _activeStreamer;
            clientCts = _activeClientCts;
        }
        if (s is not null && clientCts is not null)
        {
            EmitLog($"  codec       switching -> {PyrolinkVR.Video.VideoCodecCatalog.GetCapabilities(codecId).DisplayName} (clean reconnect)");
            _codecReconnectPending = true;
            _preserveLiveCodecOnNextConnect = true;
            _skipFinalLogOnCodecRestart = true;
            s.RequestClientReconnectForCodecSwitch();
            try { clientCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        else
        {
            EmitLog($"  codec       {PyrolinkVR.Video.VideoCodecCatalog.GetCapabilities(codecId).DisplayName}");
        }
        LiveStateChanged?.Invoke();
    }

    /// <summary>
    /// Updates the headset-side motion reprojection backend for both future sessions and any active stream.
    /// </summary>
    public void SetReprojectionBackend(ReprojectionBackend backend)
    {
        var changed = _reprojectionBackend != backend;
        _reprojectionBackend = backend;
        BringUpStreamer? s;
        lock (_stateLock) s = _activeStreamer;
        if (s is not null)
        {
            s.SetReprojectionBackend(backend);
            if (changed) EmitLog($"  reproj back {backend}");
        }
        else if (changed)
        {
            EmitLog($"  reproj back {backend}");
        }
    }

    /// <summary>
    /// Updates the global diagnostic log level for both standby/future sessions and any active stream.
    /// </summary>
    public void SetLogLevel(StreamerLogLevel level)
    {
        var changed = _logLevel != level;
        _logLevel = level;
        BringUpStreamer? s;
        lock (_stateLock) s = _activeStreamer;
        if (s is not null)
        {
            var cmd = level == StreamerLogLevel.Debug ? "log debug" : "log info";
            if (s.ApplyLiveCommand(cmd, out var summary) && summary is not null)
                EmitLog($"  {summary}");
        }
        else if (changed)
        {
            EmitLog($"  log level   {level}");
        }
    }

    private readonly LiveSessionHealthMonitor _health = new();

    public SessionHealthReport CurrentHealth => _health.Current;
    public event Action<SessionHealthReport>? HealthChanged
    {
        add => _health.HealthChanged += value;
        remove => _health.HealthChanged -= value;
    }
    public void DismissHealthFinding(string code) => _health.DismissFinding(code);

    /// <summary>
    /// Requests a SteamVR restart so the active session recycles and relaunches SteamVR
    /// with the latest cached optics, device profile, and render-resolution settings.
    /// </summary>
    public bool RequestSteamVrRestart()
    {
        if (_disposed) return false;
        EmitLog("  vrserver    user requested SteamVR restart from Health diagnostics");
        _health.DismissFinding("ENV_STEAMVR_STALE_OPTICS");
        _health.DismissFinding("ENV_STEAMVR_RESOLUTION_CLAMPED");
        _ = Task.Run(() =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                SteamVrProcesses.Stop(cts.Token);
            }
            catch (Exception ex)
            {
                EmitLog($"  vrserver    SteamVR restart failed: {ex.Message}");
            }
        });
        return true;
    }

    public event Action<HostSessionStatus>? StatusChanged;
    public event Action<HostTelemetrySnapshot>? TelemetryUpdated;
    public event Action? LiveStateChanged;
    public event Action<string>? LogMessage;
    public event Action<DiscoveryPayload>? PairRequested;

    /// <summary>
    /// Raised when the streamer wants to restart SteamVR and needs the user to agree.
    /// </summary>
    /// <remarks>
    /// Restarting SteamVR closes whatever the user is running in it. That was acceptable
    /// when the streamer was a foreground app the user had just launched; it is not
    /// acceptable from an app that is resident from login and may be reacting to a headset
    /// the user is not looking at. The handler returns true to allow the restart.
    /// </remarks>
    public Func<string, bool>? ConfirmSteamVrRestart { get; set; }

    /// <summary>
    /// Stops a running SteamVR so it can be restarted with the streamer's driver settings.
    /// </summary>
    /// <remarks>
    /// Replaceable so a test can assert that a restart was requested without killing the
    /// developer's own SteamVR, and so a host that would rather not touch the user's
    /// processes can substitute a no-op.
    /// </remarks>
    public ISteamVrProcessControl SteamVrProcesses { get; set; } = SteamVrProcessControl.Instance;

    public bool IsRunning
    {
        get
        {
            lock (_stateLock)
                return _runTask is { IsCompleted: false };
        }
    }

    public HostSessionStatus CurrentStatus { get; private set; } = new(HostSessionState.Idle, "Idle");

    public PairingStore? PairingStore
    {
        get
        {
            lock (_stateLock) return _activeDiscovery?.Store;
        }
    }

    public bool Start(HostSessionConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_stateLock)
        {
            if (_runTask is { IsCompleted: false }) return false;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _runTask = Task.Run(() => RunHostInternal(config, ct), CancellationToken.None);
            return true;
        }
    }

    public int RunBlocking(HostSessionConfig config, CancellationToken cancellationToken = default)
        => RunHostInternal(config, cancellationToken);

    public void Stop()
    {
        Task? t;
        lock (_stateLock)
        {
            if (CurrentStatus.State is HostSessionState.WaitingForHeadset or HostSessionState.AwaitingPairing or HostSessionState.PreparingSteamVr or HostSessionState.Streaming)
                PublishStatus(CurrentStatus with { State = HostSessionState.Stopping, Summary = "Stopping..." });
            _cts?.Cancel();
            t = _runTask;
        }
        try { t?.Wait(5000); }
        catch { }
    }

    public void WaitForExit()
    {
        Task? t;
        lock (_stateLock) t = _runTask;
        t?.GetAwaiter().GetResult();
    }

    public MicAudioStats GetMicStats()
    {
        BringUpStreamer? s;
        lock (_stateLock) s = _activeStreamer;
        return s?.GetMicStats() ?? new MicAudioStats(0, 0, 0, 0, -96.0f);
    }

    public bool ApplyLiveCommand(string? command, out string? summary)
    {
        if (!string.IsNullOrWhiteSpace(command))
        {
            var parts = command.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[0].Equals("log", StringComparison.OrdinalIgnoreCase))
            {
                if (parts[1].Equals("debug", StringComparison.OrdinalIgnoreCase))
                {
                    _logLevel = StreamerLogLevel.Debug;
                }
                else if (parts[1].Equals("info", StringComparison.OrdinalIgnoreCase))
                {
                    _logLevel = StreamerLogLevel.Info;
                }
            }
        }
        BringUpStreamer? s;
        lock (_stateLock) s = _activeStreamer;
        if (s is null)
        {
            summary = null;
            return false;
        }
        var ok = s.ApplyLiveCommand(command, out summary);
        if (ok)
        {
            if (summary is not null) EmitLog($"  {summary}");
            if (!string.IsNullOrWhiteSpace(command))
            {
                var parts = command.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0].Equals("mbps", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(parts[1], out var parsedMbps))
                {
                    var clampedMbps = Math.Clamp(parsedMbps, 50, 4000);
                    Volatile.Write(ref _configuredMbps, clampedMbps);
                    lock (_stateLock) _liveBitrateOverrideMbps = clampedMbps;
                    LiveStateChanged?.Invoke();
                }
                else if (parts.Length >= 2 && parts[0].Equals("abr", StringComparison.OrdinalIgnoreCase))
                {
                    if (parts[1].Equals("on", StringComparison.OrdinalIgnoreCase))
                        lock (_stateLock) _liveAbrOverride = true;
                    else if (parts[1].Equals("off", StringComparison.OrdinalIgnoreCase))
                        lock (_stateLock) _liveAbrOverride = false;
                }
                else if (parts.Length >= 2 && parts[0].Equals("motion", StringComparison.OrdinalIgnoreCase))
                {
                    if (parts[1].Equals("on", StringComparison.OrdinalIgnoreCase))
                        lock (_stateLock) _liveMotionOverride = true;
                    else if (parts[1].Equals("off", StringComparison.OrdinalIgnoreCase))
                        lock (_stateLock) _liveMotionOverride = false;
                }
                else if (parts.Length >= 2 && parts[0].Equals("hud", StringComparison.OrdinalIgnoreCase))
                {
                    if (parts[1].Equals("on", StringComparison.OrdinalIgnoreCase))
                    {
                        Volatile.Write(ref _hudOverlayEnabled, true);
                        LiveStateChanged?.Invoke();
                    }
                    else if (parts[1].Equals("off", StringComparison.OrdinalIgnoreCase))
                    {
                        Volatile.Write(ref _hudOverlayEnabled, false);
                        LiveStateChanged?.Invoke();
                    }
                }
            }
        }
        return ok;
    }

    private sealed record PendingIdn1Request(
        string DeviceIdBase64,
        string DeviceName,
        string FingerprintHex,
        byte[] Ed25519PublicKey,
        long LastPromptTicks,
        long LastSeenTicks);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PendingIdn1Request> _pendingIdn1Requests = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<IPAddress, DateTimeOffset> _authorizedSpeedTestPeers = new();
    private static readonly TimeSpan Idn1PromptCooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Idn1PendingTimeout = TimeSpan.FromSeconds(60);
    private PairingStore? _activePairingStore;

    private void ExpirePendingIdn1Requests()
    {
        if (_pendingIdn1Requests.IsEmpty) return;
        var nowTicks = Stopwatch.GetTimestamp();
        var removedAny = false;
        foreach (var kv in _pendingIdn1Requests)
        {
            if (Stopwatch.GetElapsedTime(kv.Value.LastSeenTicks, nowTicks) >= Idn1PendingTimeout)
            {
                if (_pendingIdn1Requests.TryRemove(kv.Key, out _))
                    removedAny = true;
            }
        }
        if (removedAny && _pendingIdn1Requests.IsEmpty &&
            _activeDiscovery?.HasPendingRequests != true &&
            CurrentStatus.State == HostSessionState.AwaitingPairing)
        {
            PublishStatus(new HostSessionStatus(HostSessionState.WaitingForHeadset, "Broadcasting // Waiting for headset..."));
        }
    }

    public void ApprovePairing(byte[] deviceId, string name)
    {
        _activeDiscovery?.ApproveDevice(deviceId, name);
        var b64 = Convert.ToBase64String(deviceId);
        if (_pendingIdn1Requests.TryRemove(b64, out var pending))
        {
            _activePairingStore?.Approve(pending.DeviceIdBase64, pending.DeviceName, pending.Ed25519PublicKey);
        }
        if (_pendingIdn1Requests.IsEmpty && _activeDiscovery?.HasPendingRequests != true && CurrentStatus.State == HostSessionState.AwaitingPairing)
        {
            PublishStatus(new HostSessionStatus(HostSessionState.WaitingForHeadset, "Broadcasting // Waiting for headset..."));
        }
    }
    public void DeclinePairing(byte[] deviceId)
    {
        _activeDiscovery?.DeclineDevice(deviceId);
        _pendingIdn1Requests.TryRemove(Convert.ToBase64String(deviceId), out _);
        if (_pendingIdn1Requests.IsEmpty && _activeDiscovery?.HasPendingRequests != true && CurrentStatus.State == HostSessionState.AwaitingPairing)
        {
            PublishStatus(new HostSessionStatus(HostSessionState.WaitingForHeadset, "Broadcasting // Waiting for headset..."));
        }
    }

    internal static (VideoCodecId Codec, string? LogMessage) ResolveEffectiveClientCodec(
        VideoCodecId requestedCodec,
        bool isSteamFrameClient,
        bool clientSupportsHybridHevc,
        Func<VideoCodecId, bool> isSupportedOnThisMachine)
    {
        if (requestedCodec == VideoCodecId.HybridHevcPyroWave && !clientSupportsHybridHevc)
        {
            var msg = isSteamFrameClient
                ? $"  codec       Steam Frame client did not advertise V4L2 Hybrid HEVC support; falling back to PyroWave instead of {VideoCodecCatalog.GetCapabilities(requestedCodec).DisplayName}"
                : $"  codec       headset client did not advertise Hybrid HEVC support (older APK?); falling back to PyroWave instead of {VideoCodecCatalog.GetCapabilities(requestedCodec).DisplayName}";
            return (VideoCodecId.PyroWave, msg);
        }
        if (isSteamFrameClient && requestedCodec != VideoCodecId.PyroWave &&
            requestedCodec != VideoCodecId.HybridHevcPyroWave)
        {
            return (VideoCodecId.PyroWave,
                $"  codec       Steam Frame (Linux client) requires Hybrid or PyroWave; falling back to PyroWave instead of {VideoCodecCatalog.GetCapabilities(requestedCodec).DisplayName}");
        }
        if (requestedCodec != VideoCodecId.PyroWave && !isSupportedOnThisMachine(requestedCodec))
        {
            return (VideoCodecId.PyroWave,
                $"  codec       {VideoCodecCatalog.GetCapabilities(requestedCodec).DisplayName} is not supported on this GPU; falling back to PyroWave");
        }
        if (isSteamFrameClient && requestedCodec == VideoCodecId.HybridHevcPyroWave)
        {
            return (VideoCodecId.HybridHevcPyroWave,
                "  codec       Steam Frame advertised V4L2 DMA-BUF Hybrid HEVC support");
        }
        return (requestedCodec, null);
    }

    private static bool SyncHandTrackingConfig(string stateDir, HandTrackingMode mode, Action<string>? log)
    {
        var sanitized = HeadsetProfileSettings.SanitizeHandTrackingMode(mode);
        var desired = ((int)sanitized).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var cfgPath = Path.Combine(stateDir, "hand_tracking.cfg");

        string? previous = null;
        try
        {
            if (File.Exists(cfgPath))
                previous = File.ReadAllText(cfgPath).Trim();
        }
        catch
        {
            // Treat unreadable file as changed so we rewrite cleanly.
        }

        if (string.Equals(previous, desired, StringComparison.Ordinal))
            return false;

        try
        {
            Directory.CreateDirectory(stateDir);
            AtomicFileHelper.WriteAllTextAtomic(cfgPath, desired);
            log?.Invoke($"  hand-track  synced hand_tracking.cfg: {previous ?? "<none>"} -> {desired} ({sanitized})");
        }
        catch (Exception ex)
        {
            log?.Invoke($"  hand-track  failed to write hand_tracking.cfg: {ex.Message}");
        }

        return previous is not null;
    }

    private void WriteHostStatusMirror(HostSessionStatus status, bool firstFrameSent, double fps = 0.0, double bitrateMbps = 0.0, long framesSent = 0)
    {
        string? path;
        lock (_statusFileLock)
        {
            path = _statusFilePath;
            if (string.IsNullOrWhiteSpace(path)) return;
            if (status.State != HostSessionState.Streaming)
                _statusFirstFrameSent = false;
            else if (firstFrameSent)
                _statusFirstFrameSent = true;
            firstFrameSent = status.State == HostSessionState.Streaming && _statusFirstFrameSent;
            _lastStatusHeartbeatTick = Stopwatch.GetTimestamp();
        }

        var transport = HostStatusFile.ResolveTransport(
            status.IsUsbTransport,
            status.IsEthernetTransport,
            !string.IsNullOrWhiteSpace(status.ClientEndPoint));
        var snap = new HostStatusFileSnapshot(
            State: status.State,
            FirstFrameSent: firstFrameSent,
            HeadsetModel: status.HeadsetModel,
            ClientEndPoint: status.ClientEndPoint,
            Transport: transport,
            Fps: fps,
            BitrateMbps: bitrateMbps,
            FramesSent: framesSent,
            Summary: status.Summary);
        lock (_statusFileLock)
        {
            HostStatusFile.TryWriteAtomic(path!, snap);
        }
    }

    private void PublishStatus(HostSessionStatus status)
    {
        CurrentStatus = status;
        WriteHostStatusMirror(status, firstFrameSent: false);
        StatusChanged?.Invoke(status);
    }

    private void EmitLog(string line) => LogMessage?.Invoke(line);

    private int RunHostInternal(HostSessionConfig config, CancellationToken ct)
    {
        var stateDir = string.IsNullOrWhiteSpace(config.StateDirectory)
            ? AppPaths.StateDirectory
            : config.StateDirectory;
        lock (_statusFileLock)
        {
            _statusFilePath = config.WriteStatusFile ? Path.Combine(stateDir, HostStatusFile.FileName) : null;
            _statusFirstFrameSent = false;
            _lastStatusHeartbeatTick = 0;
        }

        EmitLog("PyrolinkVR bring-up streamer (host mode)");

        _codecReconnectPending = false;
        _preserveLiveCodecOnNextConnect = false;
        lock (_stateLock)
        {
            _liveAbrOverride = null;
            _liveMotionOverride = null;
            _liveBitrateOverrideMbps = null;
        }
        try
        {
            _pendingIdn1Requests.Clear();
            var pairingStore = new PairingStore(Path.Combine(stateDir, "approved_devices.json"));
            _activePairingStore = pairingStore;
            using var adbReverse = new AdbReverseManager(config.HandshakePort, EmitLog);
            using var discovery = DiscoveryResponder.TryStart(
                pairingStore: pairingStore,
                autoApproveNewDevices: config.AutoApprovePairing);
            if (discovery is not null)
            {
                discovery.PairRequested += payload =>
                {
                    if (CurrentStatus.State == HostSessionState.WaitingForHeadset)
                    {
                        PublishStatus(new HostSessionStatus(
                            HostSessionState.AwaitingPairing,
                            $"Awaiting pairing approval for {payload.Name} ({PairingStore.FormatFingerprintHex(payload.DeviceId)})..."));
                    }
                    PairRequested?.Invoke(payload);
                };
                discovery.PendingRequestsCleared += () =>
                {
                    if (_pendingIdn1Requests.IsEmpty && CurrentStatus.State == HostSessionState.AwaitingPairing)
                    {
                        PublishStatus(new HostSessionStatus(
                            HostSessionState.WaitingForHeadset,
                            "Broadcasting // Waiting for headset..."));
                    }
                };
                lock (_stateLock) _activeDiscovery = discovery;
                EmitLog($"  discovery   listening on UDP {DiscoveryMessage.DefaultPort} (auto-broadcast ready)");
            }
            else
            {
                EmitLog($"  discovery   LAN auto-discovery unavailable (UDP {DiscoveryMessage.DefaultPort} busy/blocked); use manual IP");
            }

            string? lastLaunchError = null;
            var consecutiveFaults = 0;
            var firstFaultAtMs = Environment.TickCount64;
            do
            {
                try
                {
                // One bundle per connection attempt, so a bring-up that never reaches the
                // headset still leaves its logs behind.
                BeginSessionLogs();
                config = config.ReloadConfig?.Invoke() ?? config;
                var options = config.StreamerOptions;
                var rateHz = options.FramesPerSecond > 0 ? options.FramesPerSecond : 90;

                using var handshake = BringUpHandshakeHost.Create(config.BindAddress, config.HandshakePort);
                handshake.SetSpeedTestLogger(EmitLog);
                handshake.SetSpeedTestAuthorization(
                    ip =>
                    {
                        var normalized = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
                        if (_authorizedSpeedTestPeers.TryGetValue(normalized, out var expiresAt)
                            && expiresAt > DateTimeOffset.UtcNow)
                        {
                            return true;
                        }
                        if (BringUpHandshakeHost.IsPrivateOrLinkLocalLan(normalized)
                            && (config.AutoApprovePairing || pairingStore.ListApproved().Count > 0))
                        {
                            return true;
                        }
                        return false;
                    },
                    ip =>
                    {
                        var normalized = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
                        _authorizedSpeedTestPeers[normalized] = DateTimeOffset.UtcNow.AddHours(24);
                    });
                EmitLog($"  handshake   UDP {handshake.Port}");
                foreach (var address in LocalAddresses())
                    EmitLog($"  connect     UDP {address}:{handshake.Port}");

                var waitMsg = lastLaunchError is null
                    ? $"Broadcasting // Waiting for headset on UDP {handshake.Port}..."
                    : $"Waiting for headset (last error: {lastLaunchError})";
                PublishStatus(new HostSessionStatus(
                    HostSessionState.WaitingForHeadset,
                    waitMsg));

                if (!WaitForHelloLoop(handshake, pairingStore, config.AutoApprovePairing, config.WaitIndefinitely, ct,
                    out var client, out var clientKey, out var reqHz, out var reqHeight, out var clientOptics, out var clientDevice))
                {
                    PublishStatus(new HostSessionStatus(HostSessionState.Stopped, "Stopped"));
                    return 0;
                }

                while (handshake.TryPollClientHello(out var dupClient, out var dupKey, out var dupHz, out var dupHeight, out var dupOptics, out var dupDev))
                {
                    if (dupKey.AsSpan().SequenceEqual(clientKey))
                    {
                        client = dupClient;
                        reqHz = dupHz;
                        reqHeight = dupHeight;
                        if (dupOptics.HasValue) clientOptics = dupOptics;
                        if (dupDev.HasValue) clientDevice = dupDev;
                    }
                }

                // Refresh standby configuration or resolve the connected headset's default/custom profile.
                config = config.ResolveConfigForClient?.Invoke(clientDevice)
                    ?? config.ReloadConfig?.Invoke()
                    ?? config;
                if (clientOptics.HasValue &&
                    (!float.IsFinite(clientOptics.Value.RefreshHz) ||
                     clientOptics.Value.RefreshHz < 50f || clientOptics.Value.RefreshHz > 241f))
                {
                    var clampedHz = BringUpHandshake.SanitizeRefreshRateHz(clientOptics.Value.RefreshHz, reqHz);
                    EmitLog($"  client opt  clamped invalid refresh rate {clientOptics.Value.RefreshHz:0.##} Hz -> {clampedHz:0.#} Hz");
                    clientOptics = clientOptics.Value with { RefreshHz = clampedHz };
                }
                var preserveLiveCodec = _preserveLiveCodecOnNextConnect;
                _preserveLiveCodecOnNextConnect = false;
                bool? preservedAbr = null;
                bool? preservedMotion = null;
                int? preservedBitrateMbps = null;
                lock (_stateLock)
                {
                    if (preserveLiveCodec)
                    {
                        preservedAbr = _liveAbrOverride;
                        preservedMotion = _liveMotionOverride;
                        preservedBitrateMbps = _liveBitrateOverrideMbps;
                    }
                    else
                    {
                        _liveAbrOverride = null;
                        _liveMotionOverride = null;
                        _liveBitrateOverrideMbps = null;
                    }
                }
                var effectiveCodec = _videoCodec;
                if (!preserveLiveCodec && config.HasExplicitProfileVideoCodec)
                {
                    var profileCodec = config.StreamerOptions.VideoCodec;
                    if (profileCodec == VideoCodecId.PyroWave || VideoEncoderFactory.IsSupportedOnThisMachine(profileCodec))
                    {
                        effectiveCodec = profileCodec;
                        if (_videoCodec != profileCodec)
                        {
                            _videoCodec = profileCodec;
                            LiveStateChanged?.Invoke();
                        }
                    }
                    else
                    {
                        EmitLog($"  codec       profile requested {VideoCodecCatalog.GetCapabilities(profileCodec).DisplayName} (unsupported on this GPU); using {VideoCodecCatalog.GetCapabilities(effectiveCodec).DisplayName}");
                    }
                }
                var isSteamFrameClient = clientDevice?.Family == ControllerFamily.SteamFrame ||
                    string.Equals(HeadsetProfileStore.ResolveHeadsetKey(clientDevice), "SteamFrame", StringComparison.OrdinalIgnoreCase);
                var (resolvedCodec, codecNote) = ResolveEffectiveClientCodec(
                    effectiveCodec,
                    isSteamFrameClient,
                    clientDevice?.SupportsHybridHevc == true,
                    VideoEncoderFactory.IsSupportedOnThisMachine);
                if (!string.IsNullOrEmpty(codecNote))
                {
                    EmitLog(codecNote);
                }
                if (resolvedCodec != effectiveCodec)
                {
                    effectiveCodec = resolvedCodec;
                    if (_videoCodec != effectiveCodec)
                    {
                        _videoCodec = effectiveCodec;
                        LiveStateChanged?.Invoke();
                    }
                }
                var effectiveWarp = _hardwareWarpMode;
                if (!preserveLiveCodec && config.HasExplicitProfileHardwareWarpMode)
                {
                    effectiveWarp = config.StreamerOptions.HardwareWarpMode;
                    if (_hardwareWarpMode != effectiveWarp)
                    {
                        _hardwareWarpMode = effectiveWarp;
                        LiveStateChanged?.Invoke();
                    }
                }
                options = config.StreamerOptions with
                {
                    LogLevel = _logLevel,
                    MotionReprojectionMode = _reprojectionMode,
                    ReprojectionBackend = _reprojectionBackend,
                    VideoCodec = effectiveCodec,
                    HardwareWarpMode = effectiveWarp,
                    AdaptiveBitrate = preservedAbr ?? config.StreamerOptions.AdaptiveBitrate,
                    MotionBitrateScaling = preservedMotion ?? config.StreamerOptions.MotionBitrateScaling,
                    BitrateMbps = preservedBitrateMbps ?? config.StreamerOptions.BitrateMbps,
                };
                rateHz = options.FramesPerSecond > 0
                    ? options.FramesPerSecond
                    : (clientOptics is { RefreshHz: >= 50f and <= 241f } optHz
                        ? (int)Math.Round(optHz.RefreshHz)
                        : (reqHz is >= 50 and <= 240 ? reqHz : 90));

                int canvasWidth, canvasHeight;
                int codedWidth, codedHeight;
                byte layout;
                var split = options.EffectiveViewSplit;
                ScreenCaptureSelection? preOpenedDesktop = null;
                using var driverSessionLock = options.Source == FrameSource.Vr
                    ? DriverSessionLock.Acquire()
                    : null;

                if (options.Source == FrameSource.Vr)
                {
                    // Hardware inter-frame VR streams always use the single-stream warped transport
                    // (entering Unwarped 1:1 mode when FoveatedStreaming is Off).
                    layout = (options.FoveatedStreaming || options.VideoCodec != PyrolinkVR.Video.VideoCodecId.PyroWave)
                        ? BringUpHandshake.LayoutFoveated
                        : BringUpHandshake.LayoutSideBySide;

                    var syncResult = OpticsCacheSync.SyncFiles(stateDir, clientOptics, reqHeight, reqHz, clientDevice);
                    var handModeChanged = SyncHandTrackingConfig(stateDir, options.HandTrackingMode, EmitLog);
                    double reqSvScale = 1.0;
                    int reqDriverBase = 0;
                    if (reqHeight > 0 || reqHz > 0)
                    {
                        reqSvScale = OpticsCacheSync.ReadSteamVrAreaSupersampleScale(null);
                        reqDriverBase = reqHeight > 0
                            ? Math.Clamp((int)Math.Round(reqHeight / Math.Sqrt(Math.Max(0.25, reqSvScale))), 480, 6144)
                            : 0;
                        EmitLog(string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"  client req  height={reqHeight} hz={reqHz} (SteamVR {reqSvScale * 100.0:F0}% -> driver base {reqDriverBase})"));
                    }
                    if (clientOptics.HasValue)
                    {
                        var fl = clientOptics.Value.FovLeft;
                        const double r2d = 180.0 / Math.PI;
                        EmitLog($"  client opt  ipd={clientOptics.Value.IpdMeters:F4}m hz={clientOptics.Value.RefreshHz:F0} fovL=({fl[0] * r2d:F1},{fl[1] * r2d:F1},{fl[2] * r2d:F1},{fl[3] * r2d:F1})deg ({syncResult.Summary})");
                    }
                    if (clientDevice.HasValue)
                        EmitLog($"  headset     {clientDevice.Value.Manufacturer} {clientDevice.Value.Model} ({OpticsCacheSync.FamilyWireName(clientDevice.Value.Family)}) [{clientDevice.Value.InteractionProfile}]");

                    PublishStatus(new HostSessionStatus(
                        HostSessionState.PreparingSteamVr,
                        "Preparing SteamVR...",
                        client.ToString(),
                        clientDevice?.Model,
                        clientDevice.HasValue ? OpticsCacheSync.FamilyWireName(clientDevice.Value.Family) : null,
                        clientDevice?.InteractionProfile,
                        ResolvedProfileKey: config.ResolvedProfileKey));

                    var regResult = SteamVrEnvironment.EnsureDriverRegistered();
                    if (!string.IsNullOrWhiteSpace(regResult.Note))
                        EmitLog($"  {regResult.Note}");

                    _health.ResetForNewSession();
                _loggedLimiterAlertCodes.Clear();
                    if (SteamVrEnvironment.ReadWindowsOpenXrActiveRuntime() is { } oxr)
                    {
                        if (oxr.IsSteamVr)
                        {
                            EmitLog($"  openxr      ActiveRuntime: SteamVR ({oxr.ActiveRuntimePath})");
                        }
                        else
                        {
                            EmitLog(
                                $"  openxr      ActiveRuntime is NOT SteamVR: {oxr.FriendlyName} ({oxr.ActiveRuntimePath ?? "<unset>"}). " +
                                "OpenXR games (e.g. MSFS 2024) will show a black screen / no tracking until SteamVR is set as the active OpenXR runtime.");
                            _health.ReportOpenXrRuntimeMismatch(oxr.FriendlyName, oxr.ActiveRuntimePath);
                        }
                    }
                    var oxrLayers = SteamVrEnvironment.EnumerateEnabledOpenXrApiLayers();
                    var conflicts = oxrLayers.Where(l => l.IsKnownConflict).Select(l => Path.GetFileName(l.ManifestPath)).ToArray();
                    if (conflicts.Length > 0)
                        _health.ReportConflictingOpenXrLayers(conflicts);
                    if (oxrLayers.Count > 0)
                    {
                        EmitLog($"  openxr      {oxrLayers.Count} enabled implicit API layer(s):");
                        foreach (var layer in oxrLayers)
                        {
                            var flag = layer.IsKnownConflict
                                ? " [WARN: may conflict with DX12/foveated VR titles]"
                                : "";
                            EmitLog($"  openxr        [{layer.Scope}] {Path.GetFileName(layer.ManifestPath)}{flag}");
                        }
                    }

                    var vrProbe = ScreenCaptureFactory.TryCreateVr(out var vrProbeReason);
                    // Ask to restart SteamVR whenever headset optics, device profile, or render resolution/Hz changed.
                    if (vrProbe is not null && (syncResult.OpticsWritten || syncResult.DeviceWritten || syncResult.RequestWritten || handModeChanged))
                    {
                        var reason = $"SteamVR is running with a stale optics/display cache ({syncResult.Summary}).";
                        // Default to false when no UI confirmation handler is attached so headless/tray
                        // sessions never silently kill a running SteamVR app without asking.
                        var confirmed = ConfirmSteamVrRestart?.Invoke(reason) ?? false;
                        if (confirmed)
                        {
                            EmitLog($"  {reason} Restarting SteamVR...");
                            vrProbe.Dispose();
                            vrProbe = null;
                            SteamVrProcesses.Stop(ct);
                        }
                        else
                        {
                            EmitLog($"  {reason} Continuing with existing SteamVR session.");
                            _health.ReportStaleSteamVrOptics(syncResult.Summary);
                        }
                    }
                    else if (vrProbe is null && SteamVrProcesses.IsRunning())
                    {
                        // SteamVR is already running without the PyrolinkVR driver frame channel.
                        // Give it a brief 3 s window in case it is still starting up, then offer
                        // a SteamVR restart regardless of whether registration happened on this run.
                        var quickDeadline = Environment.TickCount64 + 3_000;
                        while (vrProbe is null && Environment.TickCount64 < quickDeadline && !ct.IsCancellationRequested)
                        {
                            Thread.Sleep(250);
                            vrProbe = ScreenCaptureFactory.TryCreateVr(out vrProbeReason);
                        }
                        if (vrProbe is null && SteamVrProcesses.IsRunning() && !ct.IsCancellationRequested)
                        {
                            var reason = "SteamVR is already running without the PyrolinkVR driver loaded.";
                            var confirmed = ConfirmSteamVrRestart?.Invoke(reason) ?? false;
                            if (confirmed)
                            {
                                EmitLog($"  {reason} Restarting SteamVR...");
                                SteamVrProcesses.Stop(ct);
                            }
                            else
                            {
                                EmitLog($"  {reason} Restart declined.");
                            }
                        }
                    }
                    if (vrProbe is null && !ct.IsCancellationRequested)
                    {
                        if (SteamVrProcesses.IsRunning())
                        {
                            EmitLog("  SteamVR is already running; waiting for the PyrolinkVR driver...");
                        }
                        else
                        {
                            EmitLog("  SteamVR is not running; launching SteamVR...");
                            if (!SteamVrEnvironment.TryLaunchSteamVr(out var launchNote, out var launchErr))
                                EmitLog($"  could not launch SteamVR: {launchErr}");
                            else if (!string.IsNullOrWhiteSpace(launchNote))
                                EmitLog($"  launched SteamVR ({launchNote})");
                        }
                        var waitMs = OperatingSystem.IsLinux() ? 45_000 : 30_000;
                        var waitDeadline = Environment.TickCount64 + waitMs;
                        while (vrProbe is null && Environment.TickCount64 < waitDeadline && !ct.IsCancellationRequested)
                        {
                            Thread.Sleep(250);
                            vrProbe = ScreenCaptureFactory.TryCreateVr(out vrProbeReason);
                        }
                    }
                    while (handshake.TryPollClientHello(out var latestClient, out var latestKey, out _, out _, out _, out var latestDev))
                    {
                        if (latestKey.AsSpan().SequenceEqual(clientKey))
                        {
                            client = latestClient;
                            if (latestDev.HasValue) clientDevice = latestDev;
                        }
                    }
                    if (ct.IsCancellationRequested)
                    {
                        vrProbe?.Dispose();
                        PublishStatus(new HostSessionStatus(HostSessionState.Stopped, "Stopped"));
                        return 0;
                    }
                    if (vrProbe is null)
                    {
                        var diagnosed = SteamVrEnvironment.DiagnoseVrFailure(vrProbeReason);
                        var err = $"VR source unavailable: {diagnosed}";
                        lastLaunchError = diagnosed;
                        EmitLog($"  {err}");
                        if (config.Continuous && !ct.IsCancellationRequested)
                        {
                            PublishStatus(new HostSessionStatus(HostSessionState.Recovering, $"Recovering: {diagnosed}"));
                            ct.WaitHandle.WaitOne(2000);
                            continue;
                        }
                        PublishStatus(new HostSessionStatus(HostSessionState.Faulted, err));
                        return 3;
                    }
                    lastLaunchError = null;
                    using (vrProbe)
                    {
                        canvasWidth = vrProbe.Width & ~1;
                        canvasHeight = vrProbe.Height & ~1;
                    }
                    EmitLog($"  capture     {canvasWidth}x{canvasHeight} side-by-side from the SteamVR driver");
                    EmitLog($"  eyes        {canvasWidth / 2}x{canvasHeight} each (stereo)");
                    if (reqHeight > 0)
                    {
                        var maxRecRes = OpticsCacheSync.ReadSteamVrMaxRecommendedResolution(null);
                        var clampCheck = SessionBundleHealthAnalyzer.EvaluateSteamVrResolutionClamp(
                            reqHeight, reqDriverBase, reqSvScale, canvasWidth / 2, canvasHeight, maxRecRes);
                        if (clampCheck is not null)
                        {
                            EmitLog(maxRecRes is > 0
                                ? $"  resolution  WARN: SteamVR eye canvas {canvasWidth / 2}x{canvasHeight} is below requested {reqHeight}p (maxRecommendedResolution={maxRecRes})."
                                : $"  resolution  WARN: SteamVR eye canvas {canvasWidth / 2}x{canvasHeight} is below requested {reqHeight}p.");
                        }
                        _health.ReportSteamVrEyeResolution(
                            reqHeight, reqDriverBase, reqSvScale, canvasWidth / 2, canvasHeight, maxRecRes);
                    }
                }
                else
                {
                    layout = BringUpHandshake.LayoutMono;
                    // Reuse the opened capture session instead of tearing down and re-prompting a
                    // Wayland ScreenCast portal session milliseconds before starting the streamer.
                    preOpenedDesktop = ScreenCaptureFactory.CreateDesktop();
                    canvasWidth = preOpenedDesktop.Width;
                    canvasHeight = preOpenedDesktop.Height;
                    EmitLog(preOpenedDesktop.Note is null
                        ? $"  capture     {canvasWidth}x{canvasHeight} desktop capture ready"
                        : $"  capture     {canvasWidth}x{canvasHeight} ({preOpenedDesktop.Note})");
                }

                var announceScale = (options.FoveatedStreaming || (options.Source == FrameSource.Vr && options.VideoCodec != PyrolinkVR.Video.VideoCodecId.PyroWave))
                    ? 1.0
                    : (options.EncodeScale > 0
                        ? options.EncodeScale
                        : BringUpStreamer.ChooseEncodeScale(canvasWidth, canvasHeight, rateHz, gpuEncoding: true));
                codedWidth = Math.Max(2, (int)(canvasWidth * announceScale) & ~1);
                codedHeight = Math.Max(2, (int)(canvasHeight * announceScale) & ~1);

                BringUpStreamer streamer;
                FramedTcpDatagramChannel? ownedUsbCtrlChannel = null;
                try
                {
                    var isPureInterFrame = VideoCodecCatalog.GetCapabilities(options.VideoCodec).IsInterFrame;
                    var isPurePyroWave = options.VideoCodec == PyrolinkVR.Video.VideoCodecId.PyroWave;
                    var isHybridCodec = options.VideoCodec == PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave;
                    var ycocgEnvEnabled = !string.Equals(
                        Environment.GetEnvironmentVariable("PYROWAVE_YCOCG"), "0", StringComparison.Ordinal);
                    var clientSupportsHybridFocusYCoCg = clientDevice?.SupportsHybridFocusYCoCg == true;
                    var clientSupportsHybridSkipFrames = clientDevice?.SupportsHybridSkipFrames == true;
                    var useYCoCg = ycocgEnvEnabled && clientDevice?.SupportsYCoCg == true &&
                        (isPurePyroWave || (isHybridCodec && clientSupportsHybridFocusYCoCg));
                    var logQuantCompact1Allowed = !isPureInterFrame && !string.Equals(
                        Environment.GetEnvironmentVariable("PYROWAVE_LOGQUANT_COMPACT1"), "0", StringComparison.Ordinal)
                        && CodecDevice.DefaultDeviceSupportsLogQuantCompact1();
                    var useLogQuantCompact1 = logQuantCompact1Allowed && clientDevice?.SupportsLogQuantCompact1 == true;
                    handshake.SendHostReply(client, codedWidth, codedHeight, layout,
                        (byte)Math.Round(split.FocusSectionX * 100),
                        (byte)Math.Round(split.FocusSectionY * 100),
                        (byte)Math.Round(split.PeripheralScale * 100),
                        (byte)Math.Round(split.EffectiveFocusMultiplier * 100),
                        !isPureInterFrame && options.Chroma444,
                        message => EmitLog($"  {message}"),
                        options.CompositorFilter,
                        options.ClientLumaSharpen,
                        options.SmoothJitterBuffer,
                        ycocg: useYCoCg,
                        logQuantCompact1: useLogQuantCompact1,
                        videoCodecId: (byte)options.VideoCodec);

                    var handedDesktop = preOpenedDesktop;
                    preOpenedDesktop = null;
                    var videoPayloadSize = handshake.LastClientSupportsMaxPayload
                        ? PyrolinkVR.Transport.DatagramHeader.MaxFecPayloadSize
                        : PyrolinkVR.Transport.DatagramHeader.SafePayloadSize;
                    var usbTcp = handshake.TakeUsbTcpChannel();
                    var usbCtrlTcp = usbTcp is not null ? handshake.TakeUsbControlTcpChannel(usbTcp.RemoteEndPoint.Address) : null;
                    ownedUsbCtrlChannel = usbCtrlTcp;
                    var clientSupportsSkipFrames = clientDevice?.SupportsSkipFrames == true;
                    var clientWiredEthernet = clientDevice?.SupportsWiredEthernet == true;
                    var clientSupportsHeaderYCoCg = clientDevice?.SupportsHeaderYCoCg == true;
                    var colorLabel = !useYCoCg ? "BT.709" : (isHybridCodec ? "BT.709+FocusYCoCg" : "YCoCg");
                    if (usbTcp is not null)
                    {
                        var tcpLabel = usbTcp.IsLoopbackPeer ? "Direct USB 3" : "Ethernet";
                        EmitLog($"  transport   {tcpLabel} (framed TCP 48 KB, FEC off, ctrl {(usbCtrlTcp is not null ? "40222" : "shared")}, skip-frame {(clientSupportsSkipFrames ? "on" : "off")}, color {colorLabel}, bitstream {(useLogQuantCompact1 ? "LogQuant+Compact1" : "standard")})");
                    }
                    else if (clientWiredEthernet)
                    {
                        EmitLog($"  transport   Ethernet (Wired UDP {videoPayloadSize} B, FEC off, skip-frame {(clientSupportsSkipFrames ? "on" : "off")}, color {colorLabel}, bitstream {(useLogQuantCompact1 ? "LogQuant+Compact1" : "standard")})");
                    }
                    else
                    {
                        EmitLog($"  mtu         video payload {videoPayloadSize} B ({(handshake.LastClientSupportsMaxPayload ? "1500 MTU probe ok" : "safe default")}), skip-frame {(clientSupportsSkipFrames ? "on" : "off")}, color {colorLabel}, bitstream {(useLogQuantCompact1 ? "LogQuant+Compact1" : "standard")}");
                    }
                    streamer = BringUpStreamer.Create(
                        options, client, clientKey, handshake.OwnKeys.PrivateKey, handshake.OwnKeys.PublicKey,
                        out var note, handedDesktop, videoPayloadSize, clientSupportsSkipFrames, usbTcp, useYCoCg,
                        clientDevice?.MaxImageRectWidth ?? 0, clientDevice?.MaxImageRectHeight ?? 0, useLogQuantCompact1,
                        isWiredEthernet: clientWiredEthernet,
                        clientSupportsHeaderYCoCg: clientSupportsHeaderYCoCg,
                        clientFamily: clientDevice?.Family ?? ControllerFamily.Generic,
                        clientSupportsHybridFocusYCoCg: clientSupportsHybridFocusYCoCg,
                        clientSupportsHybridSkipFrames: clientSupportsHybridSkipFrames,
                        clientSupportsYCoCg: clientDevice?.SupportsYCoCg == true,
                        clientSupportsLogQuantCompact1: clientDevice?.SupportsLogQuantCompact1 == true);
                    if (usbCtrlTcp is not null)
                    {
                        streamer.AttachControlTcpChannel(usbCtrlTcp);
                        ownedUsbCtrlChannel = null;
                    }
                    if (note is not null) EmitLog($"  note        {note}");
                }
                catch
                {
                    try { ownedUsbCtrlChannel?.Dispose(); } catch { }
                    preOpenedDesktop?.Capture.Dispose();
                    throw;
                }
                using var ownedStreamer = streamer;
                streamer.ClientHudStateChanged += OnStreamerClientHudStateChanged;
                lock (_stateLock) _activeStreamer = streamer;

                if (streamer.CodedWidth != codedWidth || streamer.CodedHeight != codedHeight)
                {
                    throw new InvalidOperationException(
                        $"announced {codedWidth}x{codedHeight} in the handshake but the encoder is " +
                        $"{streamer.CodedWidth}x{streamer.CodedHeight}; the client would not be able to decode");
                }

                PublishStatus(new HostSessionStatus(
                    HostSessionState.Streaming,
                    $"Streaming to {streamer.ClientEndPoint}",
                    streamer.ClientEndPoint,
                    clientDevice?.Model,
                    clientDevice.HasValue ? OpticsCacheSync.FamilyWireName(clientDevice.Value.Family) : null,
                    clientDevice?.InteractionProfile,
                    streamer.CodedWidth,
                    streamer.CodedHeight,
                    streamer.TargetFps,
                    streamer.FoveatedPeriphWidth,
                    streamer.FoveatedPeriphHeight,
                    streamer.FoveatedFocusWidth,
                    streamer.FoveatedFocusHeight,
                    ResolvedProfileKey: config.ResolvedProfileKey,
                    FocusStatus: streamer.LatestFocusStatus,
                    IsUsbTransport: streamer.IsUsbTcp,
                    IsEthernetTransport: streamer.IsEthernetTransport));

                EmitLog($"  streaming {streamer.CodedWidth}x{streamer.CodedHeight} at {rateHz} Hz, cap {options.BitrateMbps} Mbps" +
                    (options.FramesPerSecond > 0 ? "" : " (rate follows the headset once a pose arrives)"));
                EmitLog($"  tracking    expecting poses from {streamer.ClientEndPoint}");
                var stageLabel = streamer.UsesGpuEncode ? "upload" : "conv";
                EmitLog(streamer.UsesGpuEncode
                    ? "  path        GPU (BGRA upload + GPU colour convert + GPU encode)"
                    : "  path        CPU fallback (BGRA -> NV12 on CPU)");

                SyncInitialLiveState(options.BitrateMbps, options.ShowHudOverlay, _reprojectionMode);

                using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lock (_stateLock) _activeClientCts = clientCts;
                bool codecReconnectLogged = false;
                try
                {
                    RunStreamingLoop(streamer, handshake, options, codedWidth, codedHeight, layout, clientKey, ref clientDevice, stageLabel, config.Continuous, config.AutoApprovePairing, clientCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (_codecReconnectPending)
                    {
                        _codecReconnectPending = false;
                        codecReconnectLogged = true;
                        EmitLog($"  codec       waiting for headset clean reconnect -> {PyrolinkVR.Video.VideoCodecCatalog.GetCapabilities(_videoCodec).DisplayName}...");
                    }
                    else
                    {
                        EmitLog("  client disconnected by host; returning to standby.");
                    }
                }
                finally
                {
                    // Always clear _codecReconnectPending in finally (both on clean clientCts exit
                    // and on unexpected exceptions) so IsCodecSwitchReconnectPending can never stick true.
                    if (_codecReconnectPending)
                    {
                        _codecReconnectPending = false;
                        if (!codecReconnectLogged && !ct.IsCancellationRequested && clientCts.IsCancellationRequested)
                        {
                            EmitLog($"  codec       waiting for headset clean reconnect -> {PyrolinkVR.Video.VideoCodecCatalog.GetCapabilities(_videoCodec).DisplayName}...");
                        }
                        else if (!clientCts.IsCancellationRequested)
                        {
                            _preserveLiveCodecOnNextConnect = false;
                        }
                    }
                    streamer.AttachControlTcpChannel(null);
                    try { ownedUsbCtrlChannel?.Dispose(); } catch { }
                    streamer.ClientHudStateChanged -= OnStreamerClientHudStateChanged;
                    lock (_stateLock)
                    {
                        _activeClientCts = null;
                        _activeStreamer = null;
                    }
                }
                consecutiveFaults = 0;

                if (config.Continuous && !ct.IsCancellationRequested)
                {
                    EmitLog("  session ended; returning to auto-broadcast standby.");
                }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (config.Continuous && !ct.IsCancellationRequested)
                {
                    lock (_stateLock) _activeStreamer = null;
                    var nowMs = Environment.TickCount64;
                    if (nowMs - firstFaultAtMs > 60_000)
                    {
                        consecutiveFaults = 0;
                        firstFaultAtMs = nowMs;
                    }
                    if (++consecutiveFaults >= 5)
                    {
                        EmitLog($"error: {ex.Message} (gave up after {consecutiveFaults} consecutive faults)");
                        PublishStatus(new HostSessionStatus(HostSessionState.Faulted, $"Error: {ex.Message}"));
                        return 1;
                    }
                    lastLaunchError = ex.Message;
                    EmitLog($"  session faulted ({ex.GetType().Name}: {ex.Message}); recovering to standby ({consecutiveFaults}/5).");
                    PublishStatus(new HostSessionStatus(HostSessionState.Recovering, $"Recovering: {ex.Message}"));
                    ct.WaitHandle.WaitOne(Math.Min(500 * consecutiveFaults, 5000));
                }
                finally
                {
                    // Runs on every exit from the attempt, including the fault and cancel
                    // paths, because those are the sessions whose logs matter most. When the
                    // streamer was created, RunStreamingLoop's own finally has already ended
                    // the session while the streamer was still alive to answer for its log,
                    // so this is a no-op; it only does the work when bring-up failed before
                    // the streamer existed.
                    EndSessionLogs();
                }
            }
            while (config.Continuous && !ct.IsCancellationRequested);

            PublishStatus(new HostSessionStatus(HostSessionState.Stopped, "Stopped"));
            return 0;
        }
        catch (OperationCanceledException)
        {
            PublishStatus(new HostSessionStatus(HostSessionState.Stopped, "Stopped"));
            return 0;
        }
        catch (Exception ex)
        {
            EmitLog($"error: {ex.Message}");
            PublishStatus(new HostSessionStatus(HostSessionState.Faulted, $"Error: {ex.Message}"));
            return 1;
        }
        finally
        {
            _pendingIdn1Requests.Clear();
            lock (_stateLock)
            {
                _activeStreamer = null;
                _activeDiscovery = null;
            }
        }
    }

    private bool WaitForHelloLoop(
        BringUpHandshakeHost handshake,
        PairingStore pairingStore,
        bool autoApprovePairing,
        bool waitIndefinitely,
        CancellationToken ct,
        out IPEndPoint client,
        out byte[] clientKey,
        out int reqHz,
        out int reqHeight,
        out ClientOpticsHint? optics,
        out ClientDeviceHint? device)
    {
        EmitLog($"  waiting for a viewer on UDP {handshake.Port}");
        var deadline = waitIndefinitely ? long.MaxValue : Environment.TickCount64 + 300_000;
        while (!ct.IsCancellationRequested && (waitIndefinitely || Environment.TickCount64 < deadline))
        {
            if (handshake.TryPollClientHello(out client, out clientKey, out reqHz, out reqHeight, out optics, out device, out var identity))
            {
                if (!autoApprovePairing)
                {
                    if (identity is null)
                    {
                        EmitLog($"  handshake   rejected unauthenticated ClientHello from {client} (missing IDN1 identity trailer)");
                        continue;
                    }
                    bool approved = pairingStore.TryGetApprovedPublicKey(identity.Value.DeviceIdBase64, out var pinnedKey)
                        && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(pinnedKey, identity.Value.Ed25519PublicKey);
                    if (!approved)
                    {
                        var name = "VR Headset";
                        var nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                        var shouldPrompt = true;
                        if (_pendingIdn1Requests.TryGetValue(identity.Value.DeviceIdBase64, out var existing) &&
                            System.Diagnostics.Stopwatch.GetElapsedTime(existing.LastPromptTicks, nowTicks) < Idn1PromptCooldown)
                        {
                            shouldPrompt = false;
                        }
                        _pendingIdn1Requests[identity.Value.DeviceIdBase64] = new PendingIdn1Request(
                            identity.Value.DeviceIdBase64,
                            name,
                            identity.Value.FingerprintHex,
                            identity.Value.Ed25519PublicKey,
                            shouldPrompt ? nowTicks : existing?.LastPromptTicks ?? nowTicks,
                            nowTicks);
                        if (CurrentStatus.State != HostSessionState.AwaitingPairing)
                        {
                            PublishStatus(new HostSessionStatus(
                                HostSessionState.AwaitingPairing,
                                $"Awaiting pairing approval for {name} ({identity.Value.FingerprintHex})..."));
                        }
                        if (shouldPrompt)
                        {
                            EmitLog($"  handshake   rejected unapproved headset '{name}' ({client}, fp={identity.Value.FingerprintHex}); prompting user for approval");
                            PairRequested?.Invoke(new DiscoveryPayload(
                                DiscoveryMessageType.PairRequest,
                                1,
                                Convert.FromBase64String(identity.Value.DeviceIdBase64),
                                name,
                                identity.Value.Ed25519PublicKey));
                        }
                        // Inform the headset so it can display a "check PC screen to accept pairing" prompt in VR.
                        handshake.SendPairingPending(client);
                        continue;
                    }
                }
                return true;
            }
            ExpirePendingIdn1Requests();
            if ((Stopwatch.GetTimestamp() - _lastStatusHeartbeatTick) >= Stopwatch.Frequency * 2L)
            {
                WriteHostStatusMirror(CurrentStatus, firstFrameSent: false);
            }
            Thread.Sleep(25);
        }
        client = null!;
        clientKey = [];
        reqHz = 0;
        reqHeight = 0;
        optics = null;
        device = null;
        if (!ct.IsCancellationRequested)
            throw new TimeoutException($"no viewer connected within 300000 ms on UDP {handshake.Port}");
        return false;
    }

    private void RunStreamingLoop(
        BringUpStreamer streamer,
        BringUpHandshakeHost handshake,
        StreamerOptions options,
        int codedWidth,
        int codedHeight,
        byte layout,
        byte[] activeClientKey,
        ref ClientDeviceHint? knownDevice,
        string stageLabel,
        bool continuous,
        bool autoApprovePairing,
        CancellationToken ct)
    {
        using var fineTimer = FramePacer.RequestFineTimer();
        long frames = 0, totalDatagrams = 0, totalWireBytes = 0;
        long noFrame = 0;
        long lastTrackingSeen = streamer.TrackingDatagramsSeen;
        var lastClientActivityTick = Stopwatch.GetTimestamp();
        var lastPeerSwitchTick = lastClientActivityTick;
        var loggedNoPoseHint = false;
        double captureMs = 0, convertMs = 0, encodeMs = 0;
        double gameMs = 0, driverMs = 0, handoffMs = 0, sendMs = 0;
        var lastReport = Stopwatch.GetTimestamp();
        var started = Stopwatch.GetTimestamp();
        long lastFrames = 0, lastWireBytes = 0, lastNoFrame = 0, lastSkipped = 0;
        double prevCaptureMs = 0, prevConvertMs = 0, prevEncodeMs = 0;
        double prevGameMs = 0, prevDriverMs = 0, prevHandoffMs = 0, prevSendMs = 0;
        double maxGameMs = 0, maxDriverMs = 0, maxHandoffMs = 0, maxCaptureMs = 0;
        double maxConvertMs = 0, maxEncodeMs = 0, maxSendMs = 0, maxFrameGapMs = 0;
        double poseAgeSumMs = 0, poseAgeMaxMs = 0;
        double poseSubSumMs = 0, poseSubMaxMs = 0;
        double encFocusSumMs = 0, encFocusMaxMs = 0;
        long totalEncodedBytes = 0, focusPktsSum = 0, periphPktsSum = 0;
        int poseAgeCount = 0;
        int fovStatCount = 0;
        long lastDeliveredTick = 0;
        long lastTraceTick = 0;
        // S0 skip-frame instrumentation: a "dup" is a delivered slot whose pose identity equals the
        // previous slot's, i.e. the compositor re-published the last submitted frame. These are
        // re-encoded and re-sent at the full byte cap today. Counts only; no behavior change.
        ulong lastSlotPoseId = 0;
        long dupSlots = 0, skipSlots = 0, dupWireBytes = 0, dupInRunSlots = 0, dupRun = 0, dupRunMax = 0;
        long dupTotalSlots = 0, skipTotalSlots = 0, dupTotalWireBytes = 0, dupTotalDelivered = 0, dupTotalWire = 0;
        long dupTotalRunMax = 0;
        var codecAcctTicks = 0;
        var vrServerExited = 0;
        using var vrMonitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? vrMonitorTask = null;
        if (options.Source == FrameSource.Vr)
        {
            var initialVrPids = SnapshotVrServerPids();
            vrMonitorTask = Task.Run(async () =>
            {
                try
                {
                    while (!vrMonitorCts.Token.IsCancellationRequested)
                    {
                        await Task.Delay(250, vrMonitorCts.Token).ConfigureAwait(false);
                        var currentPids = SnapshotVrServerPids();
                        if (HasVrServerExitedOrRestarted(initialVrPids, currentPids))
                        {
                            EmitLog(
                                $"  vrserver    detected exit/restart (initial=[{string.Join(",", initialVrPids)}], " +
                                $"current=[{string.Join(",", currentPids)}]); recycling streamer session");
                            Interlocked.Exchange(ref vrServerExited, 1);
                            break;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            }, vrMonitorCts.Token);
        }

        try
        {
        while (!ct.IsCancellationRequested)
        {
            while (handshake.TryPollClientHello(out var nextClient, out var nextKey, out _, out _, out _, out var nextDev, out var nextIdentity))
            {
                if (!autoApprovePairing)
                {
                    if (nextIdentity is null)
                    {
                        EmitLog($"  handshake   rejected unauthenticated reconnect ClientHello from {nextClient} (missing IDN1 identity trailer)");
                        continue;
                    }
                    bool approved = _activePairingStore is not null
                        && _activePairingStore.TryGetApprovedPublicKey(nextIdentity.Value.DeviceIdBase64, out var pinnedKey)
                        && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(pinnedKey, nextIdentity.Value.Ed25519PublicKey);
                    if (!approved)
                    {
                        EmitLog($"  handshake   rejected unapproved reconnect headset from {nextClient} (fp={nextIdentity.Value.FingerprintHex})");
                        continue;
                    }
                }
                lastClientActivityTick = Stopwatch.GetTimestamp();
                var curSplit = streamer.CurrentViewSplit;
                var fxPct = (byte)Math.Round(curSplit.FocusSectionX * 100);
                var fyPct = (byte)Math.Round(curSplit.FocusSectionY * 100);
                var ppPct = (byte)Math.Round(curSplit.PeripheralScale * 100);
                var fmPct = (byte)Math.Round(curSplit.EffectiveFocusMultiplier * 100);
                if (nextDev.HasValue) knownDevice = nextDev;
                var liveFocusChroma444 = streamer.ActiveFocusChroma444;
                if (activeClientKey is not null && nextKey.AsSpan().SequenceEqual(activeClientKey))
                {
                    var sameKeyPureInter = VideoCodecCatalog.GetCapabilities(streamer.ActiveVideoCodec).IsInterFrame;
                    handshake.SendHostReply(nextClient, codedWidth, codedHeight, layout,
                        fxPct, fyPct, ppPct, fmPct, !sameKeyPureInter && liveFocusChroma444,
                        log: null, options.CompositorFilter, options.ClientLumaSharpen, options.SmoothJitterBuffer,
                        ycocg: streamer.UsesYCoCg, logQuantCompact1: streamer.UsesLogQuantCompact1,
                        videoCodecId: (byte)streamer.ActiveVideoCodec);
                }
                else
                {
                    var resumedPureInter = VideoCodecCatalog.GetCapabilities(streamer.ActiveVideoCodec).IsInterFrame;
                    var resumedPurePyroWave = streamer.ActiveVideoCodec == PyrolinkVR.Video.VideoCodecId.PyroWave;
                    var resumedHybrid = streamer.ActiveVideoCodec == PyrolinkVR.Video.VideoCodecId.HybridHevcPyroWave;
                    var ycocgEnvEnabled = !string.Equals(
                        Environment.GetEnvironmentVariable("PYROWAVE_YCOCG"), "0", StringComparison.Ordinal);
                    var resumedHybridFocusYCoCg = nextDev?.SupportsHybridFocusYCoCg == true;
                    var resumedHybridSkipFrames = nextDev?.SupportsHybridSkipFrames == true;
                    var resumedYCoCg = ycocgEnvEnabled && nextDev?.SupportsYCoCg == true &&
                        (resumedPurePyroWave || (resumedHybrid && resumedHybridFocusYCoCg));
                    var logQuantCompact1Allowed = !resumedPureInter && !string.Equals(
                        Environment.GetEnvironmentVariable("PYROWAVE_LOGQUANT_COMPACT1"), "0", StringComparison.Ordinal)
                        && CodecDevice.DefaultDeviceSupportsLogQuantCompact1();
                    var resumedLogQuantCompact1 = logQuantCompact1Allowed && nextDev?.SupportsLogQuantCompact1 == true;
                    var resumedHeaderYCoCg = nextDev?.SupportsHeaderYCoCg == true;
                    handshake.SendHostReply(nextClient, codedWidth, codedHeight, layout,
                        fxPct, fyPct, ppPct, fmPct, !resumedPureInter && liveFocusChroma444,
                        message => EmitLog($"  {message}"),
                        options.CompositorFilter, options.ClientLumaSharpen, options.SmoothJitterBuffer,
                        ycocg: resumedYCoCg, logQuantCompact1: resumedLogQuantCompact1,
                        videoCodecId: (byte)streamer.ActiveVideoCodec);
                    var resumedTcp = handshake.TakeUsbTcpChannel();
                    var resumedCtrlTcp = resumedTcp is not null ? handshake.TakeUsbControlTcpChannel(resumedTcp.RemoteEndPoint.Address) : null;
                    var resumedWiredEthernet = nextDev?.SupportsWiredEthernet == true;
                    var resumedPayloadSize = resumedTcp is not null
                        ? PyrolinkVR.Transport.DatagramHeader.MaxFramedTcpPayloadSize
                        : (handshake.LastClientSupportsMaxPayload
                            ? PyrolinkVR.Transport.DatagramHeader.MaxFecPayloadSize
                            : PyrolinkVR.Transport.DatagramHeader.SafePayloadSize);
                    var resumedSkipFrames = nextDev?.SupportsSkipFrames == true;
                    streamer.ResumeClient(nextClient, nextKey, handshake.OwnKeys.PrivateKey, handshake.OwnKeys.PublicKey,
                        resumedPayloadSize, resumedSkipFrames, resumedYCoCg,
                        nextDev?.MaxImageRectWidth ?? 0, nextDev?.MaxImageRectHeight ?? 0, resumedLogQuantCompact1,
                        isWiredEthernet: resumedWiredEthernet, newTcpChannel: resumedTcp, newControlTcpChannel: resumedCtrlTcp,
                        clientSupportsHeaderYCoCg: resumedHeaderYCoCg,
                        clientSupportsHybridFocusYCoCg: resumedHybridFocusYCoCg,
                        clientSupportsHybridSkipFrames: resumedHybridSkipFrames);
                    activeClientKey = nextKey;
                    lastPeerSwitchTick = Stopwatch.GetTimestamp();
                    loggedNoPoseHint = false;
                    PublishStatus(CurrentStatus with
                    {
                        Summary = $"Streaming to {streamer.ClientEndPoint}",
                        ClientEndPoint = streamer.ClientEndPoint,
                        IsUsbTransport = streamer.IsUsbTcp,
                        IsEthernetTransport = streamer.IsEthernetTransport,
                    });
                    var resumedColorLabel = !resumedYCoCg ? "BT.709" : (resumedHybrid ? "BT.709+FocusYCoCg" : "YCoCg");
                    EmitLog($"  resumed     viewer switched to {streamer.ClientEndPoint} (payload {resumedPayloadSize} B, skip-frame {(resumedSkipFrames ? "on" : "off")}, color {resumedColorLabel}, bitstream {(resumedLogQuantCompact1 ? "LogQuant+Compact1" : "standard")})");
                }
            }

            if (streamer.Tracking.LatestDeviceProfile is { } liveDev &&
                (!knownDevice.HasValue || OpticsCacheSync.DeviceProfilesDiffer(knownDevice.Value, liveDev)))
            {
                knownDevice = liveDev;
                PublishStatus(CurrentStatus with
                {
                    HeadsetModel = liveDev.Model,
                    ControllerFamily = OpticsCacheSync.FamilyWireName(liveDev.Family),
                    InteractionProfile = liveDev.InteractionProfile,
                    TargetFps = streamer.TargetFps,
                });
            }

            var startedFrame = Stopwatch.GetTimestamp();
            if (streamer.ClientDisconnected)
            {
                _skipFinalLogOnClientBye = true;
                EmitLog("  headset sent BYE; returning to standby immediately (SteamVR stays running).");
                break;
            }
            if (options.Source == FrameSource.Vr && Volatile.Read(ref vrServerExited) != 0)
            {
                EmitLog("  SteamVR exited or restarted; stopping stream immediately to release shared handles.");
                break;
            }
            var stats = streamer.SendOneFrame();
            if (streamer.ClientDisconnected)
            {
                _skipFinalLogOnClientBye = true;
                EmitLog("  headset sent BYE; returning to standby immediately (SteamVR stays running).");
                break;
            }
            if (stats is not null)
            {
                var deliveredTick = Stopwatch.GetTimestamp();
                if (lastDeliveredTick != 0)
                {
                    var gapMs = (deliveredTick - lastDeliveredTick) * 1000.0 / Stopwatch.Frequency;
                    if (gapMs > maxFrameGapMs) maxFrameGapMs = gapMs;
                }
                lastDeliveredTick = deliveredTick;
                frames++;
                if (frames == 1)
                {
                    WriteHostStatusMirror(CurrentStatus, firstFrameSent: true, framesSent: frames);
                }
                totalDatagrams += stats.Value.Datagrams;
                totalWireBytes += stats.Value.WireBytes;
                dupTotalDelivered++;
                dupTotalWire += stats.Value.WireBytes;
                if (stats.Value.Skipped)
                {
                    skipSlots++;
                    skipTotalSlots++;
                }
                if (stats.Value.PoseId != 0 && stats.Value.PoseId == lastSlotPoseId)
                {
                    dupSlots++;
                    dupTotalSlots++;
                    dupWireBytes += stats.Value.WireBytes;
                    dupTotalWireBytes += stats.Value.WireBytes;
                    dupRun++;
                    if (dupRun >= 4) dupInRunSlots++;
                    if (dupRun > dupRunMax) dupRunMax = dupRun;
                    if (dupRun > dupTotalRunMax) dupTotalRunMax = dupRun;
                }
                else
                {
                    dupRun = 0;
                }
                lastSlotPoseId = stats.Value.PoseId;
                captureMs += stats.Value.CaptureMs;
                convertMs += stats.Value.ConvertMs;
                encodeMs += stats.Value.EncodeMs;
                gameMs += stats.Value.GameMs;
                driverMs += stats.Value.DriverMs;
                handoffMs += stats.Value.HandoffMs;
                sendMs += stats.Value.SendMs;
                if (stats.Value.GameMs > maxGameMs) maxGameMs = stats.Value.GameMs;
                if (stats.Value.DriverMs > maxDriverMs) maxDriverMs = stats.Value.DriverMs;
                if (stats.Value.HandoffMs > maxHandoffMs) maxHandoffMs = stats.Value.HandoffMs;
                if (stats.Value.CaptureMs > maxCaptureMs) maxCaptureMs = stats.Value.CaptureMs;
                if (stats.Value.ConvertMs > maxConvertMs) maxConvertMs = stats.Value.ConvertMs;
                if (stats.Value.EncodeMs > maxEncodeMs) maxEncodeMs = stats.Value.EncodeMs;
                if (stats.Value.SendMs > maxSendMs) maxSendMs = stats.Value.SendMs;
                if (stats.Value.PoseAgeCapMs > 0)
                {
                    poseAgeSumMs += stats.Value.PoseAgeCapMs;
                    poseSubSumMs += stats.Value.PoseToSubMs;
                    poseAgeCount++;
                    if (stats.Value.PoseAgeCapMs > poseAgeMaxMs) poseAgeMaxMs = stats.Value.PoseAgeCapMs;
                    if (stats.Value.PoseToSubMs > poseSubMaxMs) poseSubMaxMs = stats.Value.PoseToSubMs;
                }
                totalEncodedBytes += stats.Value.EncodedBytes;
                if (stats.Value.FocusDatagrams > 0 || stats.Value.PeriphDatagrams > 0)
                {
                    encFocusSumMs += stats.Value.EncFocusMs;
                    if (stats.Value.EncFocusMs > encFocusMaxMs) encFocusMaxMs = stats.Value.EncFocusMs;
                    focusPktsSum += stats.Value.FocusDatagrams;
                    periphPktsSum += stats.Value.PeriphDatagrams;
                    fovStatCount++;
                }
                if (streamer.LogLevel == StreamerLogLevel.Debug)
                {
                    var periodMs = 1000.0 / Math.Max(1, streamer.TargetFps);
                    var isAnchor = frames == 1 || frames % 360 == 0;
                    var isAnomaly = stats.Value.GameMs > periodMs * 1.15 ||
                                    (stats.Value.EncodeMs + stats.Value.SendMs) > periodMs * 0.85 ||
                                    stats.Value.SendMs > 3.5 ||
                                    stats.Value.PoseAgeCapMs > periodMs * 1.8;
                    if (isAnchor || (isAnomaly && (deliveredTick - lastTraceTick) * 1000.0 / Stopwatch.Frequency >= 500.0))
                    {
                        lastTraceTick = deliveredTick;
                        EmitLog(
                            $"        [diag pc-trace] wire={stats.Value.WireFrameIndex} pose={stats.Value.PoseId} " +
                            $"game={stats.Value.GameMs:F2} drv={stats.Value.DriverMs:F2} wait={stats.Value.HandoffMs:F2} " +
                            $"sub={stats.Value.PoseToSubMs:F2} age={stats.Value.PoseAgeCapMs:F2} " +
                            $"focEnc={stats.Value.EncFocusMs:F2} enc={stats.Value.EncodeMs:F2} tx={stats.Value.SendMs:F2} " +
                            $"kb={stats.Value.EncodedBytes / 1024} pkts={stats.Value.FocusDatagrams}/{stats.Value.PeriphDatagrams}");
                    }
                }
            }
            else
            {
                noFrame++;
            }

            var now = Stopwatch.GetTimestamp();
            var sinceReport = (now - lastReport) / (double)Stopwatch.Frequency;
            if (sinceReport >= 1.0)
            {
                var curTrackingSeen = streamer.TrackingDatagramsSeen;
                if (curTrackingSeen != lastTrackingSeen)
                {
                    lastTrackingSeen = curTrackingSeen;
                    lastClientActivityTick = now;
                }
                if (options.Source == FrameSource.Vr && Volatile.Read(ref vrServerExited) != 0)
                {
                    EmitLog("  SteamVR exited; stopping stream.");
                    break;
                }
                var silenceSeconds = (now - lastClientActivityTick) / (double)Stopwatch.Frequency;
                var startupElapsedSec = (now - started) / (double)Stopwatch.Frequency;
                if (continuous && silenceSeconds >= 10.0)
                {
                    var lastVrFrameAgeSec = lastDeliveredTick != 0
                        ? (now - lastDeliveredTick) / (double)Stopwatch.Frequency
                        : startupElapsedSec;
                    var captureStalled = (noFrame - lastNoFrame) > 0 && frames == lastFrames;
                    EmitLog(string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"  watchdog    headset silent for {silenceSeconds:F1} s " +
                        $"(lastVrFrameAge={lastVrFrameAgeSec:F1} s, maxFrameGapMs={maxFrameGapMs:F1}, " +
                        $"framesSent={frames}, captureStalled={captureStalled}); " +
                        $"returning to standby (SteamVR stays running)."));
                    break;
                }
                if (ShouldTriggerZeroVideoStartupWatchdog(
                        options.Source == FrameSource.Vr,
                        continuous,
                        frames,
                        startupElapsedSec,
                        lastTrackingSeen,
                        silenceSeconds))
                {
                    EmitLog(string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"  watchdog    0 video frames sent after {startupElapsedSec:F1} s while headset tracking is active " +
                        $"(poses={lastTrackingSeen}, noFrame={noFrame}); requesting clean headset reconnect and recycling capture/encoder."));
                    streamer.RequestClientReconnectForRecovery();
                    break;
                }
                var fps = (frames - lastFrames) / sinceReport;
                var meanMbps = (totalWireBytes - lastWireBytes) * 8.0 / sinceReport / 1e6;
                lastWireBytes = totalWireBytes;
                var windowFrames = Math.Max(1, (int)(frames - lastFrames));
                var capMs = (captureMs - prevCaptureMs) / windowFrames;
                var convMs = (convertMs - prevConvertMs) / windowFrames;
                var encMs = (encodeMs - prevEncodeMs) / windowFrames;
                var gMs = (gameMs - prevGameMs) / windowFrames;
                var dMs = (driverMs - prevDriverMs) / windowFrames;
                var hMs = (handoffMs - prevHandoffMs) / windowFrames;
                var sMs = (sendMs - prevSendMs) / windowFrames;
                prevCaptureMs = captureMs;
                prevConvertMs = convertMs;
                prevEncodeMs = encodeMs;
                prevGameMs = gameMs;
                prevDriverMs = driverMs;
                prevHandoffMs = handoffMs;
                prevSendMs = sendMs;

                var pipelineMs = capMs + convMs + encMs;
                var windowNoFrame = noFrame - lastNoFrame;
                var idle = windowNoFrame > Math.Max(1, frames - lastFrames);
                var head = streamer.Tracking.LatestHead;
                var elapsedSec = (now - started) / (double)Stopwatch.Frequency;
                var rejected = streamer.TakeRejectedFragments();
                var skippedNow = streamer.DriverFramesSkipped;
                var skippedDelta = skippedNow - lastSkipped;
                lastSkipped = skippedNow;
                var (fwdMean, fwdMax, fwdCount) = streamer.TakePoseForwardStats();

                string trackingText = head.HasValue
                    ? $"   pose {head.Value.PoseId} ({head.Value.PositionX:F2}, {head.Value.PositionY:F2}, {head.Value.PositionZ:F2})"
                    : (streamer.TrackingDatagramsSeen == 0
                        ? "   pose none (no datagrams on the video socket)"
                        : $"   pose none ({streamer.TrackingDatagramsSeen} datagrams, {streamer.TrackingDatagramsRejected} rejected)");

                var line =
                    $"  {fps,5:F1} fps   {meanMbps,6:F0} Mbps mean   frames {frames}   " +
                    $"cap {capMs:F1} {stageLabel} {convMs:F1} enc {encMs:F1} ms   " +
                    $"pipeline {pipelineMs:F1} ms   {elapsedSec:F0}s" +
                    (idle ? "   idle" : string.Empty) + trackingText +
                    (rejected > 0 ? $"   SEND DROPS {rejected}" : string.Empty);
                EmitLog(line);

                if (!loggedNoPoseHint && !head.HasValue && streamer.TrackingDatagramsSeen == 0 &&
                    (now - lastPeerSwitchTick) >= Stopwatch.Frequency * 3)
                {
                    loggedNoPoseHint = true;
                    EmitLog($"  diag        no UDP tracking datagrams received on local video socket {streamer.LocalVideoEndPoint} from {streamer.ClientEndPoint} after 3 s (check Windows Firewall for ephemeral UDP ports, headset NAT, or a post-handshake client abort)");
                }

                if (options.Source == FrameSource.Vr)
                {
                    // Encode+send run asynchronously in parallel with capture's wait for the next VR
                    // frame, so omit inter-frame idle cap wait from PC total to avoid double-counting.
                    var pcTotal = gMs + dMs + hMs + convMs + encMs + sMs;
                    EmitLog(
                        $"        game {gMs:F1}  driver {dMs:F1}  wait {hMs:F1}  " +
                        $"cap {capMs:F1}  conv {convMs:F1}  enc {encMs:F1}  send {sMs:F1} ms" +
                        $"   PC total {pcTotal:F1} ms   abr {streamer.ActiveBitrateMbps:F0}/{streamer.ConfiguredBitrateMbps} Mbps");
                    EmitLog(
                        $"        cadence: driver frames skipped {skippedDelta}  " +
                        $"poses to driver {fwdCount / sinceReport:F1}/s  " +
                        $"pose forward mean {fwdMean:F1} max {fwdMax:F1} ms");
                }

                var (pacerDiag, fbDiag) = streamer.TakeDiagnostics();
                var poseAgeMean = poseAgeCount > 0 ? poseAgeSumMs / poseAgeCount : 0.0;
                var poseSubMean = poseAgeCount > 0 ? poseSubSumMs / poseAgeCount : 0.0;
                var meanFrameKb = totalEncodedBytes / 1024.0 / windowFrames;
                if (streamer.LogLevel == StreamerLogLevel.Debug)
                {
                    var fovText = fovStatCount > 0
                        ? $" | encFoc {encFocusSumMs / fovStatCount:F1}/{encFocusMaxMs:F1}ms pkts {(double)focusPktsSum / fovStatCount:F0}/{(double)periphPktsSum / fovStatCount:F0}"
                        : string.Empty;
                    EmitLog(
                        $"        debug host: max(ms) game {maxGameMs:F1} drv {maxDriverMs:F1} wait {maxHandoffMs:F1} " +
                        $"cap {maxCaptureMs:F1} conv {maxConvertMs:F1} enc {maxEncodeMs:F1} send {maxSendMs:F1} " +
                        $"gap {maxFrameGapMs:F1} | noFrame {windowNoFrame} | poseSub {poseSubMean:F1}/{poseSubMaxMs:F1}ms poseAge {poseAgeMean:F1}/{poseAgeMaxMs:F1}ms size {meanFrameKb:F0}KB{fovText}");
                    EmitLog(
                        $"        debug net : pacer qMax {pacerDiag.QueueDepthMax} acqStalls {pacerDiag.AcquireStallCount} " +
                        $"({pacerDiag.AcquireWaitMaxMs:F1}ms) pacerSendMax {pacerDiag.FrameSendMaxMs:F1}ms " +
                        $"paceWait {pacerDiag.SubmitToSentMeanMs:F1}/{pacerDiag.SubmitToSentMaxMs:F1}ms " +
                        $"paceOver {pacerDiag.PacingOverrunCount} | fb({fbDiag.Count}) " +
                        $"qDelay {fbDiag.QDelayMeanMs:F1}/{fbDiag.QDelayMaxMs:F1}ms minRtt {fbDiag.MinRttMs:F1} pcWork {fbDiag.SmoothedPcWorkMs:F1} " +
                        $"pace {fbDiag.PaceScale:F2}(fl {fbDiag.PaceFloor:F2}) fec {fbDiag.FecGroupSize} loss {fbDiag.LossFrames}" +
                        $"(rep {fbDiag.FecRepaired},burst {fbDiag.MaxBurstLoss}) cRep {fbDiag.ClientRepeats} " +
                        $"rxSpan {fbDiag.RxSpanMeanMs:F1}ms gap {fbDiag.PktGapMaxMs:F1}ms abrCut {fbDiag.AbrCuts} " +
                        $"phaseErr {fbDiag.PhaseErrMs:+0.00;-0.00;0.00}ms#{fbDiag.PhaseSeq} mot {fbDiag.MotionScale:F2}");
                    var dupMbps = dupWireBytes * 8.0 / sinceReport / 1e6;
                    EmitLog(
                        $"        debug skip: skip {skipSlots} dup {dupSlots}/{windowFrames} slots ({100.0 * dupSlots / windowFrames:F0}%) " +
                        $"{dupMbps:F0} of {meanMbps:F0} Mbps | in-run>=4 {dupInRunSlots} runMax {dupRunMax} | " +
                        $"session skip {skipTotalSlots} dup {dupTotalSlots}/{dupTotalDelivered} ({(dupTotalDelivered > 0 ? 100.0 * dupTotalSlots / dupTotalDelivered : 0.0):F1}% slots, " +
                        $"{(dupTotalWire > 0 ? 100.0 * dupTotalWireBytes / dupTotalWire : 0.0):F1}% bytes) runMax {dupTotalRunMax}");
                    if (++codecAcctTicks >= 8)
                    {
                        codecAcctTicks = 0;
                        foreach (var codecLine in streamer.TakeCodecAccountingReport())
                            foreach (var part in codecLine.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                                EmitLog($"        debug codec: {part}");
                    }
                }
                dupSlots = skipSlots = dupWireBytes = dupInRunSlots = dupRunMax = 0;
                maxGameMs = maxDriverMs = maxHandoffMs = maxCaptureMs = 0;
                maxConvertMs = maxEncodeMs = maxSendMs = maxFrameGapMs = 0;
                poseAgeSumMs = poseAgeMaxMs = 0;
                poseSubSumMs = poseSubMaxMs = 0;
                encFocusSumMs = encFocusMaxMs = 0;
                totalEncodedBytes = focusPktsSum = periphPktsSum = 0;
                poseAgeCount = fovStatCount = 0;

                var batSnap = streamer.Tracking.LatestBatteryStatus;
                TelemetryUpdated?.Invoke(new HostTelemetrySnapshot(
                    fps, meanMbps, streamer.ActiveBitrateMbps, streamer.ConfiguredBitrateMbps,
                    capMs, convMs, encMs, sMs, gMs, dMs, hMs, frames, skippedDelta,
                    fwdMean, fwdMax, fwdCount / sinceReport, rejected,
                    head.HasValue, head?.PoseId ?? 0,
                    head?.PositionX ?? 0f, head?.PositionY ?? 0f, head?.PositionZ ?? 0f,
                    streamer.TrackingDatagramsSeen, streamer.TrackingDatagramsRejected,
                    idle, elapsedSec, streamer.UsesGpuEncode, options.Source == FrameSource.Vr,
                    streamer.FoveatedPeriphWidth, streamer.FoveatedPeriphHeight,
                    streamer.FoveatedFocusWidth, streamer.FoveatedFocusHeight,
                    batSnap?.HeadsetPercent ?? (byte)255,
                    batSnap?.HeadsetCharging ?? false,
                    streamer.LatestFocusStatus,
                    streamer.IsUsbTcp,
                    streamer.LatestFocusQualityStatus,
                    streamer.LatestPeripheralQualityStatus,
                    BaseAbrMbps: streamer.BaseAbrBitrateMbps));

                if ((now - _lastStatusHeartbeatTick) >= Stopwatch.Frequency * 2L)
                {
                    WriteHostStatusMirror(CurrentStatus, firstFrameSent: frames > 0, fps: fps, bitrateMbps: meanMbps, framesSent: frames);
                }

                var framePeriodMs = fps > 10.0 ? 1000.0 / fps : 11.1;
                _health.OnTelemetryTick(new LiveHealthSample(
                    FramePeriodMs: framePeriodMs,
                    ConfiguredMbps: streamer.ConfiguredBitrateMbps,
                    ActiveAbrMbps: streamer.BaseAbrBitrateMbps,
                    GameMs: gMs,
                    EncodeMs: encMs,
                    RejectedFragmentsDelta: rejected,
                    FecGroupSize: fbDiag.FecGroupSize,
                    IsIdle: idle,
                    SceneChanged: false,
                    ActiveFps: fps,
                    TargetFps: streamer.TargetFps,
                    PosesPerSec: fwdCount / sinceReport,
                    TotalFrames: frames,
                    HalfRateActive: streamer.IsHalfRateLocked,
                    IsUsbTransport: streamer.IsUsbTcp,
                    IsEthernetTransport: streamer.IsEthernetTransport));

                foreach (var f in _health.Current.Findings)
                {
                    if ((f.Code == "GPU_VR_CAPTURE_STALLED" || f.Code == "GPU_EXTERNAL_FRAME_LIMITER") &&
                        _loggedLimiterAlertCodes.Add(f.Code))
                    {
                        EmitLog($"  health      [{f.Severity}] {f.Title}: {f.Recommendation}");
                    }
                }

                lastReport = now;
                lastFrames = frames;
                lastNoFrame = noFrame;
            }

            if (options.Source == FrameSource.Vr)
            {
                if (stats is null) Thread.Yield();
            }
            else if (stats is not null)
            {
                var liveIntervalMs = 1000.0 / Math.Max(1, streamer.TargetFps);
                FramePacer.WaitUntil(FramePacer.Deadline(startedFrame, liveIntervalMs));
            }
            else
            {
                Thread.Sleep(1);
            }
        }
        }
        finally
        {
            vrMonitorCts.Cancel();
            try { vrMonitorTask?.Wait(500); } catch { }

            // The streamer is still alive here: RunStreamingLoop has returned but the caller
            // has not disposed it yet, so BYE has not gone out and the client is still
            // reading the control channel. This is the last point where its log can be
            // pulled, and it runs on every exit path including faults and cancellation.
            EndSessionLogs();
        }
    }

    private static HashSet<int> SnapshotVrServerPids()
    {
        var pids = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName("vrserver"))
        {
            try { pids.Add(p.Id); }
            catch { }
            finally { p.Dispose(); }
        }
        return pids;
    }

    /// <summary>
    /// Detects a cold-boot / startup capture stall where the headset is actively sending
    /// tracking poses yet zero VR video frames have been delivered for <paramref name="thresholdSeconds"/>.
    /// Never fires once at least one frame has been delivered (so mid-session game loads are untouched).
    /// </summary>
    public static bool ShouldTriggerZeroVideoStartupWatchdog(
        bool isVr,
        bool continuous,
        long framesSent,
        double elapsedSeconds,
        long trackingDatagramsSeen,
        double clientSilenceSeconds,
        double thresholdSeconds = 8.0) =>
        isVr && continuous && framesSent == 0 && trackingDatagramsSeen > 0 &&
        double.IsFinite(elapsedSeconds) && elapsedSeconds >= thresholdSeconds &&
        double.IsFinite(clientSilenceSeconds) && clientSilenceSeconds < 5.0;

    public static bool HasVrServerExitedOrRestarted(
        IReadOnlyCollection<int> initialPids,
        IReadOnlyCollection<int> currentPids)
    {
        if (currentPids.Count == 0) return true;
        if (initialPids.Count == 0) return false;
        foreach (var pid in initialPids)
        {
            if (currentPids.Contains(pid))
                return false;
        }
        return true;
    }

    internal static IReadOnlyList<IPAddress> LocalAddresses()
    {
        var results = new List<IPAddress> { IPAddress.Loopback };
        var seen = new HashSet<IPAddress> { IPAddress.Loopback };

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(address) &&
                        seen.Add(address))
                    {
                        results.Add(address);
                    }
                }
            }
        }
        catch
        {
            // Fall through to DNS fallback if interface enumeration is restricted.
        }

        if (results.Count == 1)
        {
            try
            {
                foreach (var address in Dns.GetHostAddresses(Dns.GetHostName()))
                {
                    if (address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(address) &&
                        seen.Add(address))
                    {
                        results.Add(address);
                    }
                }
            }
            catch
            {
                // Unresolvable hostnames (e.g., Linux /etc/hosts missing local name) must never abort host startup.
            }
        }

        return results;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        if (CurrentStatus.State != HostSessionState.Stopped)
        {
            WriteHostStatusMirror(new HostSessionStatus(HostSessionState.Stopped, "Stopped"), firstFrameSent: false);
        }
        lock (_stateLock)
        {
            if (_runTask is null || _runTask.IsCompleted)
            {
                _cts?.Dispose();
                _cts = null;
            }
        }
    }
}
