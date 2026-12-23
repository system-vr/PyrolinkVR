using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using Xunit;
using Xunit.Abstractions;

namespace PyrolinkVR.Platform.Tests;

/// <summary>
/// The pose channel closes the tracking loop: headset → streamer → driver → SteamVR. A layout
/// mismatch here would render the game for the wrong view, which looks like broken tracking
/// rather than a wire bug.
/// </summary>
/// <remarks>
/// The offsets are asserted against the C++ header's constants, and a reader implemented to
/// the driver's seqlock discipline checks what the writer produces. Writing and reading with
/// the same wrong offsets would pass a naive round-trip, so the offsets are pinned explicitly.
/// </remarks>
[Collection(VrSharedChannelCollection.Name)]
public class VrPoseChannelTests : IDisposable
{
    private const string ChannelName = @"Local\PyrolinkVR.Pose";
    private const int HeadSize = 128;
    private const int ControllerSize = 128;
        // Must match VrPosePublisher: version 8 appends a 32-byte status record after the 32-byte haptic record.
        private const int EyeRecordSize = 64;
        private const int HapticRecordSize = 32;
        private const int StatusRecordSize = 32;
        private const int EyeRecordOffset = HeadSize + 2 * ControllerSize;
        private const int HapticRecordOffset = EyeRecordOffset + EyeRecordSize;
        private const int StatusRecordOffset = HapticRecordOffset + HapticRecordSize;
        private const int V7ChannelSize = StatusRecordOffset;
        private const int ChannelSize = StatusRecordOffset + StatusRecordSize;
    private const uint Magic = 0x50564C50;

    private readonly ITestOutputHelper _output;
    private readonly List<IDisposable> _owned = new();

    public VrPoseChannelTests(ITestOutputHelper output) => _output = output;

    /// <summary>Creates the slot as the driver does, so the publisher can attach.</summary>
    private MemoryMappedViewAccessor CreateDriverSlot(uint version = 8u)
    {
        var size = version >= 8u ? ChannelSize : V7ChannelSize;
        VrSharedMemory.CreateOrOpen(ChannelName, size, out var mapping, out var view);
        _owned.Add(mapping);
        _owned.Add(view);
        for (var i = 0; i < size; i++) view.Write(i, (byte)0);
        view.Write(0, Magic);
        view.Write(4, version);
        return view;
    }

    [Fact]
    public void WritesControllerRecordsAtTheHeadersOffsets()
    {
        var slot = CreateDriverSlot();
        using var publisher = new VrPosePublisher();

        var record = new VrPosePublisher.ControllerRecord(
            PoseId: 7, Active: true, Buttons: 0b101,
            GripPosX: -0.2f, GripPosY: 1.2f, GripPosZ: -0.3f,
            GripRotX: 0f, GripRotY: 0f, GripRotZ: 0f, GripRotW: 1f,
            AimPosX: -0.21f, AimPosY: 1.21f, AimPosZ: -0.31f,
            AimRotX: 0f, AimRotY: 0f, AimRotZ: 0f, AimRotW: 1f,
            LinX: 0.4f, LinY: 0f, LinZ: 0f,
            AngX: 0f, AngY: 0.1f, AngZ: 0f,
            Trigger: 0.25f, Grip: 0.5f, StickX: -0.5f, StickY: 0.75f);

        Assert.True(publisher.PublishController(right: false, record));
        // Left slot starts at 128; offsets from pose_channel.h.
        const int b = HeadSize;
        Assert.Equal(7UL, slot.ReadUInt64(b + 0));
        Assert.Equal(3u, slot.ReadUInt32(b + 8));      // active | aim valid
        Assert.Equal(0b101u, slot.ReadUInt32(b + 12));
        Assert.Equal(-0.2f, slot.ReadSingle(b + 16));
        Assert.Equal(1f, slot.ReadSingle(b + 40));     // grip rot w
        Assert.Equal(-0.21f, slot.ReadSingle(b + 44)); // aim pos x
        Assert.Equal(0.4f, slot.ReadSingle(b + 72));
        Assert.Equal(0.25f, slot.ReadSingle(b + 96));
        Assert.Equal(0.5f, slot.ReadSingle(b + 100));
        Assert.Equal(-0.5f, slot.ReadSingle(b + 104));
        Assert.Equal(0.75f, slot.ReadSingle(b + 108));

        // The right slot is separate and must not be touched by a left write.
        Assert.Equal(0UL, slot.ReadUInt64(HeadSize + ControllerSize));

        Assert.True(publisher.PublishController(right: true, record with { PoseId = 8, GripPosX = 0.2f }));
        Assert.Equal(8UL, slot.ReadUInt64(HeadSize + ControllerSize));
        Assert.Equal(0.2f, slot.ReadSingle(HeadSize + ControllerSize + 16));
        // Left is unchanged.
        Assert.Equal(-0.2f, slot.ReadSingle(b + 16));
    }

