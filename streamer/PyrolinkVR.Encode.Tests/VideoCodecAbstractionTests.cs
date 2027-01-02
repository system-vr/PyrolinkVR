using PyrolinkVR.Encode.Codecs;
using PyrolinkVR.Video;
using Xunit;

namespace PyrolinkVR.Encode.Tests;

public sealed class VideoCodecAbstractionTests
{
    [Fact]
    public void VideoCodecId_WireValues_AreStableAndMatchNative()
    {
        Assert.Equal((byte)0, (byte)VideoCodecId.PyroWave);
        Assert.Equal((byte)1, (byte)VideoCodecId.H264);
        Assert.Equal((byte)2, (byte)VideoCodecId.Hevc);
        Assert.Equal((byte)3, (byte)VideoCodecId.Av1);
    }

    [Fact]
    public void VideoCodecCatalog_DistinguishesIntraAndInterFrameCodecs()
    {
        var pw = VideoCodecCatalog.GetCapabilities(VideoCodecId.PyroWave);
        Assert.False(pw.IsInterFrame);
        Assert.True(pw.SupportsPartialPrefixDecode);
        Assert.True(pw.SupportsWaveletProfile);
        Assert.True(pw.SupportsConditionalReplenishment);

        foreach (var id in new[] { VideoCodecId.H264, VideoCodecId.Hevc, VideoCodecId.Av1 })
        {
            var caps = VideoCodecCatalog.GetCapabilities(id);
            Assert.True(caps.IsInterFrame);
            Assert.False(caps.SupportsPartialPrefixDecode);
            Assert.False(caps.SupportsWaveletProfile);
            Assert.True(caps.SupportsFoveatedMultiView);
        }
        Assert.False(VideoCodecCatalog.GetCapabilities(VideoCodecId.H264).Supports10Bit);
        Assert.True(VideoCodecCatalog.GetCapabilities(VideoCodecId.Hevc).Supports10Bit);
        Assert.True(VideoCodecCatalog.GetCapabilities(VideoCodecId.Av1).Supports10Bit);
    }

    [Fact]
    public void VideoCodecCatalog_ParseAndFormat_RoundTrips()
    {
        Assert.Equal(VideoCodecId.PyroWave, VideoCodecCatalog.ParseOrDefault(null));
        Assert.Equal(VideoCodecId.PyroWave, VideoCodecCatalog.ParseOrDefault("unknown"));
        Assert.Equal(VideoCodecId.H264, VideoCodecCatalog.ParseOrDefault("h.264"));
        Assert.Equal(VideoCodecId.Hevc, VideoCodecCatalog.ParseOrDefault("H265"));
        Assert.Equal(VideoCodecId.Av1, VideoCodecCatalog.ParseOrDefault("av1"));

        foreach (var id in Enum.GetValues<VideoCodecId>())
        {
            var s = VideoCodecCatalog.ToConfigString(id);
            Assert.Equal(id, VideoCodecCatalog.ParseOrDefault(s));
        }
    }

    [Fact]
    public void ComputeHardwareFoveatedEyeBitrates_PrioritizesFocusPairAndClampsSafely()
    {
        var (focusEye, periphEye) = StreamerScheduling.ComputeHardwareFoveatedEyeBitrates(100.0);
        // 70% to focus pair (35 Mbps/eye), 30% to periph pair (15 Mbps/eye)
        Assert.Equal(35_000_000, focusEye);
        Assert.Equal(15_000_000, periphEye);
        Assert.Equal(100_000_000, (focusEye + periphEye) * 2);

        // Floor clamping at very low bitrate
        var (minFocus, minPeriph) = StreamerScheduling.ComputeHardwareFoveatedEyeBitrates(1.0);
        Assert.Equal(2_000_000, minFocus);
        Assert.Equal(1_500_000, minPeriph);
    }

    [Fact]
    public void VideoEncoderFactory_ReportsImplementedCodecs()
    {
        Assert.True(VideoEncoderFactory.IsImplemented(VideoCodecId.PyroWave));
        Assert.Equal(OperatingSystem.IsWindows(), VideoEncoderFactory.IsImplemented(VideoCodecId.H264));
        Assert.Equal(OperatingSystem.IsWindows(), VideoEncoderFactory.IsImplemented(VideoCodecId.Hevc));
        Assert.Equal(OperatingSystem.IsWindows(), VideoEncoderFactory.IsImplemented(VideoCodecId.Av1));
    }

