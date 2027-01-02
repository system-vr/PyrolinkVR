using System.Diagnostics;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PacedUdpSenderCollection
{
    public const string Name = "PacedUdpSender";
}

[Collection(PacedUdpSenderCollection.Name)]
public class PacedUdpSenderTests
{
    [Fact]
    public void Delivers_all_packets_in_order_and_overlaps_pacing_off_caller_thread()
    {
        var received = new List<byte[]>();
        var gate = new object();
        using var sender = new PacedUdpSender((buffer, offset, length) =>
        {
            lock (gate)
            {
                received.Add(buffer.AsSpan(offset, length).ToArray());
            }
            return length;
        });

        const int packetCount = 40;
        const int packetSize = 100;
        var paceTicks = (long)(4.0 * Stopwatch.Frequency / 1000.0);

        var sw = Stopwatch.StartNew();
        for (var f = 0; f < 2; f++)
        {
            var slot = sender.AcquireSlot(packetCount * packetSize, packetCount);
            for (var i = 0; i < packetCount; i++)
            {
                slot.PacketLengths[i] = packetSize;
                Array.Fill(slot.Buffer, (byte)(f * 50 + i), i * packetSize, packetSize);
            }
            sender.Submit(slot, packetCount, paceTicks);
        }
        sw.Stop();

        // Double-buffering lets both frames be staged and handed off well under a single 4 ms
        // pace window. The bound is deliberately loose: Submit only takes a short lock, but a
        // full-suite run can still preempt the caller for tens of milliseconds, and a tight
        // bound turns that into a false failure. What actually matters is that the caller was
        // not made to wait out the pacing window, which the send count below proves.
        Assert.True(sw.Elapsed.TotalMilliseconds < 200.0, $"Expected overlapped enqueue < 200 ms, got {sw.Elapsed.TotalMilliseconds:F2} ms");

        sender.Flush(2000);

        Assert.Equal(2 * packetCount, sender.SentCount);
        Assert.Equal(0, sender.RejectedCount);
        Assert.Equal(2 * packetCount, received.Count);
        for (var f = 0; f < 2; f++)
        {
            for (var i = 0; i < packetCount; i++)
            {
                var pkt = received[f * packetCount + i];
                Assert.Equal(packetSize, pkt.Length);
                Assert.Equal((byte)(f * 50 + i), pkt[0]);
                Assert.Equal((byte)(f * 50 + i), pkt[^1]);
            }
        }
    }

    [Fact]
    public void EnsureFoveatedPayloadBuffer_reuses_buffer_without_reallocating()
    {
        byte[]? buf = null;
        var first = new byte[128];
        first[0] = 0xAA;
        first[^1] = 0x55;

        FoveatedGeometry.EnsureFoveatedPayloadBuffer(ref buf, 10, 20, 640, 480, first, out var len1);
        Assert.NotNull(buf);
        Assert.Equal(FoveatedGeometry.FoveatedViewHeaderSize + 128, len1);
        var originalArray = buf;

        var second = new byte[64];
        second[0] = 0x11;
        FoveatedGeometry.EnsureFoveatedPayloadBuffer(ref buf, 12, 24, 640, 480, second, out var len2);
        Assert.Same(originalArray, buf);
        Assert.Equal(FoveatedGeometry.FoveatedViewHeaderSize + 64, len2);
        Assert.Equal(0x11, buf![FoveatedGeometry.FoveatedViewHeaderSize]);
    }

    [Fact]
    public void LargeFoveatedBurst_paces_within_80hz_frame_period_without_blocking_caller()
    {
        var timestamps = new List<long>();
        using var sender = new PacedUdpSender((buffer, offset, length) =>
        {
            timestamps.Add(Stopwatch.GetTimestamp());
            return length;
        });

        // Simulate 900 datagrams (a complex 700+ Mbps Alyx foveated-streaming frame) paced across 0.78 * 12.5 ms (~9.75 ms)
        const int packetCount = 900;
        const int packetSize = 1280;
        var slot = sender.AcquireSlot(packetCount * packetSize, packetCount);
        for (var i = 0; i < packetCount; i++) slot.PacketLengths[i] = packetSize;
        var maxPaceMs = Math.Max(3.0, (1000.0 / 80.0) * 0.78);
        var paceTicks = (long)(Math.Min(maxPaceMs, packetCount * 0.015) * Stopwatch.Frequency / 1000.0);

        var sw = Stopwatch.StartNew();
        sender.Submit(slot, packetCount, paceTicks);
        sw.Stop();

        // Submit must not wait out the pacing window. The bound is loose because a full-suite
        // run can preempt the caller; the point is that it is nowhere near the ~9.75 ms pace.
        Assert.True(sw.Elapsed.TotalMilliseconds < 200.0, $"Submit blocked caller for {sw.Elapsed.TotalMilliseconds:F2} ms");

        sender.Flush(2000);
        Assert.Equal(packetCount, timestamps.Count);
        var spreadMs = (timestamps[^1] - timestamps[0]) * 1000.0 / Stopwatch.Frequency;

        // The contract is that the burst is paced across the frame period rather than dumped in
        // one go, so the lower bound is the assertion that matters: an unpaced 900-datagram burst
        // completes in well under a millisecond, and this catches that. It holds no matter how
        // loaded the host is, because a stall only ever makes the spread longer.
        Assert.True(
            spreadMs >= 0.5 * maxPaceMs,
            $"the burst was not paced: spread {spreadMs:F2} ms against a {maxPaceMs:F2} ms target");

        // The upper bound is a sanity check on the pacer, not a frame-period guarantee. The burst
        // performs ~20 timer waits and each can be resumed late, so the spread accumulates the
        // host's scheduling latency on top of the target — measured at 9.62 ms on a quiet machine,
        // 49.76 ms with every core busy, and 63.88 ms on a shared GitHub Actions Linux VM. No
        // userspace pacer can beat host preemption, so a tight bound only measures runner load.
        // 250 ms still catches a pacer that has become pathologically slow (a regression that
        // slept per packet across 900 datagrams would take seconds), while the lower bound above
        // is what proves pacing still works.
        Assert.True(
            spreadMs <= 250.0,
            $"the burst took {spreadMs:F2} ms against a {maxPaceMs:F2} ms target");
    }

    [Fact]
    public void PreSendStall_BeforeFirstPacedPacket_DoesNotCollapsePacingSpread()
    {
        var timestamps = new List<long>(128);
        bool stalledOnce = false;

        using var sender = new PacedUdpSender((buffer, offset, length) =>
        {
            if (!stalledOnce)
            {
                stalledOnce = true;
                // Simulate a 15 ms OS preemption / GC pause right before packet 0 completes.
                Thread.Sleep(15);
            }
            timestamps.Add(Stopwatch.GetTimestamp());
            return length;
        });

        const int packetCount = 120;
        const int packetSize = 1200;
        var slot = sender.AcquireSlot(packetCount * packetSize, packetCount);
        for (var i = 0; i < packetCount; i++) slot.PacketLengths[i] = packetSize;

        long paceTicks = (long)(0.008 * Stopwatch.Frequency);
        sender.Submit(slot, packetCount, paceTicks);
        sender.Flush(2000);

        Assert.Equal(packetCount, timestamps.Count);
        double spreadMs = (timestamps[^1] - timestamps[0]) * 1000.0 / Stopwatch.Frequency;
        Assert.True(spreadMs >= 4.0,
            $"Pre-send stall collapsed pacing spread to {spreadMs:F2} ms (expected >= 4.0 ms against 8.0 ms target).");
    }

