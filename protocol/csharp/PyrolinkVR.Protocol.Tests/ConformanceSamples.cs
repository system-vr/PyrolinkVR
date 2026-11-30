// Lockstep mirror of protocol/cpp/conformance/conformance_main.cpp. Constants
// and sample construction here must match the C++ side exactly; the cross-
// language tests in ProtocolConformanceTests.cs fail loudly if they drift.
using Google.FlatBuffers;
using Xunit;

namespace PyrolinkVR.Protocol.Tests;

public static class ConformanceSamples
{
    public const uint ProtoVersion = 1;
    public const int CanvasW = 3840;
    public const int CanvasH = 3552;
    public const int RefreshHz = 90;
    public const uint BitrateKbps = 1_500_000;
    public const float FoveaFraction = 0.35f;
    public const float PeripheralFloorBpp = 0.05f;
    public const float FoveaCenterX = 0.5f;
    public const float FoveaCenterY = 0.5f;
    public const int AudioSampleRate = 48000;
    public const int AudioChannels = 2;
    public const int OpusBitrateKbps = 128;

    public static byte[] BuildSettingsSample()
    {
        var fbb = new FlatBufferBuilder(1024);
        var settings = PyrolinkVR.Protocol.Settings.CreateSettings(
            fbb,
            codec: Codec.Pyrowave,
            canvas_w: CanvasW,
            canvas_h: CanvasH,
            refresh_hz: RefreshHz,
            bitrate_kbps: BitrateKbps,
            chroma_420: true,
            foveation_enabled: true,
            fovea_fraction: FoveaFraction,
            peripheral_floor_bpp: PeripheralFloorBpp,
            fovea_center_x: FoveaCenterX,
            fovea_center_y: FoveaCenterY,
            audio_sample_rate: AudioSampleRate,
            audio_channels: AudioChannels,
            opus_bitrate_kbps: OpusBitrateKbps);
        fbb.Finish(settings.Value);
        return fbb.SizedByteArray();
    }

    public static void VerifySettingsSample(byte[] data)
    {
        var settings = PyrolinkVR.Protocol.Settings.GetRootAsSettings(new ByteBuffer(data));
        Assert.Equal(Codec.Pyrowave, settings.Codec);
        Assert.Equal(CanvasW, settings.CanvasW);
        Assert.Equal(CanvasH, settings.CanvasH);
        Assert.Equal(RefreshHz, settings.RefreshHz);
        Assert.Equal(BitrateKbps, settings.BitrateKbps);
        Assert.True(settings.Chroma420);
        Assert.True(settings.FoveationEnabled);
        Assert.Equal(FoveaFraction, settings.FoveaFraction, 6);
        Assert.Equal(PeripheralFloorBpp, settings.PeripheralFloorBpp, 6);
        Assert.Equal(FoveaCenterX, settings.FoveaCenterX, 6);
        Assert.Equal(FoveaCenterY, settings.FoveaCenterY, 6);
        Assert.Equal(AudioSampleRate, settings.AudioSampleRate);
        Assert.Equal(AudioChannels, settings.AudioChannels);
        Assert.Equal(OpusBitrateKbps, settings.OpusBitrateKbps);
    }

    public static byte[] BuildPoseFrameSample()
    {
        var fbb = new FlatBufferBuilder(1024);

        // Pose has struct fields; flatc 25.2.10 emits no CreatePose factory in
        // C#, so use the Start/Add/End path with struct Create helpers.
        PyrolinkVR.Protocol.Pose.StartPose(fbb);
        PyrolinkVR.Protocol.Pose.AddSource(fbb, TrackingSource.Head);
        PyrolinkVR.Protocol.Pose.AddPos(fbb, Vec3f.CreateVec3f(fbb, 1f, 2f, 3f));
        PyrolinkVR.Protocol.Pose.AddRot(fbb, Quatf.CreateQuatf(fbb, 0f, 0f, 0f, 1f));
        PyrolinkVR.Protocol.Pose.AddDeviceTimeUs(fbb, 1000);
        PyrolinkVR.Protocol.Pose.AddPcRecvTimeUs(fbb, 2000);
        var head = PyrolinkVR.Protocol.Pose.EndPose(fbb);

        PyrolinkVR.Protocol.Pose.StartPose(fbb);
        PyrolinkVR.Protocol.Pose.AddSource(fbb, TrackingSource.Gaze);
        PyrolinkVR.Protocol.Pose.AddPos(fbb, Vec3f.CreateVec3f(fbb, 4f, 5f, 6f));
        PyrolinkVR.Protocol.Pose.AddRot(fbb, Quatf.CreateQuatf(fbb, 0f, 1f, 0f, 0f));
        PyrolinkVR.Protocol.Pose.AddDeviceTimeUs(fbb, 1001);
        PyrolinkVR.Protocol.Pose.AddPcRecvTimeUs(fbb, 2001);
        var gaze = PyrolinkVR.Protocol.Pose.EndPose(fbb);

        var poses = PyrolinkVR.Protocol.PoseFrame.CreatePosesVector(fbb, new[] { head, gaze });
        var frame = PyrolinkVR.Protocol.PoseFrame.CreatePoseFrame(fbb, poses);
        fbb.Finish(frame.Value);
        return fbb.SizedByteArray();
    }

