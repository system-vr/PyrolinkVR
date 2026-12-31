using System.Diagnostics;

namespace PyrolinkVR.Platform;

/// <summary>
/// Captures Linux desktop playback through PipeWire's <c>pw-cat</c>.
/// </summary>
/// <remarks>
/// <para>
/// PipeWire exposes every sink's monitor as a source, so recording the default sink's monitor
/// is the direct equivalent of WASAPI loopback: no virtual cable, no extra configuration. The
/// sink is named explicitly (<c>--target</c>) rather than relying on the default source,
/// because the default source is usually the microphone.
/// </para>
/// <para>
/// <c>pw-cat --record --raw</c> writes headerless PCM to stdout, which is the same layout the
/// WASAPI path produces, so the chunking and silence suppression below are shared logic rather
/// than a second implementation.
/// </para>
/// </remarks>
public sealed class PipeWireAudioCapture : IAudioCapture
{
    /// <summary>Frames per emitted chunk: 240 stereo frames = 5 ms at 48 kHz.</summary>
    /// <remarks>
    /// Matches the WASAPI path. 960 PCM bytes plus the 8-byte header is 968 bytes, which stays
    /// under a typical 1500-byte MTU so one chunk is one datagram.
    /// </remarks>
    private const int ChunkFrames = 240;

    private const int ChunkPcmBytes = ChunkFrames * AudioFormat.CaptureBlockAlign;

    /// <summary>Chunks of silence emitted before the stream goes quiet.</summary>
    /// <remarks>
    /// Ten chunks is 50 ms: enough to cover the gap between two tracks or a short pause without
    /// flooding Wi-Fi for the whole time the desktop is idle.
    /// </remarks>
    private const int SilentChunkLimit = 10;

    private readonly Action<ReadOnlySpan<byte>> _onChunk;
    private readonly string _target;
    private readonly string _pwCatPath;
    private readonly Thread _thread;
    private readonly object _procLock = new();
    private Process? _activeProcess;
    private volatile bool _stop;
    private bool _disposed;

