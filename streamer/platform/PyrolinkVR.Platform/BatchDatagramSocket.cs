using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using PyrolinkVR.Transport;

namespace PyrolinkVR.Platform;

/// <summary>
/// UDP socket tuned for the video path: batch send, poll-style receive,
/// loss observability. Every OS call this type makes lives here so the rest
/// of the streamer never touches System.Net.Sockets directly (platform
/// isolation rule).
/// </summary>
/// <remarks>
/// Design notes, in the order the wire discipline demands them:
/// <list type="number">
/// <item><description>
/// <see cref="DontFragment"/> is set so an oversized send fails locally with
/// EMSGSIZE instead of vanishing into a router-side drop the app never sees.
/// IP_MTU_DISCOVER on Linux and IP_DONTFRAG on Windows both reject the send
/// at the local stack, which turns silent loss into a countable error.
/// </description></item>
/// <item><description>
/// The receive buffer defaults to 4 MB. A too-small kernel buffer drops
/// bursts before the application observes them, and adaptive bitrate cannot
/// react to loss it never sees. 4 MB absorbs roughly 2.9 ms of traffic at
/// 1.2 Gbps — enough to survive scheduler hiccups on a desktop OS.
/// </description></item>
/// <item><description>
/// Receives are a blocking poll (<see cref="Socket.ReceiveTimeout"/> = 1 ms)
/// rather than an overlapped wait. The streamer's main loop drains the socket
/// between frame steps; a pending overlapped receive would hold the single
/// reused <see cref="SocketAsyncEventArgs"/> and complicate shutdown.
/// </description></item>
/// <item><description>
/// Sends are counted as sent the moment they are queued
/// (<see cref="SocketError"/>.WouldBlock / IsPending both count). The video
/// path has no retransmit for frame datagrams, so a pending send is
/// indistinguishable from a link drop — either way the datagram is gone from
/// the application's point of view and the next frame carries the recovery.
/// </description></item>
/// <item><description>
/// ConnectionReset from <see cref="ReceiveFrom"/> is swallowed: it is the
/// ICMP port-unreachable echo of a send to a peer that has gone away, not a
/// receive failure. Drop-don't-reply discipline (datagram-header.md §6).
/// </description></item>
/// </list>
/// </remarks>
public sealed class BatchDatagramSocket : IDisposable
{
    /// <summary>Largest single datagram this socket will emit or accept.</summary>
    /// <remarks>
    /// Wire datagram = header (20) + payload (1436 MTU-tuned max) + GCM tag (16).
    /// Anything larger than this is dropped by the receiver by header rule
    /// anyway, so sending it would only waste the send budget.
    /// </remarks>
    public const int MaxDatagramSize =
            DatagramHeader.Size + DatagramHeader.MaxPayloadSize + SessionCrypto.TagSize; // 20 + 1436 + 16 = 1472

    /// <summary>
    /// Upper bound on datagrams flushed per <see cref="SendBatch"/> call.
    /// The caller fragments frames into batches; this is a loop bound, not a
    /// gathered send — UDP has no scatter/gather across separate datagrams.
    /// </summary>
    public const int MaxBatchSize = 64;

    /// <summary>Kernel receive buffer bytes (4 MB).</summary>
    public const int DefaultReceiveBufferBytes = 4 * 1024 * 1024;

    private readonly Socket _socket;
    private readonly byte[] _receiveBuffer = new byte[MaxDatagramSize];
        private EndPoint _anyEndPoint = new IPEndPoint(IPAddress.Any, 0);
    private int _sendDrops;
    private int _receiveDrops;
    private bool _disposed;

