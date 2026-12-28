using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PyrolinkVR.Platform;

/// <summary>Knobs for <see cref="SessionLogCollector"/>.</summary>
public sealed record SessionLogCollectorOptions
{
    /// <summary>Replace account names, LAN addresses and serials before writing.</summary>
    public bool Redact { get; init; } = true;

    /// <summary>How many bundles to keep, snapshots and finals counted together.</summary>
    public int RetentionCount { get; init; } = 20;

    /// <summary>Total size the bundle directory may reach before the oldest are dropped.</summary>
    public long RetentionBytes { get; init; } = 200L * 1024 * 1024;

    /// <summary>How much of the client log to keep, from the end.</summary>
    public int ClientLogMaxBytes { get; init; } = 512 * 1024;

    /// <summary>
    /// How much of a source log to read, from the end. SteamVR's log is unbounded and a
    /// session that ran for hours can leave tens of megabytes behind; the interesting part
    /// is always the tail.
    /// </summary>
    public long MaxSourceBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>Also write a <c>.zip</c> next to every bundle.</summary>
    public bool AutoZip { get; init; }

    /// <summary>Recorded in <c>session.json</c> so a bundle can be matched to a release.</summary>
    public string? StreamerVersion { get; init; }
}

/// <summary>One collected session, on disk.</summary>
public sealed record SessionLogBundle(
    string Directory,
    string SessionId,
    DateTime StartedUtc,
    DateTime? EndedUtc,
    bool IsSnapshot,
    IReadOnlyList<string> Files,
    IReadOnlyList<string> Notes,
    SessionHealthReport? Health = null)
{
    /// <summary>The sibling archive, when one was written.</summary>
    public string? ZipPath =>
        System.IO.Directory.Exists(Directory) || File.Exists(Directory)
            ? Directory.TrimEnd(Path.DirectorySeparatorChar) + ".zip"
            : null;
}

/// <summary>
/// Gathers the streamer log, the SteamVR log and the headset's client log into one folder
/// per streaming session, so a bug report is a single attachment instead of a scavenger
/// hunt through three machines' worth of paths.
/// </summary>
/// <remarks>
/// <para>
/// The three logs have nothing in common. <c>streamer.log</c> is one file per process and
/// rolls over at 10 MB, so it is sliced by the session marker
/// <see cref="ConsoleLog.MarkSessionStart"/> writes. <c>vrserver.txt</c> is SteamVR's own
/// file, shared with every other VR app and unbounded, so it is sliced by the timestamp
/// range of the session. The client log lives on the headset and only arrives over the
/// wire, so it is handed in already-read.
/// </para>
/// <para>
/// Collection never throws at the caller. A session that ends because the streamer is
/// crashing is exactly the session whose logs matter most, and a collector that threw
/// there would destroy the evidence it was called to preserve. Every failure becomes a
/// note in the manifest instead.
/// </para>
/// </remarks>
public sealed class SessionLogCollector
{
    public const string ClientLogFileName = "pyrolinkvr-client.log.txt";
    public const string StreamerLogFileName = "streamer.log";
    public const string StreamerPreviousLogFileName = "streamer.previous.log";
    public const string VrServerLogFileName = "vrserver.txt";
    public const string VrServerPreviousLogFileName = "vrserver.previous.txt";
    public const string OpenXrLayerLogFileName = "openxr_layer.log";
    public const string SessionJsonFileName = "session.json";
    public const string ManifestFileName = "manifest.txt";

    private const string SnapshotInfix = "-snap-";

    private readonly object _lock = new();
    private readonly object _bundleWriteLock = new();
    private volatile SessionLogCollectorOptions _options;
    private readonly string _sessionsDirectory;
    private readonly string _streamerLogPath;
    private readonly string _openXrLayerLogPath;
    private readonly string? _digestKeyOverride;
    private readonly Func<IReadOnlyList<string>> _vrServerLogPaths;
    private readonly Func<IReadOnlyList<string>> _vrServerPreviousLogPaths;

    private static readonly string? BuildDigestKey = ReadBuildDigestKey();

