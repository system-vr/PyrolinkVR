using System.Globalization;
using System.Text.Json;

namespace PyrolinkVR.Platform;

/// <summary>
/// Enumerates PipeWire sinks and sources through <c>pw-dump</c>.
/// </summary>
/// <remarks>
/// <para>
/// <c>pw-dump</c> prints the whole PipeWire graph as JSON, which is the only stable,
/// machine-readable view the tools offer. Parsing it is preferable to scraping
/// <c>pactl</c> output, whose column layout is locale-dependent.
/// </para>
/// <para>
/// Every method degrades to an empty result rather than throwing: a machine without PipeWire
/// is a supported configuration (the session simply has no audio), and the caller's job is to
/// report that, not to handle an exception.
/// </para>
/// </remarks>
public static class PipeWireAudioDevices
{
    /// <summary>
    /// Lists the sinks whose monitor can be captured, i.e. the desktop playback devices.
    /// </summary>
    public static IReadOnlyList<AudioEndpointInfo> ListSinks()
    {
        var nodes = ReadNodes();
        if (nodes.Count == 0) return [];

        var defaultSink = GetDefaultSinkName();
        var results = new List<AudioEndpointInfo>();
        foreach (var node in nodes)
        {
            if (!node.IsSink) continue;
            results.Add(new AudioEndpointInfo(
                node.Name,
                node.Description,
                string.Equals(node.Name, defaultSink, StringComparison.Ordinal),
                IsVirtualMicSink: false));
        }
        return results;
    }

    /// <summary>
    /// Lists the sources that can be played into, i.e. the recording devices.
    /// </summary>
    /// <remarks>
    /// Used by the microphone path: the headset's microphone is rendered into whichever source
    /// the user picked, typically a virtual device that an application then records from.
    /// </remarks>
    public static IReadOnlyList<AudioEndpointInfo> ListSources()
    {
        var nodes = ReadNodes();
        if (nodes.Count == 0) return [];

        var defaultSource = GetDefaultSourceName();
        var results = new List<AudioEndpointInfo>();
        foreach (var node in nodes)
        {
            if (!node.IsSource) continue;
            results.Add(new AudioEndpointInfo(
                node.Name,
                node.Description,
                string.Equals(node.Name, defaultSource, StringComparison.Ordinal),
                IsVirtualMicSink: false));
        }
        return results;
    }

    /// <summary>
    /// The node name of the current default sink, or null when PipeWire is not running.
    /// </summary>
    /// <remarks>
    /// Read from <c>pactl info</c> rather than inferred from the graph: the default is a
    /// server-side setting, not a property of any node.
    /// </remarks>
    public static string? GetDefaultSinkName() => ReadPactlInfo("Default Sink");

    /// <summary>The node name of the current default source, or null.</summary>
    public static string? GetDefaultSourceName() => ReadPactlInfo("Default Source");

    /// <summary>
    /// Whether a node with this name exists.
    /// </summary>
    /// <remarks>
    /// Checked before starting capture so a stale saved device name produces a clear message
    /// instead of a capture thread that silently never emits.
    /// </remarks>
    public static bool SinkExists(string name)
    {
        foreach (var node in ReadNodes())
        {
            if (node.IsSink && string.Equals(node.Name, name, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Whether a node with this name exists and can be played into.</summary>
    public static bool SourceExists(string name)
    {
        foreach (var node in ReadNodes())
        {
            if (node.IsSource && string.Equals(node.Name, name, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static string? ReadPactlInfo(string key)
    {
        var pactl = ProcessRunner.FindExecutable("pactl");
        if (pactl is null) return null;

        var output = ProcessRunner.Run(pactl, ["info"]);
        if (output is null) return null;

        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith(key, StringComparison.Ordinal)) continue;

            var colon = trimmed.IndexOf(':');
            if (colon < 0) continue;

            var value = trimmed[(colon + 1)..].Trim();
            return value.Length == 0 ? null : value;
        }
        return null;
    }

    private static List<PipeWireNode> ReadNodes()
    {
        var pwDump = ProcessRunner.FindExecutable("pw-dump");
        if (pwDump is null) return [];

        // The graph can be large on a busy machine, so allow more than the default.
        var json = ProcessRunner.Run(pwDump, [], timeoutMs: 5000);
        if (string.IsNullOrWhiteSpace(json)) return [];

        return ParseNodes(json);
    }

    /// <summary>
    /// Parses a <c>pw-dump</c> document into the audio nodes it contains.
    /// </summary>
    /// <remarks>
    /// Separated from <see cref="ReadNodes"/> so the parser can be tested against a captured
    /// document. The real output is 70 KB of nested objects, which is not something to
    /// reconstruct by hand in a test.
    /// </remarks>
    internal static List<PipeWireNode> ParseNodes(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];

            var nodes = new List<PipeWireNode>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (TryReadNode(element, out var node)) nodes.Add(node);
            }
            return nodes;
        }
        catch (JsonException)
        {
            // A truncated dump (PipeWire restarting mid-read) is not worth reporting.
            return [];
        }
    }

    /// <summary>
    /// Reads one <c>pw-dump</c> entry, keeping only audio nodes that are sinks or sources.
    /// </summary>
    /// <remarks>
    /// The shape is <c>{ "type": "PipeWire:Interface:Node", "info": { "props": { ... } } }</c>.
    /// <c>media.class</c> is what distinguishes a playback sink from a capture source; the
    /// monitor of a sink is itself a source, which is why the class is checked rather than the
    /// node's direction.
    /// </remarks>
    private static bool TryReadNode(JsonElement element, out PipeWireNode node)
    {
        node = default;

        if (element.ValueKind != JsonValueKind.Object)
            return false;

        if (GetString(element, "type") != "PipeWire:Interface:Node")
            return false;

        if (!element.TryGetProperty("info", out var info) ||
            info.ValueKind != JsonValueKind.Object ||
            !info.TryGetProperty("props", out var props) ||
            props.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var mediaClass = GetString(props, "media.class");
        if (mediaClass is null) return false;

        var isSink = mediaClass == "Audio/Sink";
        var isSource = mediaClass == "Audio/Source" || mediaClass == "Audio/Source/Virtual";
        if (!isSink && !isSource) return false;

        var name = GetString(props, "node.name");
        if (string.IsNullOrEmpty(name)) return false;

        // node.description is the localised, human-readable name; node.nick is a shorter
        // fallback that some drivers set instead.
        var description = GetString(props, "node.description")
            ?? GetString(props, "node.nick")
            ?? name;

        node = new PipeWireNode(name, description, isSink, isSource);
        return true;
    }

    private static string? GetString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value))
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>One audio node from the PipeWire graph.</summary>
    internal readonly record struct PipeWireNode(string Name, string Description, bool IsSink, bool IsSource);
}