    [Theory]
    [InlineData(VideoCodecId.H264, 640, 360, 90)]
    [InlineData(VideoCodecId.H264, 2284, 1758, 80)]
    [InlineData(VideoCodecId.H264, 2610, 2010, 90)]
    [InlineData(VideoCodecId.Hevc, 2284, 1758, 80)]
    [InlineData(VideoCodecId.Hevc, 2610, 2010, 60)]
    [InlineData(VideoCodecId.Hevc, 2610, 2010, 90)]
    [InlineData(VideoCodecId.Hevc, 3840, 2160, 60)]
    [InlineData(VideoCodecId.Av1, 2284, 1758, 80)]
    [InlineData(VideoCodecId.Av1, 2610, 2010, 90)]
    public void HardwareVideoEncoderBackend_EncodesBgraFrameAtVrResolutions(
        VideoCodecId codecId, int width, int height, int fps)
    {
        if (!OperatingSystem.IsWindows() || !VideoEncoderFactory.IsSupportedOnThisMachine(codecId))
            return;

        using var backend = VideoEncoderFactory.Create(codecId);
        Assert.Equal(codecId, backend.CodecId);
        Assert.True(backend.Capabilities.IsInterFrame);

        using var enc = Assert.IsType<HardwareViewEncoder>(
            backend.CreateViewEncoder(new VideoViewEncoderConfig(width, height, TargetFps: fps)));
        // Feed a 640x360 BGRA source and let the GPU VideoProcessor scale it to width x height.
        var bgra = new byte[640 * 360 * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 40;
            bgra[i + 1] = 120;
            bgra[i + 2] = 200;
            bgra[i + 3] = 255;
        }
        var outBuf = new byte[1_048_576];
        int bytes = 0;
        bool isKey = false;
        for (int f = 0; f < 6 && bytes == 0; f++)
        {
            bytes = enc.EncodeBgra(bgra, 640, 360, 640 * 4, 0, 0, 640, 360, 35_000_000, outBuf, 0, out isKey);
        }
        Assert.True(bytes > 0, $"Expected non-empty {codecId} ({width}x{height}@{fps}) output from hardware encoder ({enc.EncoderInfo}), got {bytes}.");
        Assert.False(string.IsNullOrWhiteSpace(enc.EncoderInfo));
    }

