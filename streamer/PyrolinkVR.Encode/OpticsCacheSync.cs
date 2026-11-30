using System.Globalization;
using System.Text;
using PyrolinkVR.Protocol;

namespace PyrolinkVR.Encode;

public readonly record struct OpticsSyncResult(
    bool OpticsWritten,
    bool RequestWritten,
    bool AnyChanged,
    string Summary,
    bool DeviceWritten = false);

/// <summary>
/// Reads, compares, and writes SteamVR driver startup hints (<c>optics.cache</c>,
/// <c>device_profile.cache</c>, and <c>client_request.txt</c>) under <c>%LOCALAPPDATA%\PyrolinkVR</c>
/// so SteamVR starts with the live headset's FoV, canting, IPD, controller model, resolution,
/// and refresh rate on the very first launch.
/// </summary>
public static class OpticsCacheSync
{
    public const string OpticsFileName = "optics.cache";
    public const string RequestFileName = "client_request.txt";
    public const string DeviceProfileFileName = "device_profile.cache";

    /// <summary>
    /// Formats <paramref name="hint"/> using the exact 19-value invariant text layout read by
    /// <c>driver_pyrolinkvr.cpp::load_cached_optics()</c>.
    /// </summary>
    public static string FormatOpticsCache(in ClientOpticsHint hint)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(256);
        for (int i = 0; i < 4; i++)
        {
            sb.Append(hint.FovLeft[i].ToString("G9", inv)).Append(' ');
            sb.Append(hint.FovRight[i].ToString("G9", inv)).Append(' ');
        }
        bool fov2Valid = MathF.Abs(hint.FovRight[1]) > 0.01f;
        sb.Append(fov2Valid ? '1' : '0').Append(' ');
        sb.Append(((double)hint.IpdMeters).ToString("G9", inv)).Append(' ');
        sb.Append(hint.RefreshHz.ToString("G9", inv)).Append(' ');
        for (int i = 0; i < 4; i++) sb.Append(hint.RelRotLeft[i].ToString("G9", inv)).Append(' ');
        for (int i = 0; i < 4; i++)
        {
            sb.Append(hint.RelRotRight[i].ToString("G9", inv));
            sb.Append(i < 3 ? ' ' : '\n');
        }
        return sb.ToString();
    }

    public static bool TryParseOpticsCache(string content, out ClientOpticsHint hint)
    {
        hint = default;
        if (string.IsNullOrWhiteSpace(content)) return false;
        var tokens = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 9) return false;

        var inv = CultureInfo.InvariantCulture;
        var fov0 = new float[4];
        var fov1 = new float[4];
        for (int i = 0; i < 4; i++)
        {
            if (!float.TryParse(tokens[2 * i], NumberStyles.Float, inv, out fov0[i]) || !float.IsFinite(fov0[i]))
                return false;
            if (!float.TryParse(tokens[2 * i + 1], NumberStyles.Float, inv, out fov1[i]) || !float.IsFinite(fov1[i]))
                return false;
        }
        if (MathF.Abs(fov0[1]) <= 0.01f) return false;

        float ipd = 0f;
        if (tokens.Length >= 10 && float.TryParse(tokens[9], NumberStyles.Float, inv, out var parsedIpd) && float.IsFinite(parsedIpd))
            ipd = parsedIpd;

        float hz = 0f;
        if (tokens.Length >= 11 && float.TryParse(tokens[10], NumberStyles.Float, inv, out var parsedHz) && float.IsFinite(parsedHz))
            hz = parsedHz;

        float[] rl = [1f, 0f, 0f, 0f];
        float[] rr = [1f, 0f, 0f, 0f];
        if (tokens.Length >= 19)
        {
            bool ok = true;
            for (int i = 0; i < 4; i++)
            {
                if (!float.TryParse(tokens[11 + i], NumberStyles.Float, inv, out rl[i]) || !float.IsFinite(rl[i]) ||
                    !float.TryParse(tokens[15 + i], NumberStyles.Float, inv, out rr[i]) || !float.IsFinite(rr[i]))
                {
                    ok = false;
                    break;
                }
            }
            if (!ok)
            {
                rl = [1f, 0f, 0f, 0f];
                rr = [1f, 0f, 0f, 0f];
            }
        }

        hint = new ClientOpticsHint(fov0, fov1, rl, rr, ipd, hz);
        return true;
    }

    public static bool OpticsDiffer(in ClientOpticsHint existing, in ClientOpticsHint incoming)
    {
        for (int i = 0; i < 4; i++)
        {
            if (MathF.Abs(existing.FovLeft[i] - incoming.FovLeft[i]) > 0.002f) return true;
            if (MathF.Abs(existing.FovRight[i] - incoming.FovRight[i]) > 0.002f) return true;
        }
        if (QuatAngleDiffers(existing.RelRotLeft, incoming.RelRotLeft)) return true;
        if (QuatAngleDiffers(existing.RelRotRight, incoming.RelRotRight)) return true;
        if (existing.IpdMeters > 0.005f && incoming.IpdMeters > 0.005f &&
            MathF.Abs(existing.IpdMeters - incoming.IpdMeters) > 0.002f)
            return true;
        if (existing.RefreshHz > 10f && incoming.RefreshHz > 10f &&
            MathF.Abs(existing.RefreshHz - incoming.RefreshHz) > 1.5f)
            return true;
        return false;
    }

    public static string FamilyWireName(ControllerFamily family) => family switch
    {
        ControllerFamily.Quest1 => "Quest1",
        ControllerFamily.Quest2 => "Quest2",
        ControllerFamily.Quest3 => "Quest3",
        ControllerFamily.Quest3S => "Quest3S",
        ControllerFamily.QuestPro => "QuestPro",
        ControllerFamily.PlayForDreamMR => "PlayForDreamMR",
        ControllerFamily.Pico3 => "PicoNeo3",
        ControllerFamily.Pico4 => "Pico4",
        ControllerFamily.Pico4Ultra => "Pico4Ultra",
        ControllerFamily.ViveFocus => "ViveFocus",
        _ => "Generic",
    };

    public static string FormatDeviceProfileCache(in ClientDeviceHint hint)
    {
        static string Clean(string? v) => (v ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        var sb = new StringBuilder(256);
        sb.Append("manufacturer=").AppendLine(Clean(hint.Manufacturer));
        sb.Append("model=").AppendLine(Clean(hint.Model));
        sb.Append("device=").AppendLine(Clean(hint.Device));
        sb.Append("runtime=").AppendLine(Clean(hint.RuntimeName));
        sb.Append("interaction=").AppendLine(Clean(hint.InteractionProfile));
        sb.Append("family=").AppendLine(FamilyWireName(hint.Family));
        return sb.ToString();
    }

    public static bool TryParseDeviceProfileCache(string content, out ClientDeviceHint hint)
    {
        hint = default;
        if (string.IsNullOrWhiteSpace(content)) return false;
        string mf = "", mdl = "", dev = "", rt = "", ip = "", fam = "";
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var k = line[..eq];
            var v = line[(eq + 1)..];
            switch (k)
            {
                case "manufacturer": mf = v; break;
                case "model": mdl = v; break;
                case "device": dev = v; break;
                case "runtime": rt = v; break;
                case "interaction": ip = v; break;
                case "family": fam = v; break;
            }
        }
        var parsedFam = fam switch
        {
            "Quest1" => ControllerFamily.Quest1,
            "Quest2" => ControllerFamily.Quest2,
            "Quest3" => ControllerFamily.Quest3,
            "Quest3S" => ControllerFamily.Quest3S,
            "QuestPro" => ControllerFamily.QuestPro,
            "PlayForDreamMR" => ControllerFamily.PlayForDreamMR,
            "PicoNeo3" => ControllerFamily.Pico3,
            "Pico4" => ControllerFamily.Pico4,
            "Pico4Ultra" => ControllerFamily.Pico4Ultra,
            "ViveFocus" => ControllerFamily.ViveFocus,
            _ => ControllerFamily.Generic,
        };
        if (string.IsNullOrEmpty(mf) && string.IsNullOrEmpty(mdl) && string.IsNullOrEmpty(fam))
            return false;
        hint = new ClientDeviceHint(parsedFam, false, mf, mdl, dev, rt, ip);
        return true;
    }

    public static bool DeviceProfilesDiffer(in ClientDeviceHint existing, in ClientDeviceHint incoming) =>
        existing.Family != incoming.Family ||
        !string.Equals(existing.Model, incoming.Model, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(existing.Manufacturer, incoming.Manufacturer, StringComparison.OrdinalIgnoreCase) ||
        (!string.IsNullOrEmpty(incoming.InteractionProfile) &&
         !string.Equals(existing.InteractionProfile, incoming.InteractionProfile, StringComparison.Ordinal));

    public static OpticsSyncResult SyncFiles(
        string stateDir,
        ClientOpticsHint? optics,
        int reqHeight,
        int reqHz,
        ClientDeviceHint? device = null)
    {
        Directory.CreateDirectory(stateDir);
        bool opticsChanged = false;
        bool requestChanged = false;
        bool deviceChanged = false;
        var summaryParts = new List<string>();

        if (reqHeight > 0 || reqHz > 0)
        {
            var reqPath = Path.Combine(stateDir, RequestFileName);
            int oldH = 0, oldHz = 0;
            bool parsed = false;
            if (File.Exists(reqPath))
            {
                var parts = File.ReadAllText(reqPath).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 &&
                    int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out oldH) &&
                    int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out oldHz))
                {
                    parsed = true;
                }
            }
            if (!parsed || (reqHeight > 0 && oldH != reqHeight) || (reqHz > 0 && oldHz != reqHz))
            {
                File.WriteAllText(reqPath, $"{reqHeight} {reqHz}\n");
                requestChanged = true;
                summaryParts.Add($"req={reqHeight}x@{reqHz}Hz");
            }
        }

        if (optics.HasValue)
        {
            var hint = optics.Value;
            var cachePath = Path.Combine(stateDir, OpticsFileName);
            ClientOpticsHint existing = default;
            bool haveExisting = File.Exists(cachePath) && TryParseOpticsCache(File.ReadAllText(cachePath), out existing);
            // Only overwrite/compare IPD against a zero IPD cleanly: preserve previous cached IPD
            // if the headset hadn't populated eyes_positioned yet during handshake.
            if (haveExisting && hint.IpdMeters <= 0.005f && existing.IpdMeters > 0.005f)
                hint = hint with { IpdMeters = existing.IpdMeters };

            if (!haveExisting || OpticsDiffer(existing, hint))
            {
                File.WriteAllText(cachePath, FormatOpticsCache(hint));
                opticsChanged = true;
                var yawL = QuatYawDeg(hint.RelRotLeft);
                var yawR = QuatYawDeg(hint.RelRotRight);
                summaryParts.Add(string.Create(CultureInfo.InvariantCulture,
                    $"optics(ipd={hint.IpdMeters:F4}m yaw=({yawL:F1},{yawR:F1})deg hz={hint.RefreshHz:F0})"));
            }
        }

        if (device.HasValue)
        {
            var dev = device.Value;
            var devPath = Path.Combine(stateDir, DeviceProfileFileName);
            ClientDeviceHint existingDev = default;
            bool haveDev = File.Exists(devPath) && TryParseDeviceProfileCache(File.ReadAllText(devPath), out existingDev);
            if (!haveDev || DeviceProfilesDiffer(existingDev, dev))
            {
                File.WriteAllText(devPath, FormatDeviceProfileCache(dev));
                deviceChanged = true;
                summaryParts.Add($"device({FamilyWireName(dev.Family)}:{dev.Model})");
            }
        }

        return new OpticsSyncResult(
            opticsChanged,
            requestChanged,
            opticsChanged || requestChanged || deviceChanged,
            summaryParts.Count > 0 ? string.Join(", ", summaryParts) : "unchanged",
            deviceChanged);
    }

    private static bool QuatAngleDiffers(float[] a, float[] b)
    {
        float na = MathF.Sqrt(a[0] * a[0] + a[1] * a[1] + a[2] * a[2] + a[3] * a[3]);
        float nb = MathF.Sqrt(b[0] * b[0] + b[1] * b[1] + b[2] * b[2] + b[3] * b[3]);
        if (na < 0.5f || nb < 0.5f) return true;
        float dot = MathF.Abs((a[0] * b[0] + a[1] * b[1] + a[2] * b[2] + a[3] * b[3]) / (na * nb));
        // 1 - |dot| > 2e-5 corresponds to rotation angle difference > ~0.7 deg? Wait:
        // cos(theta/2) = 1 - 2e-5 => theta/2 = 0.00632 rad => theta = 0.72 deg; PFD MR vs Quest is 4.0 deg per eye.
        return 1.0f - dot > 2e-5f;
    }

    private static double QuatYawDeg(float[] q)
    {
        double w = q[0], x = q[1], y = q[2], z = q[3];
        double sinyCosp = 2.0 * (w * y + x * z);
        double cosyCosp = 1.0 - 2.0 * (y * y + z * z);
        return Math.Atan2(sinyCosp, cosyCosp) * (180.0 / Math.PI);
    }
}