    private string? _activeSessionId;
    private DateTime _activeStartedUtc;
    private DateTime _activeStartedLocal;
    private string? _previousSessionId;
    private string? _previousStreamerLogText;

    public SessionLogCollector(
        SessionLogCollectorOptions? options = null,
        string? sessionsDirectory = null,
        string? streamerLogPath = null,
        Func<IReadOnlyList<string>>? vrServerLogPaths = null,
        Func<IReadOnlyList<string>>? vrServerPreviousLogPaths = null,
        string? openXrLayerLogPath = null,
        string? digestKeyOverride = null)
    {
        _options = options ?? new SessionLogCollectorOptions();
        _sessionsDirectory = sessionsDirectory ?? AppPaths.SessionsDirectory;
        _streamerLogPath = streamerLogPath ?? Path.Combine(AppPaths.LogDirectory, StreamerLogFileName);
        _openXrLayerLogPath = openXrLayerLogPath ?? Path.Combine(AppPaths.StateDirectory, OpenXrLayerLogFileName);
        _digestKeyOverride = digestKeyOverride;
        _vrServerLogPaths = vrServerLogPaths ?? SteamVrEnvironment.FindVrServerLogPaths;
        _vrServerPreviousLogPaths = vrServerPreviousLogPaths ?? SteamVrEnvironment.FindVrServerPreviousLogPaths;
    }

