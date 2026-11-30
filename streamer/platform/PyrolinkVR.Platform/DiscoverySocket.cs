using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using PyrolinkVR.Transport;

namespace PyrolinkVR.Platform;

/// <summary>
/// The UDP socket the LAN discovery protocol runs on: it must receive
/// datagrams sent to a broadcast address, which <see cref="BatchDatagramSocket"/>
/// deliberately does not support — the video socket is unicast-only and its
/// <c>DontFragment</c>/buffer tuning is wrong for discovery. Keeping them separate
/// also means a flood of discovery traffic can never sit in front of a video
/// datagram in the same kernel queue.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Socket.EnableBroadcast"/> is set on a socket bound to
/// <see cref="IPAddress.Any"/> — a socket bound to a unicast address does not
/// receive broadcast datagrams on Windows, which is the platform that ships first.
/// </para>
/// <para>
/// The receive timeout is 1 ms (poll style, matching <see cref="BatchDatagramSocket"/>):
/// discovery is answered between video frames, never by blocking a thread on it.
/// </para>
/// </remarks>
public sealed class DiscoverySocket : IDisposable
{
    private readonly Socket _socket;
    private readonly byte[] _buffer = new byte[DiscoveryMessage.MaxSize];
    private EndPoint _anyEndPoint = new IPEndPoint(IPAddress.Any, 0);
    private bool _disposed;

    /// <summary>Binds to <paramref name="localEndPoint"/>; the port is fixed for
    /// the streamer (see <see cref="DiscoveryMessage.DefaultPort"/>) but tests bind
    /// an ephemeral one.</summary>
    public DiscoverySocket(IPEndPoint localEndPoint)
    {
        _socket = new Socket(localEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
        {
            EnableBroadcast = true,
            ReceiveTimeout = 1,
        };
        _socket.Bind(localEndPoint);
    }

    public IPEndPoint LocalEndPoint => (IPEndPoint)_socket.LocalEndPoint!;

    /// <summary>Receive delegate for <see cref="DiscoveryListener"/> /
    /// <see cref="DiscoveryClient"/>. Returns false on a quiet poll.</summary>
    public bool Receive(out IPEndPoint? sender, out ReadOnlyMemory<byte> datagram)
    {
        sender = null;
        datagram = default;
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            int length = _socket.ReceiveFrom(_buffer, SocketFlags.None, ref _anyEndPoint);
            var from = (IPEndPoint)_anyEndPoint;
            sender = new IPEndPoint(from.Address, from.Port);
            datagram = _buffer.AsMemory(0, length);
            return true;
        }
        catch (SocketException ex) when (
            ex.SocketErrorCode == SocketError.TimedOut ||
            ex.SocketErrorCode == SocketError.WouldBlock ||
            ex.SocketErrorCode == SocketError.ConnectionReset)
        {
            return false; // quiet poll; ConnectionReset is the ICMP echo of a dead reply target
        }
    }

    /// <summary>Send delegate. Broadcasting needs
    /// <see cref="Socket.EnableBroadcast"/> and a destination on the same subnet;
    /// every reply in the protocol is unicast.</summary>
    public void Send(ReadOnlySpan<byte> datagram, IPEndPoint to)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            _socket.SendTo(datagram, SocketFlags.None, to);
        }
        catch (SocketException ex) when (
            ex.SocketErrorCode == SocketError.NetworkUnreachable ||
            ex.SocketErrorCode == SocketError.HostUnreachable ||
            ex.SocketErrorCode == SocketError.MessageSize ||
            ex.SocketErrorCode == SocketError.NoBufferSpaceAvailable)
        {
            // Discovery is best-effort: the client re-probes on its interval, so a
            // lost probe or announce costs one interval, never the session.
        }
    }

    /// <summary>
    /// Broadcast destinations for this machine: the directed broadcast address of
    /// every up, IPv4, non-loopback interface, on the discovery port.
    ///
    /// <para>
    /// Directed broadcast (subnet address with an all-ones host part) rather than
    /// 255.255.255.255: routers drop the limited broadcast, and some Wi-Fi drivers
    /// only pass the directed form. Multiple interfaces are returned because a
    /// machine with Ethernet and Wi-Fi can reach the headset through either.
    /// </para>
    /// </summary>
    public static IReadOnlyList<IPEndPoint> GetBroadcastEndpoints(int port = DiscoveryMessage.DefaultPort)
    {
        var endpoints = new List<IPEndPoint>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            if (IsVirtualInterfaceName(nic.Name)) continue;

            foreach (var info in nic.GetIPProperties().UnicastAddresses)
            {
                if (info.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IPAddress.IsLoopback(info.Address)) continue;

                var broadcast = SubnetBroadcast(info.Address, info.IPv4Mask);
                if (broadcast is not null) endpoints.Add(new IPEndPoint(broadcast, port));
            }
        }
        return endpoints;
    }

    /// <summary>
    /// Identifies virtual bridge and container interfaces on Linux (such as <c>docker0</c>,
    /// <c>veth*</c>, <c>br-*</c> and <c>virbr*</c>) whose subnets never hold a physical headset.
    /// </summary>
    public static bool IsVirtualInterfaceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.StartsWith("veth", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("docker", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("br-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("virbr", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("cni", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("flannel", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("lxc", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("podman", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Computes the directed broadcast address for an IPv4 host address
    /// and its subnet mask, or null when the mask is absent or useless (e.g. /32).
    /// The Wi-Fi interface matters here (LAN only), and this is what turns a
    /// unicast address into the one address every headset on the LAN hears.</summary>
    public static IPAddress? SubnetBroadcast(IPAddress address, IPAddress? mask)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return null;
        if (mask is null || mask.AddressFamily != AddressFamily.InterNetwork) return null;

        var host = address.GetAddressBytes();
        var subnet = mask.GetAddressBytes();
        if (host.Length != 4 || subnet.Length != 4) return null;

                // An all-zero mask carries no subnet information (GetIPProperties returns
                // it when the interface has no usable configuration). The computed value
                // would be the limited broadcast 255.255.255.255, which routers drop and
                // which this design deliberately does not use — treat it as absent.
                if (subnet[0] == 0 && subnet[1] == 0 && subnet[2] == 0 && subnet[3] == 0) return null;

                var result = new byte[4];
                bool anyHostBit = false;
                for (int i = 0; i < 4; i++)
                {
                    result[i] = (byte)(host[i] | (byte)~subnet[i]);
                    if ((host[i] & ~subnet[i]) != 0) anyHostBit = true;
                }
                // A /32 (or a mask that leaves no host bits) has no broadcast address;
                // sending to the host address itself would be unicast, not discovery.
                return anyHostBit ? new IPAddress(result) : null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _socket.Dispose();
    }
}