using Xunit;

namespace PyrolinkVR.Protocol.Tests;

/// <summary>
/// The bandwidth and latency model as executable arithmetic. Every constant and
/// derived figure quoted in the transport/video design is asserted here so a
/// documentation edit cannot drift silently from the code.
///
/// If a real measurement invalidates an assertion, change the assertion and the
/// documents together -- that is the point of having it here.
/// </summary>
public class BandwidthModelTests
{
    // ---- Canvas geometry -------------------------------------------------

        /// <summary>The confirmed PFD MR target canvas, supersampled beyond the panel.</summary>
        private const int PfdTargetW = 5530;
        private const int PfdTargetH = 5120;
        private const int PfdTargetPxPerFrameStereo = PfdTargetW * PfdTargetH * 2;

        /// <summary>Native panel; kept for the panel-level reference comparisons.</summary>
        private const int PfdPanelPxPerFrameStereo = 3840 * 3552 * 2;

        /// <summary>Native Quest 3 panel: the canvas the decode figures were measured at.</summary>
        private const int QuestNativePxPerFrameStereo = 2064 * 2208 * 2;

        /// <summary>Quest 3 recommended render profile.</summary>
        private const int QuestRenderPxPerFrameStereo = 2272 * 2432 * 2;

        private const int RefreshHz = 90;

        private static readonly double PfdTargetPixelRate = (double)PfdTargetPxPerFrameStereo * RefreshHz;
        private static readonly double MsPerFrame = 1000.0 / RefreshHz;

    private static readonly double ScaleNative = (double)PfdPanelPxPerFrameStereo / QuestNativePxPerFrameStereo;
    private static readonly double ScaleRender = (double)PfdPanelPxPerFrameStereo / QuestRenderPxPerFrameStereo;

    // ---- Transport overhead ----------------------------------------------

    private const double FecRatio = 0.25;          // 4 data : 1 parity
    private const double HeaderBytes = 48;         // 28 UDP/IPv4 + 20 protocol
    private const double PayloadBytesPerFragment = 1400;
    private const double SideChannelMbps = 2.5;

    private static readonly double OverheadFactor =
        (1 + FecRatio) * (1 + HeaderBytes / PayloadBytesPerFragment);
    
    // ---- View-split parameters -------------------------------------------
    
    /// <summary>Focus section as a fraction of each tangent axis; 0.35x0.35 of the canvas.</summary>
    private const double FocusSection = 0.35;
    
    /// <summary>Peripheral view linear scale.</summary>
    private const double PeripheralScale = 0.30;
    
    /// <summary>Focus view is coded at the codec's reference operating point.</summary>
    private const double FocusBpp = 0.45;
    
    /// <summary>Peripheral view is coded at the codec's measured quality floor.</summary>
    private const double PeripheralBpp = 0.25;
    
    /// <summary>Measured rANS gain: -20.5% bytes at equal quality.</summary>
    private const double EntropyFactor = 1 - 0.205;

        // ---- The superseded single-canvas foveation constants ----------------
        // Kept only so the "why we changed" tests in section 5 can assert against
        // them. The production design no longer uses these.

        private const double FoveaFraction = 0.35;
        private const double FoveaBpp = 0.45;
        private const double PeripheralFloorBpp = 0.05;
        private const double FullCanvasBpp = 0.45;
    
    // ---- helpers ----------------------------------------------------------
    
    private static void AssertClose(double expected, double actual, double tolerance, string? because = null)
    {
        Assert.True(
            Math.Abs(expected - actual) <= tolerance + 1e-9,
            $"{because ?? "value"}: expected {expected} +/-{tolerance} but was {actual}");
    }

    private static double FoveatedBpp(double fraction, double centreBpp, double floorBpp)
        => fraction * centreBpp + (1 - fraction) * floorBpp;

        private static double PayloadMbps(double bpp) => bpp * PfdTargetPixelRate / 1e6;

    /// <summary>Payload at the native-panel pixel rate; used only by the historical (superseded) tests.</summary>
        private static double PayloadMbpsAtPanel(double bpp) => bpp * ((double)PfdPanelPxPerFrameStereo * RefreshHz) / 1e6;

        private static double WireMbps(double payloadMbps)
            => payloadMbps * OverheadFactor + SideChannelMbps;

    /// <summary>Fovea fraction needed to hit a target bpp at unchanged centre sharpness.</summary>
    private static double RequiredFoveaFraction(double targetBpp)
        => (targetBpp - PeripheralFloorBpp) / (FoveaBpp - PeripheralFloorBpp);

