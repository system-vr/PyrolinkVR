using System.Text.Json;
using System.Text.Json.Serialization;
using PyrolinkVR.Platform;
using PyrolinkVR.Protocol;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode;

/// <summary>
/// Controls headset-to-PCVR hand and finger tracking passthrough.
/// </summary>
public enum HandTrackingMode
{
    Off = 0,
    ControllerFingers = 1,
    HandsAndControllers = 2,
    LighthouseCameraFingers = 3,
}

/// <summary>
/// Serializable headset UI and encoding configuration stored in distributed default and
/// user-overridable custom JSON profile files.
/// </summary>
public sealed record HeadsetProfileSettings
{
    public bool VrMode { get; init; } = true;
    public int BitrateMbps { get; init; } = 1500;
    public int TargetFps { get; init; } = 0;
    public bool FoveatedStreaming { get; init; } = true;
    public bool Chroma444 { get; init; } = true;
    public bool FocusCdf97 { get; init; } = false;
    public bool CompositorFilter { get; init; } = true;
    public bool ClientLumaSharpen { get; init; } = true;
    public bool SmoothJitterBuffer { get; init; } = true;
    public bool AdaptiveBitrate { get; init; } = true;
    public bool MotionBitrateScaling { get; init; } = true;
    public bool DynamicPeripheralScale { get; init; } = true;
    public bool HeadsetGpuGovernor { get; init; } = true;
    public bool ConditionalReplenishment { get; init; } = true;
    public bool HudOverlay { get; init; } = false;
    public double PeripheralMultiplier { get; init; } = 0.30;
    public double FocusMultiplier { get; init; } = 1.00;
    public double HorizontalFocusSection { get; init; } = 0.35;
    public double VerticalFocusSection { get; init; } = 0.35;
    /// <summary>Focus quality ceiling in dB (41.0-48.0 dB in 0.5 dB steps, or 48.5 = Max/Uncapped; default 46.5 dB).</summary>
    public double FocusQualityCeilingDb { get; init; } = FoveatedGeometry.DefaultFocusQualityCeilingDb;
    public string? AudioOutputDeviceId { get; init; }
    public AudioOutputMode AudioOutputMode { get; init; } = AudioOutputMode.HeadsetAndPc;
    public string? MicTargetDeviceId { get; init; }
    /// <summary>Headset microphone uplink gain in dB (-12 to +24 dB, default 0 dB).</summary>
    public int MicGainDb { get; init; } = 0;

    /// <summary>
    /// Controller haptics strength multiplier in percent (0 = Off, 100 = 1.0x default, 200 = 2.0x boost).
    /// </summary>
    public int HapticsStrengthPercent { get; init; } = 100;

    /// <summary>
    /// Opt-in headset hand &amp; finger tracking passthrough mode (default: Off).
    /// </summary>
    public HandTrackingMode HandTrackingMode { get; init; } = HandTrackingMode.Off;
    public VoidHandColor VoidHandColor { get; init; } = VoidHandColor.StealthCarbon;

    public static HandTrackingMode SanitizeHandTrackingMode(HandTrackingMode mode) =>
        mode is HandTrackingMode.Off or HandTrackingMode.ControllerFingers or HandTrackingMode.HandsAndControllers or HandTrackingMode.LighthouseCameraFingers
            ? mode
            : HandTrackingMode.Off;

    public static VoidHandColor SanitizeVoidHandColor(VoidHandColor color) =>
        Enum.IsDefined(typeof(VoidHandColor), color) ? color : VoidHandColor.StealthCarbon;

    /// <summary>
    /// Whether a headset that asks to pair is accepted without asking the user.
    /// </summary>
    /// <remarks>
    /// Off by default. Requirements F8.2 requires an explicit approval, and the streamer is
    /// now resident and listening whenever the machine is on, so an auto-approving default
    /// would let any device on the LAN start a stream without the user ever seeing it.
    /// </remarks>
    public bool AutoApprovePairing { get; init; } = false;