    [Fact]
    public void InactiveControllerIsPublishedSoTheDriverLearnsItWentAway()
    {
        var slot = CreateDriverSlot();
        using var publisher = new VrPosePublisher();
        var record = new VrPosePublisher.ControllerRecord(
            PoseId: 1, Active: true, Buttons: 0,
            GripPosX: 0, GripPosY: 0, GripPosZ: 0,
            GripRotX: 0, GripRotY: 0, GripRotZ: 0, GripRotW: 1,
            AimPosX: 0, AimPosY: 0, AimPosZ: 0,
            AimRotX: 0, AimRotY: 0, AimRotZ: 0, AimRotW: 1,
            LinX: 0, LinY: 0, LinZ: 0, AngX: 0, AngY: 0, AngZ: 0,
            Trigger: 0, Grip: 0, StickX: 0, StickY: 0);
        Assert.True(publisher.PublishController(false, record));
        Assert.Equal(3u, slot.ReadUInt32(HeadSize + 8));

        // Skipping the write would leave the last pose frozen in mid-air.
        Assert.True(publisher.PublishController(false, record with { Active = false }));
        Assert.Equal(0u, slot.ReadUInt32(HeadSize + 8));
    }

    [Fact]
    public void ReadsHapticPulsesWrittenByDriver()
    {
        var slot = CreateDriverSlot();
        using var publisher = new VrPosePublisher();

        // Simulate driver writing right-hand (hand=1) haptic pulse at HapticRecordOffset + 16
        int rightOff = HapticRecordOffset + 16;
        slot.Write(rightOff + 4, 0.05f);   // duration
        slot.Write(rightOff + 8, 160.0f);  // frequency
        slot.Write(rightOff + 12, 0.75f);  // amplitude
        slot.Write(rightOff + 0, 1u);      // seq

        uint leftSeq = 0;
        uint rightSeq = 0;
        Assert.False(publisher.TryPollHapticPulse(0, ref leftSeq, out _, out _, out _));
        Assert.True(publisher.TryPollHapticPulse(1, ref rightSeq, out var dur, out var hz, out var amp));
        Assert.Equal(1u, rightSeq);
        Assert.Equal(0.05f, dur, 3);
        Assert.Equal(160.0f, hz, 1);
        Assert.Equal(0.75f, amp, 3);
        // Polling same sequence again returns false
        Assert.False(publisher.TryPollHapticPulse(1, ref rightSeq, out _, out _, out _));
    }

    [Fact]
    public void DropsPosesWhenTheDriverIsNotRunning()
    {
        // No slot: SteamVR not running is a normal state and must not throw.
        using var publisher = new VrPosePublisher();
        var published = publisher.Publish(1, 1000, 0, 1.6f, 0, 0, 0, 0, 1,
            0, 0, 0, 0, 0, 0, -0.8f, 0.8f, 0.8f, -0.8f, true, true);
        if (published)
        {
            _output.WriteLine("SKIP: a real driver slot is present");
            return;
        }
        Assert.False(publisher.IsConnected);
        Assert.Equal(1, publisher.Dropped);
    }