    /// <summary>Create a UDP socket bound to <paramref name="localEndPoint"/>.</summary>
    public BatchDatagramSocket(IPEndPoint localEndPoint)
    {
        _socket = new Socket(localEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        _socket.ReceiveBufferSize = DefaultReceiveBufferBytes;
        _socket.SendBufferSize = DefaultReceiveBufferBytes;
        _socket.DontFragment = true;
        _socket.ReceiveTimeout = 1; // poll-style receive; see remarks
        _socket.Bind(localEndPoint);
    }

    /// <summary>Sends that failed locally (EMSGSIZE, no route, pending-counted-as-sent is NOT included here).</summary>
    public int SendDrops => Volatile.Read(ref _sendDrops);

    /// <summary>Datagrams discarded on receive (oversized, or attacker traffic).</summary>
    public int ReceiveDrops => Volatile.Read(ref _receiveDrops);

    /// <summary>Local bound endpoint; useful for logging and discovery replies.</summary>
    public IPEndPoint LocalEndPoint => (IPEndPoint)_socket.LocalEndPoint!;

    /// <summary>
    /// Send one datagram. Returns true if the OS accepted it.
    /// </summary>
    public bool Send(ReadOnlySpan<byte> datagram, IPEndPoint destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (datagram.Length > MaxDatagramSize)
        {
            Interlocked.Increment(ref _sendDrops);
            return false;
        }

            // Socket.SendTo(ReadOnlySpan) pins through fixed on .NET 10's Unix
            // path but copies on Windows; SendBatch avoids this by pre-checking
            // the array-backed fast path below.
            return SendCore(datagram.ToArray(), destination);
        }

        /// <summary>Array-backed send: no copy when the caller already has the
        /// bytes in an array (the <see cref="DatagramCodec.Split"/> case).</summary>
        public bool Send(byte[] datagram, IPEndPoint destination)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (datagram.Length > MaxDatagramSize)
            {
                Interlocked.Increment(ref _sendDrops);
                return false;
            }
            return SendCore(datagram, destination);
        }

        private bool SendCore(byte[] datagram, IPEndPoint destination)
        {
            try
            {
                _socket.SendTo(datagram, SocketFlags.None, destination);
                return true;
            }
            catch (SocketException ex) when (
                ex.SocketErrorCode == SocketError.MessageSize ||   // EMSGSIZE
                ex.SocketErrorCode == SocketError.NetworkUnreachable ||
                ex.SocketErrorCode == SocketError.HostUnreachable ||
                ex.SocketErrorCode == SocketError.NoBufferSpaceAvailable)
            {
                Interlocked.Increment(ref _sendDrops);
                return false;
            }
        }

    /// <summary>
    /// Send a batch of complete datagrams. <paramref name="datagrams"/> must
    /// contain whole datagrams (as produced by <see cref="DatagramCodec.Split"/>);
        /// each slice is sent as its own datagram, zero-copy when array-backed.
    /// </summary>
    /// <returns>Number of datagrams the OS accepted.</returns>
    public int SendBatch(ReadOnlyMemory<byte>[] datagrams, int count, IPEndPoint destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int sent = 0;
        for (int i = 0; i < count && i < datagrams.Length; i++)
        {
                // DatagramCodec writes fragments into array-backed slots, so the
                // common case here is a single-segment array slice: send without
                // copying. Fall back to the span path otherwise.
                if (MemoryMarshal.TryGetArray(datagrams[i], out ArraySegment<byte> segment) &&
                    segment.Offset == 0 && segment.Count == segment.Array!.Length)
                {
                    if (Send(segment.Array, destination))
                    {
                        sent++;
                    }
                }
                else if (Send(datagrams[i].Span, destination))
                {
                    sent++;
                }
            }
            return sent;
        }