    [Theory]
    [InlineData(VideoCodecId.H264)]
    [InlineData(VideoCodecId.Hevc)]
    public void HardwareVideoEncoderBackend_EncodesFourFoveatedViewsInParallel(VideoCodecId codecId)
    {
        if (!OperatingSystem.IsWindows() || !VideoEncoderFactory.IsSupportedOnThisMachine(codecId))
            return;

        using var backend = VideoEncoderFactory.Create(codecId);
        using var p0 = Assert.IsType<HardwareViewEncoder>(backend.CreateViewEncoder(new VideoViewEncoderConfig(960, 1040, TargetFps: 90, IsFocus: false)));
        using var p1 = Assert.IsType<HardwareViewEncoder>(backend.CreateViewEncoder(new VideoViewEncoderConfig(960, 1040, TargetFps: 90, IsFocus: false)));
        using var f0 = Assert.IsType<HardwareViewEncoder>(backend.CreateViewEncoder(new VideoViewEncoderConfig(1240, 1344, TargetFps: 90, IsFocus: true)));
        using var f1 = Assert.IsType<HardwareViewEncoder>(backend.CreateViewEncoder(new VideoViewEncoderConfig(1240, 1344, TargetFps: 90, IsFocus: true)));

        var bgra = new byte[640 * 360 * 4];
        var b0 = new byte[1_572_864];
        var b1 = new byte[1_572_864];
        var b2 = new byte[1_572_864];
        var b3 = new byte[1_572_864];

        int l0 = 0, l1 = 0, l2 = 0, l3 = 0;
        int producedFrames = 0;
        for (int frame = 0; frame < 5; frame++)
        {
            if (frame == 2)
            {
                p0.RequestKeyframe();
                p1.RequestKeyframe();
                f0.RequestKeyframe();
                f1.RequestKeyframe();
            }
            Parallel.Invoke(
                () => l0 = p0.EncodeBgra(bgra, 640, 360, 640 * 4, 0, 0, 640, 360, 30_000_000, b0, 0, out _),
                () => l1 = p1.EncodeBgra(bgra, 640, 360, 640 * 4, 0, 0, 640, 360, 30_000_000, b1, 0, out _),
                () => l2 = f0.EncodeBgra(bgra, 640, 360, 640 * 4, 0, 0, 640, 360, 50_000_000, b2, 0, out _),
                () => l3 = f1.EncodeBgra(bgra, 640, 360, 640 * 4, 0, 0, 640, 360, 50_000_000, b3, 0, out _));
            Assert.True(l0 >= 0 && l1 >= 0 && l2 >= 0 && l3 >= 0,
                $"4-view parallel {codecId} frame {frame} error: p0={l0}, p1={l1}, f0={l2}, f1={l3}");
            if (l0 > 0 && l1 > 0 && l2 > 0 && l3 > 0) producedFrames++;
        }
        Assert.True(producedFrames >= 3,
            $"4-view parallel {codecId} only produced {producedFrames}/5 frames");
        if (f0.EncoderInfo.Contains("NVENC", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Contains("ref=1", p0.EncoderInfo, StringComparison.OrdinalIgnoreCase);
            Assert.True(
                f0.EncoderInfo.Contains("ref=2", StringComparison.OrdinalIgnoreCase) ||
                f0.EncoderInfo.Contains("ref=8", StringComparison.OrdinalIgnoreCase) ||
                f0.EncoderInfo.Contains("ref=1", StringComparison.OrdinalIgnoreCase),
                $"Unexpected NVENC focus DPB info: {f0.EncoderInfo}");
        }
    }

    [Fact]
    public void HardwareVideoEncoderBackend_HevcTenBitAndQpDeltaMap_EncodesCleanlyWhenSupported()
    {
        if (!OperatingSystem.IsWindows() || !VideoEncoderFactory.IsSupportedOnThisMachine(VideoCodecId.Hevc))
            return;

        using IVideoEncoderBackend backend = VideoEncoderFactory.Create(VideoCodecId.Hevc);
        var use10Bit = BringUpStreamer.ShouldUseTenBitHardwareEncode(backend);
        using var enc = Assert.IsType<HardwareViewEncoder>(backend.CreateViewEncoder(
            new VideoViewEncoderConfig(1280, 1280, TargetFps: 90, TenBit: use10Bit, IsFocus: true)));
        enc.SetFoveatedQpMap(0.5f, 0.5f, 0.38f, maxDelta: 6);

        var bgra = new byte[640 * 360 * 4];
        var outBuf = new byte[1_048_576];
        int bytes = 0;
        for (int f = 0; f < 4 && bytes <= 0; f++)
        {
            bytes = enc.EncodeBgra(bgra, 640, 360, 640 * 4, 0, 0, 640, 360, 45_000_000, outBuf, 0, out _);
        }
        Assert.True(bytes > 0, $"Expected HEVC output ({enc.EncoderInfo}), got {bytes}.");
        if (use10Bit)
            Assert.Contains("10b", enc.EncoderInfo, StringComparison.OrdinalIgnoreCase);
        if (VideoEncoderFactory.IsSupportedOnThisMachine(VideoCodecId.H264))
        {
            using IVideoEncoderBackend h264 = VideoEncoderFactory.Create(VideoCodecId.H264);
            Assert.False(h264.Supports10Bit);
            Assert.False(BringUpStreamer.ShouldUseTenBitHardwareEncode(h264));
        }
    }

    [Fact]
    public void HardwareVideoEncoderBackend_SingleStreamFoveatedStereoWarp_EncodesCleanly()
    {
        var (sw, sh) = FoveatedGeometry.ComputeSingleStreamWarpedStereoExtent(3560, 3848);
        Assert.Equal(0, sw % 64);
        Assert.Equal(0, sh % 64);
        Assert.Equal(3840, sw);
        Assert.Equal(2048, sh);
        Assert.True((long)sw * sh <= 8_000_000L);

        var staticWarp = FoveatedGeometry.ComputeSingleStreamWarpParams(eyeTrackingActive: false);
        Assert.Equal((0.42f, 0.20f, 0.20f), staticWarp);
        var etWarp = FoveatedGeometry.ComputeSingleStreamWarpParams(eyeTrackingActive: true);
        Assert.Equal((0.36f, 0.18f, 0.18f), etWarp);

        if (!OperatingSystem.IsWindows() || !VideoEncoderFactory.IsSupportedOnThisMachine(VideoCodecId.Hevc))
            return;

        using var backend = Assert.IsType<HardwareVideoEncoderBackend>(VideoEncoderFactory.Create(VideoCodecId.Hevc));
        using var enc = Assert.IsType<HardwareViewEncoder>(backend.CreateViewEncoder(
            new VideoViewEncoderConfig(1920, 1080, TargetFps: 90, IsFocus: true)));
        enc.SetStereoWarpedQpMap(0.275f, 0.275f, 0.275f, 0.275f, 0.45f, 0.30f, 0.30f, maxDelta: 6);

        var stereoBgra = new byte[1280 * 720 * 4];
        var outBuf = new byte[FoveatedGeometry.SingleStreamWarpHeaderSize + 1_048_576];
        FoveatedGeometry.WriteSingleStreamWarpHeader(
            outBuf.AsSpan(0, FoveatedGeometry.SingleStreamWarpHeaderSize),
            (ushort)enc.Width, (ushort)enc.Height,
            0.275f, 0.275f, 0.275f, 0.275f, 0.45f, 0.30f, 0.30f);
        int bytes = 0;
        for (int f = 0; f < 4 && bytes <= 0; f++)
        {
            bytes = enc.EncodeBgraFoveatedStereo(
                stereoBgra, 1280, 720, 1280 * 4,
                0.275f, 0.275f, 0.275f, 0.275f, 0.45f, 0.30f, 0.30f,
                60_000_000, outBuf, FoveatedGeometry.SingleStreamWarpHeaderSize, out _);
        }
        Assert.True(bytes > 0, $"Expected single-stream warped HEVC output ({enc.EncoderInfo}), got {bytes}.");
        if (enc.IsAsync)
            Assert.Contains("async", enc.EncoderInfo, StringComparison.OrdinalIgnoreCase);

        Assert.True(enc.TryBenchmarkWarmup(60_000_000, timedFrames: 3, out var warmupMedianMs, srcStereoWidth: 2048, srcStereoHeight: 1024));
        Assert.True(warmupMedianMs > 0.0 && warmupMedianMs < 200.0,
            $"Expected positive warmup median ms, got {warmupMedianMs}");
    }

    [Fact]
    public void BringUpHandshake_HostCodecTrailer_RoundTripsWithAndWithoutVersion()
    {
        var pk = new byte[PyrolinkVR.Transport.SessionCrypto.KeySize];
        pk[0] = 7;
        var baseLen = BringUpHandshake.Size + BringUpHandshake.FoveatedStreamingExtraSize;
        var verLen = 5 + 5; // 'VER1' + len(5) + "0.120"
        var buf = new byte[baseLen + verLen + BringUpHandshake.HostCodecTrailerSize];
        BringUpHandshake.Write(buf.AsSpan(0, baseLen), BringUpHandshake.RoleHostReply, pk,
            7120, 3848, BringUpHandshake.LayoutFoveated, 45, 45, 30, 100);
        var vw = BringUpHandshake.WriteHostVersionTrailer(buf.AsSpan(baseLen), "0.120");
        Assert.Equal(verLen, vw);
        var cw = BringUpHandshake.WriteHostCodecTrailer(buf.AsSpan(baseLen + vw), (byte)VideoCodecId.Hevc);
        Assert.Equal(BringUpHandshake.HostCodecTrailerSize, cw);

        Assert.True(BringUpHandshake.TryRead(buf, out var role, out _, out var w, out var h, out var layout));
        Assert.Equal(BringUpHandshake.RoleHostReply, role);
        Assert.Equal(7120, w);
        Assert.Equal(3848, h);
        Assert.Equal(BringUpHandshake.LayoutFoveated, layout);
        Assert.Equal("0.120", BringUpHandshake.TryReadHostVersionTrailer(buf));
        Assert.Equal((byte)VideoCodecId.Hevc, BringUpHandshake.TryReadHostCodecTrailer(buf));

        // Default PyroWave (0) writes 0 trailer bytes.
        Assert.Equal(0, BringUpHandshake.WriteHostCodecTrailer(buf.AsSpan(baseLen + vw), (byte)VideoCodecId.PyroWave));
    }

    [Fact]
    public void FoveatedGeometry_AutoHardwarePixelBudget_ScalesByGpuHeadsetRefreshAndWarmup()
    {
        Assert.Equal(8_000_000, FoveatedGeometry.ComputeHardwareAutoStereoPixelBudget(
            encoderEngines: 2, supportsAv1: true, isNvEnc: true, isAmf: false,
            VideoCodecId.Hevc, targetFps: 90, PyrolinkVR.Protocol.ControllerFamily.Quest3));
        Assert.Equal(5_200_000, FoveatedGeometry.ComputeHardwareAutoStereoPixelBudget(
            encoderEngines: 1, supportsAv1: false, isNvEnc: true, isAmf: false,
            VideoCodecId.Hevc, targetFps: 90, PyrolinkVR.Protocol.ControllerFamily.Quest3));
        Assert.Equal(3_800_000, FoveatedGeometry.ComputeHardwareAutoStereoPixelBudget(
            encoderEngines: 2, supportsAv1: true, isNvEnc: true, isAmf: false,
            VideoCodecId.Hevc, targetFps: 90, PyrolinkVR.Protocol.ControllerFamily.Quest2));
        Assert.Equal(12_000_000, FoveatedGeometry.ComputeHardwareAutoStereoPixelBudget(
            encoderEngines: 2, supportsAv1: true, isNvEnc: true, isAmf: false,
            VideoCodecId.Hevc, targetFps: 90, PyrolinkVR.Protocol.ControllerFamily.PlayForDreamMR));
        Assert.Equal(8_000_000, FoveatedGeometry.ComputeHardwareAutoStereoPixelBudget(
            encoderEngines: 2, supportsAv1: true, isNvEnc: true, isAmf: false,
            VideoCodecId.H264, targetFps: 90, PyrolinkVR.Protocol.ControllerFamily.PlayForDreamMR));
        Assert.Equal(5632, FoveatedGeometry.ComputeSingleStreamWarpedMaxWidth(
            VideoCodecId.Hevc, PyrolinkVR.Protocol.ControllerFamily.PlayForDreamMR));
        Assert.Equal(3840, FoveatedGeometry.ComputeSingleStreamWarpedMaxWidth(
            VideoCodecId.H264, PyrolinkVR.Protocol.ControllerFamily.PlayForDreamMR));
        var (pfdmW, pfdmH) = FoveatedGeometry.ComputeSingleStreamWarpedStereoExtent(6528, 5024, 12_000_000, 5632);
        Assert.Equal(5568, pfdmW);
        Assert.Equal(2112, pfdmH);
        Assert.Equal(6_000_000, FoveatedGeometry.ComputeHardwareAutoStereoPixelBudget(
            encoderEngines: 2, supportsAv1: true, isNvEnc: true, isAmf: false,
            VideoCodecId.Hevc, targetFps: 120, PyrolinkVR.Protocol.ControllerFamily.Quest3));

        var (w3080, h3080) = FoveatedGeometry.ComputeSingleStreamWarpedStereoExtent(3560, 3848, 5_200_000);
        Assert.Equal(0, w3080 % 64);
        Assert.Equal(0, h3080 % 64);
        Assert.Equal(3072, w3080);
        Assert.Equal(1664, h3080);

        Assert.Equal(8_000_000, FoveatedGeometry.CalibratePixelBudgetFromWarmupMs(8_000_000, 7_864_320, 3.0, 90));
        var cal = FoveatedGeometry.CalibratePixelBudgetFromWarmupMs(8_000_000, 7_864_320, 7.8, 90);
        Assert.InRange(cal, 6_000_000, 6_300_000);
        Assert.Equal(12_000_000, FoveatedGeometry.CalibratePixelBudgetFromWarmupMs(12_000_000, 11_759_616, 5.8, 90));
    }

    [Fact]
    public void FoveatedGeometry_HardwareWarpModesAndPcCas_BehaveConsistently()
    {
        Assert.Equal((0.42f, 0.20f, 0.20f), FoveatedGeometry.ComputeSingleStreamWarpParams(false, HardwareFoveationWarpMode.Full));
        Assert.Equal((0.50f, 0.50f, 0.50f), FoveatedGeometry.ComputeSingleStreamWarpParams(false, HardwareFoveationWarpMode.Gentle));
        Assert.Equal((0.50f, 1.00f, 1.00f), FoveatedGeometry.ComputeSingleStreamWarpParams(false, HardwareFoveationWarpMode.Unwarped));
        Assert.Equal(HardwareFoveationWarpMode.Gentle, FoveatedGeometry.ParseHardwareWarpMode("gentle"));
        Assert.Equal(HardwareFoveationWarpMode.Unwarped, FoveatedGeometry.ParseHardwareWarpMode("unwarped"));
        Assert.Equal(HardwareFoveationWarpMode.Full, FoveatedGeometry.ParseHardwareWarpMode("unknown"));

        Assert.True(FoveatedGeometry.ComputePcPreEncodeCasStrength(true, 180.0, VideoCodecId.Hevc) > 0.1f);
        Assert.Equal(0f, FoveatedGeometry.ComputePcPreEncodeCasStrength(true, 120.0, VideoCodecId.Hevc));
        Assert.Equal(0f, FoveatedGeometry.ComputePcPreEncodeCasStrength(true, 180.0, VideoCodecId.H264));
        Assert.True(FoveatedGeometry.ComputePcPreEncodeCasStrength(true, 220.0, VideoCodecId.H264) > 0.1f);
        Assert.Equal(0f, FoveatedGeometry.ComputePcPreEncodeCasStrength(false, 250.0, VideoCodecId.Hevc));

        // Unified ViewSplitSettings -> single-stream hardware warp + HardwareEncoderBudget cap
        var rectSplit = ViewSplitSettings.Default with { PeripheralScale = 0.25, FocusMultiplier = 1.0, FocusSectionX = 0.55, FocusSectionY = 0.30 };
        var hwRect = FoveatedGeometry.ResolveSingleStreamWarpFromSplit(3560, 3848, 3200, 1728, rectSplit, foveatedEnabled: true);
        Assert.Equal(0.55f, hwRect.FoveaX, 3);
        Assert.Equal(0.30f, hwRect.FoveaY, 3);
        Assert.Equal(0.25f, hwRect.DensityX, 3);
        Assert.False(hwRect.IsUnwarped);
        Assert.Equal(FocusCapReason.HardwareEncoderBudget, hwRect.FocusStatus.CapReason);
        Assert.True(hwRect.FocusStatus.IsCapped);
        Assert.Contains("HW budget 3200×1728", FocusResolutionStatus.FormatFocusCapBadge(hwRect.FocusStatus));

        var minClampSplit = ViewSplitSettings.Default with { PeripheralScale = 0.10, FocusMultiplier = 1.0, FocusSectionX = 0.10, FocusSectionY = 0.10 };
        var hwMin = FoveatedGeometry.ResolveSingleStreamWarpFromSplit(3560, 3848, 3200, 1728, minClampSplit, foveatedEnabled: true);
        Assert.False(hwMin.PeriphClampedToMin);
        Assert.True(hwMin.FoveaClampedToMin);
        Assert.Equal(0.10f, hwMin.DensityX, 3);
        Assert.Equal(0.15f, hwMin.FoveaX, 3);

        var subMinSplit = ViewSplitSettings.Default with { PeripheralScale = 0.10, FocusMultiplier = 1.5, FocusSectionX = 0.20, FocusSectionY = 0.20 };
        var hwSubMin = FoveatedGeometry.ResolveSingleStreamWarpFromSplit(3560, 3848, 3200, 1728, subMinSplit, foveatedEnabled: true);
        Assert.True(hwSubMin.PeriphClampedToMin);
        Assert.Equal(0.10f, hwSubMin.DensityX, 3);

        var unwarped = FoveatedGeometry.ResolveSingleStreamWarpFromSplit(3560, 3848, 3200, 1728, rectSplit, foveatedEnabled: false);
        Assert.True(unwarped.IsUnwarped);
        Assert.Equal(1.0f, unwarped.DensityX, 3);
    }

    [Fact]
    public void HybridHevcPyroWave_BitrateSplitGeometryAndCatalog_MatchPolicy()
    {
        Assert.Equal(VideoCodecId.HybridHevcPyroWave, VideoCodecCatalog.ParseOrDefault("hybrid"));
        Assert.Equal(VideoCodecId.HybridHevcPyroWave, VideoCodecCatalog.ParseOrDefault("HybridHevcPyroWave"));
        Assert.Equal("hybrid", VideoCodecCatalog.ToConfigString(VideoCodecId.HybridHevcPyroWave));
        Assert.True(VideoCodecCatalog.IsHybrid(VideoCodecId.HybridHevcPyroWave));
        Assert.True(VideoCodecCatalog.IsViewInterFrame(VideoCodecId.HybridHevcPyroWave, 0));
        Assert.False(VideoCodecCatalog.IsViewInterFrame(VideoCodecId.HybridHevcPyroWave, 2));
        Assert.False(VideoCodecCatalog.IsViewInterFrame(VideoCodecId.HybridHevcPyroWave, 3));
        var caps = VideoCodecCatalog.GetCapabilities(VideoCodecId.HybridHevcPyroWave);
        Assert.False(caps.IsInterFrame);
        Assert.True(caps.SupportsChroma444);
        Assert.True(caps.SupportsWaveletProfile);

        // 180 Mbps -> 45 Mbps HEVC periph + 135 Mbps PyroWave focus
        var (p180, f180) = FoveatedGeometry.SplitHybridBitrateBps(180_000_000);
        Assert.Equal(45_000_000, p180);
        Assert.Equal(135_000_000, f180);

        // Low floor: 60 Mbps -> 25 Mbps HEVC periph (clamped floor) + 35 Mbps PyroWave focus
        var (p60, f60) = FoveatedGeometry.SplitHybridBitrateBps(60_000_000);
        Assert.Equal(25_000_000, p60);
        Assert.Equal(35_000_000, f60);

        // High ceiling: 400 Mbps -> 50 Mbps HEVC periph (clamped ceiling) + 350 Mbps PyroWave focus
        var (p400, f400) = FoveatedGeometry.SplitHybridBitrateBps(400_000_000);
        Assert.Equal(50_000_000, p400);
        Assert.Equal(350_000_000, f400);

        // 64-px CTU-aligned stereo periphery within 3200x1280 and 4.2 MP
        var (hwW, hwH) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(6528, 5024);
        Assert.Equal(0, hwW % 64);
        Assert.Equal(0, hwH % 64);
        Assert.True(hwW <= 3200 && hwH <= 1280);
        Assert.True((long)hwW * hwH <= 4_200_000L);

        // Peripheral Scale slider dynamically scales Hybrid stereo HEVC extent (64-px CTU aligned, <= 7.5 MP)
        var (sc15W, sc15H) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(6528, 5024, 0.15);
        var (sc25W, sc25H) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(6528, 5024, 0.25);
        var (sc35W, sc35H) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(6528, 5024, 0.35);
        Assert.Equal(0, sc15W % 64); Assert.Equal(0, sc15H % 64);
        Assert.Equal(0, sc25W % 64); Assert.Equal(0, sc25H % 64);
        Assert.Equal(0, sc35W % 64); Assert.Equal(0, sc35H % 64);
        Assert.True(sc15W < sc25W && sc25W < sc35W);
        Assert.True(sc15H < sc25H && sc25H < sc35H);
        Assert.True((long)sc35W * sc35H <= 7_500_000L);

        // Hybrid HEVC periphery PSNR estimate responds monotonically to bitrate and resolution
        var dbHi = FoveatedGeometry.EstimateHevcPeripheralPsnrDb(78_000, 3200, 1216, tenBit: true);
        var dbLo = FoveatedGeometry.EstimateHevcPeripheralPsnrDb(25_000, 4416, 1664, tenBit: true);
        Assert.InRange(dbHi, 42.0, 48.0);
        Assert.InRange(dbLo, 34.0, 39.5);
        Assert.True(dbHi > dbLo + 4.0);

        // Dynamic headset- & refresh-rate-aware Hybrid periphery ceilings
        var (q3W, q3H) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(3728, 4032, 0.60, PyrolinkVR.Protocol.ControllerFamily.Quest3, 90);
        var (q3HiHzW, q3HiHzH) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(3728, 4032, 0.60, PyrolinkVR.Protocol.ControllerFamily.Quest3, 120);
        var (q2W, q2H) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(2748, 2880, 0.55, PyrolinkVR.Protocol.ControllerFamily.Quest2, 90);
        var (pfdm30W, pfdm30H) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(6528, 5024, 0.30, PyrolinkVR.Protocol.ControllerFamily.PlayForDreamMR, 80);
        var (pfdm40W, pfdm40H) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(6528, 5024, 0.40, PyrolinkVR.Protocol.ControllerFamily.PlayForDreamMR, 80);
        Assert.True(q3H > 1792 && q3H <= 2176);
        Assert.True((long)q3HiHzW * q3HiHzH < (long)q3W * q3H);
        Assert.True((long)q2W * q2H <= 4_800_000L && q2H <= 1600);
        Assert.Equal((3904, 1536), (pfdm30W, pfdm30H));
        Assert.True(pfdm40W > 4288 && pfdm40H > 1728);

        // Dynamic pixel-rate HEVC bitrate split: avoids waste at tiny scale, scales up for high-res periph, protects huge focus
        var (pTiny, fTiny) = FoveatedGeometry.SplitHybridBitrateBps(350_000_000, 1280, 512, 80, 1306, 1004);
        var (pQ3Def, fQ3Def) = FoveatedGeometry.SplitHybridBitrateBps(300_000_000, q3W, q3H, 90, 746, 806);
        var (pQ3HugeFoc, fQ3HugeFoc) = FoveatedGeometry.SplitHybridBitrateBps(500_000_000, q3W, q3H, 90, 2236, 2418);
        var (pPfdmHi, fPfdmHi) = FoveatedGeometry.SplitHybridBitrateBps(450_000_000, pfdm40W, pfdm40H, 80, 1306, 1004);
        Assert.Equal(12_000_000, pTiny);
        Assert.Equal(338_000_000, fTiny);
        Assert.InRange(pQ3Def, 70_000_000, 84_000_000);
        Assert.True(fQ3Def >= 216_000_000);
        Assert.True(pQ3HugeFoc < pQ3Def && fQ3HugeFoc > 420_000_000);
        Assert.InRange(pPfdmHi, 75_000_000, 90_000_000);
        Assert.Equal(450_000_000 - pPfdmHi, fPfdmHi);
    }

    [Fact]
    public void ScaleBitrateForHardwareEncoderFps_CompensatesLiveRefreshChanges()
    {
        // Within 1 Hz delta: unchanged.
        Assert.Equal(80_000_000, BringUpStreamer.ScaleBitrateForHardwareEncoderFps(80_000_000, liveFps: 90, encoderConfiguredFps: 90));
        Assert.Equal(80_000_000, BringUpStreamer.ScaleBitrateForHardwareEncoderFps(80_000_000, liveFps: 91, encoderConfiguredFps: 90));
        // Steam Frame jumps 72 -> 144 Hz while encoder was created at 72 Hz: halve nominal bps so per-frame bytes match 144 Hz.
        Assert.Equal(40_000_000, BringUpStreamer.ScaleBitrateForHardwareEncoderFps(80_000_000, liveFps: 144, encoderConfiguredFps: 72));
        // Drops 144 -> 72 Hz while encoder was created at 144 Hz: double nominal bps so per-frame bytes match 72 Hz.
        Assert.Equal(160_000_000, BringUpStreamer.ScaleBitrateForHardwareEncoderFps(80_000_000, liveFps: 72, encoderConfiguredFps: 144));
    }

    [Fact]
    public void HybridPeriphPicSeq_RoundTripsAndSkipsZeroOnWrap()
    {
        uint seq = 0;
        Assert.Equal(1u, FoveatedGeometry.NextHybridPeriphPicSeq(ref seq));
        Assert.Equal(2u, FoveatedGeometry.NextHybridPeriphPicSeq(ref seq));
        seq = uint.MaxValue;
        Assert.Equal(1u, FoveatedGeometry.NextHybridPeriphPicSeq(ref seq));

        byte[]? buf = null;
        FoveatedGeometry.EnsureFoveatedPayloadCapacity(ref buf, 64, 0, 0, 3904, 1536, 3904, 1536);
        Assert.Equal(0u, FoveatedGeometry.ReadHybridPeriphPicSeq(buf));
        FoveatedGeometry.WriteHybridPeriphPicSeq(buf, 0x01020304u);
        Assert.Equal(0x01020304u, FoveatedGeometry.ReadHybridPeriphPicSeq(buf));
        // Bytes 4..11 (width, height, codedWidth, codedHeight) remain untouched.
        Assert.Equal(3904, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(4, 2)));
        Assert.Equal(1536, System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(6, 2)));
    }
}