    [Fact]
    public void WritesEveryFieldAtTheHeadersOffsets()
    {
        var slot = CreateDriverSlot();
        using var publisher = new VrPosePublisher();

        Assert.True(publisher.Publish(
            poseId: 42, deviceTimeUs: 123456789,
            posX: 0.25f, posY: 1.5f, posZ: -0.75f,
            rotX: 0.1f, rotY: 0.2f, rotZ: 0.3f, rotW: 0.9f,
            linX: 0.5f, linY: -0.25f, linZ: 1.25f,
            angX: 0.11f, angY: 0.22f, angZ: -0.33f,
            fovLeft: -0.875f, fovRight: 0.875f, fovUp: 0.8f, fovDown: -0.8f,
            velocityValid: true, fovValid: true));

        // Offsets from pose_channel.h. Pinning them catches a drift on either side.
        Assert.Equal(42UL, slot.ReadUInt64(8));
        Assert.Equal(123456789L, slot.ReadInt64(16));
        Assert.Equal(0.25f, slot.ReadSingle(24));
        Assert.Equal(1.5f, slot.ReadSingle(28));
        Assert.Equal(-0.75f, slot.ReadSingle(32));
        Assert.Equal(0.1f, slot.ReadSingle(36));
        Assert.Equal(0.9f, slot.ReadSingle(48));
        Assert.Equal(0.5f, slot.ReadSingle(64));
        Assert.Equal(1.25f, slot.ReadSingle(72));
        Assert.Equal(0.11f, slot.ReadSingle(76));
        Assert.Equal(-0.33f, slot.ReadSingle(84));
        Assert.Equal(-0.875f, slot.ReadSingle(88));
        Assert.Equal(0.875f, slot.ReadSingle(92));
        Assert.Equal(0.8f, slot.ReadSingle(96));
        Assert.Equal(-0.8f, slot.ReadSingle(100));
        Assert.Equal(3u, slot.ReadUInt32(52));      // both flags
        Assert.Equal(2UL, slot.ReadUInt64(56));     // even = stable
        Assert.Equal(1, publisher.Published);
    }

    [Fact]
    public void FlagsTellTheDriverWhatIsActuallyValid()
    {
        var slot = CreateDriverSlot();
        using var publisher = new VrPosePublisher();

        // No velocity, no FoV: the driver must fall back rather than use zeros as real data.
        Assert.True(publisher.Publish(1, 0, 0, 0, 0, 0, 0, 0, 1,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, velocityValid: false, fovValid: false));
        Assert.Equal(0u, slot.ReadUInt32(52));

        Assert.True(publisher.Publish(2, 0, 0, 0, 0, 0, 0, 0, 1,
            0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, velocityValid: false, fovValid: true));
        Assert.Equal(1u, slot.ReadUInt32(52));      // FoV only
    }

    [Fact]
        public void WritesTheEyeRecordSoTheDriverCanMeasureTheBaseline()
        {
            var slot = CreateDriverSlot();
            using var publisher = new VrPosePublisher();

            // Left eye slightly further out than the right: an asymmetric, realistic layout.
            Assert.True(publisher.Publish(1, 0, 0, 0, 0, 0, 0, 0, 1,
                0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true,
                eyeLeftX: -0.032f, eyeLeftY: 0.0f, eyeLeftZ: -0.031f,
                eyeRightX: 0.030f, eyeRightY: 0.001f, eyeRightZ: -0.031f,
                eyesValid: true));

            Assert.Equal(1u, slot.ReadUInt32(EyeRecordOffset));            // valid flag
            Assert.Equal(-0.032f, slot.ReadSingle(EyeRecordOffset + 4));
            Assert.Equal(-0.031f, slot.ReadSingle(EyeRecordOffset + 12));
            Assert.Equal(0.030f, slot.ReadSingle(EyeRecordOffset + 16));
            Assert.Equal(0.001f, slot.ReadSingle(EyeRecordOffset + 20));
            Assert.Equal(0.031f, Math.Abs(slot.ReadSingle(EyeRecordOffset + 24)));

            // A runtime that does not position the views must not look like a real 0 m baseline.
            Assert.True(publisher.Publish(2, 0, 0, 0, 0, 0, 0, 0, 1,
                0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true, eyesValid: false));
            Assert.Equal(0u, slot.ReadUInt32(EyeRecordOffset));
        }

