using System.Diagnostics;
using PyrolinkVR.Transport;

namespace PyrolinkVR.Encode;

/// <summary>
/// Pure rate-control, pacing, FEC group-size, motion-ABR, and remote-HUD control policies
/// consumed by <see cref="BringUpStreamer"/>.
/// </summary>
public enum StreamerLogLevel : byte
{
    Info = 0,
    Debug = 1,
}

public static class StreamerScheduling
{
    public static byte NextControlCommandSeq(byte current)
    {
        var next = (byte)(current + 1);
        return next == 0 ? (byte)1 : next;
    }

    public static byte NextHudCommandSeq(byte current) => NextControlCommandSeq(current);

    private static void EncodeFlagControlPayload(ReadOnlySpan<byte> tag, byte value, byte seq, Span<byte> destination)
    {
        tag.CopyTo(destination);
        destination[4] = value;
        destination[5] = seq;
    }

    public static void EncodeHudControlPayload(bool enabled, byte seq, Span<byte> destination) =>
        EncodeFlagControlPayload("HUDO"u8, enabled ? (byte)1 : (byte)0, seq, destination);

    public static void EncodeLogLevelControlPayload(StreamerLogLevel level, byte seq, Span<byte> destination) =>
        EncodeFlagControlPayload("LOGL"u8, (byte)level, seq, destination);

    public static void EncodeSharpenControlPayload(
        bool compositorFilter, bool lumaSharpen, bool qualityTier, byte seq, Span<byte> destination,
        bool smoothJitterBuffer = true)
    {
        byte flags = (byte)(
            (compositorFilter ? 0x01 : 0) |
            (lumaSharpen ? 0x02 : 0) |
            (qualityTier ? 0x04 : 0) |
            (smoothJitterBuffer ? 0x08 : 0) |
            0x10);
        EncodeFlagControlPayload("SHRP"u8, flags, seq, destination);
    }

    /// <summary>
    /// Computes per-eye Focus and Peripheral bitrates (bps) for 4-view hardware encoding
    /// (H.264 / HEVC / AV1). Allocates 70% to the gaze-tracked focus pair and 30% to the
    /// peripheral pair (split equally across L/R eyes) since hardware encoders do not have
    /// PyroWave's peripheral donut ROI mask.
    /// </summary>
    public static (int FocusEyeBps, int PeriphEyeBps) ComputeHardwareFoveatedEyeBitrates(double activeMbps)
    {
        var totalBps = Math.Clamp((long)(activeMbps * 1_000_000.0), 4_000_000L, 600_000_000L);
        var focusEyeBps = (int)Math.Clamp((totalBps * 70L) / 200L, 2_000_000L, 250_000_000L);
        var periphEyeBps = (int)Math.Clamp((totalBps * 30L) / 200L, 1_500_000L, 150_000_000L);
        return (focusEyeBps, periphEyeBps);
    }

    /// <summary>Size of a <c>LOGR</c> payload: tag, request sequence, reserved, max KB.</summary>
    public const int LogRequestSize = 8;

    /// <summary>Size of a <c>CLOG</c> header, before the chunk data.</summary>
    public const int LogChunkHeaderSize = 14;

    /// <summary>Size of a <c>CLAK</c> payload.</summary>
    public const int LogAckSize = 8;

    /// <summary>
    /// How much of the client log to ask for, in kilobytes. The client caps its own log at
    /// nothing, so a long session can leave megabytes behind; the tail is what matters.
    /// </summary>
    public const ushort DefaultLogRequestKb = 512;

    /// <summary>
    /// Largest chunk the client may put in one <c>CLOG</c>.
    /// </summary>
    /// <remarks>
    /// A control datagram is fragmented by <see cref="DatagramCodec.SingleFragmented"/>, so
    /// the chunk has to leave room for the datagram header, the fragment header and the
    /// authentication tag. 1200 B keeps the whole datagram inside one 1500 B MTU even with
    /// the larger of the two payload sizes.
    /// </remarks>
    public const int MaxLogChunkBytes = 1200;

