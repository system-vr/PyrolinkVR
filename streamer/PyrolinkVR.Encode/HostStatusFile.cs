using System.Text;
using System.Text.Json;

namespace PyrolinkVR.Encode;

/// <summary>
/// Snapshot written to the PC-side <c>status.json</c> file so companion apps (e.g. headset
/// managers or launch scripts) can observe streamer state without polling ADB or scraping logs.
/// </summary>
public sealed record HostStatusFileSnapshot(
    HostSessionState State,
    bool FirstFrameSent,
    string? HeadsetModel,
    string? ClientEndPoint,
    string Transport,
    double Fps,
    double BitrateMbps,
    long FramesSent,
    string Summary,
    int ProcessId = 0,
    long UpdatedMs = 0);

/// <summary>
/// Formats and atomically writes the PC-side <c>status.json</c> companion status file.
/// </summary>
public static class HostStatusFile
{
    public const string FileName = "status.json";

    public static string NormalizeState(HostSessionState state) => state switch
    {
        HostSessionState.Idle => "idle",
        HostSessionState.WaitingForHeadset => "waiting_for_headset",
        HostSessionState.AwaitingPairing => "awaiting_pairing",
        HostSessionState.PreparingSteamVr => "preparing_steamvr",
        HostSessionState.Streaming => "streaming",
        HostSessionState.Recovering => "recovering",
        HostSessionState.Stopping => "stopping",
        HostSessionState.Stopped => "stopped",
        HostSessionState.Faulted => "faulted",
        _ => "idle",
    };

    public static string ResolveTransport(bool isUsbTransport, bool isEthernetTransport, bool hasClient)
    {
        if (!hasClient) return string.Empty;
        if (isUsbTransport) return "usb";
        if (isEthernetTransport) return "ethernet";
        return "wifi";
    }

    public static string FormatJson(HostStatusFileSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var pid = snapshot.ProcessId > 0 ? snapshot.ProcessId : Environment.ProcessId;
        var updatedMs = snapshot.UpdatedMs > 0 ? snapshot.UpdatedMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var fps = double.IsFinite(snapshot.Fps) && snapshot.Fps > 0.0 ? Math.Round(snapshot.Fps, 1) : 0.0;
        var bitrateMbps = double.IsFinite(snapshot.BitrateMbps) && snapshot.BitrateMbps > 0.0
            ? Math.Round(snapshot.BitrateMbps, 1)
            : 0.0;

        using var ms = new MemoryStream(384);
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schema", 1);
            writer.WriteString("role", "host");
            writer.WriteNumber("pid", pid);
            writer.WriteString("state", NormalizeState(snapshot.State));
            writer.WriteBoolean("first_frame_sent", snapshot.FirstFrameSent);
            writer.WriteString("headset", snapshot.HeadsetModel ?? string.Empty);
            writer.WriteString("client", snapshot.ClientEndPoint ?? string.Empty);
            writer.WriteString("transport", snapshot.Transport ?? string.Empty);
            writer.WriteNumber("fps", fps);
            writer.WriteNumber("bitrate_mbps", bitrateMbps);
            writer.WriteNumber("frames_sent", Math.Max(0L, snapshot.FramesSent));
            writer.WriteString("summary", snapshot.Summary ?? string.Empty);
            writer.WriteNumber("updated_ms", updatedMs);
            writer.WriteEndObject();
        }
        ms.WriteByte((byte)'\n');
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static bool TryWriteAtomic(string path, HostStatusFileSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var tmpPath = path + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = FormatJson(snapshot);
            File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, path, overwrite: true);
            return true;
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return false;
        }
    }
}