        [Fact]
        public void WritesEachEyesOwnOrientationSoCantingSurvives()
        {
            var slot = CreateDriverSlot();
            using var publisher = new VrPosePublisher();

            // Canted displays: the two eyes are yawed differently from the head and each other.
            // Positions alone lose this, and parallel views cannot be fused on such a headset.
            Assert.True(publisher.Publish(1, 0, 0, 0, 0, 0, 0, 0, 1,
                0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true,
                eyesValid: true,
                eyeLeftRotX: -0.0693f, eyeLeftRotY: -0.0885f, eyeLeftRotZ: -0.0195f, eyeLeftRotW: 0.9935f,
                eyeRightRotX: -0.0705f, eyeRightRotY: -0.1576f, eyeRightRotZ: -0.0146f, eyeRightRotW: 0.9849f));

            Assert.Equal(-0.0693f, slot.ReadSingle(EyeRecordOffset + 28), 5);
            Assert.Equal(-0.0885f, slot.ReadSingle(EyeRecordOffset + 32), 5);
            Assert.Equal(0.9935f, slot.ReadSingle(EyeRecordOffset + 40), 5);
            Assert.Equal(-0.1576f, slot.ReadSingle(EyeRecordOffset + 48), 5);
            Assert.Equal(0.9849f, slot.ReadSingle(EyeRecordOffset + 56), 5);
            // The two eyes must not be identical: that is the canting being lost.
            Assert.NotEqual(slot.ReadSingle(EyeRecordOffset + 32), slot.ReadSingle(EyeRecordOffset + 48));
        }

        [Fact]
            public void EyeOrientationIsWhateverTheHeadsetSendsNotAFixedAngle()
            {
                var slot = CreateDriverSlot();
                using var publisher = new VrPosePublisher();

                // A different headset with a different canting (here ~2 deg apart, and pitched). The
                // channel must carry these verbatim: nothing in the pipeline may assume the 8 degrees
                // this particular headset happens to report.
                Assert.True(publisher.Publish(1, 0, 0, 0, 0, 0, 0, 0, 1,
                    0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true,
                    eyesValid: true,
                    eyeLeftRotX: 0.1000f, eyeLeftRotY: 0.0000f, eyeLeftRotZ: 0.0000f, eyeLeftRotW: 0.9950f,
                    eyeRightRotX: 0.1000f, eyeRightRotY: 0.0349f, eyeRightRotZ: 0.0000f, eyeRightRotW: 0.9944f));

                Assert.Equal(0.1000f, slot.ReadSingle(EyeRecordOffset + 28), 5);
                Assert.Equal(0.0000f, slot.ReadSingle(EyeRecordOffset + 32), 5);
                Assert.Equal(0.0349f, slot.ReadSingle(EyeRecordOffset + 48), 5);
                Assert.Equal(0.9944f, slot.ReadSingle(EyeRecordOffset + 56), 5);

                // A second sample with the eyes moved must overwrite the first, not accumulate.
                Assert.True(publisher.Publish(2, 0, 0, 0, 0, 0, 0, 0, 1,
                    0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true,
                    eyesValid: true,
                    eyeLeftRotX: 0f, eyeLeftRotY: 0f, eyeLeftRotZ: 0f, eyeLeftRotW: 1f,
                    eyeRightRotX: 0f, eyeRightRotY: 0f, eyeRightRotZ: 0f, eyeRightRotW: 1f));
                Assert.Equal(0f, slot.ReadSingle(EyeRecordOffset + 32));
                Assert.Equal(1f, slot.ReadSingle(EyeRecordOffset + 40));
                Assert.Equal(0f, slot.ReadSingle(EyeRecordOffset + 48));
            }

