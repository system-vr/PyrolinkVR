using System.Diagnostics;
using System.Net.Sockets;
using PyrolinkVR.Platform;

namespace PyrolinkVR.Encode;

/// <summary>
/// Double-buffered background UDP pacer that overlaps the per-frame network pacing window
/// (up to 4 ms) with the next frame's capture and encode on the main streamer thread.
/// </summary>
public sealed class PacedUdpSender : IDisposable
{
    public sealed class SendSlot
    {
        public byte[] Buffer = Array.Empty<byte>();
        public int[] PacketOffsets = Array.Empty<int>();
        public int[] PacketLengths = Array.Empty<int>();
        public int PacketCount;
        public int UnpacedPrefixCount;
        public long PaceTicks;
        public long SubmitTick;
        public bool InFlight;

        public void EnsureCapacity(int minBytes, int minPackets)
        {
            if (Buffer.Length < minBytes)
                Buffer = new byte[minBytes];
            if (PacketOffsets.Length < minPackets)
                PacketOffsets = new int[minPackets];
            if (PacketLengths.Length < minPackets)
                PacketLengths = new int[minPackets];
        }
    }

    public delegate int SendDatagramDelegate(byte[] buffer, int offset, int length);
    public delegate int SendBatchDelegate(byte[] buffer, int[] offsets, int[] lengths, int startIndex, int count);

    public readonly record struct DiagnosticsSnapshot(
        long FramesSent,
        int QueueDepthMax,
        long AcquireStallCount,
        double AcquireWaitMaxMs,
        double FrameSendMaxMs,
        long PacingOverrunCount,
        double SubmitToSentMeanMs = 0.0,
        double SubmitToSentMaxMs = 0.0);

    private const int SlotCount = 8;
    private readonly SendDatagramDelegate _send;
    private readonly SendBatchDelegate? _sendBatch;
    private readonly Action? _onMessageSizeError;
    private readonly SendSlot[] _slots = Enumerable.Range(0, SlotCount).Select(_ => new SendSlot()).ToArray();
    private readonly Queue<SendSlot> _queue = new(SlotCount);
    private readonly object _lock = new();
    private readonly Thread _thread;
    private readonly IHighResolutionTimer _highResTimer;
    private bool _stop;
    private bool _disposed;

    public long SentCount => Interlocked.Read(ref _sentCount);
    public long RejectedCount => Interlocked.Read(ref _rejectedCount);

    private long _sentCount;
    private long _rejectedCount;
    private long _diagFramesSent;
    private int _diagQueueDepthMax;
    private long _diagAcquireStallCount;
    private long _diagAcquireWaitMaxTicks;
    private long _diagFrameSendMaxTicks;
    private long _diagSubmitToSentSumTicks;
    private long _diagSubmitToSentMaxTicks;
    private long _diagPacingOverrunCount;

