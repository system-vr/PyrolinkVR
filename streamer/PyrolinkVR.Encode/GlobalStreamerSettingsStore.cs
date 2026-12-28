using System.Text.Json;
using System.Text.Json.Serialization;
using PyrolinkVR.Platform;

namespace PyrolinkVR.Encode;

/// <summary>
/// Controls half-rate / motion reprojection cadence locking when the PC game hovers below full display refresh rate.
/// </summary>
public enum MotionReprojectionMode
{
    Off = 0,
    Auto = 1,
    On = 2
}

/// <summary>
/// Selects the motion reprojection synthesis method when half-rate lock is active.
/// </summary>
public enum ReprojectionBackend : byte
{
    Auto = 0,
    OpenXrSpaceWarp = 1,
    OpticalFlow = 2,
    HalfRateLock = 3
}

/// <summary>
/// Resilient enum converter for <see cref="ReprojectionBackend"/> that gracefully maps removed
/// or unknown values in existing user settings files back to <see cref="ReprojectionBackend.Auto"/>.
/// </summary>
internal sealed class ReprojectionBackendJsonConverter : JsonConverter<ReprojectionBackend>
{
    public override ReprojectionBackend Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var s = reader.GetString();
            if (Enum.TryParse<ReprojectionBackend>(s, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
                return parsed;
            return ReprojectionBackend.Auto;
        }
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetByte(out var b))
        {
            var val = (ReprojectionBackend)b;
            return Enum.IsDefined(val) ? val : ReprojectionBackend.Auto;
        }
        return ReprojectionBackend.Auto;
    }

    public override void Write(Utf8JsonWriter writer, ReprojectionBackend value, JsonSerializerOptions options) =>
        writer.WriteStringValue(Enum.IsDefined(value) ? value.ToString() : nameof(ReprojectionBackend.Auto));
}

/// <summary>
/// Machine-wide streamer settings that apply across all headset profiles (for example,
/// diagnostic logging verbosity).
/// </summary>
public sealed record GlobalStreamerSettings
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public StreamerLogLevel LogLevel { get; init; } = StreamerLogLevel.Info;

    /// <summary>
    /// Motion reprojection cadence lock mode (<c>Off</c>, <c>Auto</c>, or <c>On</c>).
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MotionReprojectionMode MotionReprojectionMode { get; init; } = MotionReprojectionMode.Auto;

    /// <summary>
    /// Motion reprojection synthesis method (<c>Auto</c>, <c>OpenXrSpaceWarp</c>, <c>OpticalFlow</c>, or <c>HalfRateLock</c>).
    /// </summary>
    [JsonConverter(typeof(ReprojectionBackendJsonConverter))]
    public ReprojectionBackend ReprojectionBackend { get; init; } = ReprojectionBackend.Auto;

    /// <summary>
    /// Video codec identifier (<c>hybrid</c> default, or <c>pyrowave</c>).
    /// </summary>
    public string VideoCodec { get; init; } = "hybrid";

    /// <summary>
    /// Hardware single-stream foveation warp profile (<c>full</c>, <c>gentle</c>, or <c>unwarped</c>).
    /// </summary>
    public string HardwareWarpMode { get; init; } = "full";

    /// <summary>
    /// Write a log bundle for every streaming session, without being asked.
    /// </summary>
    /// <remarks>
    /// On by default. The session that needs diagnosing is the one that just went wrong,
    /// and by then the user is in no state to go looking for a menu item. The bundles are
    /// small, capped and pruned, so keeping them costs little.
    /// </remarks>
    public bool AutoCollectSessionLogs { get; init; } = true;

    /// <summary>Also write a <c>.zip</c> next to every bundle.</summary>
    /// <remarks>
    /// Off by default: the folder is the canonical form and can be read without unzipping,
    /// and an archive is one click away when the user actually wants to attach it.
    /// </remarks>
    public bool AutoZipSessionLogs { get; init; }

    /// <summary>How many bundles to keep, snapshots and finals counted together.</summary>
    public int SessionLogRetentionCount { get; init; } = 20;

    /// <summary>Total size the bundle directory may reach before the oldest are dropped.</summary>
    public int SessionLogRetentionMb { get; init; } = 200;

    /// <summary>How much of the headset's log to keep, from the end.</summary>
    public int ClientLogMaxKb { get; init; } = 512;

    /// <summary>Replace account names, LAN addresses and serials before writing.</summary>
    public bool RedactSessionLogs { get; init; } = true;

    /// <summary>
    /// When true, registers a PyrolinkVR icon in the SteamVR bottom dashboard tray
    /// while SteamVR is running.
    /// </summary>
    public bool ShowInSteamVrDashboard { get; init; } = true;

    /// <summary>
    /// Opt-in weekly check against GitHub Releases for newer stable PyrolinkVR versions.
    /// Off by default so the streamer makes zero outbound internet requests unless enabled.
    /// </summary>
    public bool CheckForUpdates { get; init; } = false;

    /// <summary>UTC timestamp of the last completed GitHub release check.</summary>
    public DateTimeOffset? LastUpdateCheckUtc { get; init; }

    /// <summary>Release tag the user explicitly dismissed so they are not re-notified for it.</summary>
    public string? DismissedUpdateTag { get; init; }

    /// <summary>HTTP ETag returned by the last GitHub Releases API check for conditional 304 requests.</summary>
    public string? LastReleaseETag { get; init; }

    /// <summary>Cached latest release tag from the last successful check.</summary>
    public string? LastKnownReleaseTag { get; init; }

    /// <summary>Cached validated GitHub Releases URL from the last successful check.</summary>
    public string? LastKnownReleaseUrl { get; init; }

    public static GlobalStreamerSettings Default { get; } = new();

    /// <summary>Projects these settings onto the collector's options.</summary>
    public SessionLogCollectorOptions ToCollectorOptions(string? streamerVersion = null) => new()
    {
        Redact = RedactSessionLogs,
        RetentionCount = SessionLogRetentionCount,
        RetentionBytes = Math.Max(1, SessionLogRetentionMb) * 1024L * 1024L,
        ClientLogMaxBytes = Math.Max(1, ClientLogMaxKb) * 1024,
        AutoZip = AutoZipSessionLogs,
        StreamerVersion = streamerVersion,
    };
}

