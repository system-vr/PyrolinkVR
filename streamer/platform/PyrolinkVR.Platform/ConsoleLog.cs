using System.Text;

namespace PyrolinkVR.Platform;

/// <summary>
/// Mirrors console output to a log file, so a run can be diagnosed after the window closes.
/// </summary>
/// <remarks>
/// <para>
/// The streamer's per-stage timing line is the only thing that says whether the game, the
/// driver's readback, the pacing or the encoder is the limit. It went to the console alone,
/// so it was lost as soon as the window closed and every performance round had to be
/// diagnosed from the headset's half of the picture. The client already writes a log; this
/// gives the PC side the same.
/// </para>
/// <para>
/// A tray-resident or service run has no console at all. Writing to one there is not merely
/// useless: <see cref="Console.Out"/> is a writer over a null handle, so every line is
/// formatted and then discarded, and a redirected parent can still receive output the user
/// never asked for. <see cref="StartFileOnly"/> exists for those runs.
/// </para>
/// </remarks>
public static class ConsoleLog
{
    public const long DefaultMaxBytes = 10L * 1024 * 1024;

    /// <summary>
    /// Prefix of the line that delimits one streaming session inside <c>streamer.log</c>.
    /// </summary>
    /// <remarks>
    /// The log is one file per process and rolls over at 10 MB, so a byte offset recorded
    /// when a session started is worthless by the time it ends. A marker line survives the
    /// rollover, and the collector slices from the <em>last</em> occurrence, which is the
    /// session that just ended.
    /// </remarks>
    public const string SessionMarkerPrefix = "=== pyrolinkvr-session ";

    /// <summary>The exact marker line written when <paramref name="sessionId"/> starts.</summary>
    public static string SessionStartMarker(string sessionId) =>
        $"{SessionMarkerPrefix}{sessionId} start ===";

    /// <summary>The exact marker line written when <paramref name="sessionId"/> ends.</summary>
    public static string SessionEndMarker(string sessionId) =>
        $"{SessionMarkerPrefix}{sessionId} end ===";

    /// <summary>
    /// Writes a session boundary into the log so <see cref="SessionLogCollector"/> can
    /// extract just this session's lines.
    /// </summary>
    /// <remarks>
    /// Goes through <see cref="Console.Out"/> rather than the file directly so it lands in
    /// the same stream as everything else and keeps its ordering. When no log is open the
    /// line reaches the console only, and the collector falls back to the whole file.
    /// </remarks>
    public static void MarkSessionStart(string sessionId) =>
        WriteSessionMarker(SessionStartMarker(sessionId));

    /// <summary>Writes the matching end boundary for <paramref name="sessionId"/>.</summary>
    public static void MarkSessionEnd(string sessionId) =>
        WriteSessionMarker(SessionEndMarker(sessionId));

    /// <summary>
    /// Writes a session boundary line to the console, and therefore to the log.
    /// </summary>
    /// <remarks>
    /// Split out from the two <c>Mark…</c> helpers so a caller that owns its own log stream
    /// can reuse the exact line format without going through <see cref="Console.Out"/>.
    /// </remarks>
    public static void WriteSessionMarker(string markerLine) =>
        Console.WriteLine(markerLine);

    /// <summary>
    /// Starts mirroring stdout to <c>logs/streamer.log</c> under <see cref="AppPaths"/>.
    /// </summary>
    /// <param name="fileName">Log file name within the log directory.</param>
    /// <param name="maxBytes">Soft maximum file size before rolling over to <c>.1.log</c>.</param>
    /// <returns>A handle that stops mirroring and flushes when disposed.</returns>
    /// <remarks>
    /// The previous run is kept as <c>.1.log</c> so a crash on startup does not destroy the
    /// evidence of the run before it. Failure to open the log is not fatal: the console
    /// still works, and a streamer that refuses to start because it cannot write a log
    /// would be worse than one without a log.
    /// </remarks>
    public static LogSession Start(string fileName = "streamer.log", long maxBytes = DefaultMaxBytes) =>
        StartCore(fileName, mirrorToConsole: true, maxBytes);

    /// <summary>
    /// Starts capturing stdout to a log file without writing to the console.
    /// </summary>
    /// <param name="fileName">Log file name within the log directory.</param>
    /// <param name="maxBytes">Soft maximum file size before rolling over to <c>.1.log</c>.</param>
    /// <returns>A handle that stops capturing and flushes when disposed.</returns>
    /// <remarks>
    /// Used by the tray and service modes, where there is no console to write to. The
    /// returned handle exposes the path through <see cref="LogSession.Path"/> so the caller
    /// can offer "open log" without guessing where it went.
    /// </remarks>
    public static LogSession StartFileOnly(string fileName = "streamer.log", long maxBytes = DefaultMaxBytes) =>
        StartCore(fileName, mirrorToConsole: false, maxBytes);