    /// <summary>
    /// Optional per-headset video codec (<c>hybrid</c> or <c>pyrowave</c>).
    /// Null/empty inherits the saved global default codec.
    /// </summary>
    public string? VideoCodec { get; init; }

    /// <summary>
    /// Optional per-headset hardware single-stream foveation warp mode (<c>full</c>, <c>gentle</c>, <c>unwarped</c>).
    /// Null/empty inherits the saved global default warp mode.
    /// </summary>
    public string? HardwareWarpMode { get; init; }

    public static HeadsetProfileSettings Default { get; } = new();

    public StreamerOptions ToStreamerOptions()
    {
        var split = (ViewSplitSettings.Default with
        {
            FocusSectionX = HorizontalFocusSection,
            FocusSectionY = VerticalFocusSection,
            PeripheralScale = PeripheralMultiplier,
            FocusMultiplier = FocusMultiplier,
        }).Clamped();

        var bitrate = Math.Clamp(BitrateMbps, 50, 4000);
        var fps = VrMode && TargetFps <= 0 ? 0 : Math.Max(0, TargetFps);

        return new StreamerOptions(
            CanvasWidth: 0,
            CanvasHeight: 0,
            ClientPort: 40220,
            BitrateMbps: bitrate,
            FramesPerSecond: fps,
            Source: VrMode ? FrameSource.Vr : FrameSource.Desktop,
            EncodeScale: 0.0,
            FoveatedStreaming: VrMode && FoveatedStreaming,
            ViewSplit: split,
            Chroma444: Chroma444,
            FocusCdf97: FocusCdf97,
            FocusQualityCeilingDb: FoveatedGeometry.SanitizeFocusQualityCeilingDb(FocusQualityCeilingDb),
            EnableAudio: true,
            AudioOutputDeviceId: AudioOutputDeviceId,
            AudioOutputMode: AudioOutputMode,
            MicTargetDeviceId: MicTargetDeviceId,
            MicGainDb: Math.Clamp(MicGainDb, -12, 24),
            ShowHudOverlay: VrMode && HudOverlay,
            CompositorFilter: CompositorFilter,
            ClientLumaSharpen: ClientLumaSharpen,
            AdaptiveBitrate: AdaptiveBitrate,
            MotionBitrateScaling: MotionBitrateScaling,
            DynamicPeripheralScale: DynamicPeripheralScale,
            HeadsetGpuGovernor: HeadsetGpuGovernor,
            ConditionalReplenishment: ConditionalReplenishment,
            SmoothJitterBuffer: SmoothJitterBuffer,
            HapticsStrengthPercent: Math.Clamp(HapticsStrengthPercent, 0, 200),
            HandTrackingMode: SanitizeHandTrackingMode(HandTrackingMode),
            VoidHandColor: SanitizeVoidHandColor(VoidHandColor),
            VideoCodec: VideoCodecCatalog.ParseOrDefault(VideoCodec),
            HardwareWarpMode: FoveatedGeometry.ParseHardwareWarpMode(HardwareWarpMode));
    }