    /// <summary>
    /// Receive one datagram, waiting at most the poll timeout. Returns the
        /// datagram as a slice of an internal buffer that is overwritten by the
        /// next <see cref="Receive"/> call — consume or copy before receiving again.
        /// Returns an empty span when no datagram arrived within the timeout.
        /// </summary>
        /// <param name="sender">Receives the sender endpoint, or null when nothing arrived.</param>
        public ReadOnlySpan<byte> Receive(out IPEndPoint? sender)
        {
            sender = null;
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                int length = _socket.ReceiveFrom(_receiveBuffer, SocketFlags.None, ref _anyEndPoint);
                if (length > MaxDatagramSize)
                {
                    // Cannot happen with a buffer of MaxDatagramSize, but keep
                    // the guard so a future buffer change fails loudly here.
                    Interlocked.Increment(ref _receiveDrops);
                    return default;
                }
                sender = new IPEndPoint(((IPEndPoint)_anyEndPoint).Address, ((IPEndPoint)_anyEndPoint).Port);
                return _receiveBuffer.AsSpan(0, length);
            }
            catch (SocketException ex) when (
                ex.SocketErrorCode == SocketError.TimedOut ||
                ex.SocketErrorCode == SocketError.WouldBlock)
            {
                return default; // quiet poll
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
            {
                // Oversized datagram: the kernel truncated or rejected it. Drop
                // silently — attacker or misconfigured peer traffic.
                Interlocked.Increment(ref _receiveDrops);
                return default;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                // ICMP port-unreachable echo from a previous send to a peer that
                // has gone away. Not a receive failure; keep polling.
                return default;
            }
        }