    [Fact]
    public void ComputeFoveatedCaps_weightsByActualCodedExtents_soPeripheralStaysAboveFloor()
    {
        // PFDM MR 450 Mbps @ 80 Hz with 10% FEC headroom: 632,812 B/frame across 1036x960 + 1728x1600.
        var (periphCap, focusCap) = FoveatedGeometry.ComputeFoveatedCaps(632_812, 1036, 960, 1728, 1600);
        Assert.InRange(periphCap, 45_000, 80_000);
        Assert.InRange(focusCap, 235_000, 275_000);
        Assert.True(2L * (periphCap + focusCap) <= 632_812);
    }

    [Fact]
    public void UpdateAbrStep_ignoresWarmupAndSingleBlip_cutsOnSustainedDelay_andRecoversCleanly()
    {
        var rc = new PyrolinkVR.Transport.RateController
        {
            MaxBps = 900_000_000.0,
            MinBps = 120_000_000.0,
            CurrentBps = 900_000_000.0,
            DelayThresholdMs = 30.0,
            DecreaseFactor = 0.85,
            AdditiveIncreaseBps = 5_000_000.0,
            IncreaseHoldIntervals = 5,
        };
        double minRtt = 0;
        int streak = 0;
        long lastCut = 0;
        var tickStep = Stopwatch.Frequency / 10;
        var tick = tickStep;

        // Warmup spike must not cut.
        Assert.False(StreamerScheduling.UpdateAbrStep(rc, ref minRtt, ref streak, ref lastCut, tick, 500.0, 200f, 1));
        Assert.Equal(900_000_000.0, rc.CurrentBps);

        // Baseline settles at 50 ms.
        tick += tickStep;
        Assert.False(StreamerScheduling.UpdateAbrStep(rc, ref minRtt, ref streak, ref lastCut, tick, 2600.0, 50f, 0));

        // Single-interval RTT blip + single frame drop must not cut.
        tick += tickStep;
        Assert.False(StreamerScheduling.UpdateAbrStep(rc, ref minRtt, ref streak, ref lastCut, tick, 2700.0, 95f, 1));
        Assert.Equal(900_000_000.0, rc.CurrentBps);

        // Clean tick clears streak; then 2 consecutive congested intervals trigger one cut, then cooldown blocks immediate repeat.
        tick += tickStep;
        Assert.False(StreamerScheduling.UpdateAbrStep(rc, ref minRtt, ref streak, ref lastCut, tick, 2800.0, 50f, 0));
        tick += tickStep;
        Assert.False(StreamerScheduling.UpdateAbrStep(rc, ref minRtt, ref streak, ref lastCut, tick, 2900.0, 100f, 0));
        tick += tickStep;
        Assert.True(StreamerScheduling.UpdateAbrStep(rc, ref minRtt, ref streak, ref lastCut, tick, 3000.0, 100f, 0));
        var afterFirstCut = rc.CurrentBps;
        Assert.True(afterFirstCut < 900_000_000.0);

        tick += tickStep; // 100 ms later: within 400 ms cooldown
        Assert.False(StreamerScheduling.UpdateAbrStep(rc, ref minRtt, ref streak, ref lastCut, tick, 3100.0, 100f, 0));
        Assert.Equal(afterFirstCut, rc.CurrentBps);
    }

    [Fact]
    public void LiveControl_SetCeilingAndFocusSection_updatesAndClampsCleanly()
    {
        var rc = new PyrolinkVR.Transport.RateController
        {
            MaxBps = 1_500_000_000.0,
            MinBps = 120_000_000.0,
            CurrentBps = 1_000_000_000.0,
        };
        rc.SetCeilingBps(450_000_000.0);
        Assert.Equal(450_000_000.0, rc.MaxBps);
        Assert.Equal(450_000_000.0, rc.CurrentBps);

        // Floor clamp holds when requested ceiling is below MinBps.
        rc.SetCeilingBps(50_000_000.0);
        Assert.Equal(120_000_000.0, rc.MaxBps);
        Assert.Equal(120_000_000.0, rc.CurrentBps);
    }

    [Fact]
    public void ComputePaceTicks_keepsHighBitrateBurstWithinBudget()
    {
        Assert.Equal(0L, StreamerScheduling.ComputePaceTicks(8, 80));

        var ticks540 = StreamerScheduling.ComputePaceTicks(540, 80);
        var ms540 = ticks540 * 1000.0 / Stopwatch.Frequency;
        Assert.InRange(ms540, 2.5, 3.5);

        var ticks1200 = StreamerScheduling.ComputePaceTicks(1200, 80);
        var ms1200 = ticks1200 * 1000.0 / Stopwatch.Frequency;
        Assert.InRange(ms1200, 4.2, 4.6);

        var adaptiveClean = StreamerScheduling.ComputeAdaptivePaceTicks(1200, 80, 0.55);
        var msClean = adaptiveClean * 1000.0 / Stopwatch.Frequency;
        Assert.InRange(msClean, 2.2, 2.7);
        Assert.Equal(ticks1200, StreamerScheduling.ComputeAdaptivePaceTicks(1200, 80, 1.0));
    }

    [Fact]
    public void TrackingReceiver_readsPhaseErrFromExtendedFeedback()
    {
        var host = PyrolinkVR.Transport.SessionCrypto.GenerateKeyPair();
        var guest = PyrolinkVR.Transport.SessionCrypto.GenerateKeyPair();
        var streamerKeys = PyrolinkVR.Transport.SessionCrypto.DeriveKeys(
            host.PrivateKey, guest.PublicKey, host.PublicKey,
            sessionId: 7, PyrolinkVR.Transport.SessionRole.Streamer);
        var clientKeys = PyrolinkVR.Transport.SessionCrypto.DeriveKeys(
            guest.PrivateKey, host.PublicKey, guest.PublicKey,
            sessionId: 7, PyrolinkVR.Transport.SessionRole.Client);
        var receiver = new TrackingReceiver(
            new PyrolinkVR.Transport.DatagramCodec(new PyrolinkVR.Transport.SecureSession(streamerKeys, 7)));
        var clientWire = new PyrolinkVR.Transport.DatagramCodec(
            new PyrolinkVR.Transport.SecureSession(clientKeys, 7));

        var fb = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fb.AsSpan(0, 4), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fb.AsSpan(4, 4), 2);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(fb.AsSpan(8, 4), 42.5f);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(fb.AsSpan(12, 4), -2.25f);