    public static void VerifyPoseFrameSample(byte[] data)
    {
        var frame = PyrolinkVR.Protocol.PoseFrame.GetRootAsPoseFrame(new ByteBuffer(data));
        Assert.Equal(2, frame.PosesLength);

        var head = frame.Poses(0).GetValueOrDefault();
        Assert.Equal(TrackingSource.Head, head.Source);
        Assert.Equal(1f, head.Pos!.Value.X, 6);
        Assert.Equal(2f, head.Pos!.Value.Y, 6);
        Assert.Equal(3f, head.Pos!.Value.Z, 6);
        Assert.Equal(0f, head.Rot!.Value.X, 6);
        Assert.Equal(0f, head.Rot!.Value.Y, 6);
        Assert.Equal(0f, head.Rot!.Value.Z, 6);
        Assert.Equal(1f, head.Rot!.Value.W, 6);
        Assert.Equal(1000L, head.DeviceTimeUs);
        Assert.Equal(2000L, head.PcRecvTimeUs);

        var gaze = frame.Poses(1).GetValueOrDefault();
        Assert.Equal(TrackingSource.Gaze, gaze.Source);
        Assert.Equal(4f, gaze.Pos!.Value.X, 6);
        Assert.Equal(5f, gaze.Pos!.Value.Y, 6);
        Assert.Equal(6f, gaze.Pos!.Value.Z, 6);
        Assert.Equal(0f, gaze.Rot!.Value.X, 6);
        Assert.Equal(1f, gaze.Rot!.Value.Y, 6);
        Assert.Equal(0f, gaze.Rot!.Value.Z, 6);
        Assert.Equal(0f, gaze.Rot!.Value.W, 6);
        Assert.Equal(1001L, gaze.DeviceTimeUs);
        Assert.Equal(2001L, gaze.PcRecvTimeUs);
    }

    public static byte[] BuildControlHapticSample()
    {
        var fbb = new FlatBufferBuilder(256);
        var hp = HapticPulse.CreateHapticPulse(fbb, TrackingSource.RightController, 0.05f, 160.0f, 0.75f);
        var msg = ControlMessage.CreateControlMessage(fbb, ControlPayload.HapticPulse, hp.Value);
        fbb.Finish(msg.Value);
        return fbb.SizedByteArray();
    }

    public static void VerifyControlHapticSample(byte[] data)
    {
        var msg = ControlMessage.GetRootAsControlMessage(new ByteBuffer(data));
        Assert.Equal(ControlPayload.HapticPulse, msg.PayloadType);
        var hp = msg.PayloadAsHapticPulse();
        Assert.Equal(TrackingSource.RightController, hp.Hand);
        Assert.Equal(0.05f, hp.DurationS, 6);
        Assert.Equal(160.0f, hp.FrequencyHz, 3);
        Assert.Equal(0.75f, hp.Amplitude, 6);
    }

    public static byte[] BuildControlDeviceSample()
    {
        var fbb = new FlatBufferBuilder(512);
        var mf = fbb.CreateString("Meta");
        var mdl = fbb.CreateString("Quest 3");
        var dev = fbb.CreateString("eureka");
        var rt = fbb.CreateString("Oculus");
        var ip = fbb.CreateString("/interaction_profiles/oculus/touch_controller");
        var dp = DeviceProfile.CreateDeviceProfile(fbb, ControllerFamily.Quest3, false, mf, mdl, dev, rt, ip);
        var msg = ControlMessage.CreateControlMessage(fbb, ControlPayload.DeviceProfile, dp.Value);
        fbb.Finish(msg.Value);
        return fbb.SizedByteArray();
    }

    public static void VerifyControlDeviceSample(byte[] data)
    {
        var msg = ControlMessage.GetRootAsControlMessage(new ByteBuffer(data));
        Assert.Equal(ControlPayload.DeviceProfile, msg.PayloadType);
        var dp = msg.PayloadAsDeviceProfile();
        Assert.Equal(ControllerFamily.Quest3, dp.Family);
        Assert.False(dp.PreferStageSpace);
        Assert.Equal("Meta", dp.Manufacturer);
        Assert.Equal("Quest 3", dp.Model);
        Assert.Equal("eureka", dp.Device);
        Assert.Equal("Oculus", dp.RuntimeName);
        Assert.Equal("/interaction_profiles/oculus/touch_controller", dp.InteractionProfile);
    }
}