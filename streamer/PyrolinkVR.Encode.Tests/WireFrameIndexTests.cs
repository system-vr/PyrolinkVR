using PyrolinkVR.Protocol;
using PyrolinkVR.Video;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

/// <summary>
/// Pins the wire frame index the stream is tagged with.
/// </summary>
/// <remarks>
/// The client decides "is this a new frame?" with <c>frame_index != decoded_frame_</c>, and the
/// VR path tagged frames with the headset's pose id. That is fine while poses arrive, but when
/// the headset's pose uplink stalls the pose id freezes, every frame carries the same index,
/// and the client decodes the first then discards the rest as already seen. On device this
/// looked like the stream stuck on one frame while the PC encoded at a full 80 fps.
/// </remarks>
public class WireFrameIndexTests
{
    /// <summary>
    /// The rule the streamer applies before fragmenting, extracted so it can be exercised
    /// without a GPU or a headset.
    /// </summary>
    private sealed class Sequencer
    {
        private ulong _lastPoseId;
        private uint _dupIndex;

        public uint Next(ulong poseId, uint frameCounter)
            => WireFrameIndex.NextWireFrameIndex(poseId, frameCounter, ref _lastPoseId, ref _dupIndex);
    }

    [Fact]
    public void FrozenPoseId_StillProducesDistinctConsecutiveFramesAndKeepsExactPoseId()
    {
        // The exact device case: the pose uplink dies at pose 4 while frames keep going.
        var seq = new Sequencer();
        var indices = new List<uint>();
        for (var frame = 0; frame < 12; frame++)
            indices.Add(seq.Next(poseId: 4, frameCounter: (uint)frame));

        Assert.Equal(indices.Count, indices.Distinct().Count());
        // And every single frame must unpack back to pose 4, never a ratcheted future pose id.
        Assert.All(indices, idx => Assert.Equal(4u, WireFrameIndex.UnpackWirePoseId(idx)));
    }

    [Fact]
    public void AdvancingPoseId_IsUsedDirectly()
    {
        // When poses do arrive, the pose id is what pairs a frame to its rendered view.
        var seq = new Sequencer();
        Assert.Equal(100u, seq.Next(poseId: 100, frameCounter: 1));
        Assert.Equal(101u, seq.Next(poseId: 101, frameCounter: 2));
        Assert.Equal(100u, WireFrameIndex.UnpackWirePoseId(100u));
        Assert.Equal(101u, WireFrameIndex.UnpackWirePoseId(101u));
    }

    [Fact]
    public void StartupFramesBeforeFirstPose_DoNotOffsetLaterPoseIds()
    {
        // The streamer sends ~30 frames while the client initializes OpenXR before sending pose 1.
        // The old ratcheting logic turned pose 1 into wire 31, pose 2 into wire 32, so the client's
        // pose_history_.find(wire) missed 100% of frames for the entire session.
        var seq = new Sequencer();
        for (uint f = 0; f < 30; f++)
        {
            var startupWire = seq.Next(poseId: 0, frameCounter: f);
            Assert.Equal(0u, WireFrameIndex.UnpackWirePoseId(startupWire));
        }

        var firstPoseWire = seq.Next(poseId: 1, frameCounter: 30);
        Assert.Equal(1u, firstPoseWire);
        Assert.Equal(1u, WireFrameIndex.UnpackWirePoseId(firstPoseWire));
    }

    [Fact]
    public void DuplicatePoseThenAdvancingPose_NeverRatchetsAheadOfPoseId()
    {
        var seq = new Sequencer();
        var w1 = seq.Next(poseId: 100, frameCounter: 1);
        var w2 = seq.Next(poseId: 100, frameCounter: 2);
        var w3 = seq.Next(poseId: 101, frameCounter: 3);

        Assert.NotEqual(w1, w2);
        Assert.Equal(100u, WireFrameIndex.UnpackWirePoseId(w1));
        Assert.Equal(100u, WireFrameIndex.UnpackWirePoseId(w2));
        Assert.Equal(101u, w3);
        Assert.Equal(101u, WireFrameIndex.UnpackWirePoseId(w3));
    }

