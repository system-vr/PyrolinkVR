using System.Net;
using System.Net.Sockets;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.BringUp.Tests;

/// <summary>
/// Pins the fault behind the first "pose none" report: the headset sent 1489 poses with zero
/// send failures, and the streamer received none.
/// </summary>
/// <remarks>
/// <para>
/// The streamer has two sockets: a handshake socket on a well-known port, and a video socket
/// on an ephemeral port that is <c>Connect</c>ed to the client. It reads tracking on the
/// <em>video</em> socket. The client only knew the handshake port, so every pose went to the
/// wrong socket and was discarded — no error on either side.
/// </para>
/// <para>
/// The fix is that the client learns the video endpoint from the source address of arriving
/// video. These tests pin both halves: sending to the handshake port is silently lost, and
/// sending to the learned video endpoint arrives.
/// </para>
/// </remarks>
public class TrackingSocketPathTests
{
    private readonly ITestOutputHelper _output;

    public TrackingSocketPathTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// A connected UDP socket accepts only its peer's exact IP and port, and drops everything
    /// else without an error. This is why the fault was invisible.
    /// </summary>
    [Fact]
    public void Pose_sent_to_the_handshake_port_never_reaches_the_video_socket()
    {
        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var clientEndPoint = (IPEndPoint)client.Client.LocalEndPoint!;

        using var handshake = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var handshakeEndPoint = (IPEndPoint)handshake.Client.LocalEndPoint!;

        using var video = new UdpClient(AddressFamily.InterNetwork);
        video.Connect(clientEndPoint);

        // What the broken client did: send to the only port it knew.
        client.Send(new byte[] { 9, 9 }, 2, handshakeEndPoint);

        Thread.Sleep(100);
        _output.WriteLine($"video socket Available = {video.Client.Available} (expected 0)");
        Assert.Equal(0, video.Client.Available);
        Assert.True(handshake.Client.Available > 0, "the pose went to the handshake socket instead");
    }

    /// <summary>
    /// The fix: the client takes the source endpoint of an arriving video datagram and sends
    /// poses there. This must reach the socket the streamer actually reads.
    /// </summary>
    [Fact]
    public void Pose_sent_to_the_learned_video_endpoint_arrives()
    {
        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var clientEndPoint = (IPEndPoint)client.Client.LocalEndPoint!;

        using var video = new UdpClient(AddressFamily.InterNetwork);
        video.Connect(clientEndPoint);
        var videoEndPoint = (IPEndPoint)video.Client.LocalEndPoint!;

        // One video datagram, so the client can learn where it came from. SendTo on the raw
        // socket: UdpClient.Send refuses an explicit endpoint once connected, and the real
        // client uses sendto on an unconnected socket anyway.
        var videoDatagram = new byte[] { 0xA7, 1, 2 };
        video.Client.SendTo(videoDatagram, SocketFlags.None, clientEndPoint);

        client.Client.ReceiveTimeout = 2000;
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        var buffer = new byte[64];
        var count = client.Client.ReceiveFrom(buffer, SocketFlags.None, ref from);
        Assert.Equal(videoDatagram, buffer[..count]);

        // This is the endpoint the client now uses for tracking.
        Assert.Equal(videoEndPoint.Port, ((IPEndPoint)from).Port);
        _output.WriteLine($"learned video endpoint {from}");

        var pose = new byte[] { 1, 2, 3, 4 };
        client.Client.SendTo(pose, SocketFlags.None, from);

        video.Client.ReceiveTimeout = 2000;
        Assert.True(video.Client.Available > 0, "a pose sent to the learned endpoint must arrive");
        EndPoint poseFrom = new IPEndPoint(IPAddress.Any, 0);
        var poseBuffer = new byte[64];
        var poseCount = video.Client.ReceiveFrom(poseBuffer, SocketFlags.None, ref poseFrom);
        Assert.Equal(pose, poseBuffer[..poseCount]);
    }

    /// <summary>
    /// The handshake reply comes from the handshake socket, so learning the peer from the
    /// reply would reproduce the original bug. Only video identifies the right endpoint.
    /// </summary>
    [Fact]
    public void Handshake_reply_source_is_not_the_video_endpoint()
    {
        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var clientEndPoint = (IPEndPoint)client.Client.LocalEndPoint!;

        using var handshake = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var handshakeEndPoint = (IPEndPoint)handshake.Client.LocalEndPoint!;

        using var video = new UdpClient(AddressFamily.InterNetwork);
        video.Connect(clientEndPoint);
        var videoEndPoint = (IPEndPoint)video.Client.LocalEndPoint!;

        client.Send(new byte[] { 1 }, 1, handshakeEndPoint);
        handshake.Client.ReceiveTimeout = 2000;
        var helloFrom = new IPEndPoint(IPAddress.Any, 0);
        handshake.Receive(ref helloFrom);
        handshake.Send(new byte[] { 2 }, 1, helloFrom);

        client.Client.ReceiveTimeout = 2000;
        var replyFrom = new IPEndPoint(IPAddress.Any, 0);
        client.Receive(ref replyFrom);

        Assert.Equal(handshakeEndPoint.Port, replyFrom.Port);
        Assert.NotEqual(videoEndPoint.Port, replyFrom.Port);
        _output.WriteLine($"reply from {replyFrom}, video from {videoEndPoint} — different ports, as expected");
    }
}