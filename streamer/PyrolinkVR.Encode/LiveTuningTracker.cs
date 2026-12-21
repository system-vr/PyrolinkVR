using System.Globalization;

namespace PyrolinkVR.Encode;

/// <summary>
/// Tracks the most recently applied live-tunable streamer parameters so UI changes
/// reliably emit delta commands even when standby session config snapshots are refreshed first.
/// </summary>
public sealed class LiveTuningTracker
{
    public int LastSentMbps { get; private set; }
    public double LastSentPeriph { get; private set; }
    public double LastSentFocusMult { get; private set; }
    public double LastSentFocusX { get; private set; }
    public double LastSentFocusY { get; private set; }
    public double LastSentFocusQualityCeilingDb { get; private set; } = FoveatedGeometry.DefaultFocusQualityCeilingDb;
    public string? LastSentAudioOutputId { get; private set; }
    public string? LastSentMicTargetId { get; private set; }
    public int LastSentMicGainDb { get; private set; } = 0;
    public int LastSentHapticsPercent { get; private set; } = 100;
    public HandTrackingMode LastSentHandTrackingMode { get; private set; } = HandTrackingMode.Off;
    public PyrolinkVR.Platform.VoidHandColor LastSentVoidHandColor { get; private set; } = PyrolinkVR.Platform.VoidHandColor.StealthCarbon;

    public void Reset(HeadsetProfileSettings settings)
    {
        LastSentMbps = settings.BitrateMbps;
        LastSentPeriph = Math.Round(settings.PeripheralMultiplier, 2);
        LastSentFocusMult = Math.Round(settings.FocusMultiplier, 2);
        LastSentFocusX = Math.Round(settings.HorizontalFocusSection, 2);
        LastSentFocusY = Math.Round(settings.VerticalFocusSection, 2);
        LastSentFocusQualityCeilingDb = FoveatedGeometry.SanitizeFocusQualityCeilingDb(settings.FocusQualityCeilingDb);
        LastSentAudioOutputId = NormalizeId(settings.AudioOutputDeviceId);
        LastSentMicTargetId = NormalizeId(settings.MicTargetDeviceId);
        LastSentMicGainDb = Math.Clamp(settings.MicGainDb, -12, 24);
        LastSentHapticsPercent = Math.Clamp(settings.HapticsStrengthPercent, 0, 200);
        LastSentHandTrackingMode = HeadsetProfileSettings.SanitizeHandTrackingMode(settings.HandTrackingMode);
        LastSentVoidHandColor = HeadsetProfileSettings.SanitizeVoidHandColor(settings.VoidHandColor);
    }

    public bool TryCreateBitrateCommand(double sliderValue, out string command)
    {
        var mbps = (int)Math.Round(sliderValue);
        if (mbps == LastSentMbps)
        {
            command = string.Empty;
            return false;
        }
        LastSentMbps = mbps;
        command = $"mbps {mbps}";
        return true;
    }

    public bool TryCreatePeripheralCommand(double sliderValue, out string command)
    {
        var scale = Math.Round(sliderValue, 2);
        if (Math.Abs(scale - LastSentPeriph) <= 1e-4)
        {
            command = string.Empty;
            return false;
        }
        LastSentPeriph = scale;
        command = $"periph {scale.ToString("0.00", CultureInfo.InvariantCulture)}";
        return true;
    }

    public bool TryCreateFocusMultCommand(double sliderValue, out string command)
    {
        var mult = Math.Round(sliderValue, 2);
        if (Math.Abs(mult - LastSentFocusMult) <= 1e-4)
        {
            command = string.Empty;
            return false;
        }
        LastSentFocusMult = mult;
        command = $"focus-mult {mult.ToString("0.00", CultureInfo.InvariantCulture)}";
        return true;
    }

    public bool TryCreateFocusXCommand(double sliderValue, out string command)
    {
        var fx = Math.Round(sliderValue, 2);
        if (Math.Abs(fx - LastSentFocusX) <= 1e-4)
        {
            command = string.Empty;
            return false;
        }
        LastSentFocusX = fx;
        command = $"focus-x {fx.ToString("0.00", CultureInfo.InvariantCulture)}";
        return true;
    }

