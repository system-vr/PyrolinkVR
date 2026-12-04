using System.Text.Json;
using System.Text.Json.Serialization;
using PyrolinkVR.Platform;

namespace PyrolinkVR.Encode;

/// <summary>
/// Machine-wide streamer settings that apply across all headset profiles (for example,
/// diagnostic logging verbosity).
/// </summary>
public sealed record GlobalStreamerSettings
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public StreamerLogLevel LogLevel { get; init; } = StreamerLogLevel.Info;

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
            try
            {
                if (!File.Exists(SettingsPath))
                    return GlobalStreamerSettings.Default;
                using var fs = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return JsonSerializer.Deserialize<GlobalStreamerSettings>(fs, JsonOptions)
                    ?? GlobalStreamerSettings.Default;
            }
            catch
            {
                return GlobalStreamerSettings.Default;
            }
        }
    }

    public void Save(GlobalStreamerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_lock)
        {
            var dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(SettingsPath, json + Environment.NewLine);
        }
    }
}