    /// <summary>
    /// Asks the client to send its log.
    /// </summary>
    /// <param name="requestSeq">
    /// Identifies this request. Every <c>CLOG</c> the client sends carries it back, so a
    /// chunk from a request that has already been superseded can be discarded instead of
    /// corrupting the bundle.
    /// </param>
    /// <param name="maxKb">How much of the log to send, from the end.</param>
    /// <param name="destination">At least <see cref="LogRequestSize"/> bytes.</param>
    public static void EncodeLogRequestPayload(byte requestSeq, ushort maxKb, Span<byte> destination)
    {
        "LOGR"u8.CopyTo(destination);
        destination[4] = requestSeq;
        destination[5] = 0;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], maxKb);
    }

    /// <summary>
    /// Writes the header of one <c>CLOG</c> chunk. The caller appends the data after it.
    /// </summary>
    public static void EncodeLogChunkHeader(
        byte requestSeq,
        ushort chunkIndex,
        ushort chunkCount,
        uint totalBytes,
        Span<byte> destination)
    {
        "CLOG"u8.CopyTo(destination);
        destination[4] = requestSeq;
        destination[5] = 0;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], chunkIndex);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(destination[8..], chunkCount);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(destination[10..], totalBytes);
    }

    /// <summary>
    /// Acknowledges a chunk so the client can pace itself and retransmit a lost one.
    /// </summary>
    /// <param name="requestSeq">The request being acknowledged.</param>
    /// <param name="nextExpected">The chunk index the streamer wants next.</param>
    /// <param name="attempt">How many times this index has been asked for, starting at 1.</param>
    public static void EncodeLogAckPayload(byte requestSeq, ushort nextExpected, byte attempt, Span<byte> destination)
    {
        "CLAK"u8.CopyTo(destination);
        destination[4] = requestSeq;
        destination[5] = attempt;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(destination[6..], nextExpected);
    }

    /// <summary>One parsed <c>CLOG</c> chunk.</summary>
    public readonly record struct LogChunk(
        byte RequestSeq,
        ushort ChunkIndex,
        ushort ChunkCount,
        uint TotalBytes,
        int DataOffset,
        int DataLength);

    /// <summary>
    /// Parses a <c>CLOG</c> payload, rejecting anything that could not have been produced by
    /// <see cref="EncodeLogChunkHeader"/>.
    /// </summary>
    public static bool TryParseLogChunk(ReadOnlySpan<byte> payload, out LogChunk chunk)
    {
        chunk = default;
        if (payload.Length < LogChunkHeaderSize) return false;
        if (payload[0] != (byte)'C' || payload[1] != (byte)'L' || payload[2] != (byte)'O' || payload[3] != (byte)'G')
            return false;

        var chunkIndex = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]);
        var chunkCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(payload[8..]);
        var totalBytes = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload[10..]);

        // A zero count, an index past the end, or a chunk larger than the agreed maximum is
        // a malformed or hostile datagram rather than a lost one.
        if (chunkCount == 0 || chunkIndex >= chunkCount) return false;
        var dataLength = payload.Length - LogChunkHeaderSize;
        if (dataLength > MaxLogChunkBytes) return false;

        chunk = new LogChunk(payload[4], chunkIndex, chunkCount, totalBytes, LogChunkHeaderSize, dataLength);
        return true;
    }

    /// <summary>
    /// Selects the active XOR FEC group size from the latest feedback interval: multi-packet
    /// burst losses (&gt;= 2 consecutive missing fragments) switch to compact 5-fragment groups,
    /// isolated losses/repairs engage 10-fragment groups, and sustained clean intervals relax
    /// 5 -&gt; 10 -&gt; off.
    /// </summary>
    public static int UpdateFecGroupSize(
        int currentGroupSize,
        ref int cleanStreak,
        uint lossCount,
        uint fecRepairedDelta,
        long rejectedCount,
        ushort maxBurstLoss)
    {
        if (maxBurstLoss >= 2)
        {
            cleanStreak = 0;
            return DatagramCodec.BurstFecGroupSize;
        }
        if (lossCount > 0 || fecRepairedDelta > 0 || rejectedCount > 0)
        {
            cleanStreak = 0;
            return currentGroupSize == DatagramCodec.BurstFecGroupSize
                ? DatagramCodec.BurstFecGroupSize
                : DatagramCodec.DefaultFecGroupSize;
        }

        cleanStreak++;
        if (currentGroupSize == DatagramCodec.BurstFecGroupSize)
        {
            if (cleanStreak >= 10)
            {
                cleanStreak = 0;
                return DatagramCodec.DefaultFecGroupSize;
            }
            return currentGroupSize;
        }
        if (cleanStreak >= 15)
            return 0;
        return currentGroupSize;
    }

    /// <summary>
    /// Unequal Loss Protection (ULP) FEC:
    /// - baseGroupSize == 0 (clean link): parity-free for all views.
    /// - baseGroupSize > BurstFecGroupSize (isolated loss, e.g. 10:1): protect focus views at 5:1,
    ///   keep peripheral views parity-free (0) to save ~70% of FEC bandwidth and lower rx_span.
    /// - baseGroupSize <= BurstFecGroupSize (severe burst loss, 5:1): protect focus at 5:1 and
    ///   peripheral at DefaultFecGroupSize (10:1).
    /// </summary>
    public static int ComputeViewFecGroupSize(int baseGroupSize, bool isFocusView)
    {
        if (baseGroupSize <= 0) return 0;
        if (isFocusView) return DatagramCodec.BurstFecGroupSize;
        return baseGroupSize <= DatagramCodec.BurstFecGroupSize
            ? DatagramCodec.DefaultFecGroupSize
            : 0;
    }

    /// <summary>
    /// XOR FEC group size for Hybrid View 0 (inter-frame HEVC periphery) on Wi-Fi UDP.
    /// Losing even 1 packet in an inter-frame P-frame forces a 25-60 ms PLI/IDR stall,
    /// so Wi-Fi keeps a lightweight proactive 10:1 baseline (~4-5 packets, &lt;1.2% of
    /// total Hybrid frame bytes) and escalates to 5:1 under burst loss; wired links use 0.
    /// </summary>
    public static int ComputeHybridPeriphFecGroupSize(int baseGroupSize, bool isWiredTransport)
    {
        if (isWiredTransport) return 0;
        if (baseGroupSize > 0 && baseGroupSize <= DatagramCodec.BurstFecGroupSize)
            return DatagramCodec.BurstFecGroupSize;
        return DatagramCodec.DefaultFecGroupSize;
    }

    /// <summary>
    /// Adaptive XOR FEC group size for single-stream inter-frame hardware streams (H.264/HEVC/AV1)
    /// on Wi-Fi UDP: disabled when clean or wired, 10:1 on isolated loss, 5:1 on burst loss.
    /// </summary>
    public static int ComputeHardwareSingleStreamFecGroupSize(int baseGroupSize, bool isWiredTransport)
    {
        if (isWiredTransport || baseGroupSize <= 0) return 0;
        return baseGroupSize <= DatagramCodec.BurstFecGroupSize
            ? DatagramCodec.BurstFecGroupSize
            : DatagramCodec.DefaultFecGroupSize;
    }

    /// <summary>
    /// Wire-to-payload headroom factor accounting for 64 B per-datagram headers (4.4%) and
    /// active ULP FEC parity (0% off, ~4% focus-only 5:1, ~12.5% burst mixed 5:1/10:1).
    /// </summary>
    public static double ComputeFecWireHeadroom(int fecGroupSize)
    {
        if (fecGroupSize <= 0) return 0.956;
        if (fecGroupSize <= DatagramCodec.BurstFecGroupSize) return 0.86;
        return 0.92;
    }

    public static long ComputePaceTicks(int packetCount, int targetFps)
    {
        if (packetCount <= 8) return 0L;
        var framePeriodMs = 1000.0 / Math.Max(30, targetFps);
        var maxPaceMs = Math.Clamp(framePeriodMs * 0.35, 2.0, 4.5);
        var paceMs = Math.Min(maxPaceMs, packetCount * 0.0055);
        return (long)(paceMs * Stopwatch.Frequency / 1000.0);
    }

    /// <summary>
    /// Adaptive UDP pacing duration: shrinks toward the active floor on sustained clean links
    /// and widens back toward 1.0–1.35x when loss, repairs, rejects, or AP queue delay appear.
    /// </summary>
    public static long ComputeAdaptivePaceTicks(int packetCount, int targetFps, double paceScale)
    {
        var baseTicks = ComputePaceTicks(packetCount, targetFps);
        if (baseTicks <= 0L) return 0L;
        var scale = Math.Clamp(paceScale, 0.35, 1.35);
        return (long)(baseTicks * scale);
    }

    /// <summary>
    /// Updates the closed-loop EMA of effective wire drain rate (bytes/ms) from measured
    /// per-frame wire bytes and client-observed receive span (<c>rxSpanMs</c>).
    /// </summary>
    public static double UpdateEmaDrainBytesPerMs(double currentEma, double meanWireBytes, double rxSpanMs)
    {
        if (!double.IsFinite(meanWireBytes) || !double.IsFinite(rxSpanMs) ||
            meanWireBytes <= 1024.0 || rxSpanMs <= 0.5)
        {
            return currentEma;
        }
        var sample = Math.Clamp(meanWireBytes / rxSpanMs, 10_000.0, 500_000.0);
        return currentEma <= 0.0 ? sample : (currentEma * 0.85 + sample * 0.15);
    }

    /// <summary>
    /// Computes a single frame-wide pacing budget (Focus tail + Peripheral combined)
    /// driven by excess network spread (<c>rxSpanMs - pcPaceMs</c>) and AP queue delay rather
    /// than raw <c>rxSpanMs</c>, eliminating positive-feedback pacing runaway while capping
    /// total deliberate pacing strictly at 30% of the active frame period.
    /// </summary>
    public static (long FocusTailPaceTicks, long PeriphPaceTicks, double TotalPlannedPaceMs)
        ComputeUnifiedFramePaceTicks(
            int focusTailBytes,
            int periphBytes,
            double framePeriodMs,
            double adaptivePaceScale,
            double emaExcessSpanMs,
            double qDelayMs)
    {
        var totalPacedBytes = Math.Max(0, focusTailBytes) + Math.Max(0, periphBytes);
        if (totalPacedBytes <= 0 || !double.IsFinite(framePeriodMs) || framePeriodMs <= 0.0)
            return (0L, 0L, 0.0);

        var minTotalPaceMs = Math.Min(1.2, framePeriodMs * 0.10);
        var excess = double.IsFinite(emaExcessSpanMs) ? Math.Max(0.0, emaExcessSpanMs) : 0.0;
        var qDelay = double.IsFinite(qDelayMs) ? Math.Max(0.0, qDelayMs) : 0.0;
        // Keep deliberate pacing strictly capped at 30% of frame period during normal operation
        // (qDelay <= 12 ms), and smoothly widen up to 46% only during severe AP queue spikes
        // (12..35 ms, e.g. 6 GHz head-turn beamforming dips) to prevent router TX buffer tail-drops.
        var severeQueueFrac = Math.Clamp((qDelay - 12.0) / 23.0, 0.0, 1.0);
        var maxTotalPaceMs = framePeriodMs * (0.30 + 0.16 * severeQueueFrac);
        var congestionSignalMs = Math.Max(excess, qDelay);
        var congestionFrac = Math.Clamp(congestionSignalMs / (framePeriodMs * 0.35), 0.0, 1.0);

        var targetTotalMs = minTotalPaceMs + (maxTotalPaceMs - minTotalPaceMs) * congestionFrac;
        targetTotalMs = Math.Clamp(
            targetTotalMs * Math.Clamp(adaptivePaceScale, 0.50, 1.25),
            minTotalPaceMs, maxTotalPaceMs);

        var focusShare = (double)Math.Max(0, focusTailBytes) / totalPacedBytes;
        var focusMs = targetTotalMs * focusShare;
        var periphMs = targetTotalMs - focusMs;
        var ticksPerMs = Stopwatch.Frequency / 1000.0;
        return ((long)(focusMs * ticksPerMs), (long)(periphMs * ticksPerMs), targetTotalMs);
    }

    /// <summary>
    /// Subtracts bounded high-bitrate wire serialization delta (capped at 20% of frame period)
    /// from <paramref name="effFbRttMs"/> on zero-loss, non-saturated links so normal transmission
    /// time at high bitrates does not trip false delay ABR cuts without masking real AP queue spikes.
    /// </summary>
    public static double ComputeSerializationAdjustedRttMs(
        double effFbRttMs,
        double minFeedbackRttMs,
        uint lossCount,
        uint fecRepairedDelta,
        bool airtimeSaturated,
        double meanWireBytes,
        double emaDrainBytesPerMs,
        double framePeriodMs)
    {
        if (lossCount > 0 || fecRepairedDelta > 0 || airtimeSaturated || effFbRttMs <= 0.0 ||
            !double.IsFinite(emaDrainBytesPerMs) || emaDrainBytesPerMs <= 10_000.0 ||
            meanWireBytes <= 0.0 || framePeriodMs <= 0.0)
        {
            return effFbRttMs;
        }
        var baselineBytes = 150_000_000.0 / 8.0 * (framePeriodMs / 1000.0);
        var excessBytes = Math.Max(0.0, meanWireBytes - baselineBytes);
        var serCreditMs = Math.Clamp(excessBytes / emaDrainBytesPerMs, 0.0, framePeriodMs * 0.20);
        var floor = minFeedbackRttMs > 0.0 ? minFeedbackRttMs : 0.0;
        return Math.Max(floor, effFbRttMs - serCreditMs);
    }

    public const double DefaultPaceScale = 0.75;
    public const double MinPaceFloor = 0.38;
    public const double MaxPaceFloor = 0.92;
    public const double MaxPaceScale = 1.35;
    private const int PaceCleanHoldIntervals = 20;

    /// <summary>
    /// Asymmetric router-adaptive pacing controller (10 Hz feedback cadence):
    /// holds a learned session floor that ratchets upward quickly on queue delay/loss and
    /// slowly probes downward only after sustained clean intervals.
    /// </summary>
    public static double UpdateAdaptivePaceScale(
        double currentScale,
        ref double floorScale,
        ref int cleanStreak,
        uint lossCount,
        uint fecRepairedDelta,
        long rejectedDelta,
        ushort maxBurstLoss,
        double queueDelayMs)
    {
        floorScale = Math.Clamp(floorScale, MinPaceFloor, MaxPaceFloor);
        var current = Math.Clamp(currentScale, floorScale, MaxPaceScale);

        var linkLoss = lossCount > 0 || maxBurstLoss > 0 || rejectedDelta > 0;
        var severe = linkLoss || queueDelayMs >= 22.0;
        // Mild AP queue-delay threshold (4 ms) reacts before Wi-Fi AP queues deepen and stretch
        // rx_span on lower-MCS routers, while staying completely inactive on clean Ethernet/6 GHz.
        var mild = fecRepairedDelta > 0 || queueDelayMs >= 4.0;

        if (severe)
        {
            cleanStreak = 0;
            floorScale = Math.Min(MaxPaceFloor, floorScale + 0.05);
            var target = queueDelayMs >= 22.0
                ? Math.Min(MaxPaceScale, Math.Max(current + 0.20, 1.05))
                : Math.Min(1.20, Math.Max(current + 0.20, floorScale + 0.15));
            return Math.Clamp(target, floorScale, MaxPaceScale);
        }

        if (mild)
        {
            cleanStreak = 0;
            if (fecRepairedDelta > 0)
            {
                floorScale = Math.Min(MaxPaceFloor, floorScale + 0.02);
                return Math.Clamp(Math.Max(current + 0.10, floorScale + 0.10), floorScale, 1.15);
            }

            // Moderate RTT/queue shift without any packet loss or FEC repairs (e.g., client buf=1
            // queue latency): adjust transient pacing up toward 1.00x without ratcheting floorScale
            // so pacing relaxes back to MinPaceFloor as soon as the link is clean.
            return Math.Clamp(Math.Min(1.00, Math.Max(current + 0.05, floorScale + 0.05)), floorScale, 1.00);
        }

        cleanStreak++;
        if (current > 1.0)
        {
            if (cleanStreak >= 3)
                return Math.Max(1.0, current - 0.04);
            return current;
        }
        if (cleanStreak >= PaceCleanHoldIntervals && queueDelayMs < 4.0)
        {
            if (cleanStreak >= 28 && (cleanStreak - 28) % 4 == 0 && floorScale > MinPaceFloor)
                floorScale = Math.Max(MinPaceFloor, floorScale - 0.01);
            return Math.Max(floorScale, current - 0.01);
        }
        return Math.Clamp(current, floorScale, MaxPaceScale);
    }

    public const int QosReleaseStreakThreshold = 25;
    public const int QosRestoreCleanStreakThreshold = 50;
    public const double DefaultPcStallCooldownMs = 4000.0;

    public enum QosAction
    {
        None = 0,
        Release = 1,
        Restore = 2,
    }

    public static bool IsWithinPcStallCooldown(
        long nowTick,
        long lastPcStallTick,
        long frequency,
        double cooldownMs = DefaultPcStallCooldownMs)
    {
        if (lastPcStallTick <= 0 || frequency <= 0) return false;
        var elapsedMs = (nowTick - lastPcStallTick) * 1000.0 / frequency;
        return elapsedMs >= 0.0 && elapsedMs < cooldownMs;
    }

    public static bool ShouldHoldCongestionOnStall(
        bool withinStallCooldown,
        uint lossCount,
        uint fecRepairedDelta,
        long rejectedDelta) =>
        withinStallCooldown && lossCount == 0 && fecRepairedDelta == 0 && rejectedDelta == 0;

    /// <summary>
    /// Releases WMM AC_VI only on sustained non-stall congestion and restores it automatically
    /// once the wireless link stays clean and unqueued.
    /// </summary>
    public static QosAction UpdateQosState(
        bool qosDisabled,
        ref int congestionStreak,
        ref int cleanStreak,
        double queueDelayMs,
        double paceScale,
        uint lossCount,
        uint fecRepairedDelta,
        long rejectedDelta,
        bool holdCongestion)
    {
        if (qosDisabled)
        {
            congestionStreak = 0;
            if (!holdCongestion && queueDelayMs < 8.0 && lossCount == 0 && fecRepairedDelta == 0 && rejectedDelta == 0)
            {
                cleanStreak++;
                if (cleanStreak >= QosRestoreCleanStreakThreshold)
                {
                    cleanStreak = 0;
                    return QosAction.Restore;
                }
            }
            else
            {
                cleanStreak = 0;
            }
            return QosAction.None;
        }

        cleanStreak = 0;
        if (!holdCongestion && (queueDelayMs >= 20.0 || rejectedDelta > 0) && (paceScale >= 1.0 || lossCount > 0))
        {
            congestionStreak++;
            if (congestionStreak >= QosReleaseStreakThreshold)
            {
                congestionStreak = 0;
                return QosAction.Release;
            }
        }
        else if (queueDelayMs < 10.0 && lossCount == 0 && rejectedDelta == 0)
        {
            congestionStreak = 0;
        }
        return QosAction.None;
    }

    /// <summary>
    /// Adaptive WMM QoS (<c>AC_VI</c> vs <c>AC_BE</c>) prober timed in wall-clock seconds
    /// (immune to 10–30 Hz adaptive feedback cadence): when sustained zero-loss queue delay
    /// exceeds <c>0.35 * period_ms</c> for 2.5 s under <c>AC_VI</c>, probes <c>AC_BE</c> for 5.0 s,
    /// keeps <c>AC_BE</c> on >= 8% <c>rxSpan</c> improvement (or restores <c>AC_VI</c>), and allows
    /// re-probing after a 60 s cooldown if link conditions change.
    /// </summary>
    public struct WmmQosProber
    {
        private double _highDelayStartSec;
        private double _probeStartSec;
        private double _cooldownUntilSec;
        private double _beforeRxSpanMs;
        private double _probeRxSpanSum;
        private int _probeRxSpanCount;
        private bool _probing;
        private bool _latchedAcBe;

        public bool IsProbing => _probing;
        public bool InCooldown(double nowSec) => _cooldownUntilSec > 0.0 && nowSec < _cooldownUntilSec;
        public bool LatchedAcBe => _latchedAcBe;

        public void Reset()
        {
            _highDelayStartSec = 0.0;
            _probeStartSec = 0.0;
            _cooldownUntilSec = 0.0;
            _beforeRxSpanMs = 0.0;
            _probeRxSpanSum = 0.0;
            _probeRxSpanCount = 0;
            _probing = false;
            _latchedAcBe = false;
        }

        public QosAction Step(
            double nowSec,
            bool qosDisabled,
            double queueDelayMs,
            double framePeriodMs,
            uint lossCount,
            bool holdCongestion,
            double emaRxSpanMs,
            double sampleRxSpanMs)
        {
            if (framePeriodMs <= 0.0 || !double.IsFinite(nowSec))
                return QosAction.None;

            if (_probing)
            {
                if (sampleRxSpanMs > 0.0 && double.IsFinite(sampleRxSpanMs))
                {
                    _probeRxSpanSum += sampleRxSpanMs;
                    _probeRxSpanCount++;
                }
                if (nowSec - _probeStartSec >= 5.0)
                {
                    var afterSpan = _probeRxSpanCount > 0 ? (_probeRxSpanSum / _probeRxSpanCount) : emaRxSpanMs;
                    _probing = false;
                    _cooldownUntilSec = nowSec + 60.0;
                    if (_beforeRxSpanMs > 0.5 && afterSpan > 0.0 && afterSpan < _beforeRxSpanMs * 0.92)
                    {
                        _latchedAcBe = true;
                        return QosAction.None; // keep AC_BE
                    }
                    _latchedAcBe = false;
                    return QosAction.Restore; // restore AC_VI
                }
                return QosAction.None;
            }

            if (InCooldown(nowSec) || qosDisabled || holdCongestion || lossCount > 0)
            {
                _highDelayStartSec = 0.0;
                return QosAction.None;
            }

            if (queueDelayMs > framePeriodMs * 0.35 && emaRxSpanMs > 0.5)
            {
                if (_highDelayStartSec <= 0.0)
                    _highDelayStartSec = nowSec;
                if (nowSec - _highDelayStartSec >= 2.5)
                {
                    _highDelayStartSec = 0.0;
                    _probing = true;
                    _probeStartSec = nowSec;
                    _beforeRxSpanMs = emaRxSpanMs;
                    _probeRxSpanSum = 0.0;
                    _probeRxSpanCount = 0;
                    return QosAction.Release; // probe AC_BE
                }
            }
            else
            {
                _highDelayStartSec = 0.0;
            }
            return QosAction.None;
        }
    }

    /// <summary>
    /// Allocates a single view's pacing duration within a shared frame-wide deadline so
    /// multi-view foveated frames never stack multiple per-view pacing delays past the frame budget.
    /// </summary>
    public static long ComputeRemainingFramePaceTicks(
        long frameDeadlineTick,
        long nowTick,
        int viewDatagrams,
        int remainingFrameDatagrams)
    {
        if (viewDatagrams <= 4 || remainingFrameDatagrams <= 0 || frameDeadlineTick <= nowTick)
            return 0L;
        var remainingBudget = frameDeadlineTick - nowTick;
        var share = Math.Clamp((double)viewDatagrams / remainingFrameDatagrams, 0.0, 1.0);
        return Math.Max(0L, (long)(remainingBudget * share));
    }

    public const double MotionDeadzoneRadPerSec = 1.00;
    public const double MotionMaxTurnRadPerSec = 4.50;
    public const double MotionCleanMinScale = 0.88;
    public const double MotionMinScale = 0.65;        // closed-loop pressure floor (clean turns stay at 0.88)
    public const double MotionSectorMinScale = 0.68;  // closed-loop blind-spot sector floor
    public const double MotionAttackTauSec = 0.025;
    public const double MotionReleaseTauSec = 0.055;
    public const double MotionFloorMbps = 120.0;
    public const int YawRfSectorCount = 8;

    /// <summary>
    /// Computes the instantaneous bitrate multiplier [minScale..1.00] from headset angular speed (rad/s).
    /// Stationary and small fixation movements stay at 1.00; fast head turns taper smoothly down to
    /// <paramref name="minScale"/>.
    /// </summary>
    public static double ComputeMotionBitrateTargetScale(
        double angularSpeedRadPerSec,
        double minScale = MotionCleanMinScale)
    {
        var floor = Math.Clamp(minScale, MotionMinScale, 1.0);
        if (!double.IsFinite(angularSpeedRadPerSec) || angularSpeedRadPerSec <= MotionDeadzoneRadPerSec)
            return 1.0;
        if (angularSpeedRadPerSec >= MotionMaxTurnRadPerSec)
            return floor;
        var t = (angularSpeedRadPerSec - MotionDeadzoneRadPerSec) / (MotionMaxTurnRadPerSec - MotionDeadzoneRadPerSec);
        var smooth = t * t * (3.0 - 2.0 * t);
        return 1.0 - (1.0 - floor) * smooth;
    }

    /// <summary>
    /// Closed-loop update for the proactive motion floor: stays light (<see cref="MotionCleanMinScale"/>)
    /// when turns are clean, deepens toward <see cref="MotionMinScale"/> when turns coincide with Wi-Fi
    /// queue spikes/repeats/loss, and gradually relaxes back up after sustained clean feedback.
    /// </summary>
    public static double UpdateAdaptiveMotionFloor(
        double proactiveFloor,
        ref int cleanFeedbackStreak,
        bool turningOrRecentTurn,
        double queueDelayMs,
        uint lossCount,
        uint clientRepeatsDelta,
        bool holdCongestion)
    {
        var floor = Math.Clamp(proactiveFloor, MotionMinScale, MotionCleanMinScale);
        if (holdCongestion)
            return floor;

        var severePressure = queueDelayMs >= 30.0 || lossCount > 0 || clientRepeatsDelta >= 2;
        var mildPressure = queueDelayMs >= 12.0 || clientRepeatsDelta > 0;
        if (turningOrRecentTurn && (severePressure || mildPressure))
        {
            cleanFeedbackStreak = 0;
            // Step down gently (-0.08 instead of -0.15) so a single brief 6 GHz shadow dip
            // doesn't immediately slam the floor to MotionMinScale.
            var step = severePressure ? 0.08 : 0.05;
            return Math.Max(MotionMinScale, floor - step);
        }

        if (queueDelayMs < 8.0 && lossCount == 0 && clientRepeatsDelta == 0)
        {
            if (floor < MotionCleanMinScale)
            {
                cleanFeedbackStreak++;
                // Recover after ~4.5 s of clean feedback (45 ticks instead of 150)
                // in +0.04 steps (instead of +0.02) so clean turns return to full quality quickly.
                if (cleanFeedbackStreak >= 45)
                {
                    cleanFeedbackStreak = 25; // relax +0.04 every ~2 s after 4.5 s clean
                    return Math.Min(MotionCleanMinScale, floor + 0.04);
                }
            }
            else
            {
                cleanFeedbackStreak = 0;
            }
        }
        else if (mildPressure)
        {
            cleanFeedbackStreak = 0;
        }
        return floor;
    }

    /// <summary>
    /// Computes an instantaneous active turn floor from live queue delay so even the very first
    /// orientation dip drains the Wi-Fi queue before hitting 50+ ms stalls.
    /// </summary>
    public static double ComputePressureMotionFloor(double proactiveFloor, double queueDelayMs)
    {
        var baseFloor = Math.Clamp(proactiveFloor, MotionMinScale, MotionCleanMinScale);
        if (!double.IsFinite(queueDelayMs) || queueDelayMs <= 12.0)
            return baseFloor;
        var t = Math.Clamp((queueDelayMs - 12.0) / 23.0, 0.0, 1.0); // 12..35 ms -> baseFloor..MotionMinScale
        return baseFloor - (baseFloor - MotionMinScale) * t;
    }

    /// <summary>
    /// Asymmetric attack/release envelope for velocity-based bitrate scaling: reacts rapidly when a
    /// head turn or RF-sector dip begins and recovers smoothly once the head settles.
    /// </summary>
    public static double UpdateMotionBitrateScale(
        double currentScale,
        double angularSpeedRadPerSec,
        double dtSec,
        double effectiveMinScale = MotionCleanMinScale,
        double sectorScale = 1.0)
    {
        var current = Math.Clamp(currentScale, MotionMinScale, 1.0);
        var turnTarget = ComputeMotionBitrateTargetScale(angularSpeedRadPerSec, effectiveMinScale);
        var clampedSector = double.IsFinite(sectorScale) ? Math.Clamp(sectorScale, MotionSectorMinScale, 1.0) : 1.0;
        var target = Math.Min(turnTarget, clampedSector);
        var dt = Math.Clamp(dtSec, 0.001, 0.100);
        var tau = target < current ? MotionAttackTauSec : MotionReleaseTauSec;
        var alpha = 1.0 - Math.Exp(-dt / tau);
        return Math.Clamp(current + (target - current) * alpha, MotionMinScale, 1.0);
    }

    /// <summary>
    /// Extracts head yaw in radians [-pi, pi] from an OpenXR right-handed Y-up quaternion.
    /// </summary>
    public static double ExtractYawRad(float qx, float qy, float qz, float qw)
    {
        double siny = 2.0 * (qw * qy + qx * qz);
        double cosy = 1.0 - 2.0 * (qx * qx + qy * qy);
        if (!double.IsFinite(siny) || !double.IsFinite(cosy))
            return 0.0;
        return Math.Atan2(siny, cosy);
    }

    /// <summary>
    /// Maps yaw in radians to an 8-sector ring index [0..7] (45 degrees per sector).
    /// </summary>
    public static int YawToSector(double yawRad)
    {
        if (!double.IsFinite(yawRad)) return 0;
        const double twoPi = Math.PI * 2.0;
        var wrapped = ((yawRad + Math.PI) % twoPi + twoPi) % twoPi;
        var idx = (int)Math.Floor(wrapped / (twoPi / YawRfSectorCount));
        return Math.Clamp(idx, 0, YawRfSectorCount - 1);
    }

    /// <summary>
    /// Lightweight 8-sector yaw RF quality map: tracks EWMA Wi-Fi queue delay per facing direction
    /// (with slow passive decay) so turning toward an occluded/beamforming-dip direction proactively
    /// trims bitrate while clean directions stay near 1.00x.
    /// </summary>
    public sealed class YawRfMap
    {
        private readonly double[] _sectorDelayMs = new double[YawRfSectorCount];

        public void Reset() => Array.Clear(_sectorDelayMs);

        public double GetSectorDelayMs(int sector) =>
            _sectorDelayMs[Math.Clamp(sector, 0, YawRfSectorCount - 1)];

        public void RecordFeedback(
            double yawRad,
            double queueDelayMs,
            uint lossCount,
            uint clientRepeatsDelta,
            bool holdCongestion)
        {
            // Passive decay across all sectors (~0.995 per 100 ms => half-life ~14 s) so stale
            // orientation dips fade automatically if the user moves or rotates their playspace.
            for (var i = 0; i < _sectorDelayMs.Length; i++)
                _sectorDelayMs[i] *= 0.995;

            if (holdCongestion || !double.IsFinite(queueDelayMs))
                return;

            var sector = YawToSector(yawRad);
            var sampleMs = Math.Max(0.0, queueDelayMs);
            if (lossCount > 0 || clientRepeatsDelta > 0)
                sampleMs = Math.Max(sampleMs, 22.0) + Math.Min(20.0, (lossCount + clientRepeatsDelta) * 5.0);

            var cur = _sectorDelayMs[sector];
            var alpha = sampleMs > cur ? 0.28 : 0.08;
            _sectorDelayMs[sector] = cur + (sampleMs - cur) * alpha;
        }

        public double ComputeSectorScale(double yawRad, double angularYawVelRadPerSec)
        {
            var curSector = YawToSector(yawRad);
            var predYaw = yawRad + (double.IsFinite(angularYawVelRadPerSec)
                ? Math.Clamp(angularYawVelRadPerSec, -8.0, 8.0) * 0.12
                : 0.0);
            var predSector = YawToSector(predYaw);
            var worstDelayMs = Math.Max(_sectorDelayMs[curSector], _sectorDelayMs[predSector]);
            if (worstDelayMs <= 10.0)
                return 1.0;
            var t = Math.Clamp((worstDelayMs - 10.0) / 25.0, 0.0, 1.0); // 10..35 ms -> 1.00..MotionSectorMinScale
            return 1.0 - (1.0 - MotionSectorMinScale) * t;
        }
    }

    public const double DynamicPeriphTargetBpp = 0.34;
    public const double DynamicPeriphMinScale = 0.25;
    public const double DynamicPeriphStepSize = 0.05;
    public const double DynamicPeriphStepDownHoldSec = 2.0;
    public const double DynamicPeriphStepUpHoldSec = 12.0;
    public const double DynamicPeriphCooldownSec = 4.0;

    /// <summary>
    /// Computes the quantized peripheral scale (in 0.05 steps, clamped to [0.25, userMaxScale])
    /// that keeps total coded pixels at or above <see cref="DynamicPeriphTargetBpp"/> bits/pixel
    /// for the current ABR base bitrate so lower bitrates stay sharp instead of starving bpp.
    /// </summary>
    /// <summary>
    /// Latched escalation for headset GPU decode saturation: escalates up to 3 peripheral scale
    /// steps while sustained GPU decode exceeds budget, latches for 5 s to prevent 14 s limit-cycling,
    /// and clears only after 12 s of clean zero-decode-repeat operation.
    /// </summary>
    public static void UpdateDecodeSaturationLatch(
        ref int escalationSteps,
        ref double cleanHoldSec,
        double emaGpuDecodeMs,
        uint decodeRepeats,
        double periodMs,
        double dtSec,
        double emaGpuDrawMs = 0.0)
    {
        var safePeriod = periodMs > 0.0 ? periodMs : 12.5;
        var dt = Math.Clamp(dtSec, 0.0, 0.25);
        var validDec = double.IsFinite(emaGpuDecodeMs) && emaGpuDecodeMs > 0.0;
        var validDraw = double.IsFinite(emaGpuDrawMs) && emaGpuDrawMs > 0.0;
        var totalGpuFrac = ((validDec ? emaGpuDecodeMs : 0.0) + (validDraw ? emaGpuDrawMs : 0.0)) / safePeriod;
        var saturated = (validDec && ((emaGpuDecodeMs > safePeriod * 0.55 && decodeRepeats > 0) || emaGpuDecodeMs > safePeriod * 0.72)) ||
                        totalGpuFrac > 0.78 ||
                        (totalGpuFrac > 0.65 && decodeRepeats > 0);
        if (saturated)
        {
            cleanHoldSec = 0.0;
            if (escalationSteps < 3)
                escalationSteps++;
        }
        else if (escalationSteps > 0 && decodeRepeats == 0 &&
                 (!validDec || emaGpuDecodeMs <= safePeriod * 0.52) &&
                 totalGpuFrac <= 0.62)
        {
            cleanHoldSec += dt;
            if (cleanHoldSec >= DynamicPeriphStepUpHoldSec)
            {
                escalationSteps--;
                cleanHoldSec = 0.0;
            }
        }
        else if (decodeRepeats > 0)
        {
            cleanHoldSec = 0.0;
        }
    }

    /// <summary>
    /// Wall-clock headset GPU overload governor: triggers after >= 1.5 s of sustained GPU pressure
    /// (<c>(gpu_dec + gpu_draw) / period &gt; 0.58</c>, <c>gpu_dec &gt; 0.42 * period</c>, or
    /// <c>wait_period_ratio &gt; 1.15</c>) to step <c>Focus 4:4:4 -&gt; 4:2:0</c>, latches the failed
    /// Focus pixel count to prevent 13-second stutter loops, and recovers after >= 8.0 s of clean
    /// headroom once Focus resolution is strictly below the failed pixel count (or user resets chroma).
    /// </summary>
    public enum ClientGpuGovernorAction
    {
        None = 0,
        StepDownChroma444,
        StepDownFocusMultiplier,
        EscalatePeripheral,
        RestoreChroma444,
        RestoreFocusMultiplier,
        ClearPeripheralEscalation,
        StepDownCdf97,
        RestoreCdf97
    }

    public struct ClientGpuGovernor
    {
        public const double StartupGraceSec = 8.0;
        public const double PostResizeGraceSec = 3.0;
        public const double FocusRestoreCleanHoldSec = 5.0;

        private bool _sessionStarted;
        private double _graceUntilSec;
        private double _overloadStartSec;
        private double _cleanStartSec;
        private long _failed444FocusPixels;
        private long _failed420FocusPixels;
        private long _failedCdf97FocusPixels;
        private double _focusMultiplierCap;
        private long _lastHealthyFocusPixels;
        private long _candidateHealthyPixels;
        private double _candidateHealthyStartSec;
        private double _lastStepDownSec;
        public bool Overloaded { get; private set; }
        public bool Cdf97Overloaded { get; private set; }
        public bool PeriphEscalationActive { get; private set; }
        public ClientGpuGovernorAction LastAction { get; private set; }
        public long Failed444FocusPixels => _failed444FocusPixels > 0 ? _failed444FocusPixels : long.MaxValue;
        public long Failed420FocusPixels => _failed420FocusPixels > 0 ? _failed420FocusPixels : long.MaxValue;
        public long FailedCdf97FocusPixels => _failedCdf97FocusPixels > 0 ? _failedCdf97FocusPixels : long.MaxValue;
        public long LastHealthyFocusPixels => _lastHealthyFocusPixels;
        public double FocusMultiplierCap => _focusMultiplierCap > 0.0 ? _focusMultiplierCap : double.PositiveInfinity;

        public void Reset()
        {
            _sessionStarted = false;
            _graceUntilSec = 0.0;
            _overloadStartSec = 0.0;
            _cleanStartSec = 0.0;
            _failed444FocusPixels = long.MaxValue;
            _failed420FocusPixels = long.MaxValue;
            _failedCdf97FocusPixels = long.MaxValue;
            _focusMultiplierCap = 0.0;
            _lastHealthyFocusPixels = 0;
            _candidateHealthyPixels = 0;
            _candidateHealthyStartSec = 0.0;
            _lastStepDownSec = 0.0;
            Overloaded = false;
            Cdf97Overloaded = false;
            PeriphEscalationActive = false;
            LastAction = ClientGpuGovernorAction.None;
        }

        public void Reset(double nowSec)
        {
            Reset();
            if (double.IsFinite(nowSec))
            {
                _sessionStarted = true;
                _graceUntilSec = nowSec + StartupGraceSec;
            }
        }

        public void NotifyResize(double nowSec)
        {
            if (!double.IsFinite(nowSec))
                return;
            _overloadStartSec = 0.0;
            _cleanStartSec = 0.0;
            var until = nowSec + PostResizeGraceSec;
            if (until > _graceUntilSec)
                _graceUntilSec = until;
        }

        public void ResetFocusMultiplierCap()
        {
            _overloadStartSec = 0.0;
            _cleanStartSec = 0.0;
            _failed420FocusPixels = long.MaxValue;
            _focusMultiplierCap = 0.0;
            PeriphEscalationActive = false;
            LastAction = ClientGpuGovernorAction.None;
        }

        public void ResetCdf97Fallback()
        {
            _overloadStartSec = 0.0;
            _cleanStartSec = 0.0;
            _failedCdf97FocusPixels = long.MaxValue;
            Cdf97Overloaded = false;
            LastAction = ClientGpuGovernorAction.None;
        }

        public bool Step(
            double nowSec,
            double emaGpuDecodeMs,
            double emaGpuDrawMs,
            double waitPeriodRatio,
            double framePeriodMs,
            long focusPixels = 0,
            bool focusCurrently444 = true,
            double currentFocusMultiplier = 1.0,
            double requestedFocusMultiplier = 1.0,
            bool focusCurrentlyCdf97 = false)
        {
            LastAction = ClientGpuGovernorAction.None;
            if (framePeriodMs <= 0.0 || !double.IsFinite(nowSec))
                return Overloaded;

            if (!_sessionStarted)
            {
                _sessionStarted = true;
                _graceUntilSec = nowSec + StartupGraceSec;
            }
            if (nowSec < _graceUntilSec)
            {
                _overloadStartSec = 0.0;
                return Overloaded;
            }

            var dec = (double.IsFinite(emaGpuDecodeMs) && emaGpuDecodeMs > 0.0) ? emaGpuDecodeMs : 0.0;
            var draw = (double.IsFinite(emaGpuDrawMs) && emaGpuDrawMs > 0.0) ? emaGpuDrawMs : 0.0;
            var totalFrac = (dec + draw) / framePeriodMs;
            var ratio = (double.IsFinite(waitPeriodRatio) && waitPeriodRatio > 0.0) ? waitPeriodRatio : 1.0;

            // Client reports gpu_decode_busy_ms() (non-overlapping union of all 4 split-decode submits per frame),
            // which runs partly in parallel with packet arrival before present/draw. Thresholds are calibrated
            // for full-frame busy_ms + draw_ms so healthy 90 Hz headsets (wait ~ 1.00x) are not falsely clamped.
            var gpuTimestampsAvailable = (dec > 0.0) || (draw > 0.0);
            var hasCdf97GpuPressure = !gpuTimestampsAvailable || (dec > framePeriodMs * 0.50) || (totalFrac > 0.84);
            var isOverloadedNow = (totalFrac > 0.92) || (dec > framePeriodMs * 0.62) || (ratio > 1.15);
            var isCleanNow = (totalFrac <= 0.68) && (dec <= framePeriodMs * 0.48) && (ratio <= 1.05);
            var isHealthyForBudget = (totalFrac <= 0.88) && (ratio <= 1.05);

            if (isHealthyForBudget && focusPixels > 0)
            {
                if (_candidateHealthyPixels > 0 &&
                    Math.Abs(focusPixels - _candidateHealthyPixels) <= _candidateHealthyPixels * 0.05)
                {
                    if (_candidateHealthyStartSec <= 0.0) _candidateHealthyStartSec = nowSec;
                    if (nowSec - _candidateHealthyStartSec >= 4.0)
                    {
                        _lastHealthyFocusPixels = Math.Max(_lastHealthyFocusPixels, focusPixels);
                    }
                }
                else
                {
                    _candidateHealthyPixels = focusPixels;
                    _candidateHealthyStartSec = nowSec;
                }
            }
            else
            {
                _candidateHealthyPixels = 0;
                _candidateHealthyStartSec = 0.0;
            }

            if (isOverloadedNow)
            {
                _cleanStartSec = 0.0;
                if (_overloadStartSec <= 0.0) _overloadStartSec = nowSec;
                if (nowSec - _overloadStartSec >= 2.5)
                {
                    _overloadStartSec = 0.0;
                    if (focusCurrentlyCdf97 && !Cdf97Overloaded)
                    {
                        // Only drop CDF 9/7 when GPU timestamps confirm real decode/draw pressure
                        // (or are unavailable); pure Wi-Fi RTT stalls (ratio > 1.15 with low GPU load)
                        // must not falsely knock compact Focus tiles off CDF 9/7 or cascade into FocusMultiplier.
                        if (!hasCdf97GpuPressure)
                            return Overloaded;

                        // Step 1a: Drop Focus CDF 9/7 -> band-packed CDF 5/3 first (cuts wide-focus mobile GPU decode
                        // by ~4-6x with zero resolution or chroma loss) and latch the failed focus pixel count.
                        Cdf97Overloaded = true;
                        if (focusPixels > 0)
                        {
                            var prev = _failedCdf97FocusPixels > 0 ? _failedCdf97FocusPixels : long.MaxValue;
                            _failedCdf97FocusPixels = Math.Min(prev, focusPixels);
                        }
                        _lastStepDownSec = nowSec;
                        LastAction = ClientGpuGovernorAction.StepDownCdf97;
                    }
                    else if (focusCurrently444 && !Overloaded)
                    {
                        // Step 1b: Drop 4:4:4 -> 4:2:0 (cuts focus GPU decode ~45%) and latch failed pixel count.
                        Overloaded = true;
                        if (focusPixels > 0)
                        {
                            var prev = _failed444FocusPixels > 0 ? _failed444FocusPixels : long.MaxValue;
                            _failed444FocusPixels = Math.Min(prev, focusPixels);
                        }
                        _lastStepDownSec = nowSec;
                        LastAction = ClientGpuGovernorAction.StepDownChroma444;
                    }
                    else
                    {
                        // Enforce 3.0 s cooldown so residual resize stalls in feedback don't cascade.
                        if (_lastStepDownSec > 0.0 && (nowSec - _lastStepDownSec) < 3.0)
                            return Overloaded;

                        // Step 2: Already on 4:2:0 — jump proportionally in one step based on load &
                        // LastHealthyFocusPixels so any mobile SoC stabilizes without 5 cascading notches.
                        if (focusPixels > 0)
                        {
                            var prev420 = _failed420FocusPixels > 0 ? _failed420FocusPixels : long.MaxValue;
                            _failed420FocusPixels = Math.Min(prev420, focusPixels);
                        }
                        var effMult = double.IsFinite(currentFocusMultiplier) && currentFocusMultiplier > 0.0
                            ? currentFocusMultiplier
                            : 1.0;
                        if (effMult > 0.60 + 1e-3)
                        {
                            const double HealthyCeiling = 0.72;
                            var actualLoad = Math.Max(totalFrac, ratio);
                            var loadScale = actualLoad > HealthyCeiling
                                ? Math.Sqrt(HealthyCeiling / actualLoad)
                                : 0.90;
                            var proposedMult = effMult * loadScale;
                            if (_lastHealthyFocusPixels > 0 && focusPixels > _lastHealthyFocusPixels)
                            {
                                var healthyMult = effMult * Math.Sqrt((double)_lastHealthyFocusPixels / focusPixels);
                                proposedMult = Math.Min(proposedMult, healthyMult);
                            }
                            proposedMult = Math.Min(proposedMult, effMult - 0.10);
                            var nextMult = Math.Clamp(Math.Floor(proposedMult / 0.05) * 0.05, 0.60, effMult);
                            if (nextMult < effMult - 1e-4)
                            {
                                var curCap = _focusMultiplierCap > 0.0 ? _focusMultiplierCap : double.PositiveInfinity;
                                _focusMultiplierCap = Math.Min(curCap, nextMult);
                                _lastStepDownSec = nowSec;
                                LastAction = ClientGpuGovernorAction.StepDownFocusMultiplier;
                                return Overloaded;
                            }
                        }
                        if (!PeriphEscalationActive)
                        {
                            // Step 3: FocusMultiplier already at floor — escalate peripheral scale step-down.
                            PeriphEscalationActive = true;
                            _lastStepDownSec = nowSec;
                            LastAction = ClientGpuGovernorAction.EscalatePeripheral;
                        }
                    }
                }
            }
            else
            {
                _overloadStartSec = 0.0;
                var failed420Limit = _failed420FocusPixels > 0 ? _failed420FocusPixels : long.MaxValue;
                var failed444Limit = _failed444FocusPixels > 0 ? _failed444FocusPixels : long.MaxValue;
                var failedCdf97Limit = _failedCdf97FocusPixels > 0 ? _failedCdf97FocusPixels : long.MaxValue;
                var canRestoreFocus = !PeriphEscalationActive &&
                                      _focusMultiplierCap > 0.0 &&
                                      _focusMultiplierCap < requestedFocusMultiplier - 1e-3 &&
                                      (focusPixels <= 0 || focusPixels < failed420Limit);
                var canRestore444 = Overloaded && (focusPixels <= 0 || focusPixels < failed444Limit);
                var canRestoreCdf97 = Cdf97Overloaded && (focusPixels <= 0 || focusPixels < failedCdf97Limit);
                var hasActiveStepDown = PeriphEscalationActive ||
                                        canRestoreFocus ||
                                        canRestore444 ||
                                        canRestoreCdf97;
                var isFocusRestoreCleanNow = (totalFrac <= 0.62) && (ratio <= 1.08);
                var cleanEnough = canRestoreFocus ? isFocusRestoreCleanNow : isCleanNow;
                var requiredCleanHoldSec = canRestoreFocus ? FocusRestoreCleanHoldSec : 8.0;
                if (hasActiveStepDown && cleanEnough)
                {
                    if (_cleanStartSec <= 0.0) _cleanStartSec = nowSec;
                    if (nowSec - _cleanStartSec >= requiredCleanHoldSec)
                    {
                        _cleanStartSec = 0.0;
                        if (PeriphEscalationActive)
                        {
                            PeriphEscalationActive = false;
                            LastAction = ClientGpuGovernorAction.ClearPeripheralEscalation;
                        }
                        else if (canRestoreFocus)
                        {
                            var restored = Math.Min(requestedFocusMultiplier, Math.Round(_focusMultiplierCap + 0.10, 2));
                            _focusMultiplierCap = restored >= requestedFocusMultiplier - 1e-3 ? 0.0 : restored;
                            LastAction = ClientGpuGovernorAction.RestoreFocusMultiplier;
                        }
                        else if (canRestore444)
                        {
                            Overloaded = false;
                            LastAction = ClientGpuGovernorAction.RestoreChroma444;
                        }
                        else if (canRestoreCdf97)
                        {
                            Cdf97Overloaded = false;
                            LastAction = ClientGpuGovernorAction.RestoreCdf97;
                        }
                    }
                }
                else
                {
                    _cleanStartSec = 0.0;
                }
            }
            return Overloaded;
        }
    }

    /// <summary>
    /// Gently re-anchors <paramref name="minFeedbackRttMs"/> only when it sits far above the
    /// expected queue-free full-frame floor (idle 100-byte ping + baseline frame serialization/RX
    /// overhead). Never drags <paramref name="minFeedbackRttMs"/> down to a bare idle ping.
    /// </summary>
    public static double ReanchorMinFeedbackRttMs(
        double minFeedbackRttMs,
        double pingMinRttMs,
        double framePeriodMs,
        uint lossCount)
    {
        if (lossCount > 0 || !double.IsFinite(pingMinRttMs) || pingMinRttMs <= 0.5 || !double.IsFinite(minFeedbackRttMs))
            return minFeedbackRttMs;
        var safePeriod = framePeriodMs > 0.0 ? framePeriodMs : 12.5;
        var expectedFrameFloorMs = pingMinRttMs + Math.Max(2.5, safePeriod * 0.25);
        if (minFeedbackRttMs > expectedFrameFloorMs + 0.5)
            return minFeedbackRttMs * 0.92 + expectedFrameFloorMs * 0.08;
        return minFeedbackRttMs;
    }

    public static double ComputeTargetDynamicPeripheralScale(
        double baseMbps,
        double fecHeadroom,
        int targetFps,
        int eyeWidth,
        int eyeHeight,
        int focusWidth,
        int focusHeight,
        double userMaxScale,
        double gpuDecodeMs = 0.0,
        uint decodeRepeats = 0,
        int decodeEscalationSteps = 0,
        double gpuEncodeMs = 0.0)
    {
        var maxScale = Math.Clamp(userMaxScale, PyrolinkVR.Video.ViewSplitSettings.MinPeripheralScale, 1.0);
        var effectiveMinScale = Math.Min(DynamicPeriphMinScale, maxScale);
        if (!double.IsFinite(baseMbps) || baseMbps <= 0.0 || targetFps <= 0 || eyeWidth <= 0 || eyeHeight <= 0)
            return maxScale;

        var effHeadroom = Math.Clamp(fecHeadroom, 0.5, 1.0);
        var bitsPerFrame = baseMbps * 1_000_000.0 * effHeadroom / targetFps;
        var maxTotalPixels = bitsPerFrame / DynamicPeriphTargetBpp;
        var focusPixelsPerEye = Math.Max(0.0, (double)focusWidth * focusHeight);
        var periphBudgetPixelsPerEye = maxTotalPixels * 0.5 - focusPixelsPerEye;
        var eyePixels = (double)eyeWidth * eyeHeight;
        double bppTarget;
        if (periphBudgetPixelsPerEye <= 0.0)
        {
            bppTarget = effectiveMinScale;
        }
        else
        {
            var idealScale = Math.Sqrt(periphBudgetPixelsPerEye / eyePixels);
            if (idealScale >= maxScale)
                bppTarget = maxScale;
            else
                bppTarget = Math.Clamp(Math.Round(Math.Round(idealScale / DynamicPeriphStepSize) * DynamicPeriphStepSize, 2), effectiveMinScale, maxScale);
        }

        // Close both the headset GPU decode-time loop and the PC GPU encode-time loop.
        var periodMs = 1000.0 / Math.Max(30, targetFps);
        var decodeSteps = Math.Clamp(decodeEscalationSteps, 0, 3);
        if (decodeSteps == 0 && double.IsFinite(gpuDecodeMs) && gpuDecodeMs > 0.0 &&
            ((gpuDecodeMs > periodMs * 0.58 && decodeRepeats > 0) || gpuDecodeMs > periodMs * 0.72))
        {
            decodeSteps = 1;
        }
        var encodeSteps = 0;
        if (double.IsFinite(gpuEncodeMs) && gpuEncodeMs > 0.0)
        {
            if (gpuEncodeMs > periodMs * 0.78)
                encodeSteps = 2;
            else if (gpuEncodeMs > periodMs * 0.55)
                encodeSteps = 1;
        }
        var activeSteps = Math.Clamp(Math.Max(decodeSteps, encodeSteps), 0, 3);
        if (activeSteps > 0)
        {
            var loadCap = Math.Round(Math.Max(effectiveMinScale, bppTarget - activeSteps * DynamicPeriphStepSize), 2);
            return Math.Min(bppTarget, loadCap);
        }
        return bppTarget;
    }

    /// <summary>
    /// Hysteresis and cooldown filter for dynamic peripheral resolution scaling: requires sustained
    /// ABR pressure (2 s) before stepping down and sustained recovery (5 s) before stepping back up,
    /// with a 4 s cooldown between resizes so Vulkan encoders/decoders never thrash.
    /// </summary>
    public static double UpdateDynamicPeripheralScale(
        double currentScale,
        double desiredScale,
        double userMaxScale,
        double dtSec,
        ref double holdTimerSec,
        ref double cooldownSec)
    {
        var maxScale = Math.Clamp(userMaxScale, PyrolinkVR.Video.ViewSplitSettings.MinPeripheralScale, 1.0);
        var effectiveMinScale = Math.Min(DynamicPeriphMinScale, maxScale);
        var cur = Math.Clamp(currentScale, effectiveMinScale, maxScale);
        var desired = Math.Clamp(desiredScale, effectiveMinScale, maxScale);
        var dt = Math.Clamp(dtSec, 0.0, 0.25);

        if (cooldownSec > 0.0)
            cooldownSec = Math.Max(0.0, cooldownSec - dt);

        var delta = desired - cur;
        if (Math.Abs(delta) < DynamicPeriphStepSize * 0.5)
        {
            holdTimerSec = 0.0;
            return cur;
        }

        if (cooldownSec > 0.0)
            return cur;

        if (delta < 0.0)
        {
            // Stepping down: negative holdTimer tracks consecutive down-demand duration.
            holdTimerSec = holdTimerSec < 0.0 ? holdTimerSec - dt : -dt;
            if (-holdTimerSec >= DynamicPeriphStepDownHoldSec)
            {
                holdTimerSec = 0.0;
                cooldownSec = DynamicPeriphCooldownSec;
                return Math.Round(Math.Max(desired, Math.Round((cur - DynamicPeriphStepSize) / DynamicPeriphStepSize) * DynamicPeriphStepSize), 2);
            }
        }
        else
        {
            // Stepping up: positive holdTimer tracks consecutive up-demand duration.
            holdTimerSec = holdTimerSec > 0.0 ? holdTimerSec + dt : dt;
            if (holdTimerSec >= DynamicPeriphStepUpHoldSec)
            {
                holdTimerSec = 0.0;
                cooldownSec = DynamicPeriphCooldownSec;
                return Math.Round(Math.Min(desired, Math.Round((cur + DynamicPeriphStepSize) / DynamicPeriphStepSize) * DynamicPeriphStepSize), 2);
            }
        }
        return cur;
    }

    /// <summary>
    /// Derives default normalized focus crop fractions (X, Y) from per-eye OpenXR FOV radians
    /// so a fixed physical foveal cone (default +/-18 deg) maps consistently across narrow- and wide-FOV headsets.
    /// </summary>
    public static (double FocusX, double FocusY) ComputeOpticsDerivedFocusSection(
        float fovLeftRad,
        float fovRightRad,
        float fovUpRad,
        float fovDownRad,
        double fovealHalfAngleDeg = 18.0)
    {
        if (fovRightRad <= fovLeftRad + 1e-3f || fovUpRad <= fovDownRad + 1e-3f)
            return (0.35, 0.35);
        var halfRad = Math.Clamp(fovealHalfAngleDeg, 8.0, 35.0) * Math.PI / 180.0;
        var spanX = Math.Tan(fovRightRad) - Math.Tan(fovLeftRad);
        var spanY = Math.Tan(fovUpRad) - Math.Tan(fovDownRad);
        if (spanX <= 1e-4 || spanY <= 1e-4)
            return (0.35, 0.35);
        var coneSpan = 2.0 * Math.Tan(halfRad);
        var fx = Math.Clamp(Math.Round((coneSpan / spanX) * 20.0) / 20.0, 0.18, 0.55);
        var fy = Math.Clamp(Math.Round((coneSpan / spanY) * 20.0) / 20.0, 0.18, 0.55);
        return (fx, fy);
    }

    /// <summary>
    /// Tracks smoothed PC GPU encode load with hysteresis so sustained GPU contention can
    /// step down focus chroma (4:4:4 -> 4:2:0) without flapping, while returning an instant
    /// per-frame signal for zero-reallocation peripheral linear-scaler fallback.
    /// </summary>
    public static bool UpdatePcGpuLoadState(
        double sampleEncodeMs,
        double gameGpuMs,
        int targetFps,
        double dtSec,
        ref double encodeEmaMs,
        ref double overloadHoldSec,
        ref double recoveryHoldSec,
        ref bool pcGpuOverloaded)
    {
        var periodMs = 1000.0 / Math.Max(30, targetFps);
        var dt = Math.Clamp(dtSec, 0.0, 0.25);
        if (double.IsFinite(sampleEncodeMs) && sampleEncodeMs > 0.0)
        {
            encodeEmaMs = encodeEmaMs <= 0.0
                ? sampleEncodeMs
                : encodeEmaMs + (sampleEncodeMs - encodeEmaMs) * 0.15;
        }

        // Intentionally gate overload & fast-linear peripheral downscale on encode-path
        // pressure rather than game render time (gameGpuMs), so GPU-bound sims (e.g. DCS at
        // 58-65 FPS) do not suffer cockpit gauge shimmering when the encoder itself is healthy.
        _ = gameGpuMs;
        var encOverloadEnterMs = Math.Max(4.0, periodMs * 0.50);
        var encOverloadExitMs = Math.Max(2.5, periodMs * 0.32);
        var encFastLinearEnterMs = Math.Max(3.5, periodMs * 0.42);
        var highNow = encodeEmaMs > encOverloadEnterMs;
        var cleanNow = encodeEmaMs < encOverloadExitMs;

        if (!pcGpuOverloaded)
        {
            recoveryHoldSec = 0.0;
            if (highNow)
            {
                overloadHoldSec += dt;
                if (overloadHoldSec >= 2.0)
                {
                    pcGpuOverloaded = true;
                    overloadHoldSec = 0.0;
                }
            }
            else
            {
                overloadHoldSec = Math.Max(0.0, overloadHoldSec - dt);
            }
        }
        else
        {
            overloadHoldSec = 0.0;
            if (cleanNow)
            {
                recoveryHoldSec += dt;
                if (recoveryHoldSec >= 10.0)
                {
                    pcGpuOverloaded = false;
                    recoveryHoldSec = 0.0;
                }
            }
            else
            {
                recoveryHoldSec = 0.0;
            }
        }

        // Fast-linear peripheral scaler is zero-cost to toggle per frame, so engage slightly earlier.
        return pcGpuOverloaded || encodeEmaMs > encFastLinearEnterMs;
    }

    /// <summary>
    /// Computes saccade prediction lead time (in seconds) for eye-tracked foveation.
    /// Adapts to actual frame cadence when the game is running below display refresh rate
    /// so the high-resolution focus tile does not trail behind eye movements.
    /// </summary>
    public static double ComputeSaccadeLeadSec(
        int targetFps,
        double effectiveGameMs,
        double smoothedEncodeMs,
        double smoothedNetworkRttMs,
        bool halfRateLocked = false,
        double gazeAgeMs = 0.0)
    {
        var displayPeriodSec = 1.0 / Math.Max(60, targetFps);
        var streamPeriodSec = halfRateLocked ? (displayPeriodSec * 2.0) : displayPeriodSec;
        var gamePeriodSec = double.IsFinite(effectiveGameMs) && effectiveGameMs > 0.0
            ? (effectiveGameMs / 1000.0)
            : streamPeriodSec;
        var effectiveFramePeriodSec = Math.Max(streamPeriodSec, gamePeriodSec);

        var encMs = double.IsFinite(smoothedEncodeMs) ? Math.Max(0.0, smoothedEncodeMs) : 0.0;
        var rttMs = double.IsFinite(smoothedNetworkRttMs) ? Math.Max(0.0, smoothedNetworkRttMs) : 0.0;
        var ageMs = double.IsFinite(gazeAgeMs) ? Math.Clamp(gazeAgeMs, 0.0, 15.0) : 0.0;
        var pipelineSec = (encMs / 1000.0) + (rttMs / 2000.0) + (ageMs / 1000.0);
        var leadSec = (effectiveFramePeriodSec * 1.25) + (pipelineSec * 0.5);

        return Math.Clamp(leadSec, 0.011, halfRateLocked ? 0.048 : 0.032);
    }

    /// <summary>
    /// Decides whether to lock PC frame pacing to half the display refresh rate
    /// (e.g., 45 FPS @ 90 Hz) to eliminate erratic 1-2-1-2 judder when a game
    /// hovers below full refresh rate.
    /// </summary>
    public sealed class HalfRateCadenceController
    {
        private bool _locked;
        private double _aboveThresholdSec;
        private double _belowThresholdSec;

        private const double EngageHoldSec = 1.5;
        private const double DisengageHoldSec = 4.0;

        public bool IsHalfRateLocked => _locked;

        public void Reset()
        {
            _locked = false;
            _aboveThresholdSec = 0.0;
            _belowThresholdSec = 0.0;
        }

        public bool Update(MotionReprojectionMode mode, int targetFps, double effectiveGameMs, double dtSec)
        {
            if (mode == MotionReprojectionMode.Off)
            {
                Reset();
                return false;
            }
            if (mode == MotionReprojectionMode.On)
            {
                _locked = true;
                return true;
            }

            var displayPeriodMs = 1000.0 / Math.Max(60, targetFps);
            var dt = Math.Clamp(dtSec, 0.0, 0.25);

            if (!_locked)
            {
                if (double.IsFinite(effectiveGameMs) && effectiveGameMs > displayPeriodMs * 0.94)
                {
                    _aboveThresholdSec += dt;
                    if (_aboveThresholdSec >= EngageHoldSec)
                    {
                        _locked = true;
                        _aboveThresholdSec = 0.0;
                        _belowThresholdSec = 0.0;
                    }
                }
                else
                {
                    _aboveThresholdSec = Math.Max(0.0, _aboveThresholdSec - dt * 2.0);
                }
            }
            else
            {
                if (double.IsFinite(effectiveGameMs) && effectiveGameMs > 0.0 && effectiveGameMs < displayPeriodMs * 0.72)
                {
                    _belowThresholdSec += dt;
                    if (_belowThresholdSec >= DisengageHoldSec)
                    {
                        _locked = false;
                        _aboveThresholdSec = 0.0;
                        _belowThresholdSec = 0.0;
                    }
                }
                else
                {
                    _belowThresholdSec = Math.Max(0.0, _belowThresholdSec - dt * 2.0);
                }
            }

            return _locked;
        }
    }

    /// <summary>
    /// Budget- and load-conditioned Focus 4:4:4 policy: honors 4:4:4 only when the configured
    /// bitrate can carry full-chroma focus without starving luma detail (>= 320 Mbps) and the
    /// PC GPU is not in sustained encode overload.
    /// </summary>
    public static bool ShouldEnableFocusChroma444(
        bool requestedChroma444,
        double configuredBitrateMbps,
        bool pcGpuOverloaded = false)
        => requestedChroma444 &&
           !pcGpuOverloaded &&
           (!double.IsFinite(configuredBitrateMbps) || configuredBitrateMbps >= 320.0);

    /// <summary>
    /// Applies the motion scale to the base bitrate while respecting the VR quality floor.
    /// </summary>
    public static double ApplyMotionBitrateScale(double baseMbps, double motionScale)
    {
        if (baseMbps <= 0.0) return baseMbps;
        var clampedScale = Math.Clamp(motionScale, MotionMinScale, 1.0);
        return Math.Min(baseMbps, Math.Max(MotionFloorMbps, baseMbps * clampedScale));
    }

    /// <summary>
    /// Resolves effective PC game frame time: prefers SteamVR's reported GPU render time,
    /// except when DX12/OpenXR hook mods (e.g. Luke Ross AER) report only a tiny D3D11
    /// submit-shim GPU time (&lt; 45% of frame period) while actual pose-to-submit age
    /// proves the game is multi-frame stalled (&gt; 1.6x frame period).
    /// </summary>
    public static double ResolveEffectiveGameMs(
        bool hasDriverGameGpuMs,
        double driverGameGpuMs,
        double poseToSubMs,
        double periodMs,
        bool isFullRatePresents = false)
    {
        var safePeriod = periodMs > 0.0 ? periodMs : 12.5;
        if (hasDriverGameGpuMs && double.IsFinite(driverGameGpuMs) && driverGameGpuMs >= 0.0)
        {
            // Frame Generation (e.g. DLSS-FG / OFXR-Bridge / Cyberpunk VR) buffers 2-3 frames
            // asynchronously, producing poseToSubMs of 35-65 ms while driverGameGpuMs is 0.2-2.2 ms
            // on generated frames. When SteamVR reports healthy full-rate delivery (pres<=1, mis=0,
            // drop=0), that poseToSubMs is pipeline latency rather than a GPU stall, so never feed it
            // into HalfRateCadenceController.
            if (!isFullRatePresents &&
                double.IsFinite(poseToSubMs) &&
                poseToSubMs > safePeriod * 1.6 &&
                driverGameGpuMs < safePeriod * 0.45)
            {
                return Math.Min(poseToSubMs, 250.0);
            }
            return driverGameGpuMs;
        }
        if (double.IsFinite(poseToSubMs) && poseToSubMs > 0.0 && poseToSubMs <= 250.0)
            return poseToSubMs;
        return 0.0;
    }

    /// <summary>
    /// Excludes smoothed PC game-render + encode work from client pose delivery RTT so heavier
    /// GPU scenes do not trigger false Wi-Fi congestion, max pacing floors, or WMM teardown.
    /// </summary>
    public static double ComputeAdjustedNetworkRttMs(double feedbackRttMs, double pcRenderPlusEncodeMs)
    {
        if (feedbackRttMs <= 0.0) return 0.0;
        var pcWork = Math.Clamp(pcRenderPlusEncodeMs, 0.0, Math.Max(0.0, feedbackRttMs - 1.0));
        return Math.Max(1.0, feedbackRttMs - pcWork);
    }

    /// <summary>
    /// Updates ABR bitrate from a 10 Hz feedback sample, guarding against startup/loading spikes
    /// and requiring sustained delay (&gt;= 2 consecutive intervals) or loss before cutting.
    /// </summary>
    public static bool UpdateAbrStep(
        RateController rateController,
        ref double minFeedbackRttMs,
        ref int delayStreak,
        ref long lastCutTick,
        long nowTick,
        double elapsedMs,
        float feedbackRttMs,
        uint lossFrames)
    {
        if (feedbackRttMs > 0.0f)
        {
            if (minFeedbackRttMs <= 0.0 || feedbackRttMs < minFeedbackRttMs)
                minFeedbackRttMs = feedbackRttMs;
            else if (lossFrames == 0)
                minFeedbackRttMs += Math.Min(0.15, (feedbackRttMs - minFeedbackRttMs) * 0.01);
            else
                minFeedbackRttMs += 0.02;
        }

        if (elapsedMs < 2500.0)
            return false;

        var queueDelay = feedbackRttMs > 0.0f ? Math.Max(0.0, feedbackRttMs - minFeedbackRttMs) : 0.0;
        if (queueDelay > rateController.DelayThresholdMs)
            delayStreak++;
        else
            delayStreak = 0;

        var delayCongested = delayStreak >= 2;
        var lossCongested = lossFrames >= 2;
        if (queueDelay > rateController.DelayThresholdMs || lossFrames > 0)
        {
            if (!delayCongested && !lossCongested)
                return false;

            // On a zero-loss link, do not spiral bitrate below 75% of MaxBps on moderate
            // RTT baseline shifts alone; reserve deeper cuts for actual loss or severe bloat.
            if (!lossCongested && queueDelay <= rateController.DelayThresholdMs * 1.5 &&
                rateController.CurrentBps <= rateController.MaxBps * 0.75)
            {
                return false;
            }

            var cooldownOk = lastCutTick == 0 ||
                             (nowTick - lastCutTick) * 1000.0 / Stopwatch.Frequency >= 400.0;
            if (!cooldownOk)
                return false;

            var effDelay = delayCongested ? queueDelay : 0.0;
            var lossPct = lossCongested ? Math.Min(100.0, lossFrames * 5.0) : 0.0;
            var prev = rateController.CurrentBps;
            if (rateController.Update(effDelay, lossPct) < prev)
            {
                lastCutTick = nowTick;
                return true;
            }
            return false;
        }

        rateController.Update(queueDelay, 0.0);
        return false;
    }

    /// <summary>
    /// VR airtime- and reprojection-aware ABR step: trims bitrate not only on multi-frame RTT bloat,
    /// but also when Wi-Fi burst span / packet gaps saturate &gt;45% of the frame period alongside
    /// non-stall client reprojection repeats, and holds recovery while airtime remains tight (&gt;= 38%).
    /// </summary>
    public static bool UpdateVrAbrStep(
        RateController rateController,
        ref double minFeedbackRttMs,
        ref int delayStreak,
        ref long lastCutTick,
        long nowTick,
        double elapsedMs,
        float feedbackRttMs,
        uint lossFrames,
        double periodMs,
        uint clientRepeats = 0,
        double rxSpanMs = 0.0,
        double pktGapMaxMs = 0.0,
        bool withinPcStallCooldown = false,
        double meanFrameWireBytes = 0.0,
        double pingMinRttMs = 0.0,
        bool repeatedCutsInWindow = false,
        double lastPlannedPcPaceMs = 0.0,
        bool isWiredTransport = false)
    {
        if (feedbackRttMs > 0.0f)
        {
            if (minFeedbackRttMs <= 0.0 || (elapsedMs < 2500.0 && feedbackRttMs < minFeedbackRttMs))
            {
                minFeedbackRttMs = feedbackRttMs;
            }
            else if (feedbackRttMs < minFeedbackRttMs)
            {
                // Dampen post-warmup single-sample downward plunges (e.g. pcWork EMA lag during
                // scene/pipeline transitions) so one outlier cannot drag minFeedbackRttMs down
                // and manufacture phantom queueDelay on subsequent intervals.
                var drop = minFeedbackRttMs - feedbackRttMs;
                var smoothThreshold = Math.Max(1.0, minFeedbackRttMs * 0.25);
                if (drop <= smoothThreshold)
                    minFeedbackRttMs -= drop * 0.35;
                else
                    minFeedbackRttMs -= Math.Min(0.8, drop * 0.20);
            }
            else if (lossFrames == 0)
            {
                // Cap upward baseline creep at the realistic queue-free full-frame floor so
                // sustained queueing can never drift minFeedbackRttMs up and hide real qDelay.
                var safeFloorPeriod = periodMs > 0.0 ? periodMs : 12.5;
                var expectedFrameFloorMs = (double.IsFinite(pingMinRttMs) && pingMinRttMs > 0.5)
                    ? pingMinRttMs + Math.Max(2.5, safeFloorPeriod * 0.25)
                    : double.MaxValue;
                if (minFeedbackRttMs < expectedFrameFloorMs)
                {
                    var step = Math.Min(0.15, (feedbackRttMs - minFeedbackRttMs) * 0.015);
                    minFeedbackRttMs = Math.Min(expectedFrameFloorMs, minFeedbackRttMs + step);
                }
            }
            else
            {
                var safeFloorPeriod = periodMs > 0.0 ? periodMs : 12.5;
                var expectedFrameFloorMs = (double.IsFinite(pingMinRttMs) && pingMinRttMs > 0.5)
                    ? pingMinRttMs + Math.Max(2.5, safeFloorPeriod * 0.25)
                    : double.MaxValue;
                if (minFeedbackRttMs < expectedFrameFloorMs)
                    minFeedbackRttMs = Math.Min(expectedFrameFloorMs, minFeedbackRttMs + 0.02);
            }
        }
        // Re-anchor baseline against realistic full-frame floor (idle ping + serialization/RX)
        // so early-session queueing cannot bias qDelay without dragging minRtt down to a 100-byte ping.
        minFeedbackRttMs = ReanchorMinFeedbackRttMs(minFeedbackRttMs, pingMinRttMs, periodMs, lossFrames);

        if (elapsedMs < 2500.0)
            return false;

        var safePeriod = periodMs > 0.0 ? periodMs : 12.5;
        var queueDelay = feedbackRttMs > 0.0f ? Math.Max(0.0, feedbackRttMs - minFeedbackRttMs) : 0.0;
        // Scale queue delay trigger proportionally with the headset frame period (<= ~1 display period)
        // so 72/80/90/120 Hz sessions all cut queueing bloat before it spans multiple frames.
        var periodScaledDelayMs = safePeriod * 0.96;
        var effDelayThresholdMs = rateController.DelayThresholdMs > 0.0
            ? Math.Min(rateController.DelayThresholdMs, periodScaledDelayMs)
            : periodScaledDelayMs;
        var moderateQueueDelayMs = safePeriod * 0.48;
        // Subtract deliberate PC pacing before checking airtime saturation so our own
        // pacer never triggers false zero-loss ABR cuts, while still guarding total rxSpan > 85%.
        var effectiveAirSpanMs = Math.Max(0.0, rxSpanMs - Math.Max(0.0, lastPlannedPcPaceMs) * 0.75);
        double airtimeSatFactor = isWiredTransport ? 0.85 : 0.65;
        double airtimeNearFullFactor = isWiredTransport ? 0.90 : 0.72;
        var airtimeSaturated = (effectiveAirSpanMs > safePeriod * airtimeSatFactor) || (rxSpanMs > safePeriod * 0.85);
        var airtimeNearFull = (effectiveAirSpanMs >= safePeriod * airtimeNearFullFactor) || (rxSpanMs >= safePeriod * 0.88);
        var clientRepeatingFromLoad = !withinPcStallCooldown && clientRepeats >= 2 &&
                                      (airtimeSaturated || queueDelay > effDelayThresholdMs * 0.8 || lossFrames > 0);
        // During a PC-side render/pose stall, residual poseAge-to-EMA lag leaks into queueDelay
        // even on a completely clean Wi-Fi link. Do not cut bitrate on queueDelay alone unless
        // actual packet loss or Wi-Fi airtime saturation corroborates link congestion.
        var pcStallUnconfirmed = withinPcStallCooldown && lossFrames == 0 && !airtimeSaturated;
        var delayTrigger = !pcStallUnconfirmed && queueDelay > effDelayThresholdMs;

        if (delayTrigger || (airtimeSaturated && (clientRepeats > 0 || queueDelay > moderateQueueDelayMs)) || clientRepeatingFromLoad)
            delayStreak++;
        else
            delayStreak = 0;

        var delayCongested = delayStreak >= 2;
        var lossCongested = lossFrames >= 2;
        if (delayTrigger || lossFrames > 0 || (airtimeSaturated && (clientRepeats > 0 || queueDelay > moderateQueueDelayMs)) || clientRepeatingFromLoad)
        {
            if (!delayCongested && !lossCongested)
                return false;

            if (!lossCongested && !airtimeSaturated && !clientRepeatingFromLoad &&
                queueDelay <= effDelayThresholdMs * 1.5 &&
                rateController.CurrentBps <= rateController.MaxBps * 0.75)
            {
                return false;
            }

            var cooldownOk = lastCutTick == 0 ||
                             (nowTick - lastCutTick) * 1000.0 / Stopwatch.Frequency >= 400.0;
            if (!cooldownOk)
                return false;

            var effDelay = queueDelay;
            if (queueDelay > effDelayThresholdMs && rateController.DelayThresholdMs > effDelayThresholdMs)
            {
                effDelay = Math.Max(effDelay, rateController.DelayThresholdMs * 1.05);
            }
            if (lossCongested || airtimeSaturated || clientRepeatingFromLoad)
            {
                effDelay = Math.Max(effDelay, Math.Max(effDelayThresholdMs, rateController.DelayThresholdMs) * 1.6);
            }
            var lossPct = lossCongested
                ? Math.Min(100.0, lossFrames * 5.0)
                : 0.0;
            var gapDominatedStall = pktGapMaxMs > safePeriod * 0.55 && pktGapMaxMs > rxSpanMs * 0.45;
            // Ratchet the learned throughput ceiling on real packet loss, genuine near-full
            // non-gap-dominated airtime saturation (>= 78% of frame period), or repeated cuts
            // within a 30 s window when airtime is non-trivial (never trap ceiling on a low-airtime
            // zero-loss link).
            var lowAirtimeLink = rxSpanMs > 0.0 && rxSpanMs < safePeriod * 0.45;
            var throughputSaturated = lossCongested ||
                                      (!gapDominatedStall && (airtimeNearFull || (repeatedCutsInWindow && !lowAirtimeLink)));
            var prev = rateController.CurrentBps;
            if (rateController.Update(effDelay, lossPct, throughputSaturated) < prev)
            {
                // When sustained Wi-Fi saturation + measured wire bytes give an empirical goodput
                // ceiling below the stepped-down rate, snap below ~88% of delivered capacity,
                // while ignoring transient RF retry gaps and bounding single-tick collapses.
                if (airtimeSaturated && meanFrameWireBytes > 0.0 && rxSpanMs > 0.5)
                {
                    if (!gapDominatedStall)
                    {
                        var effectiveSpanMs = Math.Min(rxSpanMs, safePeriod * 1.15);
                        var observedWireBps = (meanFrameWireBytes * 8.0) / (effectiveSpanMs * 0.001);
                        var capacityTargetBps = observedWireBps * 0.88;
                        var boundedMinBps = Math.Max(rateController.MinBps, prev * 0.60);
                        if (capacityTargetBps > rateController.MinBps && capacityTargetBps < rateController.CurrentBps)
                        {
                            rateController.CurrentBps = Math.Max(boundedMinBps, capacityTargetBps);
                        }
                    }
                }
                lastCutTick = nowTick;
                return true;
            }
            return false;
        }

        // Only hold recovery when Wi-Fi airtime is genuinely near saturation (>= 78%), frames are lost,
        // or a PC render/pose stall is leaking uncorroborated queueDelay (hold steady; neither cut nor ramp).
        if (airtimeNearFull || lossFrames > 0 || (pcStallUnconfirmed && queueDelay > effDelayThresholdMs))
            return false;

        var airtimeHeadroom = rxSpanMs > 0.0
            ? Math.Clamp((safePeriod * 0.78 - rxSpanMs) / (safePeriod * 0.45), 0.0, 1.0)
            : 0.45;
        var delayHeadroom = Math.Clamp(1.0 - (queueDelay / Math.Max(1.0, effDelayThresholdMs * 0.6)), 0.0, 1.0);
        var headroomRatio = airtimeHeadroom * delayHeadroom;
        rateController.Update(queueDelay, 0.0, throughputSaturated: true, headroomRatio: headroomRatio);
        return false;
    }
}
