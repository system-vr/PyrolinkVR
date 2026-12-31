using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace PyrolinkVR.Encode;

/// <summary>
/// Handles in-VR LAN download speed test control packets (<c>SPD1</c> / <c>SPD0</c>) arriving
/// on the standby handshake socket and paces stepped-rate UDP flood datagrams (<c>SPD2</c>)
/// back to the requesting headset endpoint.
/// </summary>
public sealed class UdpSpeedTestHost : IDisposable
{
    /// <summary>'SPD1' LE: start download flood request (14 bytes).</summary>
    public const uint StartMagic = 0x31445053;

    /// <summary>'SPD0' LE: stop active download flood request (8 bytes).</summary>
    public const uint StopMagic = 0x30445053;

    /// <summary>'SPD2' LE: download flood payload datagram header.</summary>
    public const uint DataMagic = 0x32445053;

    /// <summary>'SPDE' LE: download flood completion marker (16 bytes).</summary>
    public const uint EndMagic = 0x45445053;

    public const int StartPacketSize = 14;
    public const int StopPacketSize = 8;
    public const int DataHeaderSize = 16;

    private static readonly int[] DefaultRateTiersMbps = [150, 300, 500, 750, 1000, 1350, 1700, 2000];
    private static readonly TimeSpan DefaultPerIpCooldown = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly Func<IPAddress, bool> _isAuthorizedPeer;
    private readonly TimeSpan _perIpCooldown;
    private readonly ConcurrentDictionary<IPAddress, long> _lastRunTimestamps = new();
    private int _activeTests;
    private CancellationTokenSource? _activeCts;
    private Task? _activeTask;
    private uint _activeNonce;
    private Action<string>? _log;
    private bool _disposed;

    public const byte ReasonPairingRequired = 1;
    public const byte ReasonBusy = 2;
    public const byte ReasonCooldown = 3;