    /// <summary>Close the socket. Safe to call twice.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _socket.Dispose();
    }

    /// <summary>
    /// Sends a batch of contiguous datagrams on a connected UDP <see cref="Socket"/> using
    /// <c>sendmmsg</c> on Linux or UDP Segmentation Offload (<c>WSASendMsg</c> + <c>UDP_SEND_MSG_SIZE</c>)
    /// on Windows, falling back cleanly to <see cref="Socket.Send(byte[], int, int, SocketFlags)"/>
    /// when unsupported or on other platforms.
    /// </summary>
    public static unsafe int SendConnectedBatch(
        Socket socket,
        byte[] buffer,
        int[] offsets,
        int[] lengths,
        int startIndex,
        int count)
    {
        if (count <= 0) return 0;

        if (OperatingSystem.IsLinux() && count > 1)
        {
            var sent = SendConnectedBatchLinux(socket, buffer, offsets, lengths, startIndex, count);
            if (sent >= 0) return sent;
        }
        else if (OperatingSystem.IsWindows() && count > 1 && Volatile.Read(ref _windowsUsoSupported) != 0)
        {
            var sent = SendConnectedBatchWindowsUso(socket, buffer, offsets, lengths, startIndex, count);
            if (sent >= 0) return sent;
        }

        var totalSent = 0;
        for (var i = 0; i < count; i++)
        {
            var idx = startIndex + i;
            if (socket.Send(buffer, offsets[idx], lengths[idx], SocketFlags.None) > 0)
                totalSent++;
        }
        return totalSent;
    }

    /// <summary>
    /// Finds the longest contiguous run starting at <paramref name="startIndex"/> that satisfies
    /// Windows UDP Segmentation Offload (USO) rules: all segments have equal length <c>L</c>
    /// except possibly the final segment which may be shorter (<c>0 &lt; last &lt; L</c>), packets
    /// are strictly contiguous in the backing buffer, total bytes do not exceed <paramref name="maxRunBytes"/>,
    /// and segment count does not exceed <paramref name="maxSegments"/> (bounded to avoid Wi-Fi AP micro-bursts).
    /// </summary>
    internal static int FindUsoRunLength(
        int[] offsets,
        int[] lengths,
        int startIndex,
        int remaining,
        int maxRunBytes = WindowsUsoMaxBytes,
        int maxSegments = WindowsUsoMaxSegments)
    {
        if (remaining <= 0) return 0;
        var segLen = lengths[startIndex];
        if (remaining == 1 || segLen <= 0 || segLen > MaxDatagramSize || segLen > maxRunBytes || maxSegments <= 1)
            return 1;

        var limit = Math.Min(remaining, maxSegments);
        var totalBytes = segLen;
        var run = 1;
        while (run < limit)
        {
            var prevIdx = startIndex + run - 1;
            var curIdx = startIndex + run;
            var curLen = lengths[curIdx];
            if (curLen <= 0) break;
            if (offsets[curIdx] != offsets[prevIdx] + lengths[prevIdx]) break;
            if (totalBytes + curLen > maxRunBytes) break;

            if (curLen == segLen)
            {
                totalBytes += curLen;
                run++;
            }
            else if (curLen < segLen)
            {
                // USO permits a single shorter trailing datagram at the end of a coalesced send.
                totalBytes += curLen;
                run++;
                break;
            }
            else
            {
                break;
            }
        }

        return run;
    }

    // 1 = enabled/probing, 0 = disabled after unsupported OS/NIC error.
    private static int _windowsUsoSupported = 1;
    private const int WindowsUsoMaxBytes = 16000;
    private const int WindowsUsoMaxSegments = 8;
    private const int WinIpProtoUdp = 17;
    private const int WinUdpSendMsgSize = 2;
    private const int WsaEinval = 10022;
    private const int WsaEnoprotoopt = 10042;
    private const int WsaEopnotsupp = 10045;

    [StructLayout(LayoutKind.Sequential)]
    private struct WinWsaBuf
    {
        public uint Len;
        public nint Buf;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinWsaMsg
    {
        public nint Name;
        public int NameLen;
        public nint LpBuffers;
        public uint DwBufferCount;
        public WinWsaBuf Control;
        public uint DwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinWsaCmsgHdr
    {
        public nuint CmsgLen;
        public int CmsgLevel;
        public int CmsgType;
    }

    [DllImport("ws2_32.dll", EntryPoint = "WSASendMsg", SetLastError = true)]
    private static extern unsafe int WinWsaSendMsg(
        nint s,
        WinWsaMsg* lpMsg,
        uint dwFlags,
        out uint lpNumberOfBytesSent,
        nint lpOverlapped,
        nint lpCompletionRoutine);

    private static unsafe int SendConnectedBatchWindowsUso(
        Socket socket,
        byte[] buffer,
        int[] offsets,
        int[] lengths,
        int startIndex,
        int count)
    {
        var handle = socket.Handle;
        if (handle == nint.Zero || handle == (nint)(-1))
            return -1;

        var totalSent = 0;
        var pos = 0;
        var cmsgHdrSize = sizeof(WinWsaCmsgHdr);
        // WSA_CMSG_SPACE(sizeof(uint)): header aligned + 4-byte DWORD aligned to pointer size.
        var cmsgSpace = cmsgHdrSize + IntPtr.Size;
        byte* cmsgBuf = stackalloc byte[cmsgSpace];

        fixed (byte* pBuf = buffer)
        {
            while (pos < count)
            {
                var curStart = startIndex + pos;
                var run = Volatile.Read(ref _windowsUsoSupported) != 0
                    ? FindUsoRunLength(offsets, lengths, curStart, count - pos)
                    : 1;

                if (run >= 2)
                {
                    var segLen = lengths[curStart];
                    var totalBytes = 0;
                    for (var k = 0; k < run; k++)
                        totalBytes += lengths[curStart + k];

                    new Span<byte>(cmsgBuf, cmsgSpace).Clear();
                    var hdr = (WinWsaCmsgHdr*)cmsgBuf;
                    hdr->CmsgLen = (nuint)(cmsgHdrSize + sizeof(uint));
                    hdr->CmsgLevel = WinIpProtoUdp;
                    hdr->CmsgType = WinUdpSendMsgSize;
                    *(uint*)(cmsgBuf + cmsgHdrSize) = (uint)segLen;

                    WinWsaBuf dataBuf = new()
                    {
                        Len = (uint)totalBytes,
                        Buf = (nint)(pBuf + offsets[curStart]),
                    };
                    WinWsaMsg msg = new()
                    {
                        Name = nint.Zero,
                        NameLen = 0,
                        LpBuffers = (nint)(&dataBuf),
                        DwBufferCount = 1,
                        Control = new WinWsaBuf
                        {
                            Len = (uint)cmsgSpace,
                            Buf = (nint)cmsgBuf,
                        },
                        DwFlags = 0,
                    };

                    int res;
                    try
                    {
                        res = WinWsaSendMsg(handle, &msg, 0, out _, nint.Zero, nint.Zero);
                    }
                    catch (EntryPointNotFoundException)
                    {
                        Volatile.Write(ref _windowsUsoSupported, 0);
                        res = -1;
                    }

                    if (res == 0)
                    {
                        totalSent += run;
                        pos += run;
                        continue;
                    }

                    var err = Marshal.GetLastWin32Error();
                    if (err == WsaEinval || err == WsaEnoprotoopt || err == WsaEopnotsupp)
                        Volatile.Write(ref _windowsUsoSupported, 0);

                    // Fall back to per-datagram sends for this run so zero packets are lost.
                    for (var k = 0; k < run; k++)
                    {
                        var idx = curStart + k;
                        if (socket.Send(buffer, offsets[idx], lengths[idx], SocketFlags.None) > 0)
                            totalSent++;
                    }
                    pos += run;
                }
                else
                {
                    if (socket.Send(buffer, offsets[curStart], lengths[curStart], SocketFlags.None) > 0)
                        totalSent++;
                    pos++;
                }
            }
        }

        return totalSent;
    }

    [ThreadStatic]
    private static LinuxTxBatchScratch? t_txScratch;

    private sealed class LinuxTxBatchScratch
    {
        public readonly LinuxIoVec[] Iov = new LinuxIoVec[MaxBatchSize];
        public readonly LinuxMmsgHdr[] Msgs = new LinuxMmsgHdr[MaxBatchSize];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxIoVec
    {
        public nint Base;
        public nuint Len;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxMsgHdr
    {
        public nint MsgName;
        public uint MsgNameLen;
        public uint _pad0;
        public nint MsgIov;
        public nuint MsgIovLen;
        public nint MsgControl;
        public nuint MsgControlLen;
        public int MsgFlags;
        public int _pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxMmsgHdr
    {
        public LinuxMsgHdr MsgHdr;
        public uint MsgLen;
        public uint _pad;
    }

    private const int LinuxEintr = 4;

    [DllImport("libc", EntryPoint = "sendmmsg", SetLastError = true)]
    private static extern unsafe int LinuxSendMmsg(int sockfd, LinuxMmsgHdr* msgvec, uint vlen, int flags);

    private static unsafe int SendConnectedBatchLinux(
        Socket socket,
        byte[] buffer,
        int[] offsets,
        int[] lengths,
        int startIndex,
        int count)
    {
        var sockfd = (int)socket.Handle;
        if (sockfd < 0) return -1;

        var scratch = t_txScratch ??= new LinuxTxBatchScratch();
        var totalSent = 0;
        var pos = 0;
        fixed (byte* pBuf = buffer)
        fixed (LinuxIoVec* pIov = scratch.Iov)
        fixed (LinuxMmsgHdr* pMsgs = scratch.Msgs)
        {
            while (pos < count)
            {
                var chunk = Math.Min(MaxBatchSize, count - pos);
                for (var i = 0; i < chunk; i++)
                {
                    var idx = startIndex + pos + i;
                    pIov[i].Base = (nint)(pBuf + offsets[idx]);
                    pIov[i].Len = (nuint)lengths[idx];
                    pMsgs[i].MsgHdr.MsgName = 0;
                    pMsgs[i].MsgHdr.MsgNameLen = 0;
                    pMsgs[i].MsgHdr.MsgIov = (nint)(pIov + i);
                    pMsgs[i].MsgHdr.MsgIovLen = 1;
                    pMsgs[i].MsgHdr.MsgControl = 0;
                    pMsgs[i].MsgHdr.MsgControlLen = 0;
                    pMsgs[i].MsgHdr.MsgFlags = 0;
                    pMsgs[i].MsgLen = 0;
                }

                int res;
                do
                {
                    res = LinuxSendMmsg(sockfd, pMsgs, (uint)chunk, 0);
                } while (res < 0 && Marshal.GetLastPInvokeError() == LinuxEintr);

                if (res > 0)
                {
                    totalSent += res;
                    pos += res;
                    if (res < chunk) break;
                }
                else
                {
                    // Fall back to Socket.Send when sendmmsg fails before transmitting any
                    // datagram so callers see EMSGSIZE/ENOBUFS instead of a silent drop.
                    if (totalSent == 0) return -1;
                    break;
                }
            }
        }
        return totalSent;
    }
}