        /// <summary>Wire rate for a two-view split at the target canvas.</summary>
        private static double ViewSplitWireMbps(double focusSection, double peripheralScale)
        {
            var canvasPx = (double)PfdTargetPxPerFrameStereo / 2;
            var focusPx = canvasPx * focusSection * focusSection;
            var peripheralPx = canvasPx * peripheralScale * peripheralScale;
            var payload = (focusPx * FocusBpp + peripheralPx * PeripheralBpp) * EntropyFactor * 2 * RefreshHz / 1e6;
            return WireMbps(payload);
    }

        // ---- 1. Geometry ------------------------------------------------------

        [Fact]
        public void PfdTargetCanvas_Is5530x5120PerEye()
        {
            Assert.Equal(28_313_600, PfdTargetPxPerFrameStereo / 2);
            Assert.Equal(56_627_200, PfdTargetPxPerFrameStereo);
            Assert.Equal(5_096_448_000.0, PfdTargetPixelRate);
        }

        [Fact]
        public void PfdTarget_SupersamplesThePanelBy1_44xLinearly()
        {
            AssertClose(1.440, 5530.0 / 3840, 0.001);
            AssertClose(1.441, 5120.0 / 3552, 0.001);
            AssertClose(2.076, (double)PfdTargetPxPerFrameStereo / PfdPanelPxPerFrameStereo, 0.002);
        }

        [Fact]
        public void PfdTargetCanvas_Is27_28MpxPerEye_PanelIs13_64MpxPerEye()
        {
            Assert.Equal(13_639_680, PfdPanelPxPerFrameStereo / 2);
            Assert.Equal(27_279_360, PfdPanelPxPerFrameStereo);
        }

        [Fact]
        public void FrameBudget_At90Hz_Is11_11ms()
    {
        AssertClose(11.111, MsPerFrame, 0.001);
    }

    // ---- 2. The two readings of "panel resolution" ------------------------

    [Fact]
    public void FullPanel_Is2_99xTheQuestNativePanel()
    {
        AssertClose(2.993, ScaleNative, 0.001);
    }

    [Fact]
    public void FullPanel_Is2_47xTheQuestRenderProfile()
    {
        AssertClose(2.468, ScaleRender, 0.001);
    }

    [Fact]
    public void TheTwoReadings_DifferBy21Percent()
    {
        // The 2.99x reading is 21% higher than the 2.47x reading. This spread is
        // why the reference canvas must be pinned before trusting any scaling.
        AssertClose(0.212, (ScaleNative - ScaleRender) / ScaleRender, 0.001);
    }

    // ---- 3. Decode budget under each reading ------------------------------

    private const double HaarPanelMs = 2.7;
    private const double CdfPanelHiMs = 4.0;

    [Fact]
    public void HaarAtFullPanel_LeavesOnly3msAtThe299xReading()
    {
        var haar = HaarPanelMs * ScaleNative;
        AssertClose(8.08, haar, 0.01);
        Assert.True(haar < MsPerFrame);
        AssertClose(3.03, MsPerFrame - haar, 0.01);
    }

    [Fact]
    public void HaarAtFullPanel_LeavesMoreRoomAtThe247xReading()
    {
        AssertClose(6.66, HaarPanelMs * ScaleRender, 0.01);
    }

    [Fact]
    public void Cdf5_3WorstCase_BreachesTheBudgetAtThe299xReading()
    {
        var worst = CdfPanelHiMs * ScaleNative;
        AssertClose(11.97, worst, 0.01);
        Assert.True(worst > MsPerFrame, "CDF 5/3 worst case must exceed 11.11 ms at 2.99x");
    }

    [Fact]
    public void Cdf5_3WorstCase_FitsButConsumes89PercentAtThe247xReading()
    {
        var worst = CdfPanelHiMs * ScaleRender;
        AssertClose(9.87, worst, 0.01);
        Assert.True(worst < MsPerFrame);
        AssertClose(0.89, worst / MsPerFrame, 0.005);
    }

    [Fact]
    public void Foveation_CutsFullPanelHaarDecodeToAbout3_4ms()
    {
        // 35% fovea plus a 0.05 bpp floor => ~42% of full-panel coefficients.
        var fraction = FoveatedBpp(FoveaFraction, FoveaBpp, PeripheralFloorBpp) / FoveaBpp;
        AssertClose(0.422, fraction, 0.002);
        AssertClose(3.41, HaarPanelMs * ScaleNative * fraction, 0.02);
    }

    // ---- 4. View split: the adopted bandwidth architecture ----------------