    private static void SendErrorReply(IPEndPoint remoteEndPoint, byte reason)
    {
        Span<byte> pkt = stackalloc byte[5];
        pkt[0] = (byte)'S';
        pkt[1] = (byte)'P';
        pkt[2] = (byte)'D';
        pkt[3] = (byte)'E';
        pkt[4] = reason;
        try
        {
            using var udp = new Socket(remoteEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            udp.SendTo(pkt, SocketFlags.None, remoteEndPoint);
        }
        catch
        {
            // Best-effort diagnostic reply; never throw on UDP send failure.
        }
    }

    public static bool IsStartPacket(ReadOnlySpan<byte> datagram) =>
        datagram.Length >= StartPacketSize &&
        BinaryPrimitives.ReadUInt32LittleEndian(datagram) == StartMagic;

    public UdpSpeedTestHost(Func<IPAddress, bool>? isAuthorizedPeer = null, TimeSpan? perIpCooldown = null)
    {
        _isAuthorizedPeer = isAuthorizedPeer ?? IPAddress.IsLoopback;
        _perIpCooldown = perIpCooldown ?? DefaultPerIpCooldown;
    }

    public void SetLogger(Action<string>? log)
    {
        lock (_gate) _log = log;
    }

    /// <summary>
    /// Inspects an incoming UDP datagram from the handshake socket. Returns <c>true</c> if it was
    /// consumed as a speed test control packet (<c>SPD1</c> or <c>SPD0</c>).
    /// </summary>
    public bool TryHandlePacket(ReadOnlySpan<byte> datagram, IPEndPoint remote)
    {
        if (datagram.Length < 8)
            return false;

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(datagram);
        if (magic == StopMagic)
        {
            var remoteIp = remote.Address.IsIPv4MappedToIPv6
                ? remote.Address.MapToIPv4()
                : remote.Address;
            if (!_isAuthorizedPeer(remoteIp))
                return true;

            uint nonce = BinaryPrimitives.ReadUInt32LittleEndian(datagram.Slice(4));
            StopActive(nonce);
            return true;
        }

        if (magic == StartMagic && datagram.Length >= StartPacketSize)
        {
            var remoteIp = remote.Address.IsIPv4MappedToIPv6
                ? remote.Address.MapToIPv4()
                : remote.Address;
            if (!_isAuthorizedPeer(remoteIp))
            {
                Action<string>? log;
                lock (_gate) log = _log;
                log?.Invoke($"  speed-test  rejected SPD1 from {remoteIp} (pairing required — connect to VR once to approve this headset)");
                SendErrorReply(remote, ReasonPairingRequired);
                return true;
            }

            uint nonce = BinaryPrimitives.ReadUInt32LittleEndian(datagram.Slice(4));

            // Silently ignore duplicate SPD1 retries for an already-running test with the same nonce
            // (client resends SPD1 every ~280 ms until the first SPD2 packet arrives).
            lock (_gate)
            {
                if (_activeCts is not null && _activeNonce == nonce)
                    return true;
            }

            long now = Stopwatch.GetTimestamp();
            if (_perIpCooldown > TimeSpan.Zero &&
                _lastRunTimestamps.TryGetValue(remoteIp, out long lastTicks) &&
                Stopwatch.GetElapsedTime(lastTicks, now) < _perIpCooldown)
            {
                SendErrorReply(remote, ReasonCooldown);
                return true;
            }

            if (Interlocked.CompareExchange(ref _activeTests, 1, 0) != 0)
            {
                SendErrorReply(remote, ReasonBusy);
                return true;
            }

            _lastRunTimestamps[remoteIp] = now;
            int durationMs = Math.Clamp((int)BinaryPrimitives.ReadUInt16LittleEndian(datagram.Slice(8)), 1000, 15_000);
            int maxMbps = Math.Clamp((int)BinaryPrimitives.ReadUInt16LittleEndian(datagram.Slice(10)), 25, 2500);
            int payloadBytes = Math.Clamp((int)BinaryPrimitives.ReadUInt16LittleEndian(datagram.Slice(12)), 64, 1472);
            try
            {
                StartRun(new IPEndPoint(remote.Address, remote.Port), nonce, durationMs, maxMbps, payloadBytes);
            }
            catch
            {
                Interlocked.Exchange(ref _activeTests, 0);
                throw;
            }
            return true;
        }

        return false;
    }

    /// <summary>Stops any active speed test flood (or only the matching non-zero nonce).</summary>
    public void StopActive(uint nonce = 0)
    {
        CancellationTokenSource? ctsToCancel = null;
        Action<string>? log = null;
        lock (_gate)
        {
            if (_activeCts is null) return;
            if (nonce != 0 && _activeNonce != nonce) return;
            ctsToCancel = _activeCts;
            _activeCts = null;
            _activeNonce = 0;
            log = _log;
        }

        try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { }
        log?.Invoke("  speed-test  stopped by client");
    }

    /// <summary>
    /// Handles a Direct USB (<c>adb reverse</c>) speed test over a length-prefixed framed TCP
    /// connection. Floods stepped <c>[u16_le len][SPD2...]</c> frames for the requested duration,
    /// sends the <c>SPDE</c> completion marker, and closes the connection cleanly when finished.
    /// </summary>
    public async Task HandleTcpSpeedTestAsync(
        TcpClient client,
        ReadOnlyMemory<byte> firstDatagram,
        CancellationToken ct)
    {
        using (client)
        {
            client.NoDelay = true;
            client.SendBufferSize = 4 * 1024 * 1024;
            await using NetworkStream stream = client.GetStream();

            if (!IsStartPacket(firstDatagram.Span))
                return;

            var span = firstDatagram.Span;
            uint nonce = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4, 4));
            int durationMs = Math.Clamp((int)BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(8, 2)), 500, 15_000);
            int maxMbps = Math.Clamp((int)BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(10, 2)), 10, 2500);
            int payloadBytes = Math.Clamp((int)BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(12, 2)), 64, 1472);

            if (Interlocked.CompareExchange(ref _activeTests, 1, 0) != 0)
            {
                await SendTcpErrorAsync(stream, ReasonBusy, ct);
                return;
            }

            CancellationTokenSource linkedCts;
            Action<string>? log;
            lock (_gate)
            {
                if (_disposed)
                {
                    Interlocked.Exchange(ref _activeTests, 0);
                    return;
                }
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _activeCts = linkedCts;
                _activeNonce = nonce;
                log = _log;
            }

            var tiers = BuildTiers(maxMbps);
            double stepMs = durationMs / (double)tiers.Length;
            uint peakOfferedX10 = (uint)(tiers[^1] * 10);
            uint sequence = 0;

            try
            {
                log?.Invoke($"  speed-test  starting stepped USB TCP download flood ({durationMs} ms, up to {maxMbps} Mbps)");

                byte[] frame = new byte[2 + payloadBytes];
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), (ushort)payloadBytes);
                BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(2, 4), DataMagic);
                BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(6, 4), nonce);
                // Deterministic non-zero body so USB/TCP drivers cannot compress zeros.
                for (int i = 2 + DataHeaderSize; i < frame.Length; i++)
                    frame[i] = (byte)(i * 31 + 7);

                var token = linkedCts.Token;
                var clock = Stopwatch.StartNew();
                for (int tierIdx = 0; tierIdx < tiers.Length && !token.IsCancellationRequested; tierIdx++)
                {
                    int tierMbps = tiers[tierIdx];
                    uint offeredX10 = (uint)(tierMbps * 10);
                    BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(14, 4), offeredX10);

                    double bytesPerSec = tierMbps * 1e6 / 8.0;
                    double tierEndMs = (tierIdx + 1) * stepMs;
                    double tierStartMs = clock.Elapsed.TotalMilliseconds;
                    long tierBytesSent = 0;

                    while (!token.IsCancellationRequested)
                    {
                        double nowMs = clock.Elapsed.TotalMilliseconds;
                        if (nowMs >= tierEndMs) break;

                        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(10, 4), sequence++);
                        await stream.WriteAsync(frame, token);
                        tierBytesSent += payloadBytes;

                        double elapsedSec = (clock.Elapsed.TotalMilliseconds - tierStartMs) / 1000.0;
                        double targetSec = tierBytesSent / bytesPerSec;
                        if (targetSec > elapsedSec + 0.002)
                        {
                            int sleepMs = (int)((targetSec - elapsedSec) * 1000.0);
                            if (sleepMs > 0)
                                await Task.Delay(sleepMs, token);
                        }
                    }
                }

                if (!token.IsCancellationRequested)
                {
                    byte[] endFrame = new byte[2 + DataHeaderSize];
                    BinaryPrimitives.WriteUInt16LittleEndian(endFrame.AsSpan(0, 2), (ushort)DataHeaderSize);
                    BinaryPrimitives.WriteUInt32LittleEndian(endFrame.AsSpan(2, 4), EndMagic);
                    BinaryPrimitives.WriteUInt32LittleEndian(endFrame.AsSpan(6, 4), nonce);
                    BinaryPrimitives.WriteUInt32LittleEndian(endFrame.AsSpan(10, 4), sequence);
                    BinaryPrimitives.WriteUInt32LittleEndian(endFrame.AsSpan(14, 4), peakOfferedX10);
                    await stream.WriteAsync(endFrame, token);
                    await stream.FlushAsync(token);

                    double elapsedSec = Math.Max(0.001, clock.Elapsed.TotalSeconds);
                    double avgMbps = sequence * (double)payloadBytes * 8.0 / elapsedSec / 1e6;
                    log?.Invoke($"  speed-test  finished USB TCP {sequence} pkts in {elapsedSec:F1} s (avg {avgMbps:F0} Mbps)");
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
            finally
            {
                Interlocked.Exchange(ref _activeTests, 0);
                lock (_gate)
                {
                    if (ReferenceEquals(_activeCts, linkedCts))
                    {
                        _activeCts = null;
                        _activeNonce = 0;
                    }
                }
                linkedCts.Dispose();
            }
        }
    }

    private static async Task SendTcpErrorAsync(NetworkStream stream, byte reason, CancellationToken ct)
    {
        byte[] err = new byte[2 + 5];
        BinaryPrimitives.WriteUInt16LittleEndian(err.AsSpan(0, 2), 5);
        err[2] = (byte)'S';
        err[3] = (byte)'P';
        err[4] = (byte)'D';
        err[5] = (byte)'E';
        err[6] = reason;
        try
        {
            await stream.WriteAsync(err, ct);
            await stream.FlushAsync(ct);
        }
        catch { }
    }

    private void StartRun(IPEndPoint target, uint nonce, int durationMs, int maxMbps, int payloadBytes)
    {
        CancellationTokenSource? prevCts;
        CancellationTokenSource newCts;
        Action<string>? log;

        lock (_gate)
        {
            if (_disposed)
            {
                Interlocked.Exchange(ref _activeTests, 0);
                return;
            }
            // Ignore duplicate retries for a run that is already active.
            if (_activeCts is not null && _activeNonce == nonce)
            {
                Interlocked.Exchange(ref _activeTests, 0);
                return;
            }

            prevCts = _activeCts;
            newCts = new CancellationTokenSource();
            _activeCts = newCts;
            _activeNonce = nonce;
            log = _log;
        }

        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        log?.Invoke($"  speed-test  starting stepped UDP download flood to {target} ({durationMs} ms, up to {maxMbps} Mbps)");
        var ct = newCts.Token;
        // RunFlood is a synchronous pacing/spin-wait loop that runs for up to 15 s;
        // give it a dedicated thread so it never starves or gets starved by the shared ThreadPool.
        var task = Task.Factory.StartNew(
            () => RunFlood(target, nonce, durationMs, maxMbps, payloadBytes, newCts, log, ct),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        lock (_gate) _activeTask = task;
    }

    private void RunFlood(
        IPEndPoint target,
        uint nonce,
        int durationMs,
        int maxMbps,
        int payloadBytes,
        CancellationTokenSource ownCts,
        Action<string>? log,
        CancellationToken ct)
    {
        var tiers = BuildTiers(maxMbps);
        double stepMs = durationMs / (double)tiers.Length;
        uint peakOfferedX10 = (uint)(tiers[^1] * 10);
        uint sequence = 0;

        try
        {
            using var udp = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
            {
                SendBufferSize = 4 << 20
            };

            var datagram = new byte[payloadBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(0, 4), DataMagic);
            BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(4, 4), nonce);

            var clock = Stopwatch.StartNew();
            for (int tierIdx = 0; tierIdx < tiers.Length && !ct.IsCancellationRequested; tierIdx++)
            {
                int tierMbps = tiers[tierIdx];
                uint offeredX10 = (uint)(tierMbps * 10);
                BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(12, 4), offeredX10);

                double packetsPerSec = tierMbps * 1e6 / 8.0 / payloadBytes;
                double intervalMs = 1000.0 / packetsPerSec;
                double tierEndMs = (tierIdx + 1) * stepMs;
                double nextSendMs = clock.Elapsed.TotalMilliseconds;

                while (!ct.IsCancellationRequested)
                {
                    double nowMs = clock.Elapsed.TotalMilliseconds;
                    if (nowMs >= tierEndMs) break;

                    if (nowMs < nextSendMs)
                    {
                        if (nextSendMs - nowMs > 2.0) Thread.Sleep(1);
                        else Thread.SpinWait(32);
                        continue;
                    }

                    BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(8, 4), sequence);
                    try
                    {
                        udp.SendTo(datagram, target);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.NoBufferSpaceAvailable or SocketError.WouldBlock)
                    {
                        // Kernel TX queue momentarily full during high-rate flood; yield briefly instead of aborting SPDE.
                        Thread.Sleep(1);
                        continue;
                    }
                    sequence++;
                    nextSendMs += intervalMs;

                    if (nowMs - nextSendMs > 50.0)
                        nextSendMs = nowMs;
                }
            }

            // Send completion marker 3 times even on fast finishes (not on cancellation)
            if (!ct.IsCancellationRequested)
            {
                var endPacket = new byte[DataHeaderSize];
                BinaryPrimitives.WriteUInt32LittleEndian(endPacket.AsSpan(0, 4), EndMagic);
                BinaryPrimitives.WriteUInt32LittleEndian(endPacket.AsSpan(4, 4), nonce);
                BinaryPrimitives.WriteUInt32LittleEndian(endPacket.AsSpan(8, 4), sequence);
                BinaryPrimitives.WriteUInt32LittleEndian(endPacket.AsSpan(12, 4), peakOfferedX10);
                for (int i = 0; i < 3; i++)
                {
                    try { udp.SendTo(endPacket, target); }
                    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.NoBufferSpaceAvailable or SocketError.WouldBlock) { }
                    Thread.Sleep(5);
                }

                double elapsedSec = Math.Max(0.001, clock.Elapsed.TotalSeconds);
                double avgMbps = sequence * payloadBytes * 8.0 / elapsedSec / 1e6;
                log?.Invoke($"  speed-test  finished {sequence} pkts in {elapsedSec:F1} s (avg offered {avgMbps:F0} Mbps)");
            }
        }
        catch (SocketException ex)
        {
            log?.Invoke($"  speed-test  socket error: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _activeTests, 0);
            lock (_gate)
            {
                if (ReferenceEquals(_activeCts, ownCts))
                {
                    _activeCts = null;
                    _activeNonce = 0;
                }
            }
            ownCts.Dispose();
        }
    }

    public static int[] BuildTiers(int maxMbps)
    {
        var list = new List<int>(DefaultRateTiersMbps.Length + 1);
        foreach (var tier in DefaultRateTiersMbps)
        {
            if (tier <= maxMbps)
                list.Add(tier);
        }

        if (list.Count == 0 || list[^1] < maxMbps)
        {
            // For small custom limits (e.g., tests or 100 Mbps links), ensure a progressive ramp up to maxMbps.
            if (list.Count == 0 && maxMbps >= 50)
                list.Add(maxMbps / 2);
            list.Add(maxMbps);
        }

        return [.. list];
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            cts = _activeCts;
            _activeCts = null;
            task = _activeTask;
            _activeTask = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        try { task?.Wait(TimeSpan.FromSeconds(1)); } catch { }
    }
}
