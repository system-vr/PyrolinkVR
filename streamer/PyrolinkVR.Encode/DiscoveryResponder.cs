using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using PyrolinkVR.Transport;

namespace PyrolinkVR.Encode;

/// <summary>
/// LAN discovery &amp; pairing responder on UDP 40210 (<see cref="DiscoveryMessage.DefaultPort"/>).
/// Wraps <see cref="DiscoveryListener"/> and <see cref="PairingStore"/> so known headsets reconnect
/// automatically while unknown headsets surface for explicit approval (or can auto-approve in CLI bring-up mode).
/// </summary>
public sealed class DiscoveryResponder : IDisposable
{
    private readonly UdpClient _socket;
    private readonly DiscoveryListener _listener;
    private readonly PairingStore _pairingStore;
    private readonly bool _autoApproveNewDevices;
    private readonly ConcurrentQueue<(byte[] DeviceId, bool Approved, string Name)> _pendingActions = new();
    private readonly Thread _thread;
    private volatile bool _stop;
    private volatile bool _hasPendingRequests;
    private bool _disposed;

    public event Action<DiscoveryPayload>? PairRequested;
    public event Action? PendingRequestsCleared;

    public bool HasPendingRequests => _hasPendingRequests;

    public PairingStore Store => _pairingStore;

    private DiscoveryResponder(
        UdpClient socket,
        PairingStore pairingStore,
        bool autoApproveNewDevices)
    {
        _socket = socket;
        _pairingStore = pairingStore;
        _autoApproveNewDevices = autoApproveNewDevices;
        var kp = SessionCrypto.GenerateKeyPair();
        var id = SHA256.HashData(kp.PublicKey);
        var name = Environment.MachineName;

        _listener = new DiscoveryListener(
            id,
            kp.PublicKey,
            name,
            protocolVersion: 1,
            receive: TryReceiveOne,
            send: SendOne,
            approve: deviceIdB64 => _pairingStore.IsApproved(deviceIdB64));
        _listener.PairRequested += HandlePairRequested;

        _thread = new Thread(Run) { IsBackground = true, Name = "PyrolinkVR.Discovery" };
        _thread.Start();
    }

    public static DiscoveryResponder? TryStart(
        int port = DiscoveryMessage.DefaultPort,
        PairingStore? pairingStore = null,
        bool autoApproveNewDevices = false)
    {
        try
        {
            var socket = new UdpClient();
            socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            socket.EnableBroadcast = true;
            return new DiscoveryResponder(socket, pairingStore ?? new PairingStore(), autoApproveNewDevices);
        }
        catch
        {
            return null;
        }
    }

    public void ApproveDevice(byte[] deviceId, string name)
    {
        _pendingActions.Enqueue(((byte[])deviceId.Clone(), true, name));
    }

    public void DeclineDevice(byte[] deviceId)
    {
        _pendingActions.Enqueue(((byte[])deviceId.Clone(), false, string.Empty));
    }

    private void HandlePairRequested(DiscoveryPayload payload)
    {
        if (_autoApproveNewDevices)
        {
            _pairingStore.Approve(payload.DeviceId, payload.Name);
            _listener.Approve(payload.DeviceId);
            return;
        }
        PairRequested?.Invoke(payload);
    }

    private bool TryReceiveOne(out IPEndPoint? sender, out ReadOnlyMemory<byte> datagram)
    {
        if (_stop || _disposed || !_socket.Client.Poll(200_000, SelectMode.SelectRead))
        {
            sender = null;
            datagram = default;
            return false;
        }
        var remote = new IPEndPoint(IPAddress.Any, 0);
        var data = _socket.Receive(ref remote);
        sender = remote;
        datagram = data;
        return true;
    }

    private void SendOne(ReadOnlySpan<byte> datagram, IPEndPoint to)
    {
        _socket.Send(datagram, to);
    }

    private void Run()
    {
        while (!_stop && !_disposed)
        {
            try
            {
                while (_pendingActions.TryDequeue(out var act))
                {
                    if (act.Approved)
                    {
                        _pairingStore.Approve(act.DeviceId, act.Name);
                        _listener.Approve(act.DeviceId);
                    }
                    else
                    {
                        _listener.Decline(act.DeviceId);
                    }
                }
                _listener.Poll();
                _listener.ExpirePending();
                var hadPending = _hasPendingRequests;
                var hasPending = _listener.PendingCount > 0;
                _hasPendingRequests = hasPending;
                if (hadPending && !hasPending)
                {
                    PendingRequestsCleared?.Invoke();
                }
            }
            catch
            {
                if (_stop || _disposed) break;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop = true;
        _socket.Dispose();
        _thread.Join(500);
        _listener.Dispose();
    }
}
