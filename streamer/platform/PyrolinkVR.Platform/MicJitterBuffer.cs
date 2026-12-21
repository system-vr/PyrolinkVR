using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

/// <summary>Live microphone uplink telemetry snapshot.</summary>
public readonly record struct MicAudioStats(
    long UniqueRx,
    long RedundantRecovered,
    long PlcFrames,
    long Underruns,
    float PeakDbfs);

/// <summary>
/// Sequence-ordered jitter buffer, redundant packet deduplicator, Packet Loss Concealment (PLC),
/// configurable dB gain with soft limiter, and smoothed peak meter for the 48 kHz mono headset mic.
/// </summary>
public sealed class MicJitterBuffer
{
    /// <summary>Bit 0 is legacy PCM16 indicator (0x0001); bit 1 marks a redundant retransmission.</summary>
    public const ushort AudioFlagRedundant = 1 << 1;

    public const int SampleRate = AudioFormat.SampleRate;
    public const int ChunkFrames = 480;         // 10 ms @ 48 kHz mono
    public const int JitterPrefillChunks = 3;   // 30 ms jitter reserve
    public const int MaxJitterChunks = 12;      // 120 ms upper bound
    public const int MaxConsecutivePlc = 4;     // 40 ms fade-out before re-arming prefill

    private readonly object _lock = new();
    private readonly SortedDictionary<uint, short[]> _packets = new();
    private readonly short[] _lastGood = new short[ChunkFrames];
    private bool _havePlaySeq;
    private bool _prefilled;
    private uint _nextPlaySeq;
    private int _consecutivePlc;
    private uint _fallbackSeq;

    private long _uniqueRx;
    private long _redundantRecovered;
    private long _plcFrames;
    private long _underruns;

    private volatile float _gainLinear = 1.0f;
    private volatile float _peakLinear;

    public float GainDb { get; private set; }

    public void SetGainDb(float db)
    {
        db = Math.Clamp(db, -12.0f, 24.0f);
        GainDb = db;
        _gainLinear = MathF.Pow(10.0f, db / 20.0f);
    }

    public void PushPacket(ReadOnlySpan<byte> audioPacket)
        => PushPacket(Interlocked.Increment(ref _fallbackSeq) - 1, audioPacket);

    public void PushPacket(uint seq, ReadOnlySpan<byte> audioPacket)
    {
        if (audioPacket.Length <= AudioFormat.HeaderSize) return;
        uint sr = BinaryPrimitives.ReadUInt32LittleEndian(audioPacket[..4]);
        ushort ch = BinaryPrimitives.ReadUInt16LittleEndian(audioPacket.Slice(4, 2));
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(audioPacket.Slice(6, 2));
        if (sr != SampleRate || (ch != 1 && ch != 2)) return;

        var pcmBytes = audioPacket[AudioFormat.HeaderSize..];
        short[] samples;
        if (ch == 2)
        {
            int frames = pcmBytes.Length / 4;
            if (frames <= 0) return;
            samples = new short[frames];
            for (int i = 0; i < frames; i++)
            {
                int l = BinaryPrimitives.ReadInt16LittleEndian(pcmBytes.Slice(i * 4, 2));
                int r = BinaryPrimitives.ReadInt16LittleEndian(pcmBytes.Slice(i * 4 + 2, 2));
                samples[i] = (short)((l + r) / 2);
            }
        }
        else
        {
            int frames = pcmBytes.Length / 2;
            if (frames <= 0) return;
            samples = new short[frames];
            MemoryMarshal.Cast<byte, short>(pcmBytes[..(frames * 2)]).CopyTo(samples);
        }

        bool isRedundant = (flags & AudioFlagRedundant) != 0;

        lock (_lock)
        {
            if (_havePlaySeq)
            {
                long delta = unchecked((int)(seq - _nextPlaySeq));
                // If sequence jumped wildly in either direction (e.g. client reconnected and reset seq to 0),
                // resync cleanly instead of discarding all post-reconnect packets as "already played".
                if (Math.Abs(delta) > 200)
                {
                    _packets.Clear();
                    _nextPlaySeq = seq;
                    _prefilled = false;
                    _consecutivePlc = 0;
                }
                else if (delta < 0)
                {
                    return; // Already played past this sequence number.
                }
            }
            if (_packets.ContainsKey(seq))
            {
                return; // Duplicate (e.g. redundant copy when primary arrived).
            }

            _packets[seq] = samples;

            if (isRedundant) Interlocked.Increment(ref _redundantRecovered);
            else Interlocked.Increment(ref _uniqueRx);

            if (!_havePlaySeq)
            {
                _nextPlaySeq = seq;
                _havePlaySeq = true;
            }

            while (_packets.Count > MaxJitterChunks)
            {
                uint oldest = FindOldestSeqLocked();
                _packets.Remove(oldest);
                if (unchecked((int)(oldest - _nextPlaySeq)) >= 0)
                {
                    _nextPlaySeq = oldest + 1;
                }
            }
        }
    }

