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

    public static GlobalStreamerSettings Default { get; } = new();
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