    [Fact]
    public void FocusView_IsSectionSquaredOfTheCanvas()
    {
        // The focus view is a tangent-space rectangle at full canvas density, so
        // it costs section^2 of the canvas pixels.
        AssertClose(0.1225, FocusSection * FocusSection, 0.0001);
    }

    [Fact]
    public void PeripheralView_IsScaleSquaredOfTheCanvas_RegardlessOfFocusSection()
    {
        // The peripheral view spans the whole FOV, so its cost depends only on
        // its own scale -- not on the focus section at all.
        AssertClose(0.0900, PeripheralScale * PeripheralScale, 0.0001);
    }

    [Fact]
    public void DefaultViewSplit_FitsA2bWithRealHeadroom()
    {
        var wire = ViewSplitWireMbps(FocusSection, PeripheralScale);
        AssertClose(409, wire, 1);
        Assert.True(wire < 500, "the default split must fit the wire budget");
        AssertClose(0.19, (500 - wire) / 500, 0.02);
    }

    [Fact]
    public void BothViewsSitInProvenBppRegimes()
    {
        // This is the point of the design. The single-canvas approach needed
        // 0.05 bpp, five times below the measured 0.25 bpp floor. Here every
        // pixel sits between the floor and the reference operating point.
        Assert.True(PeripheralBpp >= 0.25);
        Assert.True(FocusBpp <= 0.45);
        Assert.True(PeripheralBpp < FocusBpp);
    }

    [Fact]
    public void EntropyCoding_IsAPrecondition_NotAnOptimisation()
    {
        // Without entropy coding the same split is over the wire budget.
        var canvasPx = (double)PfdTargetPxPerFrameStereo / 2;
        var focusPx = canvasPx * FocusSection * FocusSection;
        var peripheralPx = canvasPx * PeripheralScale * PeripheralScale;
        var noEntropyPayload = (focusPx * FocusBpp + peripheralPx * PeripheralBpp) * 2 * RefreshHz / 1e6;
        var noEntropyWire = WireMbps(noEntropyPayload);

        AssertClose(514, noEntropyWire, 1);
        Assert.True(noEntropyWire > 500, "without entropy coding the default split exceeds the 500 Mbps wire cap");
        Assert.True(ViewSplitWireMbps(FocusSection, PeripheralScale) < 500);
    }

    [Fact]
    public void ViewSplit_CutsDecodeWellBelowTheFrameBudget()
    {
        // Decode tracks coded pixels. Full-canvas Haar at this canvas is 16.8 ms;
        // the split codes about 21% of that.
        var codedFraction = FocusSection * FocusSection + PeripheralScale * PeripheralScale;
        AssertClose(0.213, codedFraction, 0.002);

        var fullCanvasHaarMs = HaarPanelMs * ((double)PfdTargetPxPerFrameStereo / QuestNativePxPerFrameStereo);
        AssertClose(16.8, fullCanvasHaarMs, 0.1);
        Assert.True(fullCanvasHaarMs > MsPerFrame, "full-resolution decode does not fit the frame budget");

        AssertClose(3.6, fullCanvasHaarMs * codedFraction, 0.1);
    }

    [Fact]
    public void ViewSplit_ExceedsA4sSixtyPercent()
    {
        var canvasPx = (double)PfdTargetPxPerFrameStereo / 2;
        var focusPx = canvasPx * FocusSection * FocusSection;
        var peripheralPx = canvasPx * PeripheralScale * PeripheralScale;
        var splitPayload = (focusPx * FocusBpp + peripheralPx * PeripheralBpp) * EntropyFactor * 2 * RefreshHz;
        var fullCanvasPayload = (double)PfdTargetPxPerFrameStereo * RefreshHz * FocusBpp * EntropyFactor;

        AssertClose(0.828, 1 - splitPayload / fullCanvasPayload, 0.002);
        Assert.True(1 - splitPayload / fullCanvasPayload >= 0.60);
    }

    [Fact]
    public void SmallerFocusSection_LeavesMoreHeadroom_TheFallback()
    {
        // The fallback if the peripheral view needs more than 0.25 bpp to look
        // acceptable.
        var fallback = ViewSplitWireMbps(0.25, 0.40);
        AssertClose(359, fallback, 1);
        Assert.True(fallback < ViewSplitWireMbps(FocusSection, PeripheralScale),
            "a smaller focus section must cost less");
    }

