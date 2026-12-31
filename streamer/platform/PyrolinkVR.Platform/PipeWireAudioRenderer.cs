using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

/// <summary>
/// Plays the headset microphone into a PipeWire source through <c>pw-cat</c>.
/// </summary>
/// <remarks>
/// <para>
/// The mirror of <see cref="PipeWireAudioCapture"/>: <c>pw-cat --playback --raw</c> reads
/// headerless PCM16 from stdin and writes it to the chosen node. The headset sends mono
/// 48 kHz, which is what the wire format already carries, so no conversion is needed.
/// </para>
/// <para>
/// Writes are non-blocking with a bounded queue. A microphone that stalls must never stall the
/// video loop, so overflow drops the oldest audio rather than applying back-pressure.
/// </para>
/// </remarks>
public sealed class PipeWireAudioRenderer : IAudioRenderer
{
    /// <summary>
    /// How much audio may be queued before the oldest is dropped.
    /// </summary>
    /// <remarks>
    /// 200 ms at 96 bytes per 1 ms frame. Enough to ride out a scheduling hiccup, short enough
    /// that a persistent stall does not turn into audible lag.
    /// </remarks>
    private const int MaxQueuedBytes = AudioFormat.SampleRate / 1000 * AudioFormat.RenderBlockAlign * 200;

    private readonly string _target;
    private readonly string _pwCatPath;
    private readonly Thread _thread;
    private readonly MicJitterBuffer _jitter = new();
    private readonly object _procLock = new();
    private Process? _activeProcess;
    private volatile bool _stop;
    private bool _disposed;

    private PipeWireAudioRenderer(string target, string pwCatPath)
    {
        _target = target;
        _pwCatPath = pwCatPath;
        _thread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = "PyrolinkVR.PipeWireMic",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    /// <summary>
    /// Starts playing into <paramref name="deviceId"/>, or into the default source when it is
    /// null or empty.
    /// </summary>
    /// <param name="deviceId">A PipeWire node name, as listed by <see cref="PipeWireAudioDevices"/>.</param>
    /// <param name="reason">Why playback is unavailable, when it is.</param>
    public static PipeWireAudioRenderer? TryStart(out string? reason, string? deviceId = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            reason = "PipeWire playback requires Linux";
            return null;
        }

        var pwCat = ProcessRunner.FindExecutable("pw-cat");
        if (pwCat is null)
        {
            reason = "pw-cat not found; install pipewire-bin (or pipewire) to route the headset microphone";
            return null;
        }

        var target = string.IsNullOrWhiteSpace(deviceId)
            ? PipeWireAudioDevices.GetDefaultSourceName()
            : deviceId.Trim();

        if (string.IsNullOrEmpty(target))
        {
            reason = "no PipeWire source found; is PipeWire running?";
            return null;
        }

        if (!PipeWireAudioDevices.SourceExists(target))
        {
            reason = $"PipeWire source '{target}' not found";
            return null;
        }

        reason = null;
        return new PipeWireAudioRenderer(target, pwCat);
    }

    /// <summary>Names the node being played into, for the session status line.</summary>
    public string Description => $"PipeWire source ({_target})";

    /// <summary>
    /// Queues one packet, dropping the oldest audio when the queue is full.
    /// </summary>
    /// <remarks>
    /// The packet arrives with the same 8-byte header the capture path writes, so it is
    /// stripped here: <c>pw-cat</c> expects bare PCM.
    /// </remarks>
    public void PushPacket(ReadOnlySpan<byte> audioPacket)
    {
        if (_disposed) return;
        _jitter.PushPacket(audioPacket);
    }

    public void PushPacket(uint sequence, ReadOnlySpan<byte> audioPacket)
    {
        if (_disposed) return;
        _jitter.PushPacket(sequence, audioPacket);
    }

    public void SetGainDb(float gainDb) => _jitter.SetGainDb(gainDb);

    public void Reset() => _jitter.Reset();

    public MicAudioStats GetStats() => _jitter.GetStats();

    private void RenderLoop()
    {
        while (!_stop)
        {
            using var process = TryStartPwCat();
            if (process is null)
            {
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
                var stdin = process.StandardInput.BaseStream;
                var processed = new short[MicJitterBuffer.ChunkFrames];
                while (!_stop)
                {
                    if (!_jitter.TryDequeuePlayChunk(isBufferLow: false, out var chunk, out _) ||
                        chunk is null || chunk.Length == 0)
                    {
                        Thread.Sleep(2);
                        continue;
                    }

                    if (processed.Length < chunk.Length)
                        processed = new short[chunk.Length];
                    _jitter.ApplyGainAndSoftLimit(chunk, processed.AsSpan(0, chunk.Length));
                    stdin.Write(MemoryMarshal.AsBytes(processed.AsSpan(0, chunk.Length)));
                    stdin.Flush();
                }
            }
            catch (IOException)
            {
                // pw-cat exited (node removed, PipeWire restarted); the outer loop restarts it.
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
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        // pw-cat reads headerless PCM from stdin when the input is "-". There is no --raw
        // option: passing one makes pw-cat exit immediately with "unrecognized option".
        startInfo.ArgumentList.Add("--playback");
        startInfo.ArgumentList.Add("--format");
        startInfo.ArgumentList.Add("s16");
        startInfo.ArgumentList.Add("--rate");
        startInfo.ArgumentList.Add(AudioFormat.SampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--channels");
        startInfo.ArgumentList.Add(AudioFormat.RenderChannels.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("--target");
        startInfo.ArgumentList.Add(_target);
        startInfo.ArgumentList.Add("-");

        try
        {
            var process = Process.Start(startInfo);
            if (process is null) return null;

            process.ErrorDataReceived += static (_, _) => { };
            process.BeginErrorReadLine();
            return process;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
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
        if (active is not null) TryKill(active);
        _thread.Join(1500);
    }
}
