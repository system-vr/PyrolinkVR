using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PyrolinkVR.Encode;

/// <summary>
/// Sends lightweight VRChat-compatible native OSC eye-tracking messages over UDP to 127.0.0.1:9000
/// (<c>/tracking/eye/LeftRightPitchYaw</c> and <c>/tracking/eye/EyesClosedAmount</c>) so games like
/// VRChat get native eye movement and blinks out of the box even without external bridge software.
/// </summary>
public sealed class OscFaceEyeSender : IDisposable
{
    private readonly UdpClient _udp;
    private readonly IPEndPoint _target;
    private readonly byte[] _buffer = new byte[128];
    private bool _disposed;

    public bool Enabled { get; set; } = true;

    public OscFaceEyeSender(string host = "127.0.0.1", int port = 9000)
    {
        _udp = new UdpClient();
        _target = new IPEndPoint(IPAddress.Parse(host), port);
    }

    public void SendEyeState(
        ReadOnlySpan<float> gazeQuat,
        bool hasSocialEyes,
        ReadOnlySpan<float> leftEyeQuat,
        ReadOnlySpan<float> rightEyeQuat,
        bool hasOpenness,
        float leftBlink,
        float rightBlink)
    {
        if (_disposed || !Enabled) return;

        if (hasSocialEyes && leftEyeQuat.Length >= 4 && rightEyeQuat.Length >= 4)
        {
            var (lp, ly) = QuatToPitchYawDeg(leftEyeQuat);
            var (rp, ry) = QuatToPitchYawDeg(rightEyeQuat);
            var len = BuildFourFloatOsc(_buffer, "/tracking/eye/LeftRightPitchYaw", lp, ly, rp, ry);
            TrySend(_buffer.AsSpan(0, len));
        }
        else if (gazeQuat.Length >= 4)
        {
            var (p, y) = QuatToPitchYawDeg(gazeQuat);
            var len = BuildFourFloatOsc(_buffer, "/tracking/eye/LeftRightPitchYaw", p, y, p, y);
            TrySend(_buffer.AsSpan(0, len));
        }

        if (hasOpenness)
        {
            var closed = Math.Clamp((leftBlink + rightBlink) * 0.5f, 0f, 1f);
            var len = BuildOneFloatOsc(_buffer, "/tracking/eye/EyesClosedAmount", closed);
            TrySend(_buffer.AsSpan(0, len));
        }
    }

    private void TrySend(ReadOnlySpan<byte> payload)
    {
        try
        {
            _udp.Send(payload, _target);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Converts an OpenXR VIEW-space gaze quaternion (-Z forward, +Y up, +X right) into
    /// (pitchDeg, yawDeg) clamped to [-45..45] matching VRChat's /tracking/eye/LeftRightPitchYaw.
    /// </summary>
    public static (float PitchDeg, float YawDeg) QuatToPitchYawDeg(ReadOnlySpan<float> q)
    {
        double x = q[0], y = q[1], z = q[2], w = q[3];
        double dirX = -2.0 * (x * z + w * y);
        double dirY = -2.0 * (y * z - w * x);
        double dirZ = -(1.0 - 2.0 * (x * x + y * y));
        double forward = Math.Max(0.05, -dirZ);
        // Pitch down positive / up negative in VRChat convention (-asin(y))
        var pitch = (float)Math.Clamp(-Math.Atan2(dirY, forward) * (180.0 / Math.PI), -45.0, 45.0);
        var yaw = (float)Math.Clamp(Math.Atan2(dirX, forward) * (180.0 / Math.PI), -45.0, 45.0);
        return (pitch, yaw);
    }

    public static int BuildFourFloatOsc(Span<byte> dst, string address, float a, float b, float c, float d)
    {
        var pos = WriteOscString(dst, address);
        pos += WriteOscString(dst[pos..], ",ffff");
        BinaryPrimitives.WriteSingleBigEndian(dst.Slice(pos, 4), a); pos += 4;
        BinaryPrimitives.WriteSingleBigEndian(dst.Slice(pos, 4), b); pos += 4;
        BinaryPrimitives.WriteSingleBigEndian(dst.Slice(pos, 4), c); pos += 4;
        BinaryPrimitives.WriteSingleBigEndian(dst.Slice(pos, 4), d); pos += 4;
        return pos;
    }

    public static int BuildOneFloatOsc(Span<byte> dst, string address, float a)
    {
        var pos = WriteOscString(dst, address);
        pos += WriteOscString(dst[pos..], ",f");
        BinaryPrimitives.WriteSingleBigEndian(dst.Slice(pos, 4), a); pos += 4;
        return pos;
    }

    private static int WriteOscString(Span<byte> dst, string s)
    {
        var len = Encoding.ASCII.GetBytes(s, dst);
        dst[len] = 0;
        var padded = (len + 4) & ~3;
        dst.Slice(len + 1, padded - len - 1).Clear();
        return padded;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _udp.Dispose();
    }
}