    public bool TryCreateFocusYCommand(double sliderValue, out string command)
    {
        var fy = Math.Round(sliderValue, 2);
        if (Math.Abs(fy - LastSentFocusY) <= 1e-4)
        {
            command = string.Empty;
            return false;
        }
        LastSentFocusY = fy;
        command = $"focus-y {fy.ToString("0.00", CultureInfo.InvariantCulture)}";
        return true;
    }

    public bool TryCreateFocusQualityCommand(double sliderValue, out string command)
    {
        var db = FoveatedGeometry.SanitizeFocusQualityCeilingDb(sliderValue);
        if (Math.Abs(db - LastSentFocusQualityCeilingDb) <= 1e-4)
        {
            command = string.Empty;
            return false;
        }
        LastSentFocusQualityCeilingDb = db;
        command = FoveatedGeometry.IsUncappedFocusQuality(db)
            ? "focusqual max"
            : $"focusqual {db.ToString("0.0", CultureInfo.InvariantCulture)}";
        return true;
    }

    public bool TryCreateAudioOutputCommand(string? deviceId, out string command)
    {
        var normalized = NormalizeId(deviceId);
        if (string.Equals(normalized, LastSentAudioOutputId, StringComparison.Ordinal))
        {
            command = string.Empty;
            return false;
        }
        LastSentAudioOutputId = normalized;
        command = $"audio-out {normalized ?? "default"}";
        return true;
    }

    public bool TryCreateMicTargetCommand(string? deviceId, out string command)
    {
        var normalized = NormalizeId(deviceId);
        if (string.Equals(normalized, LastSentMicTargetId, StringComparison.Ordinal))
        {
            command = string.Empty;
            return false;
        }
        LastSentMicTargetId = normalized;
        command = $"mic-sink {normalized ?? "none"}";
        return true;
    }

    public bool TryCreateMicGainCommand(double sliderValue, out string command)
    {
        var clamped = Math.Clamp((int)Math.Round(sliderValue), -12, 24);
        if (clamped == LastSentMicGainDb)
        {
            command = string.Empty;
            return false;
        }
        LastSentMicGainDb = clamped;
        command = $"micgain {clamped}";
        return true;
    }

    public bool TryCreateHapticsCommand(double sliderValue, out string command)
    {
        var clamped = Math.Clamp((int)Math.Round(sliderValue), 0, 200);
        if (clamped == LastSentHapticsPercent)
        {
            command = string.Empty;
            return false;
        }
        LastSentHapticsPercent = clamped;
        command = $"haptics {clamped}";
        return true;
    }

    public bool TryCreateHandTrackingCommand(HandTrackingMode mode, out string command)
    {
        var sanitized = HeadsetProfileSettings.SanitizeHandTrackingMode(mode);
        if (sanitized == LastSentHandTrackingMode)
        {
            command = string.Empty;
            return false;
        }
        LastSentHandTrackingMode = sanitized;
        command = sanitized switch
        {
            HandTrackingMode.ControllerFingers => "handtracking fingers",
            HandTrackingMode.HandsAndControllers => "handtracking hands",
            _ => "handtracking off",
        };
        return true;
    }

    public static string CreateVoidHandColorCommand(PyrolinkVR.Platform.VoidHandColor color) =>
        $"voidhandcolor {HeadsetProfileSettings.SanitizeVoidHandColor(color)}";

    public bool TryCreateVoidHandColorCommand(PyrolinkVR.Platform.VoidHandColor color, out string command)
    {
        var sanitized = HeadsetProfileSettings.SanitizeVoidHandColor(color);
        if (sanitized == LastSentVoidHandColor)
        {
            command = string.Empty;
            return false;
        }
        LastSentVoidHandColor = sanitized;
        command = $"voidhandcolor {sanitized}";
        return true;
    }

    private static string? NormalizeId(string? id) => string.IsNullOrWhiteSpace(id) ? null : id.Trim();
}