            [Fact]
                public void CarriesTheHeadsetsRefreshRateSoSteamVRIsPacedCorrectly()
                {
                    var slot = CreateDriverSlot();
                    using var publisher = new VrPosePublisher();

                    // The headset may run at 80 Hz while the driver's config says 90. The measured rate
                    // has to reach the driver or SteamVR reports and paces at the wrong one.
                    Assert.True(publisher.Publish(1, 0, 0, 0, 0, 0, 0, 0, 1,
                        0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true, refreshHz: 80.0f));
                    Assert.Equal(80.0f, slot.ReadSingle(EyeRecordOffset + 60));

                    Assert.True(publisher.Publish(2, 0, 0, 0, 0, 0, 0, 0, 1,
                        0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true, refreshHz: 90.0f));
                    Assert.Equal(90.0f, slot.ReadSingle(EyeRecordOffset + 60));
                }

                [Fact]
    public void SequenceIsEvenBetweenWritesAndAdvances()
    {
        var slot = CreateDriverSlot();
        using var publisher = new VrPosePublisher();

        for (ulong id = 1; id <= 5; id++)
        {
            Assert.True(publisher.Publish(id, 0, 0, 0, 0, 0, 0, 0, 1,
                0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true));
            var sequence = slot.ReadUInt64(56);
            // A reader must never observe an odd sequence once Publish returns.
            Assert.Equal(0UL, sequence & 1);
            Assert.Equal(id * 2, sequence);
            Assert.Equal(id, slot.ReadUInt64(8));
        }
    }

    [Fact]
    public void RefusesAForeignSlot()
    {
        var slot = CreateDriverSlot();
        slot.Write(0, 0xDEADBEEF);
        using var publisher = new VrPosePublisher();
        Assert.False(publisher.Publish(1, 0, 0, 0, 0, 0, 0, 0, 1,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, true, true));
        Assert.False(publisher.IsConnected);
    }

    /// <summary>
    /// Reads the slot the way the driver does, so a torn or misordered write is caught.
    /// </summary>
    [Fact]
    public void SurvivesAConcurrentWriter()
    {
        var slot = CreateDriverSlot();
        using var publisher = new VrPosePublisher();

        using var stop = new ManualResetEventSlim();
        var writer = new Thread(() =>
        {
            ulong id = 0;
            while (!stop.IsSet)
            {
                id++;
                // Position encodes the id so a torn read is detectable: all three components
                // must describe the same sample.
                publisher.Publish(id, (long)id, id, id, id, 0, 0, 0, 1,
                    id, id, id, id, id, id, -1f, 1f, 1f, -1f, true, true);
            }
        });
        writer.IsBackground = true;
        writer.Start();

        var consistent = 0;
        var torn = 0;
        var deadline = DateTime.UtcNow.AddMilliseconds(500);
        while (DateTime.UtcNow < deadline)
        {
            var before = slot.ReadUInt64(56);
            if ((before & 1) != 0) { torn++; continue; }

            var id = slot.ReadUInt64(8);
            var x = slot.ReadSingle(24);
            var y = slot.ReadSingle(28);
            var z = slot.ReadSingle(32);
            var lin = slot.ReadSingle(64);

            var after = slot.ReadUInt64(56);
            if (after != before) { torn++; continue; }

            // Every field must come from the same sample.
            Assert.Equal((float)id, x);
            Assert.Equal((float)id, y);
            Assert.Equal((float)id, z);
            Assert.Equal((float)id, lin);
            consistent++;
        }

        stop.Set();
        writer.Join(2000);
        _output.WriteLine($"consistent reads: {consistent}, torn rejected: {torn}");
        Assert.True(consistent > 0, "the reader must make progress against a live writer");
    }

    [Fact]
    public void DebugLogFlag_writesBit2IntoHeadFlags()
    {
        var slot = CreateDriverSlot();
        using var publisher = new VrPosePublisher();

        Assert.True(publisher.Publish(10, 1000, 0, 1.5f, 0, 0, 0, 0, 1,
            0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true, debugLog: true));
        Assert.Equal(0b111u, slot.ReadUInt32(52));

        Assert.True(publisher.Publish(11, 2000, 0, 1.5f, 0, 0, 0, 0, 1,
            0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true, debugLog: false));
        Assert.Equal(0b011u, slot.ReadUInt32(52));
    }

