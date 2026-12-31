using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace PyrolinkVR.Encode;

/// <summary>
/// Framed TCP listener for Direct USB 3 (<c>127.0.0.1</c> via <c>adb reverse</c>) and
/// private-LAN Ethernet adapters (<c>IPAddress.Any</c>, gated by private-LAN peer checks).
/// Defaults to <see cref="IPAddress.Loopback"/> when <paramref name="bindAddress"/> is omitted.
/// </summary>
public sealed class FramedTcpListener : IDisposable
{
    private readonly TcpListener _listener;
    private bool _disposed;

    public int Port { get; }
    public IPAddress BindAddress { get; }

    public FramedTcpListener(int port, IPAddress? bindAddress = null)
    {
        BindAddress = bindAddress ?? IPAddress.Loopback;
        _listener = new TcpListener(BindAddress, port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start(backlog: 4);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public bool TryAccept(out FramedTcpDatagramChannel? channel,
        int sendBufferSize = FramedTcpDatagramChannel.AdbVideoSendBufferBytes)
    {
        channel = null;
        if (_disposed || !_listener.Pending()) return false;
        try
        {
            var client = _listener.AcceptTcpClient();
            channel = new FramedTcpDatagramChannel(client, sendBufferSize: sendBufferSize);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public async Task<FramedTcpDatagramChannel> AcceptAsync(CancellationToken ct)
    {
        var client = await _listener.AcceptTcpClientAsync(ct);
        return new FramedTcpDatagramChannel(client);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _listener.Stop(); } catch { }
    }
}

/// <summary>
/// Length-prefixed (<c>[uint16_le len][payload]</c>) datagram channel over a connected TCP socket
/// for lossless direct USB 3 streaming. Uses a bounded video send queue (drop-oldest above 1.5 MB)
/// so a stalled or unplugged USB cable never builds multi-frame latency, while control/audio
/// packets bypass video drops.
/// </summary>
public sealed class FramedTcpDatagramChannel : IDisposable
{
    public const int MaxFrameSize = 65507;
    public const int DefaultMaxQueuedVideoBytes = 2 * 1024 * 1024; // 2 MB floor (scales up to 12 MB dynamically)
    public const int AdbVideoSendBufferBytes = 1 * 1024 * 1024;  // 1 MB cap for ADB loopback bulk pipe
    public const int ControlSendBufferBytes = 64 * 1024;           // 64 KB for dedicated control/pose/audio port

    private readonly record struct QueuedFrame(byte[] Buffer, int Length, uint FrameIndex);
    private const int WriteBatchCapacity = 256 * 1024;
    private const int ReadBufferCapacity = 64 * 1024;

    private readonly TcpClient _client;
    private readonly Socket _socket;
    private volatile int _maxQueuedVideoBytes;
    private readonly object _queueLock = new();
    private readonly Queue<QueuedFrame> _controlQueue = new();
    private readonly Queue<QueuedFrame> _videoQueue = new();
    private readonly AutoResetEvent _sendSignal = new(false);
    private readonly byte[] _writeBatchBuf = new byte[WriteBatchCapacity];
    private readonly byte[] _rxBuf = new byte[ReadBufferCapacity];
    private readonly byte[] _asyncHdrBuf = new byte[2];
    private int _rxHead;
    private int _rxTail;
    private readonly Thread _writerThread;
    private bool _writerWaiting;
    private int _queuedVideoBytes;
    private long _droppedVideoPackets;
    private volatile bool _closed;
    private bool _detached;
    private bool _disposed;

    public IPEndPoint RemoteEndPoint { get; }
    public bool IsLoopbackPeer => IPAddress.IsLoopback(
        RemoteEndPoint.Address.IsIPv4MappedToIPv6 ? RemoteEndPoint.Address.MapToIPv4() : RemoteEndPoint.Address);
    public bool IsClosed => _closed;
    public long DroppedVideoPackets => Interlocked.Read(ref _droppedVideoPackets);
    public int SendBufferSize => _socket.SendBufferSize;

    public FramedTcpDatagramChannel(
        TcpClient client,
        int maxQueuedVideoBytes = DefaultMaxQueuedVideoBytes,
        int sendBufferSize = AdbVideoSendBufferBytes)
    {
        _client = client;
        _socket = client.Client;
        _maxQueuedVideoBytes = Math.Max(64 * 1024, maxQueuedVideoBytes);
        RemoteEndPoint = _socket.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.Loopback, 0);

        _client.NoDelay = true;
        _socket.NoDelay = true;
        _socket.SendBufferSize = Math.Max(16 * 1024, sendBufferSize);
        _socket.ReceiveBufferSize = 1 * 1024 * 1024;
        // Bound blocking Receive() calls so a half-open cable pull can never wedge TrackingLoop.
        _socket.ReceiveTimeout = 500;

        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "PyrolinkVR-UsbTcpWriter",
            Priority = ThreadPriority.AboveNormal,
        };
        _writerThread.Start();
    }

    public static int ComputeVideoQueueCapBytes(int targetMbps, int refreshHz)
    {
        int hz = Math.Max(refreshHz, 60);
        long frameBytes = (long)Math.Max(targetMbps, 10) * 1_000_000L / 8L / hz;
        // Allow 3 full frames of headroom so unpaced 1000-1500 Mbps frames never self-drop
        // when adb.exe is 1-2 ms behind draining the previous frame.
        long desired = frameBytes * 3L;
        return (int)Math.Clamp(desired, 2 * 1024 * 1024, 12 * 1024 * 1024);
    }

    public void EnsureVideoQueueCapBytes(int minBytes)
    {
        int clamped = Math.Clamp(minBytes, DefaultMaxQueuedVideoBytes, 12 * 1024 * 1024);
        if (clamped > _maxQueuedVideoBytes)
            _maxQueuedVideoBytes = clamped;
    }

    public void EnsureSendBufferSize(int bytes)
    {
        try
        {
            if (_socket.SendBufferSize < bytes)
                _socket.SendBufferSize = bytes;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Enqueues a single datagram framed as <c>[uint16_le len][payload]</c>.
    /// Control and audio packets (<paramref name="isVideo"/> = false) are never dropped.
    /// Video packets drop oldest queued video packets if queued bytes exceed the cap.
    /// </summary>
    public bool EnqueueSend(ReadOnlySpan<byte> datagram, bool isVideo)
    {
        if (_closed || datagram.Length == 0 || datagram.Length > MaxFrameSize)
            return false;

        int framedLen = 2 + datagram.Length;
        var rented = ArrayPool<byte>.Shared.Rent(framedLen);
        BinaryPrimitives.WriteUInt16LittleEndian(rented.AsSpan(0, 2), (ushort)datagram.Length);
        datagram.CopyTo(rented.AsSpan(2));

        bool shouldSignal = false;
        lock (_queueLock)
        {
            if (_closed)
            {
                ArrayPool<byte>.Shared.Return(rented);
                return false;
            }
            if (isVideo)
            {
                uint frameIndex = datagram.Length >= 16
                    ? BinaryPrimitives.ReadUInt32LittleEndian(datagram.Slice(12, 4))
                    : 0u;
                while (_queuedVideoBytes + framedLen > _maxQueuedVideoBytes && _videoQueue.Count > 0)
                {
                    uint dropFrame = _videoQueue.Peek().FrameIndex;
                    while (_videoQueue.Count > 0 && _videoQueue.Peek().FrameIndex == dropFrame)
                    {
                        var dropped = _videoQueue.Dequeue();
                        _queuedVideoBytes -= dropped.Length;
                        ArrayPool<byte>.Shared.Return(dropped.Buffer);
                        Interlocked.Increment(ref _droppedVideoPackets);
                    }
                }
                _videoQueue.Enqueue(new QueuedFrame(rented, framedLen, frameIndex));
                _queuedVideoBytes += framedLen;
            }
            else
            {
                _controlQueue.Enqueue(new QueuedFrame(rented, framedLen, 0u));
            }
            if (_writerWaiting)
            {
                _writerWaiting = false;
                shouldSignal = true;
            }
        }
        if (shouldSignal)
            SignalWriter();
        return true;
    }

    /// <summary>
    /// Packs a batch of datagrams into pre-framed chunks (up to <see cref="WriteBatchCapacity"/> each)
    /// in a single queue lock acquisition so <see cref="WriterLoop"/> can send each chunk directly
    /// without a second per-datagram copy into <c>_writeBatchBuf</c>.
    /// </summary>
    public int EnqueueSendBatch(byte[] buffer, int[] offsets, int[] lengths, int startIndex, int count, bool isVideo)
    {
        if (_closed || count <= 0)
            return 0;

        int enqueued = 0;
        int idx = 0;
        while (idx < count && !_closed)
        {
            int chunkEnd = idx;
            int chunkBytes = 0;
            while (chunkEnd < count)
            {
                int len = lengths[startIndex + chunkEnd];
                if (len <= 0 || len > MaxFrameSize)
                    break;
                int framedLen = 2 + len;
                if (chunkEnd > idx && chunkBytes + framedLen > WriteBatchCapacity)
                    break;
                chunkBytes += framedLen;
                chunkEnd++;
                if (chunkBytes >= WriteBatchCapacity)
                    break;
            }
            if (chunkEnd == idx)
            {
                idx++;
                continue;
            }

            var rented = ArrayPool<byte>.Shared.Rent(chunkBytes);
            int writeOff = 0;
            uint firstFrameIndex = 0u;
            for (int k = idx; k < chunkEnd; k++)
            {
                int srcOff = offsets[startIndex + k];
                int len = lengths[startIndex + k];
                if (isVideo && k == idx && len >= 16)
                    firstFrameIndex = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(srcOff + 12, 4));
                BinaryPrimitives.WriteUInt16LittleEndian(rented.AsSpan(writeOff, 2), (ushort)len);
                Buffer.BlockCopy(buffer, srcOff, rented, writeOff + 2, len);
                writeOff += 2 + len;
            }

            bool shouldSignal = false;
            lock (_queueLock)
            {
                if (_closed)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    return enqueued;
                }
                if (isVideo)
                {
                    while (_queuedVideoBytes + chunkBytes > _maxQueuedVideoBytes && _videoQueue.Count > 0)
                    {
                        uint dropFrame = _videoQueue.Peek().FrameIndex;
                        while (_videoQueue.Count > 0 && _videoQueue.Peek().FrameIndex == dropFrame)
                        {
                            var dropped = _videoQueue.Dequeue();
                            _queuedVideoBytes -= dropped.Length;
                            ArrayPool<byte>.Shared.Return(dropped.Buffer);
                            Interlocked.Increment(ref _droppedVideoPackets);
                        }
                    }
                    _videoQueue.Enqueue(new QueuedFrame(rented, chunkBytes, firstFrameIndex));
                    _queuedVideoBytes += chunkBytes;
                }
                else
                {
                    _controlQueue.Enqueue(new QueuedFrame(rented, chunkBytes, 0u));
                }
                if (_writerWaiting)
                {
                    _writerWaiting = false;
                    shouldSignal = true;
                }
            }
            if (shouldSignal)
                SignalWriter();

            enqueued += chunkEnd - idx;
            idx = chunkEnd;
        }
        return enqueued;
    }

    private void WriterLoop()
    {
        while (!_closed)
        {
            int batchLen = 0;
            QueuedFrame oversized = default;

            lock (_queueLock)
            {
                // Coalesce queued control (priority) and video frames into a single 64 KB batch
                // write to cut Winsock + adb loopback TCP syscalls by ~45x at high bitrates.
                while (_controlQueue.Count > 0)
                {
                    var peek = _controlQueue.Peek();
                    if (peek.Length > WriteBatchCapacity)
                    {
                        if (batchLen > 0) break;
                        oversized = _controlQueue.Dequeue();
                        break;
                    }
                    if (batchLen + peek.Length > WriteBatchCapacity) break;
                    var item = _controlQueue.Dequeue();
                    Buffer.BlockCopy(item.Buffer, 0, _writeBatchBuf, batchLen, item.Length);
                    batchLen += item.Length;
                    ArrayPool<byte>.Shared.Return(item.Buffer);
                }

                if (oversized.Buffer is null)
                {
                    while (_videoQueue.Count > 0)
                    {
                        var peek = _videoQueue.Peek();
                        // Zero-copy fast path: if a single pre-framed chunk is already large (>= 32 KB)
                        // and no control packets are pending in _writeBatchBuf, send it directly without
                        // copying into _writeBatchBuf.
                        if (peek.Length > WriteBatchCapacity || (batchLen == 0 && peek.Length >= 32 * 1024))
                        {
                            if (batchLen > 0) break;
                            oversized = _videoQueue.Dequeue();
                            _queuedVideoBytes -= oversized.Length;
                            break;
                        }
                        if (batchLen + peek.Length > WriteBatchCapacity) break;
                        var item = _videoQueue.Dequeue();
                        _queuedVideoBytes -= item.Length;
                        Buffer.BlockCopy(item.Buffer, 0, _writeBatchBuf, batchLen, item.Length);
                        batchLen += item.Length;
                        ArrayPool<byte>.Shared.Return(item.Buffer);
                    }
                }

                if (batchLen == 0 && oversized.Buffer is null)
                {
                    _writerWaiting = true;
                }
            }

            if (batchLen == 0 && oversized.Buffer is null)
            {
                _sendSignal.WaitOne(25);
                continue;
            }

            bool ok;
            if (oversized.Buffer is not null)
            {
                ok = SendAll(oversized.Buffer, oversized.Length);
                ArrayPool<byte>.Shared.Return(oversized.Buffer);
            }
            else
            {
                ok = SendAll(_writeBatchBuf, batchLen);
            }

            if (!ok)
            {
                MarkClosed();
                break;
            }
        }

        // Return any remaining pooled buffers on shutdown.
        lock (_queueLock)
        {
            while (_controlQueue.Count > 0) ArrayPool<byte>.Shared.Return(_controlQueue.Dequeue().Buffer);
            while (_videoQueue.Count > 0) ArrayPool<byte>.Shared.Return(_videoQueue.Dequeue().Buffer);
            _queuedVideoBytes = 0;
        }
    }

    private bool SendAll(byte[] buffer, int length)
    {
        int offset = 0;
        while (offset < length && !_closed)
        {
            try
            {
                int sent = _socket.Send(buffer, offset, length - offset, SocketFlags.None);
                if (sent <= 0) return false;
                offset += sent;
            }
            catch (SocketException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
        return offset == length;
    }

    /// <summary>
    /// Reads one complete framed datagram synchronously with <paramref name="timeoutMs"/> poll wait
    /// using a 64 KB user-space read buffer to minimize socket syscalls during active streaming.
    /// Returns: <c>&gt; 0</c> bytes received, <c>0</c> on timeout, or <c>-1</c> on EOF/error.
    /// </summary>
    public int TryReceiveDatagram(byte[] buffer, int timeoutMs)
    {
        if (_closed) return -1;
        try
        {
            if (_rxTail - _rxHead < 2)
            {
                if (!RefillRxBuffer(timeoutMs, out bool timedOut))
                {
                    if (timedOut) return 0;
                    MarkClosed();
                    return -1;
                }
                while (_rxTail - _rxHead < 2)
                {
                    if (!RefillRxBuffer(2000, out _))
                    {
                        MarkClosed();
                        return -1;
                    }
                }
            }

            int len = BinaryPrimitives.ReadUInt16LittleEndian(_rxBuf.AsSpan(_rxHead, 2));
            if (len <= 0 || len > MaxFrameSize || len > buffer.Length)
            {
                MarkClosed();
                return -1;
            }
            _rxHead += 2;

            int copied = 0;
            while (copied < len)
            {
                int avail = _rxTail - _rxHead;
                if (avail > 0)
                {
                    int take = Math.Min(avail, len - copied);
                    Buffer.BlockCopy(_rxBuf, _rxHead, buffer, copied, take);
                    _rxHead += take;
                    copied += take;
                    if (_rxHead == _rxTail) _rxHead = _rxTail = 0;
                }
                else
                {
                    if (!RefillRxBuffer(2000, out _))
                    {
                        MarkClosed();
                        return -1;
                    }
                }
            }

            return len;
        }
        catch (SocketException)
        {
            MarkClosed();
            return -1;
        }
        catch (ObjectDisposedException)
        {
            MarkClosed();
            return -1;
        }
    }

    private bool RefillRxBuffer(int timeoutMs, out bool timedOut)
    {
        timedOut = false;
        int avail = _rxTail - _rxHead;
        if (avail > 0 && _rxHead > 0)
        {
            Buffer.BlockCopy(_rxBuf, _rxHead, _rxBuf, 0, avail);
            _rxHead = 0;
            _rxTail = avail;
        }
        else if (avail == 0)
        {
            _rxHead = 0;
            _rxTail = 0;
        }

        if (!_socket.Poll(timeoutMs * 1000, SelectMode.SelectRead))
        {
            timedOut = true;
            return false;
        }

        int n;
        try
        {
            n = _socket.Receive(_rxBuf, _rxTail, _rxBuf.Length - _rxTail, SocketFlags.None);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
        {
            timedOut = true;
            return false;
        }
        if (n <= 0) return false;
        _rxTail += n;
        return true;
    }

    public async Task<int> TryReceiveDatagramAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_closed) return -1;
        try
        {
            if (!await ReceiveExactAsync(_asyncHdrBuf, ct))
            {
                MarkClosed();
                return -1;
            }

            int len = BinaryPrimitives.ReadUInt16LittleEndian(_asyncHdrBuf);
            if (len <= 0 || len > MaxFrameSize || len > buffer.Length)
            {
                MarkClosed();
                return -1;
            }

            if (!await ReceiveExactAsync(buffer[..len], ct))
            {
                MarkClosed();
                return -1;
            }

            return len;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch
        {
            MarkClosed();
            return -1;
        }
    }

    private bool ReceiveExact(Span<byte> dst, int timeoutMs)
    {
        _socket.ReceiveTimeout = timeoutMs;
        int offset = 0;
        while (offset < dst.Length)
        {
            int n = _socket.Receive(dst[offset..], SocketFlags.None);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private async Task<bool> ReceiveExactAsync(Memory<byte> dst, CancellationToken ct)
    {
        int offset = 0;
        int avail = _rxTail - _rxHead;
        if (avail > 0)
        {
            int take = Math.Min(avail, dst.Length);
            _rxBuf.AsSpan(_rxHead, take).CopyTo(dst.Span.Slice(0, take));
            _rxHead += take;
            if (_rxHead == _rxTail) _rxHead = _rxTail = 0;
            offset += take;
        }
        while (offset < dst.Length)
        {
            int n = await _socket.ReceiveAsync(dst[offset..], SocketFlags.None, ct);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private void SignalWriter()
    {
        if (_disposed) return;
        try { _sendSignal.Set(); } catch (ObjectDisposedException) { }
    }

    private void MarkClosed()
    {
        _closed = true;
        SignalWriter();
    }

    /// <summary>
    /// Stops the channel's background writer thread and transfers ownership of the underlying
    /// <see cref="TcpClient"/> to the caller without closing the socket (used when handing a
    /// loopback TCP connection directly to <see cref="UdpSpeedTestHost.HandleTcpSpeedTestAsync"/>).
    /// </summary>
    internal TcpClient DetachTcpClient() => DetachTcpClient(out _);

    internal TcpClient DetachTcpClient(out byte[] prefetchedRxBytes)
    {
        _detached = true;
        MarkClosed();
        try { _writerThread.Join(500); } catch { }
        int avail = _rxTail - _rxHead;
        if (avail > 0)
        {
            prefetchedRxBytes = _rxBuf.AsSpan(_rxHead, avail).ToArray();
            _rxHead = _rxTail = 0;
        }
        else
        {
            prefetchedRxBytes = [];
        }
        return _client;
    }

    public void Dispose()
    {
        if (_disposed) return;
        // Signal _sendSignal before setting _disposed so WriterLoop wakes immediately
        // instead of stalling up to 25 ms in WaitOne(25).
        MarkClosed();
        _disposed = true;
        if (!_detached)
        {
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            try { _client.Close(); } catch { }
        }
        try { _writerThread.Join(500); } catch { }
        _sendSignal.Dispose();
    }
}