    public bool ValueEquals(HeadsetProfileSettings other) =>
        VrMode == other.VrMode &&
        BitrateMbps == other.BitrateMbps &&
        TargetFps == other.TargetFps &&
        FoveatedStreaming == other.FoveatedStreaming &&
        Chroma444 == other.Chroma444 &&
        FocusCdf97 == other.FocusCdf97 &&
        CompositorFilter == other.CompositorFilter &&
        ClientLumaSharpen == other.ClientLumaSharpen &&
        SmoothJitterBuffer == other.SmoothJitterBuffer &&
        AdaptiveBitrate == other.AdaptiveBitrate &&
        MotionBitrateScaling == other.MotionBitrateScaling &&
        DynamicPeripheralScale == other.DynamicPeripheralScale &&
        HeadsetGpuGovernor == other.HeadsetGpuGovernor &&
        ConditionalReplenishment == other.ConditionalReplenishment &&
        HudOverlay == other.HudOverlay &&
        Math.Abs(PeripheralMultiplier - other.PeripheralMultiplier) < 1e-4 &&
        Math.Abs(FocusMultiplier - other.FocusMultiplier) < 1e-4 &&
        Math.Abs(HorizontalFocusSection - other.HorizontalFocusSection) < 1e-4 &&
        Math.Abs(VerticalFocusSection - other.VerticalFocusSection) < 1e-4 &&
        Math.Abs(FoveatedGeometry.SanitizeFocusQualityCeilingDb(FocusQualityCeilingDb) - FoveatedGeometry.SanitizeFocusQualityCeilingDb(other.FocusQualityCeilingDb)) < 1e-4 &&
        string.Equals(AudioOutputDeviceId, other.AudioOutputDeviceId, StringComparison.Ordinal) &&
        AudioOutputMode == other.AudioOutputMode &&
        string.Equals(MicTargetDeviceId, other.MicTargetDeviceId, StringComparison.Ordinal) &&
        Math.Clamp(MicGainDb, -12, 24) == Math.Clamp(other.MicGainDb, -12, 24) &&
        Math.Clamp(HapticsStrengthPercent, 0, 200) == Math.Clamp(other.HapticsStrengthPercent, 0, 200) &&
        SanitizeHandTrackingMode(HandTrackingMode) == SanitizeHandTrackingMode(other.HandTrackingMode) &&
        SanitizeVoidHandColor(VoidHandColor) == SanitizeVoidHandColor(other.VoidHandColor) &&
        AutoApprovePairing == other.AutoApprovePairing &&
        VideoCodecCatalog.ParseOrDefault(VideoCodec) == VideoCodecCatalog.ParseOrDefault(other.VideoCodec) &&
        FoveatedGeometry.ParseHardwareWarpMode(HardwareWarpMode) == FoveatedGeometry.ParseHardwareWarpMode(other.HardwareWarpMode);
}

public enum HeadsetProfileSource
{
    BuiltInFallback,
    DistributedDefault,
    CustomOverride,
    CustomProfile,
}

public sealed record ResolvedHeadsetProfile(
    string ProfileKey,
    HeadsetProfileSettings Settings,
    HeadsetProfileSource Source,
    bool HasDistributedDefault,
    bool HasCustomOverride,
    bool MatchedExactKey);

/// <summary>
/// Manages distributed read-only default headset profiles alongside a separate user custom
/// profile override file under LocalApplicationData.
/// </summary>
public sealed class HeadsetProfileStore
{
    public const string DefaultKey = "Default";
    public const string DefaultFileName = "headset-profiles.default.json";
    public const string CustomFileName = "headset-profiles.custom.json";

    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly object _lock = new();
    private Dictionary<string, HeadsetProfileSettings> _defaults = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, HeadsetProfileSettings> _customs = new(StringComparer.OrdinalIgnoreCase);

    public string DefaultProfilesPath { get; }
    public string CustomProfilesPath { get; }

    public HeadsetProfileStore(string? defaultProfilesPath = null, string? customProfilesPath = null)
    {
        DefaultProfilesPath = defaultProfilesPath ?? Path.Combine(AppContext.BaseDirectory, DefaultFileName);
        CustomProfilesPath = customProfilesPath ?? Path.Combine(AppPaths.StateDirectory, CustomFileName);
        Reload();
    }