    /// <summary>
    /// Attempts to dequeue the next audio chunk for playback without ever dropping packets
    /// when the backend has no room (callers only invoke this after verifying buffer space).
    /// </summary>
    public bool TryDequeuePlayChunk(bool isBufferLow, out short[]? chunk, out bool usedPlc)
    {
        chunk = null;
        usedPlc = false;

        lock (_lock)
        {
            if (!_havePlaySeq) return false;

            if (!_prefilled)
            {
                if (_packets.Count < JitterPrefillChunks)
                {
                    return false;
                }
                _prefilled = true;
            }

            if (_packets.TryGetValue(_nextPlaySeq, out var exact))
            {
                _packets.Remove(_nextPlaySeq);
                _nextPlaySeq++;
                _consecutivePlc = 0;
                int copyLen = Math.Min(exact.Length, _lastGood.Length);
                Array.Copy(exact, _lastGood, copyLen);
                if (copyLen < _lastGood.Length)
                    Array.Clear(_lastGood, copyLen, _lastGood.Length - copyLen);
                chunk = exact;
                return true;
            }

            // Missing expected packet: if a newer packet is already buffered or WASAPI is about to
            // underrun, synthesize a smooth decaying PLC frame instead of inserting a hard zero click.
            if (_packets.Count > 0 || isBufferLow)
            {
                _nextPlaySeq++;
                _consecutivePlc++;
                usedPlc = true;
                Interlocked.Increment(ref _plcFrames);
                if (_packets.Count == 0 && isBufferLow)
                {
                    Interlocked.Increment(ref _underruns);
                }

                var plc = new short[ChunkFrames];
                if (_consecutivePlc <= MaxConsecutivePlc)
                {
                    float decay = MathF.Pow(0.707f, _consecutivePlc);
                    for (int i = 0; i < ChunkFrames; i++)
                    {
                        plc[i] = (short)Math.Clamp(_lastGood[i] * decay, short.MinValue, short.MaxValue);
                    }
                }
                if (_packets.Count == 0 && _consecutivePlc >= MaxConsecutivePlc)
                {
                    // Stream went silent or stalled; re-arm prefill for the next speech burst.
                    _prefilled = false;
                }
                chunk = plc;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Applies linear gain with a soft-knee tanh limiter above 0.85 full-scale and updates peak metering.
    /// </summary>
    public void ApplyGainAndSoftLimit(ReadOnlySpan<short> src, Span<short> dst)
    {
        float gain = _gainLinear;
        float chunkPeak = 0.0f;
        const float invMax = 1.0f / 32767.0f;
        const float knee = 0.85f;
        const float headroom = 1.0f - knee;

        for (int i = 0; i < src.Length; i++)
        {
            float x = src[i] * invMax * gain;
            float ax = MathF.Abs(x);
            if (ax > knee)
            {
                float over = (ax - knee) / headroom;
                float limited = knee + headroom * MathF.Tanh(over);
                x = MathF.CopySign(limited, x);
                ax = limited;
            }
            if (ax > chunkPeak) chunkPeak = ax;
            dst[i] = (short)Math.Clamp(x * 32767.0f, short.MinValue, short.MaxValue);
        }

        // Fast attack, smooth release for UI meter readability.
        float prev = _peakLinear;
        float next = chunkPeak > prev ? chunkPeak : prev * 0.88f + chunkPeak * 0.12f;
        _peakLinear = next;
    }

    /// <summary>Resets sequence tracking and clears queued packets for a fresh client connection.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _packets.Clear();
            Array.Clear(_lastGood);
            _havePlaySeq = false;
            _prefilled = false;
            _nextPlaySeq = 0;
            _consecutivePlc = 0;
        }
    }

    public MicAudioStats GetStats()
    {
        float peak = _peakLinear;
        float dbfs = peak > 1e-5f ? 20.0f * MathF.Log10(peak) : -96.0f;
        return new MicAudioStats(
            Interlocked.Read(ref _uniqueRx),
            Interlocked.Read(ref _redundantRecovered),
            Interlocked.Read(ref _plcFrames),
            Interlocked.Read(ref _underruns),
            dbfs);
    }

    private uint FindOldestSeqLocked()
    {
        bool has = false;
        uint oldest = 0;
        foreach (var key in _packets.Keys)
        {
            if (!has || unchecked((int)(key - oldest)) < 0)
            {
                oldest = key;
                has = true;
            }
        }
        return oldest;
    }
}
