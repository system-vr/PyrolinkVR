using PyrolinkVR.Platform;
using Xunit;

namespace PyrolinkVR.Platform.Tests;

/// <summary>
/// The collector writes its session markers through <see cref="Console.Out"/>, so these run
/// in the serialised console collection alongside <see cref="ConsoleLogTests"/>.
/// </summary>
[Collection("Console")]
public sealed class SessionLogCollectorTests : IDisposable
{
    private readonly string _root;
    private readonly string _logDir;
    private readonly string _sessionsDir;
    private readonly string _streamerLog;
    private readonly TextWriter _originalOut;
    private readonly StringWriter _console;

    public SessionLogCollectorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pyrolinkvr-sessionlog-" + Guid.NewGuid().ToString("N"));
        _logDir = Path.Combine(_root, "logs");
        _sessionsDir = Path.Combine(_logDir, "sessions");
        _streamerLog = Path.Combine(_logDir, "streamer.log");
        Directory.CreateDirectory(_logDir);

        // The collector writes its markers through Console.Out. Capture that instead of
        // letting it reach the real profile's log, and keep the file under test separate so
        // each case controls exactly which markers it contains.
        _originalOut = Console.Out;
        _console = new StringWriter();
        Console.SetOut(_console);
    }

    public void Dispose()
    {
        Console.SetOut(_originalOut);
        _console.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private SessionLogCollector NewCollector(
        SessionLogCollectorOptions? options = null,
        Func<IReadOnlyList<string>>? vrServerLogPaths = null,
        Func<IReadOnlyList<string>>? vrServerPreviousLogPaths = null) =>
        new(options ?? new SessionLogCollectorOptions { Redact = false }, _sessionsDir, _streamerLog,
            vrServerLogPaths ?? (() => []), vrServerPreviousLogPaths ?? (() => []));

    private void WriteStreamerLog(params string[] lines) =>
        File.WriteAllText(_streamerLog, string.Join(Environment.NewLine, lines) + Environment.NewLine);

    private string WriteVrServerLog(string fileName, params string[] lines)
    {
        var path = Path.Combine(_root, fileName);
        File.WriteAllText(path, string.Join(Environment.NewLine, lines) + Environment.NewLine);
        return path;
    }

    [Fact]
    public void BeginSession_WritesStartMarkerIntoTheStreamerLog()
    {
        var collector = NewCollector();

        var id = collector.BeginSession("20260101-120000");

        Assert.Equal("20260101-120000", id);
        Assert.Equal(id, collector.ActiveSessionId);
        Assert.Contains(ConsoleLog.SessionStartMarker("20260101-120000"), _console.ToString());
    }

    [Fact]
    public void EndSession_WritesTheEndMarker()
    {
        var collector = NewCollector();
        collector.BeginSession("s1");

        collector.EndSession();

        Assert.Contains(ConsoleLog.SessionEndMarker("s1"), _console.ToString());
    }

    [Fact]
    public void BeginSession_DefaultsToATimestampId()
    {
        var collector = NewCollector();
        var id = collector.BeginSession();
        Assert.Matches(@"^\d{8}-\d{6}$", id);
    }

    [Fact]
    public void EndSession_SlicesTheStreamerLogToTheSession()
    {
        WriteStreamerLog(
            "before the session",
            ConsoleLog.SessionStartMarker("s1"),
            "inside the session",
            ConsoleLog.SessionEndMarker("s1"),
            "after the session");

        var collector = NewCollector();
        collector.BeginSession("s1");
        var bundle = collector.EndSession();

        Assert.NotNull(bundle);
        var text = File.ReadAllText(Path.Combine(bundle!.Directory, SessionLogCollector.StreamerLogFileName));
        Assert.Contains("inside the session", text);
        Assert.DoesNotContain("before the session", text);
        Assert.DoesNotContain("after the session", text);
    }

    [Fact]
    public void EndSession_UsesTheLastMarkerWhenTheSessionIdRepeats()
    {
        WriteStreamerLog(
            ConsoleLog.SessionStartMarker("s1"),
            "first run",
            ConsoleLog.SessionEndMarker("s1"),
            ConsoleLog.SessionStartMarker("s1"),
            "second run",
            ConsoleLog.SessionEndMarker("s1"));

        var collector = NewCollector();
        collector.BeginSession("s1");
        var bundle = collector.EndSession();

        var text = File.ReadAllText(Path.Combine(bundle!.Directory, SessionLogCollector.StreamerLogFileName));
        Assert.Contains("second run", text);
        Assert.DoesNotContain("first run", text);
    }

    [Fact]
    public void EndSession_KeepsTheWholeLogWhenTheMarkerIsMissing()
    {
        WriteStreamerLog("no marker here");

        var collector = NewCollector();
        collector.BeginSession("s1");
        var bundle = collector.EndSession();

        var text = File.ReadAllText(Path.Combine(bundle!.Directory, SessionLogCollector.StreamerLogFileName));
        Assert.Contains("no marker here", text);
        Assert.Contains(bundle.Notes, n => n.Contains("no marker", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EndSession_ReturnsNullWhenNoSessionIsActive()
    {
        var collector = NewCollector();
        Assert.Null(collector.EndSession());
    }

    [Fact]
    public void AbandonSession_ClosesTheSessionWithoutWritingABundle()
    {
        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "line");
        var collector = NewCollector();
        collector.BeginSession("s1");
        Assert.Equal("s1", collector.ActiveSessionId);

        collector.AbandonSession();

        Assert.Null(collector.ActiveSessionId);
        Assert.Empty(collector.ListBundles());
        // The end marker is still written, so the next session's slice starts cleanly.
        Assert.Contains(ConsoleLog.SessionEndMarker("s1"), _console.ToString());
    }

    [Fact]
    public void AbandonSession_IsANoOpWhenNoSessionIsActive()
    {
        var collector = NewCollector();
        collector.AbandonSession();
        Assert.Null(collector.ActiveSessionId);
    }

    [Fact]
    public void CaptureSnapshot_WorksAfterTheSessionWasAbandoned()
    {
        // Auto-collection off: the marker is written, the session is abandoned at the end,
        // and a manual capture in between must still produce a bundle.
        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "line");
        var collector = NewCollector();
        collector.BeginSession("s1");

        var snapshot = collector.CaptureSnapshot("client\n");
        Assert.NotNull(snapshot);
        Assert.True(snapshot!.IsSnapshot);

        collector.AbandonSession();
        Assert.Single(collector.ListBundles());
    }

    [Fact]
    public void EndSession_WritesTheClientLogAndCapsItFromTheEnd()
    {
        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "line");
        var collector = NewCollector(new SessionLogCollectorOptions { Redact = false, ClientLogMaxBytes = 64 });
        collector.BeginSession("s1");

        var clientLog = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"client line {i}"));
        var bundle = collector.EndSession(clientLog);

        var text = File.ReadAllText(Path.Combine(bundle!.Directory, SessionLogCollector.ClientLogFileName));
        Assert.Contains("client line 199", text);
        Assert.DoesNotContain("client line 0\n", text);
        Assert.Contains(bundle.Notes, n => n.Contains("truncated", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void EndSession_NotesWhenTheClientLogIsMissing()
    {
        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "line");
        var collector = NewCollector();
        collector.BeginSession("s1");

        var bundle = collector.EndSession(clientLogText: null, clientLogNote: "headset did not answer");

        Assert.Contains(bundle!.Notes, n => n.Contains("headset did not answer"));
        Assert.False(File.Exists(Path.Combine(bundle.Directory, SessionLogCollector.ClientLogFileName)));
    }

    [Fact]
    public void EndSession_WritesSessionJsonAndManifest()
    {
        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "line");
        var collector = NewCollector();
        collector.BeginSession("s1");
        var bundle = collector.EndSession("client");

        Assert.True(File.Exists(Path.Combine(bundle!.Directory, SessionLogCollector.SessionJsonFileName)));
        Assert.True(File.Exists(Path.Combine(bundle.Directory, SessionLogCollector.ManifestFileName)));

        var manifest = File.ReadAllText(Path.Combine(bundle.Directory, SessionLogCollector.ManifestFileName));
        Assert.Contains("s1", manifest);
        Assert.Contains(SessionLogCollector.ClientLogFileName, manifest);
    }

    [Fact]
    public void CaptureSnapshot_WritesASeparateFolderAndLeavesTheSessionActive()
    {
        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "line");
        var collector = NewCollector();
        collector.BeginSession("s1");

        var snapshot = collector.CaptureSnapshot("client");

        Assert.NotNull(snapshot);
        Assert.True(snapshot!.IsSnapshot);
        Assert.StartsWith("s1-snap-", snapshot.SessionId);
        Assert.Equal("s1", collector.ActiveSessionId);

        var final = collector.EndSession("client");
        Assert.NotNull(final);
        Assert.False(final!.IsSnapshot);
        Assert.NotEqual(snapshot.Directory, final.Directory);
    }

    [Fact]
    public void CaptureSnapshot_ReturnsNullWhenNoSessionIsActive()
    {
        var collector = NewCollector();
        Assert.Null(collector.CaptureSnapshot());
    }

    [Fact]
    public void Prune_OrdersByTimestampNotName()
    {
        // A snapshot sorts after its final bundle as a string, so name ordering would keep
        // the snapshot and delete the final bundle of the same session.
        var collector = NewCollector(new SessionLogCollectorOptions { RetentionCount = 1, Redact = false });
        Directory.CreateDirectory(_sessionsDir);

        var older = Path.Combine(_sessionsDir, "20260101-100000");
        var newer = Path.Combine(_sessionsDir, "20260101-100000-snap-120000");
        WriteBundleJson(older, "20260101-100000", new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc), isSnapshot: false);
        WriteBundleJson(newer, "20260101-100000-snap-120000", new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc), isSnapshot: true);

        collector.Prune();

        Assert.False(Directory.Exists(older));
        Assert.True(Directory.Exists(newer));
    }

    [Fact]
    public void Prune_CountsSnapshotsAndFinalsInOnePool()
    {
        var collector = NewCollector(new SessionLogCollectorOptions { RetentionCount = 2, Redact = false });
        Directory.CreateDirectory(_sessionsDir);

        var a = Path.Combine(_sessionsDir, "a");
        var b = Path.Combine(_sessionsDir, "b");
        var c = Path.Combine(_sessionsDir, "c");
        WriteBundleJson(a, "a", new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc), isSnapshot: false);
        WriteBundleJson(b, "b", new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc), isSnapshot: true);
        WriteBundleJson(c, "c", new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc), isSnapshot: false);

        collector.Prune();

        Assert.False(Directory.Exists(a));
        Assert.True(Directory.Exists(b));
        Assert.True(Directory.Exists(c));
    }

    [Fact]
    public void Prune_EnforcesTheByteBudget()
    {
        var collector = NewCollector(new SessionLogCollectorOptions
        {
            RetentionCount = 100,
            RetentionBytes = 1024,
            Redact = false,
        });
        Directory.CreateDirectory(_sessionsDir);

        var old = Path.Combine(_sessionsDir, "old");
        var recent = Path.Combine(_sessionsDir, "recent");
        WriteBundleJson(old, "old", new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc), isSnapshot: false);
        WriteBundleJson(recent, "recent", new DateTime(2026, 1, 1, 11, 0, 0, DateTimeKind.Utc), isSnapshot: false);
        File.WriteAllBytes(Path.Combine(old, "big.bin"), new byte[4096]);

        collector.Prune();

        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(recent));
    }

    [Fact]
    public void Prune_KeepsTheNewestBundleEvenWhenItExceedsTheByteBudget()
    {
        var collector = NewCollector(new SessionLogCollectorOptions
        {
            RetentionCount = 100,
            RetentionBytes = 1,
            Redact = false,
        });
        Directory.CreateDirectory(_sessionsDir);

        var only = Path.Combine(_sessionsDir, "only");
        WriteBundleJson(only, "only", new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc), isSnapshot: false);
        File.WriteAllBytes(Path.Combine(only, "big.bin"), new byte[4096]);

        collector.Prune();

        Assert.True(Directory.Exists(only));
    }

    [Fact]
    public void ZipBundle_WritesASiblingArchive()
    {
        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "line");
        var collector = NewCollector();
        collector.BeginSession("s1");
        var bundle = collector.EndSession("client");

        var zip = collector.ZipBundle(bundle!);

        Assert.NotNull(zip);
        Assert.True(File.Exists(zip));
        Assert.EndsWith(".zip", zip);
    }

    [Fact]
    public void AutoZip_WritesTheArchiveDuringCollection()
    {
        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "line");
        var collector = NewCollector(new SessionLogCollectorOptions { Redact = false, AutoZip = true });
        collector.BeginSession("s1");
        var bundle = collector.EndSession("client");

        Assert.True(File.Exists(bundle!.Directory + ".zip"));
    }

    [Fact]
    public void ListBundles_ReturnsNewestFirst()
    {
        var collector = NewCollector();
        Directory.CreateDirectory(_sessionsDir);
        WriteBundleJson(Path.Combine(_sessionsDir, "a"), "a", new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc), false);
        WriteBundleJson(Path.Combine(_sessionsDir, "b"), "b", new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc), false);

        var bundles = collector.ListBundles();

        Assert.Equal(2, bundles.Count);
        Assert.Equal("b", bundles[0].SessionId);
        Assert.Equal("a", bundles[1].SessionId);
    }

    [Fact]
    public void Redaction_IsAppliedWhenEnabled()
    {
        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "connect from 192.168.1.42");
        var collector = NewCollector(new SessionLogCollectorOptions { Redact = true });
        collector.BeginSession("s1");
        var bundle = collector.EndSession();

        var text = File.ReadAllText(Path.Combine(bundle!.Directory, SessionLogCollector.StreamerLogFileName));
        Assert.DoesNotContain("192.168.1.42", text);
        Assert.Contains("192.168.x.x", text);
    }

    [Fact]
    public void Redaction_IsSkippedWhenDisabled()
    {
        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "connect from 192.168.1.42");
        var collector = NewCollector(new SessionLogCollectorOptions { Redact = false });
        collector.BeginSession("s1");
        var bundle = collector.EndSession();

        var text = File.ReadAllText(Path.Combine(bundle!.Directory, SessionLogCollector.StreamerLogFileName));
        Assert.Contains("192.168.1.42", text);
    }

    private static void WriteBundleJson(string dir, string sessionId, DateTime startedUtc, bool isSnapshot)
    {
        Directory.CreateDirectory(dir);
        var json = $$"""
            {
              "sessionId": "{{sessionId}}",
              "startedUtc": "{{startedUtc:O}}",
              "endedUtc": "{{startedUtc.AddMinutes(5):O}}",
              "isSnapshot": {{(isSnapshot ? "true" : "false")}},
              "redacted": false,
              "files": [],
              "notes": []
            }
            """;
        File.WriteAllText(Path.Combine(dir, SessionLogCollector.SessionJsonFileName), json);
    }

    [Fact]
    public void EndSession_IncludesVrServerLogsSlicedToTheSession()
    {
        // SteamVR writes the year before the time. When the parser only accepted the year
        // after the time, every line failed to parse and both files were silently dropped.
        // The window is relative to now because EndSession stamps the end with UtcNow.
        var now = DateTime.Now;
        static string Line(DateTime t, string message) =>
            t.ToString("ddd MMM dd yyyy HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)
            + " [Info] - " + message;

        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "line");
        var vrserver = WriteVrServerLog("vrserver.txt",
            Line(now.AddMinutes(-2), "before the session"),
            Line(now.AddSeconds(-30), "inside the session"),
            Line(now.AddSeconds(-10), "also inside"),
            Line(now.AddMinutes(5), "after the session"));
        var previous = WriteVrServerLog("vrserver.previous.txt",
            Line(now.AddMinutes(-2), "previous run"));

        var collector = NewCollector(
            vrServerLogPaths: () => [vrserver],
            vrServerPreviousLogPaths: () => [previous]);
        collector.BeginSession("s1", now.AddMinutes(-1).ToUniversalTime());
        var bundle = collector.EndSession();

        Assert.NotNull(bundle);
        var dir = bundle!.Directory;
        Assert.True(File.Exists(Path.Combine(dir, SessionLogCollector.VrServerLogFileName)),
            "notes: " + string.Join(" | ", bundle.Notes));
        var vrText = File.ReadAllText(Path.Combine(dir, SessionLogCollector.VrServerLogFileName));
        Assert.Contains("inside the session", vrText);
        Assert.Contains("also inside", vrText);
        Assert.DoesNotContain("before the session", vrText);
        Assert.DoesNotContain("after the session", vrText);

        // The previous run's log is outside the session window by definition, so the tail
        // is kept rather than dropping the file.
        var prevPath = Path.Combine(dir, SessionLogCollector.VrServerPreviousLogFileName);
        Assert.True(File.Exists(prevPath), "notes: " + string.Join(" | ", bundle.Notes));
        Assert.Contains("previous run", File.ReadAllText(prevPath));
        Assert.Contains(bundle.Notes, n => n.Contains("previous SteamVR run"));
    }

    [Fact]
    public void EndSession_NotesWhenNoVrServerLogDirectoryIsRegistered()
    {
        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "line");
        var collector = NewCollector();
        collector.BeginSession("s1");

        var bundle = collector.EndSession();

        Assert.NotNull(bundle);
        Assert.Contains(bundle!.Notes, n => n.Contains("vrserver.txt not found"));
    }

    [Fact]
    public void Snapshot_Includes_Previous_Streamer_Log_After_Session_Rotation()
    {
        WriteStreamerLog(
            ConsoleLog.SessionStartMarker("s1"),
            "session faulted: test",
            ConsoleLog.SessionEndMarker("s1"),
            ConsoleLog.SessionStartMarker("s2"),
            "standby waiting for headset");

        var collector = NewCollector();
        collector.BeginSession("s1");
        collector.EndSession();

        collector.BeginSession("s2");
        var snapshot = collector.CaptureSnapshot();

        Assert.NotNull(snapshot);
        var prevPath = Path.Combine(snapshot!.Directory, SessionLogCollector.StreamerPreviousLogFileName);
        Assert.True(File.Exists(prevPath));
        var prevText = File.ReadAllText(prevPath);
        Assert.Contains("session faulted: test", prevText);
        Assert.DoesNotContain("standby waiting for headset", prevText);
        Assert.Contains(snapshot.Files, f => Path.GetFileName(f) == SessionLogCollector.StreamerPreviousLogFileName);
    }

    [Fact]
    public void Snapshot_Includes_Previous_Streamer_Log_After_Abandoned_Session()
    {
        WriteStreamerLog(
            ConsoleLog.SessionStartMarker("s1"),
            "abandoned fault trace",
            ConsoleLog.SessionEndMarker("s1"),
            ConsoleLog.SessionStartMarker("s2"),
            "new standby session");

        var collector = NewCollector();
        collector.BeginSession("s1");
        collector.AbandonSession();

        collector.BeginSession("s2");
        var snapshot = collector.CaptureSnapshot();

        Assert.NotNull(snapshot);
        var prevPath = Path.Combine(snapshot!.Directory, SessionLogCollector.StreamerPreviousLogFileName);
        Assert.True(File.Exists(prevPath));
        Assert.Contains("abandoned fault trace", File.ReadAllText(prevPath));
    }

    [Fact]
    public void EndSession_PersistsHealthReportAndLiveFindingsInSessionJsonAndManifest()
    {
        WriteStreamerLog(
            ConsoleLog.SessionStartMarker("s1"),
            "  headset     Play For Dream MR",
            "  video       at 80 Hz, cap 550 Mbps");
        var collector = NewCollector(new SessionLogCollectorOptions { Redact = false });
        collector.BeginSession("s1");

        var liveFindings = new[]
        {
            new SessionHealthFinding(
                "NET_ABR_CONGESTION",
                HealthSeverity.Warning,
                HealthCategory.Network,
                "Wi-Fi congestion",
                "ABR dropped to 280 Mbps",
                "Lower bitrate or check 6 GHz channel")
        };

        var bundle = collector.EndSession(
            clientLogText: "gpu: decode 1.10  draw 4.20 ms | new frames 1200, repeats 2, dropped 0\ncadence: rtt mean 18.5 max 24.0 ms\n",
            liveHealthFindings: liveFindings);

        Assert.NotNull(bundle);
        Assert.NotNull(bundle!.Health);
        Assert.Equal(HealthSeverity.Warning, bundle.Health!.Overall);
        Assert.Contains(bundle.Health.Findings, f => f.Code == "NET_ABR_CONGESTION");
        Assert.Equal("Play For Dream MR", bundle.Health.Summary?.HeadsetName);

        var sessionJson = File.ReadAllText(Path.Combine(bundle.Directory, SessionLogCollector.SessionJsonFileName));
        Assert.Contains("\"health\"", sessionJson);
        Assert.Contains("NET_ABR_CONGESTION", sessionJson);

        var manifest = File.ReadAllText(Path.Combine(bundle.Directory, SessionLogCollector.ManifestFileName));
        Assert.Contains("Health:", manifest);

        var listed = collector.ListBundles();
        var reloaded = Assert.Single(listed);
        Assert.NotNull(reloaded.Health);
        Assert.Equal(HealthSeverity.Warning, reloaded.Health!.Overall);
        Assert.Contains(reloaded.Health.Findings, f => f.Code == "NET_ABR_CONGESTION");
    }

    [Fact]
    public void CaptureSnapshot_ForwardsLiveHealthFindingsToPersistedHealthReport()
    {
        WriteStreamerLog(ConsoleLog.SessionStartMarker("s1"), "  headset     Quest 3");
        var collector = NewCollector(new SessionLogCollectorOptions { Redact = false });
        collector.BeginSession("s1");

        var liveFindings = new[]
        {
            new SessionHealthFinding(
                "ENC_OVER_BUDGET",
                HealthSeverity.Warning,
                HealthCategory.HostGpu,
                "Encoder slow",
                "Encode took 9.5 ms",
                "Lower focus resolution")
        };

        var snapshot = collector.CaptureSnapshot(liveHealthFindings: liveFindings);

        Assert.NotNull(snapshot);
        Assert.NotNull(snapshot!.Health);
        Assert.Contains(snapshot.Health!.Findings, f => f.Code == "ENC_OVER_BUDGET");
    }

    [Fact]
    public void EndSession_IncludesRedactedOpenXrLayerLogWhenPresent()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pyrolinkvr-oxr-layer-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var layerLogPath = Path.Combine(tempRoot, "openxr_layer.log");
            File.WriteAllText(layerLogPath, "xrLocateViews ok\npath=C:\\Users\\TestUser\\AppData\\Local\\Temp\n");

            var collector = new SessionLogCollector(
                new SessionLogCollectorOptions { Redact = true, AutoZip = true },
                sessionsDirectory: Path.Combine(tempRoot, "sessions"),
                streamerLogPath: Path.Combine(tempRoot, "streamer.log"),
                vrServerLogPaths: Array.Empty<string>,
                vrServerPreviousLogPaths: Array.Empty<string>,
                openXrLayerLogPath: layerLogPath);

            File.WriteAllText(Path.Combine(tempRoot, "streamer.log"),
                ConsoleLog.SessionStartMarker("s1") + "\n  headset     Quest Pro\n");

            collector.BeginSession("s1");
            var bundle = collector.EndSession();

            Assert.NotNull(bundle);
            var bundledLayerPath = Path.Combine(bundle!.Directory, SessionLogCollector.OpenXrLayerLogFileName);
            Assert.True(File.Exists(bundledLayerPath));
            var bundledText = File.ReadAllText(bundledLayerPath);
            Assert.Contains("xrLocateViews ok", bundledText);
            Assert.DoesNotContain("TestUser", bundledText);

            using var zip = System.IO.Compression.ZipFile.OpenRead(bundle.ZipPath!);
            Assert.NotNull(zip.GetEntry(SessionLogCollector.OpenXrLayerLogFileName));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ComputeContentDigest_ReturnsNull_WhenKeyIsEmpty()
    {
        var entries = new Dictionary<string, byte[]>
        {
            ["streamer.log"] = System.Text.Encoding.UTF8.GetBytes("hello\n"),
        };

        string? digest = SessionLogCollector.ComputeContentDigest(
            key: null, "s1", "2026-12-18T00:00:00Z", "2026-12-18T00:01:00Z", "0.114", true, entries);

        Assert.Null(digest);
    }

    [Fact]
    public void ComputeContentDigest_DetectsLogEdit_FileDrop_AndMetadataEdit()
    {
        const string key = "test-secret-key-1234";
        var baseEntries = new Dictionary<string, byte[]>
        {
            ["streamer.log"] = System.Text.Encoding.UTF8.GetBytes("abr 1000/1000 Mbps\n"),
            ["vrserver.txt"] = System.Text.Encoding.UTF8.GetBytes("vrserver ok\n"),
        };

        string? baseline = SessionLogCollector.ComputeContentDigest(
            key, "s1", "2026-12-18T00:00:00Z", "2026-12-18T00:01:00Z", "0.114", true, baseEntries);
        Assert.NotNull(baseline);
        Assert.Equal(64, baseline!.Length);

        var editedLog = new Dictionary<string, byte[]>(baseEntries)
        {
            ["streamer.log"] = System.Text.Encoding.UTF8.GetBytes("abr 1001/1000 Mbps\n"),
        };
        Assert.NotEqual(baseline, SessionLogCollector.ComputeContentDigest(
            key, "s1", "2026-12-18T00:00:00Z", "2026-12-18T00:01:00Z", "0.114", true, editedLog));

        var droppedFile = new Dictionary<string, byte[]>
        {
            ["streamer.log"] = baseEntries["streamer.log"],
        };
        Assert.NotEqual(baseline, SessionLogCollector.ComputeContentDigest(
            key, "s1", "2026-12-18T00:00:00Z", "2026-12-18T00:01:00Z", "0.114", true, droppedFile));

        Assert.NotEqual(baseline, SessionLogCollector.ComputeContentDigest(
            key, "s1", "2026-12-18T00:00:00Z", "2026-12-18T00:01:00Z", "0.115", true, baseEntries));
    }

    [Fact]
    public void EndSession_WritesContentDigest_OnlyWhenKeyProvided()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pyrolinkvr-digest-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var streamerLog = Path.Combine(tempRoot, "streamer.log");
            File.WriteAllText(streamerLog, ConsoleLog.SessionStartMarker("s-key") + "\n  headset     Quest Pro\n");

            var withKey = new SessionLogCollector(
                new SessionLogCollectorOptions { Redact = true, StreamerVersion = "0.114" },
                sessionsDirectory: Path.Combine(tempRoot, "sessions-with-key"),
                streamerLogPath: streamerLog,
                vrServerLogPaths: Array.Empty<string>,
                vrServerPreviousLogPaths: Array.Empty<string>,
                digestKeyOverride: "unit-test-hmac-key");
            withKey.BeginSession("s-key");
            var bundleWithKey = withKey.EndSession();
            Assert.NotNull(bundleWithKey);
            var jsonWithKey = File.ReadAllText(Path.Combine(bundleWithKey!.Directory, SessionLogCollector.SessionJsonFileName));
            Assert.Contains("\"contentDigest\":", jsonWithKey);

            File.WriteAllText(streamerLog, ConsoleLog.SessionStartMarker("s-nokey") + "\n  headset     Quest Pro\n");
            var withoutKey = new SessionLogCollector(
                new SessionLogCollectorOptions { Redact = true, StreamerVersion = "0.114" },
                sessionsDirectory: Path.Combine(tempRoot, "sessions-without-key"),
                streamerLogPath: streamerLog,
                vrServerLogPaths: Array.Empty<string>,
                vrServerPreviousLogPaths: Array.Empty<string>,
                digestKeyOverride: "");
            withoutKey.BeginSession("s-nokey");
            var bundleWithoutKey = withoutKey.EndSession();
            Assert.NotNull(bundleWithoutKey);
            var jsonWithoutKey = File.ReadAllText(Path.Combine(bundleWithoutKey!.Directory, SessionLogCollector.SessionJsonFileName));
            Assert.DoesNotContain("\"contentDigest\":", jsonWithoutKey);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task EndSessionBackground_ClearsActiveSessionImmediatelyAndWritesBundle()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "pyrolinkvr-bg-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var streamerLog = Path.Combine(tempRoot, "streamer.log");
            File.WriteAllText(streamerLog, ConsoleLog.SessionStartMarker("s-bg-1") + "\n  headset     Oculus Quest 3\n");

            var collector = new SessionLogCollector(
                new SessionLogCollectorOptions { Redact = true, StreamerVersion = "0.120" },
                sessionsDirectory: Path.Combine(tempRoot, "sessions"),
                streamerLogPath: streamerLog,
                vrServerLogPaths: Array.Empty<string>,
                vrServerPreviousLogPaths: Array.Empty<string>);

            collector.BeginSession("s-bg-1");
            var bgTask = collector.EndSessionBackground(clientLogNote: "codec switch");
            Assert.Null(collector.ActiveSessionId);

            // Next session can begin immediately while the previous bundle finishes writing.
            collector.BeginSession("s-bg-2");
            Assert.Equal("s-bg-2", collector.ActiveSessionId);

            var bundle = await bgTask;
            Assert.NotNull(bundle);
            Assert.Equal("s-bg-1", bundle!.SessionId);
            Assert.True(File.Exists(Path.Combine(bundle.Directory, SessionLogCollector.SessionJsonFileName)));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
