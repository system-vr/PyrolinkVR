using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace PyrolinkVR.Encode;

/// <summary>
/// Loopback-only TCP listener (<c>127.0.0.1:&lt;port&gt;</c>) for direct USB 3 connections
/// tunneled via <c>adb reverse tcp:&lt;port&gt; tcp:&lt;port&gt;</c>. Never binds to LAN interfaces
/// and never triggers Windows Firewall prompts.
/// </summary>
public sealed class FramedTcpListener : IDisposable
{
    private readonly TcpListener _listener;
    private bool _disposed;

    public int Port { get; }

    public FramedTcpListener(int port)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start(backlog: 4);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public bool TryAccept(out FramedTcpDatagramChannel? channel)
    {
        channel = null;
        if (_disposed || !_listener.Pending()) return false;
        try
        {
            var client = _listener.AcceptTcpClient();
            channel = new FramedTcpDatagramChannel(client);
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
    public const int DefaultMaxQueuedVideoBytes = 1536 * 1024; // ~1.5 MB (~2 frames)

    private readonly TcpClient _client;
    private readonly Socket _socket;
    private readonly int _maxQueuedVideoBytes;
    private readonly object _queueLock = new();
    private readonly Queue<byte[]> _controlQueue = new();
    private readonly Queue<byte[]> _videoQueue = new();
    private readonly AutoResetEvent _sendSignal = new(false);
    private readonly Thread _writerThread;
    private int _queuedVideoBytes;
    private long _droppedVideoPackets;
    private volatile bool _closed;
    private bool _detached;
    private bool _disposed;

    public IPEndPoint RemoteEndPoint { get; }
    public bool IsClosed => _closed;
    public long DroppedVideoPackets => Interlocked.Read(ref _droppedVideoPackets);

    public FramedTcpDatagramChannel(TcpClient client, int maxQueuedVideoBytes = DefaultMaxQueuedVideoBytes)
    {
        _client = client;
        _socket = client.Client;
        _maxQueuedVideoBytes = Math.Max(64 * 1024, maxQueuedVideoBytes);
        RemoteEndPoint = _socket.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.Loopback, 0);

        _client.NoDelay = true;
        _socket.NoDelay = true;
        _socket.SendBufferSize = 4 * 1024 * 1024;
        _socket.ReceiveBufferSize = 1 * 1024 * 1024;

        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "PyrolinkVR-UsbTcpWriter",
            Priority = ThreadPriority.AboveNormal,
        };
        _writerThread.Start();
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

        var framed = new byte[2 + datagram.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(framed.AsSpan(0, 2), (ushort)datagram.Length);
        datagram.CopyTo(framed.AsSpan(2));

        lock (_queueLock)
        {
            if (_closed) return false;
            if (isVideo)
            {
                while (_queuedVideoBytes + framed.Length > _maxQueuedVideoBytes && _videoQueue.Count > 0)
                {
                    var dropped = _videoQueue.Dequeue();
                    _queuedVideoBytes -= dropped.Length;
                    Interlocked.Increment(ref _droppedVideoPackets);
                }
                _videoQueue.Enqueue(framed);
                _queuedVideoBytes += framed.Length;
            }
            else
            {
                _controlQueue.Enqueue(framed);
            }
        }
        _sendSignal.Set();
        return true;
    }

    private void WriterLoop()
    {
        while (!_closed)
        {
            byte[]? next = null;
            lock (_queueLock)
            {
                if (_controlQueue.Count > 0)
                {
                    next = _controlQueue.Dequeue();
                }
                else if (_videoQueue.Count > 0)
                {
                    next = _videoQueue.Dequeue();
                    _queuedVideoBytes -= next.Length;
                }
            }

            if (next is null)
            {
                _sendSignal.WaitOne(25);
                continue;
            }

            if (!SendAll(next))
            {
                MarkClosed();
                break;
            }
        }
    }

    private bool SendAll(byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length && !_closed)
        {
            try
            {
                int sent = _socket.Send(buffer, offset, buffer.Length - offset, SocketFlags.None);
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
        return offset == buffer.Length;
    }

    /// <summary>
    /// Reads one complete framed datagram synchronously with <paramref name="timeoutMs"/> poll wait.
    /// Returns: <c>&gt; 0</c> bytes received, <c>0</c> on timeout, or <c>-1</c> on EOF/error.
    /// </summary>
    public int TryReceiveDatagram(byte[] buffer, int timeoutMs)
    {
        if (_closed) return -1;
        try
        {
            if (!_socket.Poll(timeoutMs * 1000, SelectMode.SelectRead))
                return 0;

            Span<byte> hdr = stackalloc byte[2];
            if (!ReceiveExact(hdr, 2000))
            {
                MarkClosed();
                return -1;
            }

            int len = BinaryPrimitives.ReadUInt16LittleEndian(hdr);
            if (len <= 0 || len > MaxFrameSize || len > buffer.Length)
            {
                MarkClosed();
                return -1;
            }

            if (!ReceiveExact(buffer.AsSpan(0, len), 2000))
            {
                MarkClosed();
                return -1;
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

    public async Task<int> TryReceiveDatagramAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_closed) return -1;
        try
        {
            var hdr = new byte[2];
            if (!await ReceiveExactAsync(hdr, ct))
            {
                MarkClosed();
                return -1;
            }

            int len = BinaryPrimitives.ReadUInt16LittleEndian(hdr);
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
        while (offset < dst.Length)
        {
            int n = await _socket.ReceiveAsync(dst[offset..], SocketFlags.None, ct);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
    }

    private void MarkClosed()
    {
        _closed = true;
        _sendSignal.Set();
    }

    /// <summary>
    /// Stops the channel's background writer thread and transfers ownership of the underlying
    /// <see cref="TcpClient"/> to the caller without closing the socket (used when handing a
    /// loopback TCP connection directly to <see cref="UdpSpeedTestHost.HandleTcpSpeedTestAsync"/>).
    /// </summary>
    internal TcpClient DetachTcpClient()
    {
        _detached = true;
        MarkClosed();
        try { _writerThread.Join(500); } catch { }
        return _client;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        MarkClosed();
        if (!_detached)
        {
            try { _socket.Shutdown(SocketShutdown.Both); } catch { }
            try { _client.Close(); } catch { }
        }
        try { _writerThread.Join(500); } catch { }
        _sendSignal.Dispose();
    }
}