    private PipeWireAudioCapture(Action<ReadOnlySpan<byte>> onChunk, string target, string pwCatPath)
    {
        _onChunk = onChunk;
        _target = target;
        _pwCatPath = pwCatPath;
        _thread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = "PyrolinkVR.PipeWireAudio",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    /// <summary>
    /// Starts capturing the monitor of <paramref name="deviceId"/>, or of the default sink when
    /// it is null or empty.
    /// </summary>
    /// <param name="onChunk">Receives each PCM16 chunk, header included.</param>
    /// <param name="reason">Why capture is unavailable, when it is.</param>
    /// <param name="deviceId">A PipeWire node name, as listed by <see cref="PipeWireAudioDevices"/>.</param>
    public static PipeWireAudioCapture? TryStart(
        Action<ReadOnlySpan<byte>> onChunk,
        out string? reason,
        string? deviceId = null)
    {
        ArgumentNullException.ThrowIfNull(onChunk);

        if (!OperatingSystem.IsLinux())
        {
            reason = "PipeWire capture requires Linux";
            return null;
        }

        var pwCat = ProcessRunner.FindExecutable("pw-cat");
        if (pwCat is null)
        {
            reason = "pw-cat not found; install pipewire-bin (or pipewire) to stream desktop audio";
            return null;
        }

        var target = string.IsNullOrWhiteSpace(deviceId)
            ? PipeWireAudioDevices.GetDefaultSinkName()
            : deviceId.Trim();

        if (string.IsNullOrEmpty(target))
        {
            reason = "no PipeWire sink found; is PipeWire running?";
            return null;
        }

        // Probe once so a bad node name is reported at start-up rather than as a silent
        // capture thread that never emits a chunk.
        if (!PipeWireAudioDevices.SinkExists(target))
        {
            reason = $"PipeWire sink '{target}' not found";
            return null;
        }

        reason = null;
        return new PipeWireAudioCapture(onChunk, target, pwCat);
    }

    /// <summary>Names the sink being captured, for the session status line.</summary>
    public string Description => $"PipeWire monitor ({_target})";

    private void CaptureLoop()
    {
        var chunk = new byte[AudioFormat.HeaderSize + ChunkPcmBytes];
        AudioFormat.WriteHeader(chunk);

        var accum = new byte[ChunkPcmBytes];
        var accumLen = 0;
        var silentChunks = 0;

        while (!_stop)
        {
            using var process = TryStartPwCat();
            if (process is null)
            {
                // PipeWire may be restarting (a package upgrade, a session change). Back off and
                // retry rather than ending capture for the life of the session.
                Thread.Sleep(500);
                continue;
            }
            lock (_procLock)
            {
                if (_stop)
                {
                    TryKill(process);
                    break;
                }
                _activeProcess = process;
            }

            try
            {
                var stream = process.StandardOutput.BaseStream;
                var readBuffer = new byte[ChunkPcmBytes];

                while (!_stop)
                {
                    var read = stream.Read(readBuffer, 0, readBuffer.Length);
                    if (read <= 0) break; // pw-cat exited: sink removed, or PipeWire restarted

                    var span = new ReadOnlySpan<byte>(readBuffer, 0, read);
                    if (IsAllZeroPcm(span))
                    {
                        if (silentChunks < SilentChunkLimit)
                        {
                            silentChunks++;
                            Emit(span, ref accumLen, accum, chunk);
                        }
                        else
                        {
                            accumLen = 0;
                        }
                    }
                    else
                    {
                        silentChunks = 0;
                        Emit(span, ref accumLen, accum, chunk);
                    }
                }
            }
            catch (IOException)
            {
                // The pipe broke; the outer loop restarts pw-cat.
            }
            finally
            {
                lock (_procLock)
                {
                    if (ReferenceEquals(_activeProcess, process)) _activeProcess = null;
                }
                TryKill(process);
            }

            if (!_stop) Thread.Sleep(250);
        }
    }

    private Process? TryStartPwCat()
    {
        var startInfo = new ProcessStartInfo(_pwCatPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        // pw-cat writes headerless PCM to stdout when the output is "-", so the sample format
        // flags below are the whole contract. There is no --raw option: passing one makes
        // pw-cat exit immediately with "unrecognized option".
        startInfo.ArgumentList.Add("--record");
        startInfo.ArgumentList.Add("--format");
        startInfo.ArgumentList.Add("s16");
        startInfo.ArgumentList.Add("--rate");
        startInfo.ArgumentList.Add(AudioFormat.SampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--channels");
        startInfo.ArgumentList.Add(AudioFormat.CaptureChannels.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--target");
        startInfo.ArgumentList.Add(_target);
        startInfo.ArgumentList.Add("-");

        try
        {
            var process = Process.Start(startInfo);
            if (process is null) return null;

            // Drain stderr so a chatty pw-cat cannot fill the pipe and block.
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginErrorReadLine();
            return process;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Accumulates PCM into whole chunks and emits each one.
    /// </summary>
    /// <remarks>
    /// <c>pw-cat</c> hands over whatever the graph quantum produced, which is not a fixed size,
    /// so the remainder is carried into the next read. A partial chunk is never emitted: the
    /// client decodes whole frames, and a short chunk would desynchronise its buffer.
    /// </remarks>
    private void Emit(ReadOnlySpan<byte> pcm, ref int accumLen, byte[] accum, byte[] chunk)
    {
        while (!pcm.IsEmpty)
        {
            var take = Math.Min(pcm.Length, ChunkPcmBytes - accumLen);
            pcm[..take].CopyTo(accum.AsSpan(accumLen));
            accumLen += take;
            pcm = pcm[take..];

            if (accumLen < ChunkPcmBytes) continue;

            accum.AsSpan(0, ChunkPcmBytes).CopyTo(chunk.AsSpan(AudioFormat.HeaderSize));
            _onChunk(chunk);
            accumLen = 0;
        }
    }

    /// <summary>
    /// Whether a PCM span is entirely zero samples.
    /// </summary>
    /// <remarks>
    /// PipeWire does not flag silence the way WASAPI does, so it has to be detected. Scanning
    /// 960 bytes per chunk is a few hundred nanoseconds and saves the Wi-Fi airtime of
    /// streaming silence for as long as the desktop is quiet.
    /// </remarks>
    private static bool IsAllZeroPcm(ReadOnlySpan<byte> pcm)
    {
        foreach (var b in pcm)
        {
            if (b != 0) return false;
        }
        return true;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            // Already gone, or the platform refused: nothing to clean up either way.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop = true;
        Process? active;
        lock (_procLock)
        {
            active = _activeProcess;
            _activeProcess = null;
        }
        // Kill pw-cat immediately so a blocking stdout.Read() on an idle/suspended
        // PipeWire sink unblocks cleanly instead of hanging Dispose() and leaking pw-cat.
        if (active is not null) TryKill(active);
        _thread.Join(1500);
    }
}