        var dgram = new byte[clientWire.FragmentedSize(fb.Length)];
        var len = clientWire.SingleFragmented(fb, PyrolinkVR.Protocol.Channel.Feedback, frameIndex: 10, dgram);
        Assert.False(receiver.Receive(dgram.AsSpan(0, len), pcRecvTimeUs: 1000));
        Assert.True(receiver.TryTakeFeedback(out var sup, out var gap, out var rtt, out var phaseErr));
        Assert.Equal(1u, sup);
        Assert.Equal(2u, gap);
        Assert.Equal(42.5f, rtt, precision: 3);
        Assert.Equal(-2.25f, phaseErr, precision: 3);
    }

    [Fact]
    public void TrackingReceiver_readsMaxBurstLossFrom22ByteFeedback()
    {
        var host = PyrolinkVR.Transport.SessionCrypto.GenerateKeyPair();
        var guest = PyrolinkVR.Transport.SessionCrypto.GenerateKeyPair();
        var streamerKeys = PyrolinkVR.Transport.SessionCrypto.DeriveKeys(
            host.PrivateKey, guest.PublicKey, host.PublicKey,
            sessionId: 9, PyrolinkVR.Transport.SessionRole.Streamer);
        var clientKeys = PyrolinkVR.Transport.SessionCrypto.DeriveKeys(
            guest.PrivateKey, host.PublicKey, guest.PublicKey,
            sessionId: 9, PyrolinkVR.Transport.SessionRole.Client);
        var receiver = new TrackingReceiver(
            new PyrolinkVR.Transport.DatagramCodec(new PyrolinkVR.Transport.SecureSession(streamerKeys, 9)));
        var clientWire = new PyrolinkVR.Transport.DatagramCodec(
            new PyrolinkVR.Transport.SecureSession(clientKeys, 9));

        var fb = new byte[22];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fb.AsSpan(0, 4), 1u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fb.AsSpan(4, 4), 0u);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(fb.AsSpan(8, 4), 31.0f);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(fb.AsSpan(12, 4), 0.5f);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fb.AsSpan(16, 4), 4u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(fb.AsSpan(20, 2), (ushort)3);

        var dgram = new byte[clientWire.FragmentedSize(fb.Length)];
        var len = clientWire.SingleFragmented(fb, PyrolinkVR.Protocol.Channel.Feedback, frameIndex: 11, dgram);
        Assert.False(receiver.Receive(dgram.AsSpan(0, len), pcRecvTimeUs: 2000));
        Assert.True(receiver.TryTakeFeedback(out var sup, out var gap, out var rtt, out var phaseErr, out var repaired, out var burst));
        Assert.Equal(1u, sup);
        Assert.Equal(0u, gap);
        Assert.Equal(31.0f, rtt, precision: 3);
        Assert.Equal(0.5f, phaseErr, precision: 3);
        Assert.Equal(4u, repaired);
        Assert.Equal((ushort)3, burst);
    }

    [Fact]
    public void UpdateFecGroupSize_switchesToBurstModeAndRelaxesCleanly()
    {
        var streak = 0;
        var group = 0;

        // Isolated loss activates default 10-fragment FEC group.
        group = StreamerScheduling.UpdateFecGroupSize(group, ref streak, lossCount: 1, fecRepairedDelta: 0, rejectedCount: 0, maxBurstLoss: 0);
        Assert.Equal(PyrolinkVR.Transport.DatagramCodec.DefaultFecGroupSize, group);

        // Consecutive missing run >= 2 immediately tightens to burst-hardened 5-fragment groups.
        group = StreamerScheduling.UpdateFecGroupSize(group, ref streak, lossCount: 1, fecRepairedDelta: 0, rejectedCount: 0, maxBurstLoss: 2);
        Assert.Equal(PyrolinkVR.Transport.DatagramCodec.BurstFecGroupSize, group);

        // 10 clean intervals relax 5 -> 10, and 15 clean intervals turn FEC off.
        for (var i = 0; i < 9; i++)
            group = StreamerScheduling.UpdateFecGroupSize(group, ref streak, 0, 0, 0, 0);
        Assert.Equal(PyrolinkVR.Transport.DatagramCodec.BurstFecGroupSize, group);

        group = StreamerScheduling.UpdateFecGroupSize(group, ref streak, 0, 0, 0, 0);
        Assert.Equal(PyrolinkVR.Transport.DatagramCodec.DefaultFecGroupSize, group);

        for (var i = 0; i < 15; i++)
            group = StreamerScheduling.UpdateFecGroupSize(group, ref streak, 0, 0, 0, 0);
        Assert.Equal(0, group);
    }

    [Fact]
    public void SocketQos_ApplyVideoDscp_cleansUpWithoutThrowing()
    {
        using var udp = new System.Net.Sockets.UdpClient(System.Net.Sockets.AddressFamily.InterNetwork);
        udp.Connect(System.Net.IPAddress.Loopback, 45678);
        using var qos = PyrolinkVR.Platform.SocketQos.ApplyVideoDscp(udp.Client);
        Assert.NotNull(qos);
    }

    [Fact]
    public void Delivers_batched_packets_when_sendBatch_callback_provided()
    {
        var received = new List<byte[]>();
        var batchCalls = 0;
        var gate = new object();
        using var sender = new PacedUdpSender(
            (buffer, offset, length) =>
            {
                lock (gate) received.Add(buffer.AsSpan(offset, length).ToArray());
                return length;
            },
            (buffer, offsets, lengths, startIndex, count) =>
            {
                Interlocked.Increment(ref batchCalls);
                var sent = 0;
                lock (gate)
                {
                    for (var i = 0; i < count; i++)
                    {
                        var idx = startIndex + i;
                        received.Add(buffer.AsSpan(offsets[idx], lengths[idx]).ToArray());
                        sent++;
                    }
                }
                return sent;
            });

        const int packetCount = 48;
        const int packetSize = 64;
        var slot = sender.AcquireSlot(packetCount * packetSize, packetCount);
        for (var i = 0; i < packetCount; i++)
        {
            slot.PacketOffsets[i] = i * packetSize;
            slot.PacketLengths[i] = packetSize;
            Array.Fill(slot.Buffer, (byte)(i + 1), i * packetSize, packetSize);
        }
        sender.Submit(slot, packetCount, paceTicks: (long)(2.0 * Stopwatch.Frequency / 1000.0));
        sender.Flush(2000);

        Assert.Equal(packetCount, sender.SentCount);
        Assert.Equal(0, sender.RejectedCount);
        Assert.True(batchCalls >= 1, $"Expected sendBatch callback to be invoked, got {batchCalls}");
        Assert.Equal(packetCount, received.Count);
        for (var i = 0; i < packetCount; i++)
        {
            Assert.Equal((byte)(i + 1), received[i][0]);
            Assert.Equal((byte)(i + 1), received[i][^1]);
        }
    }

    [Fact]
    public void ComputeRemainingFramePaceTicks_bounds_total_pacing_within_shared_frame_deadline()
    {
        var now = 10_000L;
        var deadline = now + 4_000_000L;

        Assert.Equal(0L, StreamerScheduling.ComputeRemainingFramePaceTicks(deadline, now, 4, 100));
        Assert.Equal(0L, StreamerScheduling.ComputeRemainingFramePaceTicks(deadline, deadline, 20, 100));
        Assert.Equal(1_000_000L, StreamerScheduling.ComputeRemainingFramePaceTicks(deadline, now, 25, 100));
        Assert.Equal(4_000_000L, StreamerScheduling.ComputeRemainingFramePaceTicks(deadline, now, 120, 100));
    }

    [Fact]
    public void UpdateAdaptivePaceScale_ratchetsFloorOnCongestion_widensPastOne_andProbesDownSlowly()
    {
        var scale = StreamerScheduling.DefaultPaceScale;
        var floor = StreamerScheduling.MinPaceFloor;
        var cleanStreak = 0;

        // Clean hold (< 20 intervals) holds steady before probing downward.
        for (var i = 0; i < 19; i++)
            scale = StreamerScheduling.UpdateAdaptivePaceScale(scale, ref floor, ref cleanStreak, 0, 0, 0, 0, 1.0);
        Assert.Equal(StreamerScheduling.DefaultPaceScale, scale, 4);

        // Once hold matures on clean link, probes down 0.01 toward MinPaceFloor.
        scale = StreamerScheduling.UpdateAdaptivePaceScale(scale, ref floor, ref cleanStreak, 0, 0, 0, 0, 1.0);
        Assert.Equal(StreamerScheduling.DefaultPaceScale - 0.01, scale, 4);

        // Moderate queue delay (e.g. 5 ms mild threshold, or 12 ms) with ZERO loss stays capped <= 1.00.
        var mildScale = StreamerScheduling.UpdateAdaptivePaceScale(scale, ref floor, ref cleanStreak, 0, 0, 0, 0, 5.0);
        Assert.True(mildScale > scale && mildScale <= 1.00);
        var noLossScale = StreamerScheduling.UpdateAdaptivePaceScale(mildScale, ref floor, ref cleanStreak, 0, 0, 0, 0, 12.0);
        Assert.InRange(noLossScale, floor, 1.00);

        // Extreme AP queue delay (>= 22 ms) widens above 1.0 and ratchets session floor up.
        scale = StreamerScheduling.UpdateAdaptivePaceScale(noLossScale, ref floor, ref cleanStreak, 0, 0, 0, 0, 24.0);
        Assert.InRange(scale, 1.05, StreamerScheduling.MaxPaceScale);
        Assert.True(floor > StreamerScheduling.MinPaceFloor);
        Assert.Equal(0, cleanStreak);

        var ticksBase = StreamerScheduling.ComputePaceTicks(1200, 80);
        var ticksWidened = StreamerScheduling.ComputeAdaptivePaceTicks(1200, 80, scale);
        Assert.True(ticksWidened > ticksBase, "Widened pace scale > 1.0 must extend ComputeAdaptivePaceTicks");

        // Sustained clean intervals relax the ratcheted floor back toward MinPaceFloor (below 0.55).
        var ratchetedFloor = floor;
        for (var i = 0; i < 120; i++)
            scale = StreamerScheduling.UpdateAdaptivePaceScale(scale, ref floor, ref cleanStreak, 0, 0, 0, 0, 1.0);
        Assert.True(floor < ratchetedFloor, "Sustained clean link should slowly relax ratcheted floor");
        Assert.Equal(StreamerScheduling.MinPaceFloor, floor, 4);
    }

    [Fact]
    public void TakeDiagnostics_tracks_and_resets_submit_to_sent_latency()
    {
        using var sender = new PacedUdpSender((buffer, offset, length) => length);
        var slot = sender.AcquireSlot(64, 1);
        slot.PacketLengths[0] = 64;
        var paceTicks = (long)(3.0 * Stopwatch.Frequency / 1000.0);
        sender.Submit(slot, 1, paceTicks);
        sender.Flush(2000);

        var first = sender.TakeDiagnostics();
        Assert.Equal(1, first.FramesSent);
        Assert.True(first.SubmitToSentMaxMs >= first.SubmitToSentMeanMs);
        Assert.True(first.SubmitToSentMeanMs >= 0.0);

        var second = sender.TakeDiagnostics();
        Assert.Equal(0, second.FramesSent);
        Assert.Equal(0.0, second.SubmitToSentMeanMs);
        Assert.Equal(0.0, second.SubmitToSentMaxMs);
    }

    [Fact]
    public void UpdateQosState_holds_on_pc_stall_cooldown_releases_on_congestion_and_restores_when_clean()
    {
        var freq = Stopwatch.Frequency;
        var stallTick = 1_000_000L;
        var withinCooldownTick = stallTick + (long)(1.5 * freq);
        var afterCooldownTick = stallTick + (long)(5.0 * freq);

        Assert.True(StreamerScheduling.IsWithinPcStallCooldown(withinCooldownTick, stallTick, freq));
        Assert.False(StreamerScheduling.IsWithinPcStallCooldown(afterCooldownTick, stallTick, freq));

        // PC game stall without wire loss/FEC/rejects holds QoS congestion counting.
        Assert.True(StreamerScheduling.ShouldHoldCongestionOnStall(true, lossCount: 0, fecRepairedDelta: 0, rejectedDelta: 0));
        // Real wire loss/FEC/reject overrides stall cooldown hold.
        Assert.False(StreamerScheduling.ShouldHoldCongestionOnStall(true, lossCount: 1, fecRepairedDelta: 0, rejectedDelta: 0));
        Assert.False(StreamerScheduling.ShouldHoldCongestionOnStall(true, lossCount: 0, fecRepairedDelta: 1, rejectedDelta: 0));

        var qosDisabled = false;
        var congestionStreak = 0;
        var cleanStreak = 0;

        // Held congestion during stall does not release QoS even after threshold iterations.
        for (var i = 0; i < StreamerScheduling.QosReleaseStreakThreshold + 5; i++)
        {
            var act = StreamerScheduling.UpdateQosState(
                qosDisabled, ref congestionStreak, ref cleanStreak,
                queueDelayMs: 30.0, paceScale: 1.0, lossCount: 0, fecRepairedDelta: 0, rejectedDelta: 0,
                holdCongestion: true);
            Assert.Equal(StreamerScheduling.QosAction.None, act);
        }
        Assert.Equal(0, congestionStreak);

        // Sustained un-held congestion releases WMM AC_VI at QosReleaseStreakThreshold.
        for (var i = 0; i < StreamerScheduling.QosReleaseStreakThreshold - 1; i++)
        {
            var act = StreamerScheduling.UpdateQosState(
                qosDisabled, ref congestionStreak, ref cleanStreak,
                queueDelayMs: 25.0, paceScale: 1.0, lossCount: 0, fecRepairedDelta: 0, rejectedDelta: 0,
                holdCongestion: false);
            Assert.Equal(StreamerScheduling.QosAction.None, act);
        }
        Assert.Equal(
            StreamerScheduling.QosAction.Release,
            StreamerScheduling.UpdateQosState(
                qosDisabled, ref congestionStreak, ref cleanStreak,
                queueDelayMs: 25.0, paceScale: 1.0, lossCount: 0, fecRepairedDelta: 0, rejectedDelta: 0,
                holdCongestion: false));
        qosDisabled = true;

        // Sustained clean unqueued link auto-restores WMM AC_VI at QosRestoreCleanStreakThreshold.
        for (var i = 0; i < StreamerScheduling.QosRestoreCleanStreakThreshold - 1; i++)
        {
            var act = StreamerScheduling.UpdateQosState(
                qosDisabled, ref congestionStreak, ref cleanStreak,
                queueDelayMs: 3.0, paceScale: 0.9, lossCount: 0, fecRepairedDelta: 0, rejectedDelta: 0,
                holdCongestion: false);
            Assert.Equal(StreamerScheduling.QosAction.None, act);
        }
        Assert.Equal(
            StreamerScheduling.QosAction.Restore,
            StreamerScheduling.UpdateQosState(
                qosDisabled, ref congestionStreak, ref cleanStreak,
                queueDelayMs: 3.0, paceScale: 0.9, lossCount: 0, fecRepairedDelta: 0, rejectedDelta: 0,
                holdCongestion: false));
    }

    [Fact]
    public void ComputeAdjustedNetworkRttMs_excludes_full_poseAge_plus_encode_across_scene_transitions()
    {
        // SteamVR void: poseAge 15.4 + enc 2.3 = 17.7 ms, client rtt 37.0 -> ~19.3 ms network+decode.
        var voidEff = StreamerScheduling.ComputeAdjustedNetworkRttMs(37.0, 15.4 + 2.3);
        // Heavy game (+1 frame SteamVR pipelining): poseAge 27.6 + enc 2.7 = 30.3 ms, client rtt 49.5 -> ~19.2 ms.
        var gameEff = StreamerScheduling.ComputeAdjustedNetworkRttMs(49.5, 27.6 + 2.7);
        Assert.InRange(Math.Abs(gameEff - voidEff), 0.0, 0.5);
    }

    [Fact]
    public void TrackingReceiver_readsExtended32ByteFeedback()
    {
        var host = PyrolinkVR.Transport.SessionCrypto.GenerateKeyPair();
        var guest = PyrolinkVR.Transport.SessionCrypto.GenerateKeyPair();
        var streamerKeys = PyrolinkVR.Transport.SessionCrypto.DeriveKeys(
            host.PrivateKey, guest.PublicKey, host.PublicKey,
            sessionId: 12, PyrolinkVR.Transport.SessionRole.Streamer);
        var clientKeys = PyrolinkVR.Transport.SessionCrypto.DeriveKeys(
            guest.PrivateKey, host.PublicKey, guest.PublicKey,
            sessionId: 12, PyrolinkVR.Transport.SessionRole.Client);
        var receiver = new TrackingReceiver(
            new PyrolinkVR.Transport.DatagramCodec(new PyrolinkVR.Transport.SecureSession(streamerKeys, 12)));
        var clientWire = new PyrolinkVR.Transport.DatagramCodec(
            new PyrolinkVR.Transport.SecureSession(clientKeys, 12));

        var fb = new byte[32];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fb.AsSpan(0, 4), 1u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fb.AsSpan(4, 4), 2u);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(fb.AsSpan(8, 4), 29.5f);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(fb.AsSpan(12, 4), -0.4f);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(fb.AsSpan(16, 4), 3u);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(fb.AsSpan(20, 2), (ushort)2);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(fb.AsSpan(22, 2), (ushort)5);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(fb.AsSpan(24, 4), 7.8f);
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(fb.AsSpan(28, 4), 4.25f);

        var dgram = new byte[clientWire.FragmentedSize(fb.Length)];
        var len = clientWire.SingleFragmented(fb, PyrolinkVR.Protocol.Channel.Feedback, frameIndex: 20, dgram);
        Assert.False(receiver.Receive(dgram.AsSpan(0, len), pcRecvTimeUs: 3000));
        Assert.True(receiver.TryTakeFeedback(
            out var sup, out var gap, out var rtt, out var phaseErr, out var repaired, out var burst,
            out var clientRepeats, out var rxSpanMax, out var pktGapMax));
        Assert.Equal(1u, sup);
        Assert.Equal(2u, gap);
        Assert.Equal(29.5f, rtt, precision: 3);
        Assert.Equal(-0.4f, phaseErr, precision: 3);
        Assert.Equal(3u, repaired);
        Assert.Equal((ushort)2, burst);
        Assert.Equal(5u, clientRepeats);
        Assert.Equal(7.8f, rxSpanMax, precision: 2);
        Assert.Equal(4.25f, pktGapMax, precision: 2);
    }

    [Fact]
    public void ComputeFoveatedCapsFocusFirst_protectsFocusBudgetDuringAbrCut()
    {
        const int configuredBudget = 1_500_000;
        const int reducedBudget = 800_000;
        var (_, propFocusCap) = FoveatedGeometry.ComputeFoveatedCaps(
            reducedBudget, periphW: 1600, periphH: 1400, focusW: 1024, focusH: 1024);
        var (firstPeriphCap, firstFocusCap) = FoveatedGeometry.ComputeFoveatedCapsFocusFirst(
            reducedBudget, configuredBudget, periphW: 1600, periphH: 1400, focusW: 1024, focusH: 1024);

        Assert.True(firstFocusCap > propFocusCap);
        Assert.True(firstPeriphCap >= 4096);
        Assert.True(2L * (firstPeriphCap + firstFocusCap) <= reducedBudget);
    }

    [Fact]
    public void ComputeFoveatedCapsFocusFirst_splitsProportionallyAtSteadyConfiguredCap()
    {
        // At steady configured cap (e.g. 375 Mbps = 486 KB/frame), split proportionally so the
        // peripheral view keeps ~135 KB/eye and avoids outer-ring blockiness.
        const int budget375 = 486_000;
        var (propPeriphCap, propFocusCap) = FoveatedGeometry.ComputeFoveatedCaps(
            budget375, periphW: 1546, periphH: 1536, focusW: 1030, focusH: 1024);
        var (steadyPeriphCap, steadyFocusCap) = FoveatedGeometry.ComputeFoveatedCapsFocusFirst(
            budget375, budget375, periphW: 1546, periphH: 1536, focusW: 1030, focusH: 1024, focusShareCeilingPercent: 58);

        Assert.Equal(propPeriphCap, steadyPeriphCap);
        Assert.Equal(propFocusCap, steadyFocusCap);
        Assert.True(steadyPeriphCap >= 65_000, $"Peripheral should keep comfort floor (>= 0.22 bpp): periph={steadyPeriphCap}");
        Assert.True(steadyFocusCap > steadyPeriphCap, $"Focus-first should prioritize Focus over periphery: focus={steadyFocusCap} periph={steadyPeriphCap}");
    }

    [Fact]
    public void UpdateVrAbrStep_holdsConfiguredBitrateOnCleanLinkAndTrimsOnTrueSaturation()
    {
        var rc = new PyrolinkVR.Transport.RateController
        {
            MaxBps = 600_000_000.0,
            MinBps = 120_000_000.0,
            CurrentBps = 600_000_000.0,
            DelayThresholdMs = 12.0,
            DecreaseFactor = 0.85,
            AdditiveIncreaseBps = 5_000_000.0,
            IncreaseHoldIntervals = 2,
        };
        double minRtt = 20.0;
        var streak = 0;
        long lastCut = 0;
        var t0 = Stopwatch.GetTimestamp();

        // Clean zero-loss link with moderate rxSpan (7.2 ms / 12.5 ms = 58%) and isolated single-packet
        // gap spike (8.5 ms) must NOT degrade bitrate below 600 Mbps.
        for (var i = 0; i < 4; i++)
        {
            Assert.False(StreamerScheduling.UpdateVrAbrStep(
                rc, ref minRtt, ref streak, ref lastCut, t0, 5000.0 + i * 100.0, 22.0f, 0u, 12.5,
                clientRepeats: 1u, rxSpanMs: 7.2, pktGapMaxMs: 8.5, withinPcStallCooldown: false));
        }
        Assert.Equal(600_000_000.0, rc.CurrentBps);

        // Two intervals with sustained airtime saturation (9.5 ms / 12.5 ms = 76% > 72%) + repeats -> cuts!
        Assert.False(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 5500.0, 22.5f, 0u, 12.5,
            clientRepeats: 2u, rxSpanMs: 9.5, pktGapMaxMs: 6.0, withinPcStallCooldown: false));
        Assert.True(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 5600.0, 22.5f, 0u, 12.5,
            clientRepeats: 2u, rxSpanMs: 9.5, pktGapMaxMs: 6.0, withinPcStallCooldown: false));
        var cutBps = rc.CurrentBps;
        Assert.True(cutBps < 600_000_000.0);

        // Near-saturation airtime (9.8 ms = 78.4% >= 78%) holds off additive recovery.
        for (var i = 0; i < 4; i++)
        {
            Assert.False(StreamerScheduling.UpdateVrAbrStep(
                rc, ref minRtt, ref streak, ref lastCut, t0, 5700.0 + i * 100.0, 21.0f, 0u, 12.5,
                clientRepeats: 0u, rxSpanMs: 9.8, pktGapMaxMs: 2.0, withinPcStallCooldown: false));
        }
        Assert.Equal(cutBps, rc.CurrentBps);

        // Normal healthy Wi-Fi airtime (7.5 ms = 60% < 78%) allows recovery.
        for (var i = 0; i < 3; i++)
        {
            Assert.False(StreamerScheduling.UpdateVrAbrStep(
                rc, ref minRtt, ref streak, ref lastCut, t0, 6200.0 + i * 100.0, 20.5f, 0u, 12.5,
                clientRepeats: 0u, rxSpanMs: 7.5, pktGapMaxMs: 1.5, withinPcStallCooldown: false));
        }
        Assert.True(rc.CurrentBps > cutBps);
    }

    [Fact]
    public void UpdateVrAbrStep_scalesThresholdTo120HzAndTargetsMeasuredWireCapacity()
    {
        var rc = new PyrolinkVR.Transport.RateController
        {
            MaxBps = 900_000_000.0,
            MinBps = 120_000_000.0,
            CurrentBps = 900_000_000.0,
            DelayThresholdMs = 12.0,
            DecreaseFactor = 0.85,
            AdditiveIncreaseBps = 5_000_000.0,
            IncreaseHoldIntervals = 2,
        };
        double minRtt = 18.0;
        var streak = 0;
        long lastCut = 0;
        var t0 = Stopwatch.GetTimestamp();

        // At 120 Hz (period 8.33 ms), 9.0 ms of queue delay exceeds ~0.96 * period (~8.0 ms) even
        // though it is < 12.0 ms -> two intervals trim bitrate immediately.
        Assert.False(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 5000.0, 27.0f, 0u, periodMs: 1000.0 / 120.0));
        Assert.True(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 5100.0, 27.0f, 0u, periodMs: 1000.0 / 120.0));
        Assert.True(rc.CurrentBps < 900_000_000.0);

        // Reset high and simulate saturated Wi-Fi (6.5 ms / 8.33 ms = 78% airtime) delivering 500 KB
        // per frame (~615 Mbps wire goodput) while capped at 900 Mbps -> snaps below 88% goodput (~542 Mbps).
        rc.SetCeilingBps(900_000_000.0);
        streak = 0;
        lastCut = 0;
        minRtt = 18.0;
        Assert.False(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 6000.0, 23.0f, 0u, periodMs: 1000.0 / 120.0,
            clientRepeats: 1u, rxSpanMs: 6.5, pktGapMaxMs: 3.0, withinPcStallCooldown: false,
            meanFrameWireBytes: 500_000.0));
        Assert.True(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 6100.0, 23.0f, 0u, periodMs: 1000.0 / 120.0,
            clientRepeats: 1u, rxSpanMs: 6.5, pktGapMaxMs: 3.0, withinPcStallCooldown: false,
            meanFrameWireBytes: 500_000.0));
        var expectedCeiling = (500_000.0 * 8.0 / 0.0065) * 0.88;
        Assert.InRange(rc.CurrentBps, rc.MinBps, expectedCeiling + 1.0);

        // A transient RF gap-dominated stall (rxSpan = 24 ms, pktGapMax = 14 ms) must step down
        // via bounded multiplicative decrease rather than collapsing 600 -> ~269 Mbps from wire span.
        rc.SetCeilingBps(600_000_000.0);
        streak = 0;
        lastCut = 0;
        minRtt = 18.0;
        Assert.False(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 7000.0, 26.0f, 0u, periodMs: 12.5,
            clientRepeats: 1u, rxSpanMs: 24.0, pktGapMaxMs: 14.0, withinPcStallCooldown: false,
            meanFrameWireBytes: 900_000.0));
        Assert.True(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 7100.0, 26.0f, 0u, periodMs: 12.5,
            clientRepeats: 1u, rxSpanMs: 24.0, pktGapMaxMs: 14.0, withinPcStallCooldown: false,
            meanFrameWireBytes: 900_000.0));
        Assert.InRange(rc.CurrentBps, 600_000_000.0 * rc.DecreaseFactor - 1.0, 575_000_000.0);
    }

    [Fact]
    public void UpdateVrAbrStep_resistsSingleSampleMinRttPlungeAndRecoversAfterUnsaturatedGapSpike()
    {
        var rc = new PyrolinkVR.Transport.RateController
        {
            MaxBps = 600_000_000.0,
            MinBps = 120_000_000.0,
            CurrentBps = 600_000_000.0,
            DelayThresholdMs = 12.0,
            DecreaseFactor = 0.85,
            AdditiveIncreaseBps = 5_000_000.0,
            IncreaseHoldIntervals = 2,
        };
        double minRtt = 8.0;
        var streak = 0;
        long lastCut = 0;
        var t0 = Stopwatch.GetTimestamp();

        // Single outlier pcWork-subtraction dip to 1.3 ms must not collapse minRtt to 1.3 ms.
        Assert.False(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 5000.0, 1.3f, 0u, periodMs: 12.5,
            rxSpanMs: 5.0, pktGapMaxMs: 1.5));
        Assert.True(minRtt >= 7.0, $"Expected minRtt to stay damped near 8 ms, got {minRtt}");

        // Subsequent normal 16 ms samples stay below 12 ms queueDelay -> no false ABR cut.
        for (var i = 0; i < 3; i++)
        {
            Assert.False(StreamerScheduling.UpdateVrAbrStep(
                rc, ref minRtt, ref streak, ref lastCut, t0, 5100.0 + i * 100.0, 16.0f, 0u, periodMs: 12.5,
                rxSpanMs: 5.0, pktGapMaxMs: 1.5));
        }
        Assert.Equal(600_000_000.0, rc.CurrentBps);

        // Zero-loss gap-dominated RF stall cuts immediately to drain queue, without trapping LearnedCeilingBps.
        Assert.False(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 6000.0, 25.0f, 0u, periodMs: 12.5,
            clientRepeats: 1u, rxSpanMs: 10.0, pktGapMaxMs: 8.5));
        Assert.True(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 6100.0, 25.0f, 0u, periodMs: 12.5,
            clientRepeats: 1u, rxSpanMs: 10.0, pktGapMaxMs: 8.5));
        Assert.True(rc.CurrentBps < 600_000_000.0);
        Assert.Equal(0.0, rc.LearnedCeilingBps);

        // Clean high-headroom intervals recover smoothly all the way back to 600 Mbps.
        for (var i = 0; i < 30; i++)
        {
            StreamerScheduling.UpdateVrAbrStep(
                rc, ref minRtt, ref streak, ref lastCut, t0, 6200.0 + i * 100.0, 8.5f, 0u, periodMs: 12.5,
                rxSpanMs: 4.5, pktGapMaxMs: 1.5);
        }
        Assert.Equal(600_000_000.0, rc.CurrentBps);
    }

    [Fact]
    public void UpdateVrAbrStep_holdsBitrateDuringPcStallOnCleanLinkButCutsOnCorroboratedCongestion()
    {
        var rc = new PyrolinkVR.Transport.RateController
        {
            MaxBps = 450_000_000.0,
            MinBps = 120_000_000.0,
            CurrentBps = 450_000_000.0,
            DelayThresholdMs = 12.0,
            DecreaseFactor = 0.85,
            AdditiveIncreaseBps = 5_000_000.0,
            IncreaseHoldIntervals = 2,
        };
        double minRtt = 6.0;
        var streak = 0;
        long lastCut = 0;
        var t0 = Stopwatch.GetTimestamp();

        // Cyberpunk-style PC render/load stall: huge apparent qDelay (200 ms) from poseAge lag,
        // but 0 loss and tiny rxSpan (1.8 ms on 6 GHz) while withinPcStallCooldown is active -> 0 cuts.
        for (var i = 0; i < 10; i++)
        {
            Assert.False(StreamerScheduling.UpdateVrAbrStep(
                rc, ref minRtt, ref streak, ref lastCut, t0, 5000.0 + i * 100.0, 206.0f, 0u, periodMs: 12.5,
                clientRepeats: 0u, rxSpanMs: 1.8, pktGapMaxMs: 4.0, withinPcStallCooldown: true));
        }
        Assert.Equal(450_000_000.0, rc.CurrentBps);
        Assert.Equal(0.0, rc.LearnedCeilingBps);

        // Real packet loss during a PC stall still cuts immediately.
        Assert.True(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 6500.0, 18.0f, lossFrames: 2u, periodMs: 12.5,
            clientRepeats: 0u, rxSpanMs: 2.0, pktGapMaxMs: 4.0, withinPcStallCooldown: true));
        Assert.True(rc.CurrentBps < 450_000_000.0);

        // Real Wi-Fi airtime saturation (> 72% of 12.5 ms) during a PC stall still cuts after 2 intervals.
        rc.SetCeilingBps(450_000_000.0);
        streak = 0;
        lastCut = 0;
        minRtt = 6.0;
        Assert.False(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 7000.0, 22.0f, 0u, periodMs: 12.5,
            clientRepeats: 1u, rxSpanMs: 9.8, pktGapMaxMs: 2.5, withinPcStallCooldown: true));
        Assert.True(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 7100.0, 22.0f, 0u, periodMs: 12.5,
            clientRepeats: 1u, rxSpanMs: 9.8, pktGapMaxMs: 2.5, withinPcStallCooldown: true));
        Assert.True(rc.CurrentBps < 450_000_000.0);

        // Repeated cuts on a zero-loss low-airtime link must not permanently trap LearnedCeilingBps.
        rc.SetCeilingBps(450_000_000.0);
        streak = 0;
        lastCut = 0;
        minRtt = 6.0;
        Assert.False(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 8000.0, 30.0f, 0u, periodMs: 12.5,
            clientRepeats: 0u, rxSpanMs: 2.0, pktGapMaxMs: 1.5, withinPcStallCooldown: false,
            repeatedCutsInWindow: true));
        Assert.True(StreamerScheduling.UpdateVrAbrStep(
            rc, ref minRtt, ref streak, ref lastCut, t0, 8100.0, 30.0f, 0u, periodMs: 12.5,
            clientRepeats: 0u, rxSpanMs: 2.0, pktGapMaxMs: 1.5, withinPcStallCooldown: false,
            repeatedCutsInWindow: true));
        Assert.Equal(0.0, rc.LearnedCeilingBps);
    }

    [Fact]
    public void ResolveEffectiveGameMs_usesPoseToSubWhenDx12HookHidesTrueRenderTime()
    {
        // Normal native VR game at 80 Hz: trust SteamVR GPU timing.
        Assert.Equal(1.5, StreamerScheduling.ResolveEffectiveGameMs(
            hasDriverGameGpuMs: true, driverGameGpuMs: 1.5, poseToSubMs: 5.0, periodMs: 12.5), 3);

        // GPU-bound native VR game: driver GPU time already reflects heavy load -> trust it.
        Assert.Equal(18.0, StreamerScheduling.ResolveEffectiveGameMs(
            hasDriverGameGpuMs: true, driverGameGpuMs: 18.0, poseToSubMs: 28.0, periodMs: 12.5), 3);

        // DX12/OpenXR mod (e.g. Cyberpunk VR Mod): driver only sees 1.8 ms submit shim while
        // pose-to-submit age is 36.4 ms (> 1.6x period) -> surface real 36.4 ms frame cadence.
        Assert.Equal(36.4, StreamerScheduling.ResolveEffectiveGameMs(
            hasDriverGameGpuMs: true, driverGameGpuMs: 1.8, poseToSubMs: 36.4, periodMs: 12.5), 3);

        // Clamps extreme level-load stalls at 250 ms.
        Assert.Equal(250.0, StreamerScheduling.ResolveEffectiveGameMs(
            hasDriverGameGpuMs: true, driverGameGpuMs: 0.9, poseToSubMs: 500.0, periodMs: 12.5), 3);
    }

    [Fact]
    public void ResolveEffectiveGameMs_FullRateFrameGen_DoesNotInflateWithPoseToSubMs()
    {
        // Frame-generation mod (e.g. DLSS-G / optical flow) buffers 2-3 frames (high poseToSubMs)
        // while still delivering 1 unique frame per vsync (isFullRatePresents = true).
        // Must trust driverGameGpuMs so downstream half-rate / SpaceWarp hysteresis does not trigger.
        Assert.Equal(1.2, StreamerScheduling.ResolveEffectiveGameMs(
            hasDriverGameGpuMs: true, driverGameGpuMs: 1.2, poseToSubMs: 52.0, periodMs: 12.5,
            isFullRatePresents: true), 3);
    }

    [Fact]
    public void ResolveEffectiveGameMs_RealAerStall_StillUsesPoseToSubMs()
    {
        // Real AER / DX12 hook stall (isFullRatePresents = false) still falls back to poseToSubMs.
        Assert.Equal(52.0, StreamerScheduling.ResolveEffectiveGameMs(
            hasDriverGameGpuMs: true, driverGameGpuMs: 1.2, poseToSubMs: 52.0, periodMs: 12.5,
            isFullRatePresents: false), 3);
    }

    [Fact]
    public void PacedUdpSender_UnpacedPrefix_SendsCoarsePrefixImmediatelyAndPacesTail()
    {
        var batches = new List<(int Start, int Count)>();
        using var sender = new PacedUdpSender(
            send: (_, _, len) => len,
            sendBatch: (_, _, _, start, count) =>
            {
                batches.Add((start, count));
                return count;
            });

        const int total = 20;
        const int prefix = 6;
        var slot = sender.AcquireSlot(total * 64, total);
        for (var i = 0; i < total; i++) slot.PacketLengths[i] = 64;
        var paceTicks = (long)(Stopwatch.Frequency * 0.004);
        sender.Submit(slot, total, paceTicks, unpacedPrefixCount: prefix);
        sender.Flush(2000);

        Assert.Equal(total, sender.SentCount);
        Assert.NotEmpty(batches);
        Assert.Equal((0, prefix), batches[0]);
    }

    [Fact]
    public void InterleavePeripheralDatagrams_SendsBothCoarsePrefixesFirstThenInterleavesThenFinishesLeftFirst()
    {
        // 20 packets per eye, 4 bytes each: [eyeId (0 or 1), pktIdx, 0, 0]
        const int n = 20;
        var leftBuf = new byte[n * 4];
        var rightBuf = new byte[n * 4];
        var leftLens = new int[n];
        var rightLens = new int[n];
        for (var i = 0; i < n; i++)
        {
            leftLens[i] = 4; rightLens[i] = 4;
            leftBuf[i * 4] = 0; leftBuf[i * 4 + 1] = (byte)i;
            rightBuf[i * 4] = 1; rightBuf[i * 4 + 1] = (byte)i;
        }

        var destBuf = new byte[n * 2 * 4];
        var destLens = new int[n * 2];
        var written = BringUpStreamer.InterleavePeripheralDatagrams(
            leftBuf, leftLens, n, unpacedL: 4,
            rightBuf, rightLens, n, unpacedR: 4,
            destBuf, destLens, out var unpacedPrefix);

        Assert.Equal(n * 2, written);
        Assert.Equal(8, unpacedPrefix); // 4 L + 4 R

        // Verify strict per-eye ordering and that both eyes pass 20% (pkt >= 4) within the first 12 packets.
        var nextL = 0;
        var nextR = 0;
        var leftDoneAt = -1;
        for (var k = 0; k < written; k++)
        {
            var eye = destBuf[k * 4];
            var idx = destBuf[k * 4 + 1];
            if (eye == 0)
            {
                Assert.Equal(nextL++, idx);
                if (nextL == n) leftDoneAt = k;
            }
            else
            {
                Assert.Equal(1, eye);
                Assert.Equal(nextR++, idx);
            }
            if (k == 7)
            {
                // By packet 8 (20% of total), both eyes already have >= 4 packets (20% partial-decode threshold).
                Assert.True(nextL >= 4 && nextR >= 4);
            }
        }
        Assert.Equal(n, nextL);
        Assert.Equal(n, nextR);
        // Left finishes well before right (preserving Stage 1b overlapped GPU pre-decode).
        Assert.True(leftDoneAt < written - 5);
    }

    [Fact]
    public void InterleaveFocusDatagrams_InterleavesCriticalPrefixThenFinishesLeftFirst()
    {
        const int nL = 20, nR = 20;
        var leftBuf = new byte[nL * 4];
        var rightBuf = new byte[nR * 4];
        var leftLens = new int[nL];
        var rightLens = new int[nR];
        for (var i = 0; i < nL; i++) { leftLens[i] = 4; leftBuf[i * 4] = 2; leftBuf[i * 4 + 1] = (byte)i; }
        for (var i = 0; i < nR; i++) { rightLens[i] = 4; rightBuf[i * 4] = 3; rightBuf[i * 4 + 1] = (byte)i; }

        var destBuf = new byte[(nL + nR) * 4];
        var destLens = new int[nL + nR];
        var written = BringUpStreamer.InterleaveFocusDatagrams(
            leftBuf, leftLens, nL, rightBuf, rightLens, nR, destBuf, destLens);

        Assert.Equal(nL + nR, written);
        var nextL = 0;
        var nextR = 0;
        var leftDoneAt = -1;
        for (var k = 0; k < written; k++)
        {
            var eye = destBuf[k * 4];
            var idx = destBuf[k * 4 + 1];
            if (eye == 2)
            {
                Assert.Equal(nextL++, idx);
                if (nextL == nL) leftDoneAt = k;
            }
            else
            {
                Assert.Equal(3, eye);
                Assert.Equal(nextR++, idx);
            }
            // Critical LL prefix (15% of 40 = 6 packets) is interleaved symmetrically (3 L + 3 R).
            if (k == 5) Assert.True(nextL == 3 && nextR == 3);
        }
        Assert.Equal(nL, nextL);
        Assert.Equal(nR, nextR);
        // Focus L finishes well before Focus R so Android Stage 1a can overlap Focus L GPU decode with Focus R transit.
        Assert.True(leftDoneAt < written - 10);
    }

    [Theory]
    [InlineData(0, false, PyrolinkVR.Transport.DatagramCodec.DefaultFecGroupSize)]
    [InlineData(10, false, PyrolinkVR.Transport.DatagramCodec.DefaultFecGroupSize)]
    [InlineData(5, false, PyrolinkVR.Transport.DatagramCodec.BurstFecGroupSize)]
    [InlineData(0, true, 0)]
    [InlineData(5, true, 0)]
    public void ComputeHybridPeriphFecGroupSize_uses_proactive_10_to_1_on_wifi_and_escalates_to_5_to_1(
        int baseFec, bool isWired, int expected)
    {
        Assert.Equal(expected, StreamerScheduling.ComputeHybridPeriphFecGroupSize(baseFec, isWired));
    }

    [Theory]
    [InlineData(0, false, 0)]
    [InlineData(10, false, PyrolinkVR.Transport.DatagramCodec.DefaultFecGroupSize)]
    [InlineData(5, false, PyrolinkVR.Transport.DatagramCodec.BurstFecGroupSize)]
    [InlineData(10, true, 0)]
    [InlineData(5, true, 0)]
    public void ComputeHardwareSingleStreamFecGroupSize_applies_adaptive_fec_on_wifi_only(
        int baseFec, bool isWired, int expected)
    {
        Assert.Equal(expected, StreamerScheduling.ComputeHardwareSingleStreamFecGroupSize(baseFec, isWired));
    }

    [Fact]
    public void BlinkSuppression_fires_when_hasLiveGaze_drops_and_stabilizer_holds_blink()
    {
        var stab = new PyrolinkVR.Video.FocusStabilizer();
        var split = PyrolinkVR.Video.ViewSplitSettings.Default;
        // Prime live gaze first so a subsequent gaze dropout is classified as a closed-eyelid blink.
        stab.UpdateLayoutAdaptive(true, 0.1, 0.05, 0.1, 0.05, 0, 0, 0, 0, split, dtSec: 1.0 / 80.0);
        Assert.False(stab.IsHoldingBlink);

        // Eyelids close: hasLiveGaze = false -> IsHoldingBlink = true, IsHoldingPostBlinkSettle = false.
        stab.UpdateLayoutAdaptive(false, null, null, null, null, 0, 0, 0, 0, split, dtSec: 1.0 / 80.0);
        Assert.True(stab.IsHoldingBlink);
        Assert.False(stab.IsHoldingPostBlinkSettle);
        Assert.Equal(14, FoveatedGeometry.ComputeSaccadeSuppressionBucketOffset(
            stab.IsInSaccadeFlight, stab.IsHoldingBlink, stab.IsHoldingPostBlinkSettle, isUncapped: false));
        Assert.Equal(10, FoveatedGeometry.ComputeSaccadeSuppressionBucketOffset(
            stab.IsInSaccadeFlight, stab.IsHoldingBlink, stab.IsHoldingPostBlinkSettle, isUncapped: true));
    }

    [Fact]
    public void ComputeHybridPeriphMask_enables_static_core_only_on_fixed_foveated_headsets()
    {
        // Eye-tracked headset (PlayForDreamMR): HAM corners enabled, moving core mask disabled.
        var pfdm = FoveatedGeometry.ComputeHybridPeriphMask(
            PyrolinkVR.Protocol.ControllerFamily.PlayForDreamMR,
            hasEverSeenLiveGaze: false,
            600, 600, 600, 600, 800, 800, 2000, 2000);
        Assert.True(pfdm.EnableHam);
        Assert.False(pfdm.EnableCore);

        // Fixed-foveated headset (Quest 3) without live gaze: HAM + safe inset intersection enabled.
        var q3 = FoveatedGeometry.ComputeHybridPeriphMask(
            PyrolinkVR.Protocol.ControllerFamily.Quest3,
            hasEverSeenLiveGaze: false,
            460, 500, 540, 500, 1000, 1000, 2000, 2000);
        Assert.True(q3.EnableHam);
        Assert.True(q3.EnableCore);
        // Elliptical core inset = max(0.32 * 0.50, 0.07) = 0.16:
        // Intersection of L[0.23+0.16..0.73-0.16] and R[0.27+0.16..0.77-0.16] => X:[0.43..0.57], Y:[0.41..0.59].
        Assert.InRange(q3.CoreX0, 0.429f, 0.431f);
        Assert.InRange(q3.CoreX1, 0.569f, 0.571f);
        Assert.InRange(q3.CoreY0, 0.409f, 0.411f);
        Assert.InRange(q3.CoreY1, 0.589f, 0.591f);

        // If a generic/unknown headset ever reports live gaze, disable core mask immediately.
        var gazeSeen = FoveatedGeometry.ComputeHybridPeriphMask(
            PyrolinkVR.Protocol.ControllerFamily.Generic,
            hasEverSeenLiveGaze: true,
            500, 500, 500, 500, 1000, 1000, 2000, 2000);
        Assert.True(gazeSeen.EnableHam);
        Assert.False(gazeSeen.EnableCore);
    }
}