    [Fact]
    public void NoPosesAtAll_ProducesDistinctIndicesWithZeroUnpackedPose()
    {
        var seq = new Sequencer();
        var w1 = seq.Next(poseId: 0, frameCounter: 0);
        var w2 = seq.Next(poseId: 0, frameCounter: 1);
        Assert.NotEqual(w1, w2);
        Assert.Equal(0u, WireFrameIndex.UnpackWirePoseId(w1));
        Assert.Equal(0u, WireFrameIndex.UnpackWirePoseId(w2));
    }

    [Fact]
    public void FoveatedHandshakeAndPayloadHeader_RoundTrip()
    {
        var key = new byte[32];
        var handshake = new byte[BringUpHandshake.Size + BringUpHandshake.FoveatedStreamingExtraSize];
        BringUpHandshake.Write(handshake, BringUpHandshake.RoleHostReply, key, 6216, 2880,
            BringUpHandshake.LayoutFoveated, 50, 45, 25, 125);
        Assert.True(BringUpHandshake.TryRead(handshake, out var role, out _, out var w, out var h, out var layout,
            out var fx, out var fy, out var pp, out var fm));
        Assert.Equal(BringUpHandshake.RoleHostReply, role);
        Assert.Equal(6216, w);
        Assert.Equal(2880, h);
        Assert.Equal(BringUpHandshake.LayoutFoveated, layout);
        Assert.Equal(50, fx);
        Assert.Equal(45, fy);
        Assert.Equal(25, pp);
        Assert.Equal(125, fm);

        var body = new byte[] { 1, 2, 3, 4 };
        var payload = FoveatedGeometry.BuildFoveatedPayload(1010, 936, 1088, 1008, body, codedWidth: 1360, codedHeight: 1260);
        Assert.Equal(FoveatedGeometry.FoveatedViewHeaderSize + body.Length, payload.Length);
        Assert.Equal(1010, BitConverter.ToUInt16(payload, 0));
        Assert.Equal(936, BitConverter.ToUInt16(payload, 2));
        Assert.Equal(1088, BitConverter.ToUInt16(payload, 4));
        Assert.Equal(1008, BitConverter.ToUInt16(payload, 6));
        Assert.Equal(1360, BitConverter.ToUInt16(payload, 8));
        Assert.Equal(1260, BitConverter.ToUInt16(payload, 10));
        Assert.Equal(body, payload[FoveatedGeometry.FoveatedViewHeaderSize..]);

        // Changing FocusSectionX/Y scales the coded focus resolution proportionally so pixel
        // density stays locked to FocusMultiplier.
        var narrow = ViewSplitSettings.Default with
        {
            PeripheralScale = 0.30,
            FocusSectionX = 0.20,
            FocusSectionY = 0.20,
            FocusMultiplier = 1.00,
        };
        var wide = narrow with { FocusSectionX = 0.50, FocusSectionY = 0.40 };
        var (nw, nh) = FoveatedGeometry.ComputeFocusCodedExtent(5156, 5120, narrow);
        var (ww, wh) = FoveatedGeometry.ComputeFocusCodedExtent(5156, 5120, wide);
        Assert.Equal(1030, nw);
        Assert.Equal(1024, nh);
        Assert.Equal(2578, ww);
        Assert.Equal(2048, wh);
        var scaled = wide with { FocusMultiplier = 1.25 };
        var (sw, sh) = FoveatedGeometry.ComputeFocusCodedExtent(5156, 5120, scaled);
        Assert.Equal(3222, sw);
        Assert.Equal(2560, sh);

        var (pw, ph) = FoveatedGeometry.ComputePeriphCodedExtent(5156, 5120, scaled);
        Assert.Equal(1546, pw);
        Assert.Equal(1536, ph);
        var (pw2, ph2) = FoveatedGeometry.ComputePeriphCodedExtent(5156, 5120, scaled with { PeripheralScale = 0.50 });
        Assert.Equal(2578, pw2);
        Assert.Equal(2560, ph2);
    }
}