/// <summary>
/// Persists <see cref="GlobalStreamerSettings"/> in <c>global-settings.json</c> under
/// <see cref="AppPaths.StateDirectory"/>.
/// </summary>
public sealed class GlobalStreamerSettingsStore
{
    public const string FileName = "global-settings.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    private readonly object _lock = new();

    public string SettingsPath { get; }

    public GlobalStreamerSettingsStore(string? settingsPath = null)
    {
        SettingsPath = settingsPath ?? Path.Combine(AppPaths.StateDirectory, FileName);
    }

    public GlobalStreamerSettings Load()
    {
        lock (_lock)
        {
            return AtomicFileHelper.ReadJsonWithBackupFallback(
                SettingsPath,
                json => JsonSerializer.Deserialize<GlobalStreamerSettings>(json, JsonOptions))
                ?? GlobalStreamerSettings.Default;
        }
    }

    public void Save(GlobalStreamerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            AtomicFileHelper.WriteAllTextAtomic(SettingsPath, json + Environment.NewLine);
        }
    }

    /// <summary>
    /// Performs an atomic, lock-serialized read-modify-write against <see cref="SettingsPath"/>
    /// so concurrent UI and background updates never overwrite unrelated fields.
    /// </summary>
    public GlobalStreamerSettings Update(Func<GlobalStreamerSettings, GlobalStreamerSettings> transform)
    {
        ArgumentNullException.ThrowIfNull(transform);
        lock (_lock)
        {
            var current = AtomicFileHelper.ReadJsonWithBackupFallback(
                SettingsPath,
                json => JsonSerializer.Deserialize<GlobalStreamerSettings>(json, JsonOptions))
                ?? GlobalStreamerSettings.Default;
            var updated = transform(current) ?? GlobalStreamerSettings.Default;
            var json = JsonSerializer.Serialize(updated, JsonOptions);
            AtomicFileHelper.WriteAllTextAtomic(SettingsPath, json + Environment.NewLine);
            return updated;
        }
    }
}