    public PacedUdpSender(
        SendDatagramDelegate send,
        SendBatchDelegate? sendBatch = null,
        Action? onMessageSizeError = null)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));
        _sendBatch = sendBatch;
        _onMessageSizeError = onMessageSizeError;
        _highResTimer = HighResolutionTimer.Create();
        _thread = new Thread(SendLoop)
        {
            IsBackground = true,
            Name = "PyrolinkVR.UdpPacer",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    public SendSlot AcquireSlot(int minBytes, int minPackets)
    {
        lock (_lock)
        {
            long waitStart = 0;
            while (!_stop)
            {
                foreach (var slot in _slots)
                {
                    if (!slot.InFlight)
                    {
                        slot.InFlight = true;
                        slot.EnsureCapacity(minBytes, minPackets);
                        if (waitStart != 0)
                        {
                            var waitTicks = Stopwatch.GetTimestamp() - waitStart;
                            _diagAcquireStallCount++;
                            if (waitTicks > _diagAcquireWaitMaxTicks)
                                _diagAcquireWaitMaxTicks = waitTicks;
                        }
                        return slot;
                    }
                }
                if (waitStart == 0)
                    waitStart = Stopwatch.GetTimestamp();
                Monitor.Wait(_lock, 50);
            }
        }
        throw new ObjectDisposedException(nameof(PacedUdpSender));
    }

    public void Submit(SendSlot slot, int packetCount, long paceTicks, int unpacedPrefixCount = 0)
    {
        slot.PacketCount = packetCount;
        slot.UnpacedPrefixCount = unpacedPrefixCount;
        slot.PaceTicks = paceTicks;
        slot.SubmitTick = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            if (_stop)
            {
                slot.InFlight = false;
                Monitor.PulseAll(_lock);
                return;
            }
            _queue.Enqueue(slot);
            if (_queue.Count > _diagQueueDepthMax)
                _diagQueueDepthMax = _queue.Count;
            Monitor.PulseAll(_lock);
        }
    }

    public DiagnosticsSnapshot TakeDiagnostics()
    {
        lock (_lock)
        {
            var freqMs = 1000.0 / Stopwatch.Frequency;
            var snap = new DiagnosticsSnapshot(
                FramesSent: _diagFramesSent,
                QueueDepthMax: _diagQueueDepthMax,
                AcquireStallCount: _diagAcquireStallCount,
                AcquireWaitMaxMs: _diagAcquireWaitMaxTicks * freqMs,
                FrameSendMaxMs: _diagFrameSendMaxTicks * freqMs,
                PacingOverrunCount: _diagPacingOverrunCount,
                SubmitToSentMeanMs: _diagFramesSent > 0 ? (_diagSubmitToSentSumTicks * freqMs / _diagFramesSent) : 0.0,
                SubmitToSentMaxMs: _diagSubmitToSentMaxTicks * freqMs);
            _diagFramesSent = 0;
            _diagQueueDepthMax = 0;
            _diagAcquireStallCount = 0;
            _diagAcquireWaitMaxTicks = 0;
            _diagFrameSendMaxTicks = 0;
            _diagSubmitToSentSumTicks = 0;
            _diagSubmitToSentMaxTicks = 0;
            _diagPacingOverrunCount = 0;
            return snap;
        }
    }

    public void ReleaseUnused(SendSlot slot)
    {
        lock (_lock)
        {
            slot.InFlight = false;
            Monitor.PulseAll(_lock);
        }
    }

    public void Flush(int timeoutMs = 500)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        lock (_lock)
        {
            while (_queue.Count > 0 || AnySlotInFlight())
            {
                var remaining = (int)(deadline - Environment.TickCount64);
                if (remaining <= 0) break;
                Monitor.Wait(_lock, remaining);
            }
        }
    }

    private bool AnySlotInFlight()
    {
        foreach (var s in _slots)
            if (s.InFlight) return true;
        return false;
    }

    private void SendLoop()
    {
        using var _mmcss = MmcssScope.Enter("Pro Audio");
        while (true)
        {
            SendSlot? slot;
            lock (_lock)
            {
                while (_queue.Count == 0 && !_stop)
                    Monitor.Wait(_lock);
                if (_queue.Count == 0 && _stop)
                    return;
                slot = _queue.Dequeue();
            }

            try
            {
                var count = slot.PacketCount;
                var paceTicks = slot.PaceTicks;
                var sendStart = Stopwatch.GetTimestamp();
                var sleepQuantumTicks = Math.Max(1L, Stopwatch.Frequency * 500L / 1_000_000L);
                var tailSpinGuardTicks = Math.Max(1L, Stopwatch.Frequency * 650L / 1_000_000L);
                var hasTimer = _highResTimer.IsAvailable;
                var cursor = 0;
                for (var k = 0; k < count; k++)
                {
                    slot.PacketOffsets[k] = cursor;
                    cursor += slot.PacketLengths[k];
                }
                var sent = 0;
                var unpacedPrefix = paceTicks > 0 ? Math.Clamp(slot.UnpacedPrefixCount, 0, count) : 0;
                var i = 0;
                if (unpacedPrefix > 0 && unpacedPrefix < count)
                {
                    // Send coarse low-frequency prefix packets immediately unpaced so the headset
                    // can always decode a softer partial frame at the display deadline if Wi-Fi stalls.
                    try
                    {
                        if (_sendBatch is not null && unpacedPrefix > 1)
                        {
                            sent += _sendBatch(slot.Buffer, slot.PacketOffsets, slot.PacketLengths, 0, unpacedPrefix);
                        }
                        else
                        {
                            for (var j = 0; j < unpacedPrefix; j++)
                            {
                                if (_send(slot.Buffer, slot.PacketOffsets[j], slot.PacketLengths[j]) > 0)
                                    sent++;
                            }
                        }
                    }
                    catch (SocketException ex)
                    {
                        if (ex.SocketErrorCode == SocketError.MessageSize)
                            _onMessageSizeError?.Invoke();
                    }
                    catch (ObjectDisposedException)
                    {
                        i = count;
                    }
                    if (i < count)
                    {
                        i = unpacedPrefix;
                        sendStart = Stopwatch.GetTimestamp();
                    }
                }
                var pacedOrigin = i;
                var pacedCount = Math.Max(1, count - pacedOrigin);
                while (i < count)
                {
                    var now = paceTicks > 0 ? Stopwatch.GetTimestamp() : 0L;
                    var pacedIdx = i - pacedOrigin;
                    if (paceTicks > 0 && pacedIdx > 0)
                    {
                        var target = sendStart + (paceTicks * pacedIdx) / pacedCount;
                        while (now < target)
                        {
                            if (Volatile.Read(ref _stop)) break;
                            var remaining = target - now;
                            // Only yield to the waitable timer when enough headroom remains beyond
                            // both the sleep quantum and timer wakeup overshoot so a wake never
                            // overshoots the deadline and forces a large catch-up burst.
                            if (hasTimer && remaining >= sleepQuantumTicks + tailSpinGuardTicks)
                            {
                                var sleepTicks = Math.Min(sleepQuantumTicks, remaining - tailSpinGuardTicks);
                                if (!_highResTimer.Wait(sleepTicks))
                                    Thread.SpinWait(4);
                            }
                            else if (remaining >= tailSpinGuardTicks)
                            {
                                Thread.Sleep(0);
                            }
                            else
                            {
                                Thread.SpinWait(4);
                            }
                            now = Stopwatch.GetTimestamp();
                        }
                    }

                    // Coalesce paced sends into Wi-Fi A-MPDU-friendly micro-bursts (up to 8 packets ≈ 11.5 KB,
                    // or 4 packets on small paced sets) when _sendBatch is available so Windows USO coalesces
                    // datagrams cleanly, while capping catch-up bursts at 12 packets.
                    const int MinBatchBurstLarge = 8;
                    const int MinBatchBurstSmall = 4;
                    const int MaxCatchUpBurst = 12;
                    var burstEnd = i + 1;
                    if (paceTicks <= 0)
                    {
                        burstEnd = count;
                    }
                    else
                    {
                        var minBurst = _sendBatch is not null
                            ? (pacedCount >= 48 ? MinBatchBurstLarge : MinBatchBurstSmall)
                            : 1;
                        burstEnd = Math.Min(count, i + minBurst);
                        var burstCap = Math.Min(count, i + MaxCatchUpBurst);
                        while (burstEnd < burstCap && sendStart + (paceTicks * (burstEnd - pacedOrigin)) / pacedCount <= now)
                            burstEnd++;
                    }
                    var burstLen = burstEnd - i;

                    try
                    {
                        if (_sendBatch is not null && burstLen > 1)
                        {
                            sent += _sendBatch(slot.Buffer, slot.PacketOffsets, slot.PacketLengths, i, burstLen);
                        }
                        else
                        {
                            for (var j = i; j < burstEnd; j++)
                            {
                                if (_send(slot.Buffer, slot.PacketOffsets[j], slot.PacketLengths[j]) > 0)
                                    sent++;
                            }
                        }
                    }
                    catch (SocketException ex)
                    {
                        if (ex.SocketErrorCode == SocketError.MessageSize)
                            _onMessageSizeError?.Invoke();
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    if (paceTicks > 0 && pacedIdx == 0)
                    {
                        // Anchor the pacing window to when the first paced packet actually leaves,
                        // so a thread preemption or JIT/GC pause before packet 0 cannot collapse
                        // the entire remaining frame into an unpaced catch-up burst.
                        sendStart = Stopwatch.GetTimestamp();
                    }
                    i = burstEnd;
                }

                Interlocked.Add(ref _sentCount, sent);
                if (sent < count)
                    Interlocked.Add(ref _rejectedCount, count - sent);
                var sentEnd = Stopwatch.GetTimestamp();
                var frameSendTicks = sentEnd - sendStart;
                var submitToSentTicks = slot.SubmitTick > 0 ? Math.Max(0L, sentEnd - slot.SubmitTick) : frameSendTicks;
                var isOverrun = paceTicks > 0 && frameSendTicks > paceTicks + (Stopwatch.Frequency / 1000L);
                lock (_lock)
                {
                    _diagFramesSent++;
                    if (frameSendTicks > _diagFrameSendMaxTicks)
                        _diagFrameSendMaxTicks = frameSendTicks;
                    _diagSubmitToSentSumTicks += submitToSentTicks;
                    if (submitToSentTicks > _diagSubmitToSentMaxTicks)
                        _diagSubmitToSentMaxTicks = submitToSentTicks;
                    if (isOverrun)
                        _diagPacingOverrunCount++;
                }
            }
            finally
            {
                lock (_lock)
                {
                    slot.InFlight = false;
                    Monitor.PulseAll(_lock);
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            _stop = true;
            Monitor.PulseAll(_lock);
        }
        _thread.Join(500);
        _highResTimer.Dispose();
    }
}