    [Fact]
    public void WritesBatteryStatusRecordAtV8Offsets()
    {
        var slot = CreateDriverSlot(version: 8u);
        using var publisher = new VrPosePublisher();

        publisher.SetBattery(new VrBatterySnapshot(
            HeadsetPercent: 78, HeadsetCharging: true,
            LeftPercent: 255, LeftCharging: false,
            RightPercent: 45, RightCharging: false));
        Assert.True(publisher.Publish(1, 1000, 0, 1.5f, 0, 0, 0, 0, 1,
            0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true));

        // flags: bit0 hmd valid (1) | bit1 hmd charging (2) | bit4 right valid (16) = 19
        Assert.Equal(19u, slot.ReadUInt32(StatusRecordOffset + 0));
        Assert.Equal((byte)78, slot.ReadByte(StatusRecordOffset + 4));
        Assert.Equal((byte)255, slot.ReadByte(StatusRecordOffset + 5));
        Assert.Equal((byte)45, slot.ReadByte(StatusRecordOffset + 6));
        Assert.Equal(1UL, slot.ReadUInt64(StatusRecordOffset + 8));

        // Second battery update bumps monotonic battery_id inside the next Publish.
        publisher.SetBattery(new VrBatterySnapshot(HeadsetPercent: 79, HeadsetCharging: false));
        Assert.True(publisher.Publish(2, 2000, 0, 1.5f, 0, 0, 0, 0, 1,
            0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true));
        Assert.Equal(1u, slot.ReadUInt32(StatusRecordOffset + 0));
        Assert.Equal((byte)79, slot.ReadByte(StatusRecordOffset + 4));
        Assert.Equal(2UL, slot.ReadUInt64(StatusRecordOffset + 8));
    }

    [Fact]
    public void WritesHapticsStrengthAtV8StatusOffset()
    {
        var slot = CreateDriverSlot(version: 8u);
        using var publisher = new VrPosePublisher();

        publisher.SetHapticsStrength(45);
        Assert.True(publisher.Publish(1, 1000, 0, 1.5f, 0, 0, 0, 0, 1,
            0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true));

        // bit 6 = StatusFlagHapticsValid (64), byte +7 = haptics strength percent.
        Assert.Equal(64u, slot.ReadUInt32(StatusRecordOffset + 0));
        Assert.Equal((byte)45, slot.ReadByte(StatusRecordOffset + 7));
        Assert.Equal(0UL, slot.ReadUInt64(StatusRecordOffset + 8));

        // Clamping checks: negative -> 0, >200 -> 200.
        publisher.SetHapticsStrength(-10);
        Assert.True(publisher.Publish(2, 2000, 0, 1.5f, 0, 0, 0, 0, 1,
            0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true));
        Assert.Equal((byte)0, slot.ReadByte(StatusRecordOffset + 7));

        publisher.SetHapticsStrength(350);
        Assert.True(publisher.Publish(3, 3000, 0, 1.5f, 0, 0, 0, 0, 1,
            0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true));
        Assert.Equal((byte)200, slot.ReadByte(StatusRecordOffset + 7));
    }

    [Fact]
    public void FallsBackGracefullyOnV7DriverMapping()
    {
        var slot = CreateDriverSlot(version: 7u);
        using var publisher = new VrPosePublisher();

        publisher.SetBattery(new VrBatterySnapshot(HeadsetPercent: 85, HeadsetCharging: true));
        Assert.True(publisher.Publish(5, 5000, 0, 1.6f, 0, 0, 0, 0, 1,
            0, 0, 0, 0, 0, 0, -1f, 1f, 1f, -1f, true, true));
        Assert.Equal(5UL, slot.ReadUInt64(8));
    }

    public void Dispose()
    {
        for (var i = _owned.Count - 1; i >= 0; i--) _owned[i].Dispose();
        _owned.Clear();
        VrSharedMemory.TryDelete(ChannelName);
    }
}