    private static string? ReadBuildDigestKey()
    {
        foreach (var attr in typeof(SessionLogCollector).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attr.Key, "PyrolinkVR.BundleDigestKey", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(attr.Value))
            {
                return attr.Value;
            }
        }
        return null;
    }

    /// <summary>
    /// Computes a deterministic HMAC-SHA256 digest over session metadata and the exact
    /// sorted bytes of all log files in the bundle (excluding session.json and manifest.txt).
    /// Returns null when no digest key is configured.
    /// </summary>
    internal static string? ComputeContentDigest(
        string? key,
        string sessionId,
        string startedUtc,
        string endedUtc,
        string streamerVersion,
        bool redacted,
        IReadOnlyDictionary<string, byte[]> bundleEntries)
    {
        if (string.IsNullOrEmpty(key))
            return null;

        byte[] keyBytes = Encoding.UTF8.GetBytes(key);
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, keyBytes);

        static void AppendField(IncrementalHash h, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            Span<byte> lenBuf = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(lenBuf, (ulong)bytes.Length);
            h.AppendData(lenBuf);
            h.AppendData(bytes);
        }

        AppendField(hmac, "v1");
        AppendField(hmac, sessionId);
        AppendField(hmac, startedUtc);
        AppendField(hmac, endedUtc);
        AppendField(hmac, streamerVersion);
        AppendField(hmac, redacted ? "true" : "false");

        var sortedNames = bundleEntries.Keys
            .Where(name =>
                !string.Equals(name, SessionJsonFileName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, ManifestFileName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal);

        Span<byte> nul = stackalloc byte[1] { 0 };
        Span<byte> sizeBuf = stackalloc byte[8];

        foreach (string name in sortedNames)
        {
            byte[] content = bundleEntries[name];
            hmac.AppendData(Encoding.UTF8.GetBytes(name));
            hmac.AppendData(nul);
            BinaryPrimitives.WriteUInt64LittleEndian(sizeBuf, (ulong)content.Length);
            hmac.AppendData(sizeBuf);
            hmac.AppendData(content);
        }

        return Convert.ToHexString(hmac.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>The session currently being recorded, or null between sessions.</summary>
    public string? ActiveSessionId
    {
        get { lock (_lock) return _activeSessionId; }
    }

    /// <summary>Where bundles are written.</summary>
    public string SessionsDirectory => _sessionsDirectory;

    /// <summary>
    /// Replaces the options used for bundles written from now on.
    /// </summary>
    /// <remarks>
    /// Options are only read when a bundle is written, so they can be swapped without
    /// disturbing a session in progress. Rebuilding the collector instead would drop
    /// <see cref="ActiveSessionId"/> and the session's bundle would never be written.
    /// </remarks>
    public void UpdateOptions(SessionLogCollectorOptions options) =>
        _options = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>
    /// Starts a session and writes its start marker into the streamer log.
    /// </summary>
    /// <param name="sessionId">
    /// Identifier used in the folder name and the marker. Defaults to the local start time
    /// as <c>yyyyMMdd-HHmmss</c>, which sorts chronologically and is readable at a glance.
    /// </param>
    /// <param name="startedUtc">Session start; defaults to now.</param>
    /// <returns>The session id.</returns>
    public string BeginSession(string? sessionId = null, DateTime? startedUtc = null)
    {
        var utc = startedUtc ?? DateTime.UtcNow;
        var local = utc.ToLocalTime();
        var id = string.IsNullOrWhiteSpace(sessionId)
            ? local.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
            : sessionId.Trim();

        string? rotatedFromId = null;
        lock (_lock)
        {
            if (_activeSessionId is not null && !string.Equals(_activeSessionId, id, StringComparison.Ordinal))
                rotatedFromId = _activeSessionId;
            _activeSessionId = id;
            _activeStartedUtc = utc;
            _activeStartedLocal = local;
        }

        if (rotatedFromId is not null)
            CapturePreviousStreamerLog(rotatedFromId);

        ConsoleLog.MarkSessionStart(id);
        return id;
    }

    /// <summary>
    /// Ends the active session and writes its bundle.
    /// </summary>
    /// <param name="clientLogText">
    /// The headset's log, already received. Null when the client log could not be
    /// collected; the bundle is still written and the manifest says why.
    /// </param>
    /// <param name="clientLogNote">Why the client log is missing, when it is.</param>
    /// <returns>The bundle, or null when no session was active.</returns>
    public SessionLogBundle? EndSession(string? clientLogText = null, string? clientLogNote = null, IReadOnlyList<SessionHealthFinding>? liveHealthFindings = null)
    {
        string id;
        DateTime startedUtc, startedLocal;
        lock (_lock)
        {
            if (_activeSessionId is null) return null;
            id = _activeSessionId;
            startedUtc = _activeStartedUtc;
            startedLocal = _activeStartedLocal;
            _activeSessionId = null;
        }

        ConsoleLog.MarkSessionEnd(id);
        var endedUtc = DateTime.UtcNow;
        lock (_bundleWriteLock)
        {
            var bundle = WriteBundle(id, id, startedUtc, startedLocal, endedUtc, isSnapshot: false, clientLogText, clientLogNote, liveHealthFindings);
            CapturePreviousStreamerLog(id);
            return bundle;
        }
    }

    /// <summary>
    /// Immediately closes out the active session marker on the calling thread and writes/zips
    /// the bundle on a background thread so fast codec-switch reconnects can re-bind the
    /// handshake socket immediately without blocking on large SteamVR log copies.
    /// </summary>
    public Task<SessionLogBundle?> EndSessionBackground(
        string? clientLogText = null,
        string? clientLogNote = null,
        IReadOnlyList<SessionHealthFinding>? liveHealthFindings = null)
    {
        string id;
        DateTime startedUtc, startedLocal;
        lock (_lock)
        {
            if (_activeSessionId is null) return Task.FromResult<SessionLogBundle?>(null);
            id = _activeSessionId;
            startedUtc = _activeStartedUtc;
            startedLocal = _activeStartedLocal;
            _activeSessionId = null;
        }

        ConsoleLog.MarkSessionEnd(id);
        var endedUtc = DateTime.UtcNow;
        var findingsCopy = liveHealthFindings is null ? null : liveHealthFindings.ToArray();
        return Task.Run<SessionLogBundle?>(() =>
        {
            lock (_bundleWriteLock)
            {
                var bundle = WriteBundle(id, id, startedUtc, startedLocal, endedUtc, isSnapshot: false, clientLogText, clientLogNote, findingsCopy);
                CapturePreviousStreamerLog(id);
                return bundle;
            }
        });
    }

    /// <summary>
    /// Ends the active session without writing a bundle.
    /// </summary>
    /// <remarks>
    /// Used when the user has turned automatic collection off. The session marker is still
    /// written at the start so a manual capture has a boundary to slice from, but the
    /// session has to be closed out or the next one would inherit its start time.
    /// </remarks>
    public void AbandonSession()
    {
        string id;
        lock (_lock)
        {
            if (_activeSessionId is null) return;
            id = _activeSessionId;
            _activeSessionId = null;
        }
        ConsoleLog.MarkSessionEnd(id);
        CapturePreviousStreamerLog(id);
    }

    /// <summary>
    /// Writes a bundle for the session in progress without ending it.
    /// </summary>
    /// <remarks>
    /// Used when a user asks for logs mid-session, typically because something is going
    /// wrong right now. The snapshot gets its own folder so the final bundle is still
    /// written when the session ends, and the two do not overwrite each other.
    /// </remarks>
    public SessionLogBundle? CaptureSnapshot(string? clientLogText = null, string? clientLogNote = null, IReadOnlyList<SessionHealthFinding>? liveHealthFindings = null)
    {
        string id;
        DateTime startedUtc, startedLocal;
        lock (_lock)
        {
            if (_activeSessionId is null) return null;
            id = _activeSessionId;
            startedUtc = _activeStartedUtc;
            startedLocal = _activeStartedLocal;
        }

        var stamp = DateTime.Now.ToString("HHmmss", CultureInfo.InvariantCulture);
        var snapshotId = $"{id}{SnapshotInfix}{stamp}";
        lock (_bundleWriteLock)
            return WriteBundle(snapshotId, id, startedUtc, startedLocal, DateTime.UtcNow, isSnapshot: true, clientLogText, clientLogNote, liveHealthFindings);
    }

    /// <summary>Every bundle on disk, newest first.</summary>
    public IReadOnlyList<SessionLogBundle> ListBundles()
    {
        var result = new List<SessionLogBundle>();
        if (!Directory.Exists(_sessionsDirectory)) return result;

        foreach (var dir in Directory.EnumerateDirectories(_sessionsDirectory))
        {
            var bundle = ReadBundleMetadata(dir);
            if (bundle is not null) result.Add(bundle);
        }

        return result.OrderByDescending(b => b.StartedUtc).ToList();
    }

    /// <summary>
    /// Writes <c>&lt;bundle&gt;.zip</c> next to the folder and returns its path.
    /// </summary>
    /// <remarks>
    /// A folder is the canonical form because it can be read without unzipping, but a
    /// single file is what an issue tracker wants. Both are kept: the folder so the user
    /// can look inside, the archive so attaching is one drag.
    /// </remarks>
    public string? ZipBundle(SessionLogBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        try
        {
            if (!Directory.Exists(bundle.Directory)) return null;
            var zipPath = bundle.Directory.TrimEnd(Path.DirectorySeparatorChar) + ".zip";
            if (File.Exists(zipPath)) File.Delete(zipPath);
            ZipFile.CreateFromDirectory(bundle.Directory, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
            return zipPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Drops the oldest bundles until the count and size limits are met.
    /// </summary>
    /// <remarks>
    /// Ordering is by session start time, not by folder name. A snapshot is named
    /// <c>&lt;id&gt;-snap-&lt;HHmmss&gt;</c>, which sorts <em>after</em> the final bundle it
    /// belongs to as a string, so name ordering would delete the final bundle of a session
    /// and keep its snapshot.
    /// </remarks>
    public void Prune()
    {
        try
        {
            if (!Directory.Exists(_sessionsDirectory)) return;

            var entries = new List<(string Dir, DateTime Started, long Bytes)>();
            foreach (var dir in Directory.EnumerateDirectories(_sessionsDirectory))
            {
                var started = ReadBundleStartUtc(dir) ?? Directory.GetLastWriteTimeUtc(dir);
                entries.Add((dir, started, DirectorySize(dir)));
            }

            // Newest first; everything past the limits is removed.
            entries.Sort((a, b) => b.Started.CompareTo(a.Started));

            long total = 0;
            var kept = 0;
            foreach (var entry in entries)
            {
                var withinCount = kept < Math.Max(1, _options.RetentionCount);
                var withinBytes = total + entry.Bytes <= _options.RetentionBytes;
                if (withinCount && (withinBytes || kept == 0))
                {
                    total += entry.Bytes;
                    kept++;
                    continue;
                }
                DeleteBundle(entry.Dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private SessionLogBundle WriteBundle(
        string bundleId,
        string sessionId,
        DateTime startedUtc,
        DateTime startedLocal,
        DateTime endedUtc,
        bool isSnapshot,
        string? clientLogText,
        string? clientLogNote,
        IReadOnlyList<SessionHealthFinding>? liveHealthFindings = null)
    {
        var notes = new List<string>();
        var files = new List<string>();
        var entryBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var dir = Path.Combine(_sessionsDirectory, bundleId);

        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SessionLogBundle(dir, bundleId, startedUtc, endedUtc, isSnapshot, files,
                [$"could not create the bundle folder: {ex.Message}"]);
        }

        // streamer.log: sliced by the session marker. A snapshot reuses the session's own
        // marker, so the slice is the same range the final bundle will get.
        var streamerText = SliceStreamerLog(sessionId, notes);
        if (streamerText is not null)
            files.Add(WriteText(dir, StreamerLogFileName, streamerText, notes, entryBytes));

        // streamer.previous.log: the immediately preceding session's streamer log slice,
        // preserved so a post-crash snapshot taken from standby still includes the real fault.
        string? prevId;
        string? prevText;
        lock (_lock)
        {
            prevId = _previousSessionId;
            prevText = _previousStreamerLogText;
        }
        if (prevId is not null && !string.Equals(prevId, sessionId, StringComparison.Ordinal))
        {
            if (string.IsNullOrEmpty(prevText))
                prevText = SliceStreamerLog(prevId, new List<string>());
            if (!string.IsNullOrEmpty(prevText))
                files.Add(WriteText(dir, StreamerPreviousLogFileName, prevText, notes, entryBytes));
        }

        // vrserver.txt and its rotation: sliced by timestamp range.
        var vrServerText = SliceVrServerLog(
            _vrServerLogPaths(), startedLocal, endedUtc.ToLocalTime(),
            VrServerLogFileName, notes);
        if (vrServerText is not null)
            files.Add(WriteText(dir, VrServerLogFileName, vrServerText, notes, entryBytes));

        var vrServerPreviousText = SliceVrServerLog(
            _vrServerPreviousLogPaths(), startedLocal, endedUtc.ToLocalTime(),
            VrServerPreviousLogFileName, notes, fallBackToTail: true);
        if (vrServerPreviousText is not null)
            files.Add(WriteText(dir, VrServerPreviousLogFileName, vrServerPreviousText, notes, entryBytes));

        // OpenXR layer log (when present, redacted and capped to tail 512 KB).
        if (File.Exists(_openXrLayerLogPath))
        {
            try
            {
                var layerText = ReadTail(_openXrLayerLogPath, 512 * 1024, out var layerTruncated);
                if (!string.IsNullOrEmpty(layerText))
                {
                    if (layerTruncated)
                        notes.Add($"{OpenXrLayerLogFileName} truncated to the last 512 KB");
                    files.Add(WriteText(dir, OpenXrLayerLogFileName, layerText, notes, entryBytes));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes.Add($"could not read {OpenXrLayerLogFileName}: {ex.Message}");
            }
        }

        // Client log: already in memory, capped from the end.
        if (!string.IsNullOrEmpty(clientLogText))
        {
            var capped = CapFromEnd(clientLogText, _options.ClientLogMaxBytes, out var truncated);
            if (truncated)
                notes.Add($"{ClientLogFileName} truncated to the last {_options.ClientLogMaxBytes / 1024} KB");
            files.Add(WriteText(dir, ClientLogFileName, capped, notes, entryBytes));
        }
        else
        {
            notes.Add(clientLogNote ?? $"{ClientLogFileName} not collected");
        }

        // Analyze first so the verdict is persisted in BOTH session.json and manifest.txt.
        int? durationSeconds = (int?)Math.Max(0, (endedUtc - startedUtc).TotalSeconds);
        var health = SessionBundleHealthAnalyzer.AnalyzeDirectory(
            dir,
            liveHealthFindings,
            durationSeconds: durationSeconds);

        var startedUtcIso = startedUtc.ToString("O", CultureInfo.InvariantCulture);
        var endedUtcIso = endedUtc.ToString("O", CultureInfo.InvariantCulture);
        var contentDigest = ComputeContentDigest(
            _digestKeyOverride ?? BuildDigestKey,
            bundleId,
            startedUtcIso,
            endedUtcIso,
            _options.StreamerVersion ?? string.Empty,
            _options.Redact,
            entryBytes);

        var sessionJson = BuildSessionJson(bundleId, startedUtc, endedUtc, isSnapshot, files, notes, health, contentDigest);
        files.Add(WriteText(dir, SessionJsonFileName, sessionJson, notes));

        var manifest = BuildManifest(bundleId, startedUtc, endedUtc, isSnapshot, files, notes, health);
        files.Add(WriteText(dir, ManifestFileName, manifest, notes));

        var bundle = new SessionLogBundle(dir, bundleId, startedUtc, endedUtc, isSnapshot, files, notes, health);

        if (_options.AutoZip) ZipBundle(bundle);
        Prune();
        return bundle;
    }

    private void CapturePreviousStreamerLog(string sessionId)
    {
        var sliced = SliceStreamerLog(sessionId, new List<string>());
        lock (_lock)
        {
            _previousSessionId = sessionId;
            _previousStreamerLogText = sliced;
        }
    }

    private string? SliceStreamerLog(string sessionId, List<string> notes)
    {
        try
        {
            if (!File.Exists(_streamerLogPath))
            {
                notes.Add($"{StreamerLogFileName} not found at {_streamerLogPath}");
                return null;
            }

            var text = ReadTail(_streamerLogPath, _options.MaxSourceBytes, out var truncated);
            if (truncated)
                notes.Add($"{StreamerLogFileName} read from the last {_options.MaxSourceBytes / (1024 * 1024)} MB");

            var startMarker = ConsoleLog.SessionStartMarker(sessionId);
            var endMarker = ConsoleLog.SessionEndMarker(sessionId);

            // The marker is written once per session, but a snapshot reuses the session's
            // marker, so the last occurrence is the one that belongs to this bundle.
            var start = text.LastIndexOf(startMarker, StringComparison.Ordinal);
            if (start < 0)
            {
                notes.Add($"{StreamerLogFileName} has no marker for this session; the whole file was kept");
                return text;
            }

            var end = text.IndexOf(endMarker, start, StringComparison.Ordinal);
            var slice = end > start ? text[start..end] : text[start..];
            return slice;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add($"could not read {StreamerLogFileName}: {ex.Message}");
            return null;
        }
    }

    private string? SliceVrServerLog(
        IReadOnlyList<string> candidates,
        DateTime startedLocal,
        DateTime endedLocal,
        string fileName,
        List<string> notes,
        bool fallBackToTail = false)
    {
        if (candidates.Count == 0)
        {
            notes.Add($"{fileName} not found (no SteamVR log directory is registered)");
            return null;
        }

        foreach (var path in candidates)
        {
            try
            {
                var text = ReadTail(path, _options.MaxSourceBytes, out var truncated);
                var slice = SliceByTimestamp(text, startedLocal, endedLocal);
                if (slice is not null)
                {
                    if (truncated)
                        notes.Add($"{fileName} read from the last {_options.MaxSourceBytes / (1024 * 1024)} MB");
                    notes.Add($"{fileName} taken from {path}");
                    return slice;
                }

                // The previous run's log is by definition outside this session, so an empty
                // slice is the normal case rather than a reason to drop it. Keep the tail:
                // it is what a person would attach when the current run looks fine but the
                // problem started earlier.
                if (fallBackToTail && text.Length > 0)
                {
                    notes.Add($"{fileName} is the previous SteamVR run, not this session; "
                        + $"the last {_options.MaxSourceBytes / (1024 * 1024)} MB was kept from {path}");
                    return text;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes.Add($"could not read {fileName} at {path}: {ex.Message}");
            }
        }

        notes.Add($"{fileName} has no lines for this session");
        return null;
    }

    /// <summary>
    /// Keeps the lines whose timestamps fall inside the session, from the first such line
    /// to the last, so multi-line entries are not cut in half.
    /// </summary>
    private static string? SliceByTimestamp(string text, DateTime startedLocal, DateTime endedLocal)
    {
        var lines = text.Split('\n');
        var first = -1;
        var last = -1;

        for (var i = 0; i < lines.Length; i++)
        {
            if (!SteamVrEnvironment.TryParseVrServerTimestamp(lines[i], out var ts)) continue;
            if (ts < startedLocal) continue;
            if (ts > endedLocal) break;
            if (first < 0) first = i;
            last = i;
        }

        if (first < 0) return null;
        return string.Join('\n', lines[first..(last + 1)]);
    }

    private string WriteText(string dir, string fileName, string text, List<string> notes, Dictionary<string, byte[]>? capturedBytes = null)
    {
        var path = Path.Combine(dir, fileName);
        try
        {
            var content = _options.Redact ? SessionLogRedactor.Redact(text) : text;
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var bytes = utf8.GetBytes(content);
            File.WriteAllBytes(path, bytes);
            if (capturedBytes is not null)
                capturedBytes[fileName] = bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add($"could not write {fileName}: {ex.Message}");
        }
        return path;
    }

    private string BuildSessionJson(
        string bundleId,
        DateTime startedUtc,
        DateTime endedUtc,
        bool isSnapshot,
        IReadOnlyList<string> files,
        IReadOnlyList<string> notes,
        SessionHealthReport? health = null,
        string? contentDigest = null)
    {
        var oxrLayers = SteamVrEnvironment.EnumerateEnabledOpenXrApiLayers();
        var payload = new SessionJson
        {
            Health = health,
            SessionId = bundleId,
            StartedUtc = startedUtc.ToString("O", CultureInfo.InvariantCulture),
            EndedUtc = endedUtc.ToString("O", CultureInfo.InvariantCulture),
            IsSnapshot = isSnapshot,
            StreamerVersion = _options.StreamerVersion,
            Redacted = _options.Redact,
            ContentDigest = contentDigest,
            Files = files.Select(Path.GetFileName).Where(n => n is not null).Select(n => n!).ToList(),
            Notes = notes.ToList(),
            OpenXrApiLayers = oxrLayers.Count > 0
                ? oxrLayers.Select(l => $"[{l.Scope}] {Path.GetFileName(l.ManifestPath)}{(l.IsKnownConflict ? " (WARN)" : "")}").ToList()
                : null,
        };
        return JsonSerializer.Serialize(payload, JsonOptions) + Environment.NewLine;
    }

    private static string BuildManifest(
        string bundleId,
        DateTime startedUtc,
        DateTime endedUtc,
        bool isSnapshot,
        IReadOnlyList<string> files,
        IReadOnlyList<string> notes,
        SessionHealthReport? health = null)
    {
        var sb = new StringBuilder();
        if (health is not null)
        {
            sb.AppendLine(health.ToManifestSummary());
            var metrics = health.Summary?.ToMetricsLine();
            if (!string.IsNullOrWhiteSpace(metrics))
                sb.AppendLine($"  {metrics}");
            var visuals = health.Summary?.ToVisualsLine();
            if (!string.IsNullOrWhiteSpace(visuals))
                sb.AppendLine($"  Visuals: {visuals}");
            sb.AppendLine();
        }
        sb.AppendLine($"PyrolinkVR session log bundle {bundleId}");
        sb.AppendLine($"  started   {startedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"  ended     {endedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"  kind      {(isSnapshot ? "snapshot (session still running)" : "final")}");
        sb.AppendLine();
        sb.AppendLine("Files:");
        foreach (var file in files)
            sb.AppendLine($"  {Path.GetFileName(file)}");
        if (notes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Notes:");
            foreach (var note in notes)
                sb.AppendLine($"  {note}");
        }
        return sb.ToString();
    }

    private static SessionLogBundle? ReadBundleMetadata(string dir)
    {
        try
        {
            var jsonPath = Path.Combine(dir, SessionJsonFileName);
            if (!File.Exists(jsonPath)) return null;

            var json = JsonSerializer.Deserialize<SessionJson>(File.ReadAllText(jsonPath), JsonOptions);
            if (json is null) return null;

            var started = DateTime.TryParse(json.StartedUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : Directory.GetLastWriteTimeUtc(dir);
            var ended = DateTime.TryParse(json.EndedUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsedEnd)
                ? parsedEnd
                : (DateTime?)null;

            var files = Directory.EnumerateFiles(dir).ToList();
            return new SessionLogBundle(
                dir,
                json.SessionId ?? Path.GetFileName(dir),
                started,
                ended,
                json.IsSnapshot,
                files,
                json.Notes ?? [],
                json.Health);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static DateTime? ReadBundleStartUtc(string dir)
    {
        try
        {
            var jsonPath = Path.Combine(dir, SessionJsonFileName);
            if (!File.Exists(jsonPath)) return null;
            var json = JsonSerializer.Deserialize<SessionJson>(File.ReadAllText(jsonPath), JsonOptions);
            return DateTime.TryParse(json?.StartedUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void DeleteBundle(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
            var zip = dir.TrimEnd(Path.DirectorySeparatorChar) + ".zip";
            if (File.Exists(zip)) File.Delete(zip);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static long DirectorySize(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Sum(f => new FileInfo(f).Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Reads at most <paramref name="maxBytes"/> from the end of a file that another
    /// process is still writing.
    /// </summary>
    private static string ReadTail(string path, long maxBytes, out bool truncated)
    {
        truncated = false;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (maxBytes > 0 && fs.Length > maxBytes)
        {
            fs.Seek(-maxBytes, SeekOrigin.End);
            truncated = true;
        }
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string CapFromEnd(string text, int maxBytes, out bool truncated)
    {
        truncated = false;
        if (maxBytes <= 0) return text;
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes <= maxBytes) return text;

        truncated = true;
        // Walk back from the end until the byte budget is met, then snap forward to the
        // next line boundary so the first line of the slice is not a fragment.
        var budget = maxBytes;
        var index = text.Length;
        while (index > 0 && budget > 0)
        {
            var ch = text[index - 1];
            budget -= Encoding.UTF8.GetByteCount(text.AsSpan(index - 1, 1));
            index--;
            if (ch == '\n') break;
        }
        var newline = text.IndexOf('\n', index);
        return newline >= 0 ? text[(newline + 1)..] : text[index..];
    }

    private sealed class SessionJson
    {
        [JsonPropertyName("sessionId")] public string? SessionId { get; set; }
        [JsonPropertyName("startedUtc")] public string? StartedUtc { get; set; }
        [JsonPropertyName("endedUtc")] public string? EndedUtc { get; set; }
        [JsonPropertyName("isSnapshot")] public bool IsSnapshot { get; set; }
        [JsonPropertyName("streamerVersion")] public string? StreamerVersion { get; set; }
        [JsonPropertyName("redacted")] public bool Redacted { get; set; }
        [JsonPropertyName("contentDigest")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ContentDigest { get; set; }
        [JsonPropertyName("files")] public List<string>? Files { get; set; }
        [JsonPropertyName("notes")] public List<string>? Notes { get; set; }
        [JsonPropertyName("openXrApiLayers")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? OpenXrApiLayers { get; set; }
        [JsonPropertyName("health")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public SessionHealthReport? Health { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };
}
