using PyrolinkVR.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Encode.Tests;

/// <summary>
/// Controllers are what make a VR game playable, so the PC must read exactly what the
/// headset sends: poses, buttons and axes.
/// </summary>
/// <remarks>
/// The decisive test runs the headset client's own encoder (compiled into conformance.exe)
/// and feeds its bytes to <see cref="TrackingReceiver"/>. A mirrored test would pass even if
/// both sides were mutually wrong.
/// </remarks>
public class ControllerUplinkTests
{
    private readonly ITestOutputHelper _output;

    public ControllerUplinkTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void ParsesControllerPosesAndButtonsFromTheClientEncoder()
    {
        var exe = FindConformanceExe();
        if (exe.Length == 0)
        {
            _output.WriteLine("SKIP: conformance.exe not found; build it with scripts\\build-conformance.ps1");
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), $"pyrolinkvr-ctrl-{Guid.NewGuid():N}.bin");
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe, $"produce-controllers \"{path}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(30_000);
            Assert.True(proc.ExitCode == 0, $"conformance produce-controllers failed: {stdout}");

            var bytes = File.ReadAllBytes(path);
            // One datagram: the uplink is unfragmented, so a sample that needs splitting
            // would be dropped rather than delivered.
            Assert.True(bytes.Length <= Transport.DatagramHeader.MaxPayloadSize,
                $"controller sample is {bytes.Length} bytes, must fit one datagram");

            Assert.True(TrackingReceiver.TryParse(bytes, 0, out var samples, out var controllers),
                "the PC must parse the headset client's own controller encoding");

            // Head + grip/aim for each hand.
            Assert.Equal(5, samples.Count);
            Assert.Equal(2, controllers.Count);

            var leftGrip = samples[1];
            var leftAim = samples[2];
            Assert.Equal(TrackingSource.LeftController, leftGrip.Source);
            Assert.False(leftGrip.IsAim);
            Assert.True(leftAim.IsAim, "the second record for a hand is the aim pose");
            // Lockstep with conformance_main.cpp's BuildControllerSample.
            Assert.Equal(-0.2f, leftGrip.PositionX, 5);
            Assert.Equal(1.2f, leftGrip.PositionY, 5);
            Assert.Equal(-0.21f, leftAim.PositionX, 5);
            Assert.Equal(0.4f, leftGrip.LinearVelocityX, 5);

            var rightGrip = samples[3];
            Assert.Equal(TrackingSource.RightController, rightGrip.Source);
            Assert.Equal(0.2f, rightGrip.PositionX, 5);

            var left = controllers[0];
            Assert.Equal(TrackingSource.LeftController, left.Source);
            Assert.True(left.Active);
            Assert.Equal(0.25f, left.Trigger, 5);
            Assert.Equal(0.5f, left.Grip, 5);
            Assert.Equal(-0.5f, left.ThumbstickX, 5);
            Assert.Equal(0.75f, left.ThumbstickY, 5);
            // PrimaryClick | ThumbstickClick
            Assert.Equal((uint)(ControllerButton.PrimaryClick | ControllerButton.ThumbstickClick), left.Buttons);

            var right = controllers[1];
            Assert.Equal(TrackingSource.RightController, right.Source);
            Assert.Equal(1.0f, right.Trigger, 5);
            Assert.Equal(0.5f, right.ThumbstickX, 5);
            Assert.Equal(-0.75f, right.ThumbstickY, 5);
            Assert.Equal((uint)(ControllerButton.SecondaryClick | ControllerButton.TriggerClick), right.Buttons);

            // Buttons inherit the frame's pose id so they apply at the same instant as the pose.
            Assert.Equal(42UL, left.PoseId);
            Assert.Equal(42UL, right.PoseId);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void KeepsGripAndAimSeparatelyAndLatestWins()
    {
        var exe = FindConformanceExe();
        if (exe.Length == 0)
        {
            _output.WriteLine("SKIP: conformance.exe not found");
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), $"pyrolinkvr-ctrl2-{Guid.NewGuid():N}.bin");
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe, $"produce-controllers \"{path}\"")
            {
                RedirectStandardOutput = true, UseShellExecute = false,
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            proc.WaitForExit(30_000);
            Assert.True(proc.ExitCode == 0);

            var bytes = File.ReadAllBytes(path);
            var host = Transport.SessionCrypto.GenerateKeyPair();
            var guest = Transport.SessionCrypto.GenerateKeyPair();
            var streamerKeys = Transport.SessionCrypto.DeriveKeys(host.PrivateKey, guest.PublicKey,
                host.PublicKey, 1, Transport.SessionRole.Streamer);
            var clientKeys = Transport.SessionCrypto.DeriveKeys(guest.PrivateKey, host.PublicKey,
                guest.PublicKey, 1, Transport.SessionRole.Client);
            var receiver = new TrackingReceiver(
                new Transport.DatagramCodec(new Transport.SecureSession(streamerKeys, 1)));

            var header = new Transport.DatagramHeader
            {
                Version = Transport.SessionCrypto.ProtocolVersion,
                Channel = Channel.Tracking,
                SessionId = 1,
                Sequence = 1,
                FrameIndex = 1,
                FragmentIndex = 0,
                FragmentCount = 1,
            };
            var wire = new byte[Transport.DatagramHeader.Size + bytes.Length + Transport.SessionCrypto.TagSize];
            header.WriteTo(wire.AsSpan(0, Transport.DatagramHeader.Size));
            Transport.SessionCrypto.Protect(clientKeys, header, bytes,
                wire.AsSpan(Transport.DatagramHeader.Size));

            Assert.True(receiver.Receive(wire, 1));

            var grip = receiver.Latest(TrackingSource.LeftController);
            var aim = receiver.LatestAim(TrackingSource.LeftController);
            Assert.NotNull(grip);
            Assert.NotNull(aim);
            // Grip and aim must not overwrite each other: they are different poses.
            Assert.NotEqual(grip!.Value.PositionX, aim!.Value.PositionX);

            var state = receiver.LatestController(TrackingSource.LeftController);
            Assert.NotNull(state);
            Assert.True(state!.Value.Active);
            Assert.Equal(0.25f, state.Value.Trigger, 5);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static string FindConformanceExe()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "protocol", "cpp", "conformance", "out", "conformance.exe");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return string.Empty;
    }
}