    public static string? ResolveHeadsetKey(ClientDeviceHint? device)
    {
        if (!device.HasValue) return null;
        if (device.Value.Family != ControllerFamily.Generic)
            return OpticsCacheSync.FamilyWireName(device.Value.Family);

        var combined = $"{device.Value.Manufacturer} {device.Value.Model} {device.Value.Device} {device.Value.RuntimeName}"
            .ToLowerInvariant();
        if (combined.Contains("dream", StringComparison.Ordinal) ||
            combined.Contains("pfdm", StringComparison.Ordinal) ||
            combined.Contains("yvr", StringComparison.Ordinal))
            return "PlayForDreamMR";
        if (combined.Contains("quest 3s", StringComparison.Ordinal)) return "Quest3S";
        if (combined.Contains("quest 3", StringComparison.Ordinal)) return "Quest3";
        if (combined.Contains("quest pro", StringComparison.Ordinal)) return "QuestPro";
        if (combined.Contains("quest 2", StringComparison.Ordinal)) return "Quest2";
        if (combined.Contains("space pro", StringComparison.Ordinal) ||
            combined.Contains("pico space", StringComparison.Ordinal) ||
            combined.Contains("project swan", StringComparison.Ordinal))
            return "PicoSpacePro";
        if (combined.Contains("galaxy xr", StringComparison.Ordinal) ||
            combined.Contains("moohan", StringComparison.Ordinal) ||
            (combined.Contains("samsung", StringComparison.Ordinal) && combined.Contains("xr", StringComparison.Ordinal)))
            return "SamsungGalaxyXR";
        if (combined.Contains("steam frame", StringComparison.Ordinal) ||
            combined.Contains("steamframe", StringComparison.Ordinal) ||
            combined.Contains("deckard", StringComparison.Ordinal) ||
            combined.Contains("lepton", StringComparison.Ordinal))
            return "SteamFrame";
        if (combined.Contains("pico 4 ultra", StringComparison.Ordinal)) return "Pico4Ultra";
        if (combined.Contains("pico 4", StringComparison.Ordinal)) return "Pico4";
        if (combined.Contains("focus", StringComparison.Ordinal)) return "ViveFocus";

        var model = SanitizeKey(device.Value.Model);
        return string.IsNullOrEmpty(model) ? null : model;
    }

    public void Reload()
    {
        lock (_lock)
        {
            _defaults = LoadReadOnlyDictionary(DefaultProfilesPath);
            _customs = LoadReadOnlyDictionary(CustomProfilesPath);
        }
    }

    public IReadOnlyList<string> GetProfileKeys()
    {
        lock (_lock)
        {
            var keys = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Add(string k)
            {
                if (seen.Add(k)) keys.Add(k);
            }

            Add(DefaultKey);
            foreach (var k in _defaults.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
                Add(k);
            foreach (var k in _customs.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
                Add(k);
            return keys;
        }
    }

    public ResolvedHeadsetProfile ResolveByKey(string? profileKey)
    {
        var key = string.IsNullOrWhiteSpace(profileKey) ? DefaultKey : profileKey.Trim();
        lock (_lock)
        {
            return ResolveLocked(key, fallbackToDefault: true);
        }
    }

    public static string FormatSourceLabel(HeadsetProfileSource source) => source switch
    {
        HeadsetProfileSource.CustomOverride => "Custom Override",
        HeadsetProfileSource.CustomProfile => "Custom Profile",
        HeadsetProfileSource.DistributedDefault => "Distributed Default",
        _ => "Default",
    };

    public ResolvedHeadsetProfile ResolveForHeadset(ClientDeviceHint? device, out string? detectedKey)
    {
        detectedKey = ResolveHeadsetKey(device);
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(detectedKey))
            {
                var exact = ResolveLocked(detectedKey, fallbackToDefault: false);
                if (exact.MatchedExactKey) return exact;
            }
            return ResolveLocked(DefaultKey, fallbackToDefault: true) with { MatchedExactKey = false };
        }
    }

    public void SaveCustomProfile(string profileKey, HeadsetProfileSettings settings)
    {
        var cleanKey = SanitizeKey(profileKey);
        if (string.IsNullOrEmpty(cleanKey))
            throw new ArgumentException("Profile name cannot be empty.", nameof(profileKey));

        lock (_lock)
        {
            _customs[cleanKey] = settings;
            WriteCustomDictionaryLocked();
        }
    }

