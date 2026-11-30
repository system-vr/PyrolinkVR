using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace PyrolinkVR.Platform;

/// <summary>
/// Best-effort DSCP / WMM QoS marking for outbound video sockets. On Windows, user-mode
/// IP_TOS is ignored by default so qWAVE marks packets cleanly in the kernel scheduler;
/// on Linux, IP_TOS is applied directly. Failures never abort streaming.
/// </summary>
public static class SocketQos
{
    private const int QosTrafficTypeAudioVideo = 3;
    private const uint QosNonAdaptiveFlow = 0x00000002;
    private const int LinuxTosAf41 = 0x88; // DSCP AF41 (34 << 2) -> WMM AC_VI (interactive video)

    [StructLayout(LayoutKind.Sequential)]
    private struct QosVersion
    {
        public ushort MajorVersion;
        public ushort MinorVersion;
    }

    [DllImport("qwave.dll", SetLastError = true)]
    private static extern bool QOSCreateHandle(ref QosVersion version, out nint qosHandle);

    [DllImport("qwave.dll", SetLastError = true)]
    private static extern bool QOSAddSocketToFlow(
        nint qosHandle,
        nint socket,
        nint destAddr,
        int trafficType,
        uint flags,
        ref uint flowId);

    [DllImport("qwave.dll", SetLastError = true)]
    private static extern bool QOSRemoveSocketFromFlow(
        nint qosHandle,
        nint socket,
        uint flowId,
        uint reserved);

    [DllImport("qwave.dll", SetLastError = true)]
    private static extern bool QOSCloseHandle(nint qosHandle);

    private sealed class WindowsQosRegistration : IDisposable
    {
        private nint _qosHandle;
        private readonly Socket _socket;
        private uint _flowId;
        private bool _disposed;

        public WindowsQosRegistration(nint qosHandle, Socket socket, uint flowId)
        {
            _qosHandle = qosHandle;
            _socket = socket;
            _flowId = flowId;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_qosHandle != nint.Zero && _flowId != 0)
                    QOSRemoveSocketFromFlow(_qosHandle, _socket.Handle, _flowId, 0);
            }
            catch { }
            try
            {
                if (_qosHandle != nint.Zero)
                    QOSCloseHandle(_qosHandle);
            }
            catch { }
            _qosHandle = nint.Zero;
            _flowId = 0;
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    /// <summary>
    /// Marks a connected UDP video socket for WMM video priority. Dispose the returned
    /// handle before closing or reconnecting the socket.
    /// </summary>
    public static IDisposable ApplyVideoDscp(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);

        if (OperatingSystem.IsWindows())
        {
            try
            {
                var version = new QosVersion { MajorVersion = 1, MinorVersion = 0 };
                if (!QOSCreateHandle(ref version, out var qosHandle) || qosHandle == nint.Zero)
                    return NoopDisposable.Instance;

                uint flowId = 0;
                if (!QOSAddSocketToFlow(qosHandle, socket.Handle, nint.Zero,
                        QosTrafficTypeAudioVideo, QosNonAdaptiveFlow, ref flowId))
                {
                    QOSCloseHandle(qosHandle);
                    return NoopDisposable.Instance;
                }
                return new WindowsQosRegistration(qosHandle, socket, flowId);
            }
            catch
            {
                return NoopDisposable.Instance;
            }
        }

        if (OperatingSystem.IsLinux())
        {
            try
            {
                socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, LinuxTosAf41);
            }
            catch { }
        }

        return NoopDisposable.Instance;
    }
}