    [Fact]
    public void LargerCanvas_CostsMore_EvenAtTheSameSectionSizes()
    {
        // Canvas size is not free: everything scales with area because the focus
        // section is a constant fraction of it. 6000x6000 would break the budget.
        static double WireAt(int w, int h)
        {
            var canvasPx = (double)w * h;
            var focusPx = canvasPx * FocusSection * FocusSection;
            var peripheralPx = canvasPx * PeripheralScale * PeripheralScale;
            var payload = (focusPx * FocusBpp + peripheralPx * PeripheralBpp) * EntropyFactor * 2 * RefreshHz / 1e6;
            return payload * OverheadFactor + SideChannelMbps;
        }

        AssertClose(519, WireAt(6000, 6000), 1);
        Assert.True(WireAt(6000, 6000) > 500, "6000x6000 exceeds the 500 Mbps wire cap at the default section sizes");
        Assert.True(WireAt(5530, 5120) < 500);
    }

    // ---- 5. The single-canvas arithmetic that drove the change -------------

    [Fact]
    public void SingleCanvasFoveation_IsAboutTwiceThePayloadBudget()
    {
        // Kept as the record of why the view split replaced single-canvas foveation.
        var fi = 0.331;                       // 30-40% of area
        var avg = FoveatedBpp(fi, FoveaBpp, PeripheralFloorBpp);
        var payload = avg * PfdTargetPixelRate * EntropyFactor / 1e6;
        var budgetPayload = (500 - SideChannelMbps) / OverheadFactor;

        AssertClose(739, payload, 2);
        Assert.True(payload > budgetPayload * 1.9, "single-canvas foveation must be far over budget");
    }

    [Fact]
    public void SingleCanvasPeriphery_WouldNeedAnUnprovenBpp()
    {
        AssertClose(5.0, 0.25 / PeripheralFloorBpp, 0.1);
        Assert.True(PeripheralFloorBpp < 0.25, "0.05 bpp is below the measured codec floor");
    }

    [Fact]
    public void SingleCanvasHaarDecode_ExceedsTheFrameBudget()
    {
        var fullCanvasHaarMs = HaarPanelMs * ((double)PfdTargetPxPerFrameStereo / QuestNativePxPerFrameStereo);
        AssertClose(16.8, fullCanvasHaarMs, 0.1);
        Assert.True(fullCanvasHaarMs > MsPerFrame * 1.5);
    }
    // ---- 6. Wire overhead and bitrate ceiling ----------------------------

    [Fact]
    public void WireOverhead_IsAbout29Percent()
    {
        AssertClose(0.293, OverheadFactor - 1, 0.001);
    }

    [Fact]
    public void FoveationWithoutEntropyCoding_CannotMeetA2bOnTheWire()
    {
        var wire = WireMbps(PayloadMbpsAtPanel(FoveatedBpp(FoveaFraction, FoveaBpp, PeripheralFloorBpp)));
        AssertClose(606, wire, 1);
        Assert.True(wire > 500, "without entropy coding the wire rate must exceed the 500 Mbps wire cap");
    }

    [Fact]
    public void FoveationWithEntropyCoding_MeetsA2bWithAbout4PercentHeadroom()
    {
        var wire = WireMbps(PayloadMbpsAtPanel(FoveatedBpp(FoveaFraction, FoveaBpp, PeripheralFloorBpp) * EntropyFactor));
        AssertClose(482, wire, 1);
        Assert.True(wire < 500);
        AssertClose(0.036, (500 - wire) / 500, 0.005);
    }

    [Fact]
    public void RelaxedFoveaWithEntropy_IsOutsideA2bOnTheWire_ButInsideAsPayload()
    {
        // Why the relaxed profile still exceeded the 500 Mbps wire cap:
        // at the panel canvas it was 461 Mbps payload but ~598 Mbps wire.
        var payload = PayloadMbpsAtPanel(FoveatedBpp(0.40, 0.50, 0.06) * EntropyFactor);
        var wire = WireMbps(payload);
        AssertClose(461, payload, 1);
        Assert.True(payload < 500);
        AssertClose(598, wire, 1);
        Assert.True(wire > 500);
    }

    [Fact]
    public void PayloadAndWireRate_DifferByTheOverheadTax()
    {
        // The 500 Mbps budget applies to wire rate, so wire rate vs payload corresponds
        // to two different bpp limits and the wire rate is the binding one.
        AssertClose(0.204, 500e6 / ((double)PfdPanelPxPerFrameStereo * RefreshHz), 0.001);
        AssertClose(0.158, 500e6 / OverheadFactor / ((double)PfdPanelPxPerFrameStereo * RefreshHz), 0.001);
    }

    // ---- 7. High-density 6000x6000 canvas budget -------------------------