    public bool ResetCustomProfile(string profileKey)
    {
        var cleanKey = SanitizeKey(profileKey);
        if (string.IsNullOrEmpty(cleanKey)) return false;

        lock (_lock)
        {
            if (!_customs.Remove(cleanKey)) return false;
            WriteCustomDictionaryLocked();
            return true;
        }
    }

    public bool HasCustomOverride(string? profileKey)
    {
        if (string.IsNullOrWhiteSpace(profileKey)) return false;
        lock (_lock) return _customs.ContainsKey(profileKey.Trim());
    }

    public bool HasDistributedDefault(string? profileKey)
    {
        if (string.IsNullOrWhiteSpace(profileKey)) return false;
        lock (_lock) return _defaults.ContainsKey(profileKey.Trim());
    }

    /// <summary>
    /// Returns the distributed default settings for <paramref name="profileKey"/>,
    /// falling back to the distributed <c>Default</c> profile and finally <see cref="HeadsetProfileSettings.Default"/>.
    /// </summary>
    public HeadsetProfileSettings GetDistributedDefault(string? profileKey)
    {
        lock (_lock)
        {
            var cleanKey = SanitizeKey(profileKey);
            if (!string.IsNullOrEmpty(cleanKey) && _defaults.TryGetValue(cleanKey, out var exact) && exact is not null)
                return exact;
            if (_defaults.TryGetValue(DefaultKey, out var baseDefault) && baseDefault is not null)
                return baseDefault;
            return HeadsetProfileSettings.Default;
        }
    }

    private ResolvedHeadsetProfile ResolveLocked(string key, bool fallbackToDefault)
    {
        bool hasDefault = _defaults.TryGetValue(key, out var defaultSettings);
        bool hasCustom = _customs.TryGetValue(key, out var customSettings);

        if (hasCustom && customSettings is not null)
        {
            return new ResolvedHeadsetProfile(
                key,
                customSettings,
                hasDefault ? HeadsetProfileSource.CustomOverride : HeadsetProfileSource.CustomProfile,
                hasDefault,
                true,
                MatchedExactKey: true);
        }

        if (hasDefault && defaultSettings is not null)
        {
            return new ResolvedHeadsetProfile(
                key,
                defaultSettings,
                HeadsetProfileSource.DistributedDefault,
                true,
                false,
                MatchedExactKey: true);
        }

        if (fallbackToDefault && !string.Equals(key, DefaultKey, StringComparison.OrdinalIgnoreCase))
        {
            var fallback = ResolveLocked(DefaultKey, fallbackToDefault: false);
            return fallback with { MatchedExactKey = false };
        }

        return new ResolvedHeadsetProfile(
            DefaultKey,
            HeadsetProfileSettings.Default,
            HeadsetProfileSource.BuiltInFallback,
            false,
            false,
            MatchedExactKey: false);
    }

    private static Dictionary<string, HeadsetProfileSettings> LoadReadOnlyDictionary(string path)
    {
        var dict = new Dictionary<string, HeadsetProfileSettings>(StringComparer.OrdinalIgnoreCase);
        var parsed = AtomicFileHelper.ReadJsonWithBackupFallback(
            path,
            json => JsonSerializer.Deserialize<Dictionary<string, HeadsetProfileSettings>>(json, ReadJsonOptions));
        if (parsed is null) return dict;
        foreach (var kv in parsed)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
                dict[kv.Key.Trim()] = kv.Value;
        }
        return dict;
    }

    private void WriteCustomDictionaryLocked()
    {
        var ordered = new SortedDictionary<string, HeadsetProfileSettings>(_customs, StringComparer.OrdinalIgnoreCase);
        var json = JsonSerializer.Serialize(ordered, WriteJsonOptions);
        AtomicFileHelper.WriteAllTextAtomic(CustomProfilesPath, json + Environment.NewLine);
    }

    private static string SanitizeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return raw.Trim();
    }
}