    private static LogSession StartCore(string fileName, bool mirrorToConsole, long maxBytes)
    {
        try
        {
            var dir = AppPaths.LogDirectory;
            Directory.CreateDirectory(dir);

            var path = Path.Combine(dir, fileName);
            var backup = Path.Combine(dir, Path.GetFileNameWithoutExtension(fileName) + ".1.log");
            if (File.Exists(path))
                File.Copy(path, backup, overwrite: true);

            var writer = new StreamWriter(path, append: false, Encoding.UTF8) { AutoFlush = true };
            var header = $"=== PyrolinkVR streamer start {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===";
            writer.WriteLine(header);

            var original = Console.Out;
            var mirror = new LogMirrorWriter(
                mirrorToConsole ? original : null,
                path,
                backup,
                writer,
                initialBytes: Encoding.UTF8.GetByteCount(header) + Encoding.UTF8.GetByteCount(Environment.NewLine),
                maxBytes: Math.Max(0, maxBytes));
            Console.SetOut(mirror);

            // Announced up front as well as on exit, so the path is known even if the run
            // is killed or crashes before it finishes. In file-only mode this line goes to
            // the file, which is the only place anyone will look for it.
            Console.WriteLine($"  log         {path}");
            return new LogSession(original, mirror, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"  note        could not open a log file: {ex.Message}");
            return LogSession.None;
        }
    }

    /// <summary>A running log capture.</summary>
    public sealed class LogSession : IDisposable
    {
        internal static readonly LogSession None = new(null, null, null);

        private readonly TextWriter? _original;
        private readonly LogMirrorWriter? _mirror;
        private int _disposed;

        internal LogSession(TextWriter? original, LogMirrorWriter? mirror, string? path)
        {
            _original = original;
            _mirror = mirror;
            Path = path;
        }

        /// <summary>The log file being written, or null when the log could not be opened.</summary>
        public string? Path { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            if (_original is not null)
                Console.SetOut(_original);
            _mirror?.CloseFile();
        }
    }

    internal sealed class LogMirrorWriter(
        TextWriter? console,
        string path,
        string backupPath,
        StreamWriter file,
        long initialBytes,
        long maxBytes) : TextWriter
    {
        private readonly object _sync = new();
        private StreamWriter? _file = file;
        private long _bytesWritten = initialBytes;
        private bool _atLineStart = true;

        public override Encoding Encoding => console?.Encoding ?? Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_sync)
            {
                console?.Write(value);
                if (_file is null) return;
                EnsureLinePrefix();
                _file.Write(value);
                _bytesWritten += Encoding.UTF8.GetByteCount(new ReadOnlySpan<char>(in value));
                if (value == '\n')
                {
                    _atLineStart = true;
                    MaybeRolloverLocked();
                }
            }
        }

        public override void Write(string? value)
        {
            if (value is null) return;
            lock (_sync)
            {
                console?.Write(value);
                if (_file is null) return;
                EnsureLinePrefix();
                _file.Write(value);
                _bytesWritten += Encoding.UTF8.GetByteCount(value);
                if (value.EndsWith('\n'))
                {
                    _atLineStart = true;
                    MaybeRolloverLocked();
                }
            }
        }

        public override void WriteLine(string? value)
        {
            lock (_sync)
            {
                console?.WriteLine(value);
                if (_file is null) return;
                EnsureLinePrefix();
                var text = value ?? string.Empty;
                _file.WriteLine(text);
                _bytesWritten += Encoding.UTF8.GetByteCount(text) + Encoding.UTF8.GetByteCount(Environment.NewLine);
                _atLineStart = true;
                MaybeRolloverLocked();
            }
        }

        public override void Flush()
        {
            lock (_sync)
            {
                console?.Flush();
                _file?.Flush();
            }
        }

        internal void CloseFile()
        {
            lock (_sync)
            {
                _file?.Dispose();
                _file = null;
            }
        }

        private void EnsureLinePrefix()
        {
            if (!_atLineStart || _file is null) return;
            var prefix = $"[{DateTime.Now:HH:mm:ss.fff}] ";
            _file.Write(prefix);
            _bytesWritten += Encoding.UTF8.GetByteCount(prefix);
            _atLineStart = false;
        }

        private void MaybeRolloverLocked()
        {
            if (maxBytes <= 0 || _bytesWritten < maxBytes || _file is null) return;
            try
            {
                _file.Flush();
                _file.Dispose();
                _file = null;
                if (File.Exists(path))
                    File.Copy(path, backupPath, overwrite: true);
                var reopened = new StreamWriter(path, append: false, Encoding.UTF8) { AutoFlush = true };
                var header = $"=== PyrolinkVR streamer rollover {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===";
                reopened.WriteLine(header);
                _file = reopened;
                _bytesWritten = Encoding.UTF8.GetByteCount(header) + Encoding.UTF8.GetByteCount(Environment.NewLine);
            }
            catch
            {
                _file = null;
            }
        }
    }
}