    private const int SuperPxPerFrameStereo = 6000 * 6000 * 2;

    [Fact]
    public void Super6000PerEye_Is2_64xTheFullPanel()
    {
        AssertClose(2.639, (double)SuperPxPerFrameStereo / PfdPanelPxPerFrameStereo, 0.001);
    }

    [Fact]
    public void At6000PerEye_TheA2bBudgetIsOnly0_06To0_08Bpp()
    {
        var rate = (double)SuperPxPerFrameStereo * RefreshHz;
        AssertClose(0.060, 500e6 / OverheadFactor / rate, 0.001);
        AssertClose(0.077, 500e6 / rate, 0.001);
    }

    [Fact]
    public void At6000PerEye_TheFoveaWouldHaveToCover2To7Percent_OutsideF2_2sRange()
    {
        var rate = (double)SuperPxPerFrameStereo * RefreshHz;
        AssertClose(0.0244, RequiredFoveaFraction(500e6 / OverheadFactor / rate), 0.001);
        AssertClose(0.0680, RequiredFoveaFraction(500e6 / rate), 0.001);
        // The foveated focus region needs 30-40% coverage, so neither figure is reachable by shrinking it.
        Assert.True(RequiredFoveaFraction(500e6 / rate) < 0.30);
    }

    [Fact]
    public void At6000PerEye_HaarDecodeAloneIsNearlyDoubleTheFrameBudget()
    {
        var haar = HaarPanelMs * ScaleNative * ((double)SuperPxPerFrameStereo / PfdPanelPxPerFrameStereo);
        AssertClose(21.3, haar, 0.1);
        Assert.True(haar > MsPerFrame * 1.9);
    }

    // ---- 8. Datagram sizing ----------------------------------------------

    [Fact]
    public void DatagramRate_AtTheStretchProfile_IsAbout268kPerSecond()
    {
        const double stretchMbps = 3000;
        var fragmentsPerFrame = stretchMbps * 1e6 / 8 / RefreshHz / PayloadBytesPerFragment;
        AssertClose(2976, fragmentsPerFrame, 1);
        AssertClose(267_857, fragmentsPerFrame * RefreshHz, 100);
    }

    [Fact]
    public void FragmentIndex_NeedsMoreThan8Bits()
    {
        var fragments = 1500.0 * 1e6 / 8 / RefreshHz / PayloadBytesPerFragment;
        Assert.True(fragments > 255, "8-bit fragment_index cannot cover the profile table");
        Assert.True(fragments < 65536, "16-bit fragment_index is sufficient");
    }

    [Fact]
    public void FrameIndex_At24Bits_WrapsInAbout52Hours()
    {
        AssertClose(51.8, Math.Pow(2, 24) / RefreshHz / 3600, 0.1);
        Assert.True(Math.Pow(2, 24) / RefreshHz / 3600 < 100, "24-bit frame_index is too short");
    }

    [Fact]
    public void HeaderOverhead_Is1_4PercentOfAnMTUDatagram()
    {
        // 20 B protocol header on a 1460 B datagram (1400 payload + 20 + 40 IP/UDP).
        AssertClose(0.014, 20.0 / 1460, 0.001);
    }

    // ---- 9. Presentation latency chain (<= 45 ms p50 target) -------------

    [Fact]
    public void LatencyChain_BestCase_MeetsA3WithMargin()
    {
        // render, encode, packetise, transit, reassembly, decode, present
        var beforeScanOut = 8 + 5 + 0.5 + 2 + 0.5 + 3 + 1;
        AssertClose(31.1, beforeScanOut + MsPerFrame, 0.05);
        AssertClose(13.9, 45 - (beforeScanOut + MsPerFrame), 0.05);
    }

    [Fact]
    public void LatencyChain_WorstCase_BreachesA3()
    {
        var beforeScanOut = 11 + 10 + 1 + 5 + 1 + 8 + 3;
        AssertClose(50.1, beforeScanOut + MsPerFrame, 0.05);
        AssertClose(5.1, beforeScanOut + MsPerFrame - 45, 0.05);
    }

    // ---- 10. Encode budget (Q3) ------------------------------------------

    [Fact]
    public void EncodeAt8To10ms_Consumes72To90PercentOfTheFrame()
    {
        AssertClose(0.72, 8 / MsPerFrame, 0.005);
        AssertClose(0.90, 10 / MsPerFrame, 0.005);
        Assert.True(10 / MsPerFrame > 0.85, "an 8-10 ms encode cannot be additive to render inside an 11.11 ms frame");
    }
}
