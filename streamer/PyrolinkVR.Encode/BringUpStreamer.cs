using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using PyrolinkVR.Codec;
using PyrolinkVR.Encode.Codecs;
using PyrolinkVR.Platform;
using PyrolinkVR.Protocol;
using PyrolinkVR.Transport;
using PyrolinkVR.Video;

namespace PyrolinkVR.Encode;

/// <summary>
/// Where the streamer's frames come from.
/// </summary>
public enum FrameSource
{
    /// <summary>Mirror the desktop (DXGI duplication, GDI fallback). A wireless monitor.</summary>
    Desktop,

    /// <summary>
    /// Stereo frames from the PyrolinkVR SteamVR driver: the game renders two eyes and the
    /// driver composites them side-by-side. This is the VR path.
    /// </summary>
    Vr,
}

/// <summary>
/// Configuration for the bring-up streamer.
/// </summary>
/// <param name="CanvasWidth">
/// Per-eye canvas width to encode. Zero means "match the captured desktop".
/// </param>
/// <param name="CanvasHeight">Per-eye canvas height to encode. Zero means "match the desktop".</param>
/// <param name="ClientPort">UDP port the client listens on.</param>
/// <param name="BitrateMbps">Target wire rate.</param>
/// <param name="FramesPerSecond">Frame rate to aim for.</param>
/// <param name="Source">
/// Where frames come from. <see cref="FrameSource.Desktop"/> mirrors the screen;
/// <see cref="FrameSource.Vr"/> takes stereo frames from the SteamVR driver, which is what
/// makes games render in VR rather than showing a flat desktop.
/// </param>
/// <param name="EncodeScale">
/// Coded size as a fraction of the captured canvas, applied on the GPU by the codec's
/// scaled encode. 0 means "choose from the measured encode cost" (see
/// <see cref="BringUpStreamer.ChooseEncodeScale"/>); 1 codes every captured pixel.
/// </param>
public readonly record struct StreamerOptions(
    int CanvasWidth,
    int CanvasHeight,
    int ClientPort,
    int BitrateMbps,
    int FramesPerSecond,
    FrameSource Source = FrameSource.Desktop,
    double EncodeScale = 0.0,
    bool FoveatedStreaming = false,
    ViewSplitSettings? ViewSplit = null,
    bool Chroma444 = false,
    bool FocusCdf97 = false,
    double FocusQualityCeilingDb = FoveatedGeometry.DefaultFocusQualityCeilingDb,
    bool EnableAudio = false,
    string? AudioOutputDeviceId = null,
    AudioOutputMode AudioOutputMode = AudioOutputMode.HeadsetAndPc,
    string? MicTargetDeviceId = null,
    int MicGainDb = 0,
    bool ShowHudOverlay = false,
    StreamerLogLevel LogLevel = StreamerLogLevel.Info,
    bool CompositorFilter = true,
    bool ClientLumaSharpen = true,
    bool MotionBitrateScaling = true,
    bool DynamicPeripheralScale = true,
    bool SmoothJitterBuffer = true,
    MotionReprojectionMode MotionReprojectionMode = MotionReprojectionMode.Auto,
    ReprojectionBackend ReprojectionBackend = ReprojectionBackend.Auto,
    int HapticsStrengthPercent = 100,
    HandTrackingMode HandTrackingMode = HandTrackingMode.Off,
    VoidHandColor VoidHandColor = VoidHandColor.StealthCarbon,
    bool AdaptiveBitrate = true,
    bool HeadsetGpuGovernor = true,
    bool ConditionalReplenishment = true,
    VideoCodecId VideoCodec = VideoCodecId.PyroWave,
    HardwareFoveationWarpMode HardwareWarpMode = HardwareFoveationWarpMode.Full)
{
    public ViewSplitSettings EffectiveViewSplit => (ViewSplit ?? ViewSplitSettings.Default).Clamped();
    /// <summary>
    /// Capture at the desktop's own resolution.
    /// </summary>
    /// <remarks>
    /// Measured on this machine: a 2292×960 canvas captured at native size costs 27 ms of
    /// blit, while a 1280×720 canvas made by scaling that same desktop down costs 44 ms.
    /// Asking GDI to downscale is therefore <em>more</em> expensive than capturing every
    /// pixel, which makes "capture native, scale later" both faster and higher quality.
    /// The canvas is left at native size; resolution adaptation belongs to the codec, which
    /// does it on the GPU and already supports arbitrary output extents.
    /// </remarks>
    public static StreamerOptions Default => new(
        CanvasWidth: 0,
        CanvasHeight: 0,
        ClientPort: 40220,
            // 100 Mbps is a desktop-mirror rate. At the VR canvas it is 0.047 bits per pixel,
            // which is 5x BELOW the 0.25 bpp floor the codec documents as unsupported, so every
            // frame is starved and comes out visibly soft. Over Wi-Fi 7 the Play For Dream MR
            // recommended profile uses ~1500 Mbps; the VR path uses that unless --mbps overrides
            // it. This default only affects non-VR streaming.
        BitrateMbps: 100,
        FramesPerSecond: 60);
}

/// <summary>
/// The smallest end-to-end streamer: capture → convert → encode → UDP.
/// </summary>
/// <remarks>
/// <para>
/// This exists to make the project <em>runnable</em> before the production pieces land.
/// It is deliberately not the final streamer: it captures with GDI rather than DXGI,
/// converts on the CPU rather than on the GPU, sends one view per frame rather than four,
/// and does not do congestion control. Every one of those is a deliberate, recorded
/// substitution so that a real frame can be seen today.
/// </para>
/// <para>
/// What it does not compromise on is the wire format and the codec. Datagrams are the
/// real AEAD-protected format with real packet boundaries, and the bytes are real Pyrowave
/// output from the real GPU path. So a client built against this will still work when the
/// capture and view-split work lands.
/// </para>
/// <para>
/// Threading: one loop on the caller's thread. Capture blocks for at most the frame
/// interval, encode is synchronous and sub-millisecond once warm, and the socket send is
/// non-blocking. A single loop keeps the timing honest, which is what makes the reported
/// statistics meaningful.
/// </para>
/// </remarks>
public sealed class BringUpStreamer : IDisposable
{
    private readonly StreamerOptions _options;
    private readonly IScreenCapture _capture;
    private IVideoEncoderBackend _backend;
    private CodecDevice? _device;
    private IVideoViewEncoder _encoder;
    private IVideoViewEncoder[]? _foveatedEncoders;
    private readonly byte[] _codecControlPayload = new byte[8];
    private readonly HardwareBatchViewPrep[] _hwBatchPrep = new HardwareBatchViewPrep[4];
    private readonly byte[] _codecControlDatagram = new byte[DatagramHeader.Size + 8 + SessionCrypto.TagSize];
    private ushort _codecCommandSeq;
    private volatile int _pendingCodecSwitchId = -1;
    private bool _sentInitialCodecControl;
    private PyrowaveChromaSubsampling _focusChroma;
    private PyrowaveChromaSubsampling _activeFocusEncoderChroma;
    private PyrowaveWavelet _focusWavelet;
    private PyrowaveWavelet _activeFocusEncoderWavelet;
    private readonly FocusStabilizer _focusStabilizer = new();
    // Not readonly: the GPU path builds it on the first frame and rebuilds it if the
    // desktop changes size, because the encoder's view must stay inside the surface.
    private const int MaxConsecutiveEncodeFaults = 5;
    public const int HwSharedCacheResetThreshold = 15;
    public const int MaxConsecutiveHwEncodeFaults = 30;
    public const int MaxZeroCopyFenceAttempts = 5;
    public const int ZeroCopyFenceRetryIntervalMs = 500;
    private GpuCanvas? _canvas;
    private GpuCanvas? _externalFdCanvas;
    private GpuCanvas?[]? _zeroCopyCanvases;
    private string?[]? _zeroCopyHandleNames;
    private GpuExternalFence? _zeroCopyFence;
    private int _zeroCopyFenceAttempts;
    private long _lastZeroCopyFenceAttemptTick;
    private bool _linuxDmaBufDisabled;
    private int _consecutiveEncodeFaults;
    private int _consecutiveHwFinishFaults;
    private int _zeroCopyImportFailures;
    private SecureSession _session;
    private DatagramCodec _wire;
    private readonly UdpClient _socket;
    private IPEndPoint? _activeClient;
    private IDisposable? _socketQos;
    // CPU-fallback planes, allocated only if that path is actually taken. At a 3440x1440
    // canvas they are 7.4 MB, and the GPU path never touches them.
    private byte[][]? _planes;
    private readonly int _canvasWidth;
    private readonly int _canvasHeight;
    private byte[] _bgraBuffer;
    // Double-buffered 4-view payload slots so frame N+1 can configure ROI, prepare buffers,
    // and submit GPU encode in parallel with frame N's peripheral FEC/crypto/UDP send.
    private readonly byte[]?[][] _foveatedPayloadBuffers = [new byte[4][], new byte[4][]];
    private int _activePayloadSlot;
    private int[] _periphScratchLensL = Array.Empty<int>();
    private int[] _periphScratchLensR = Array.Empty<int>();
    private int[] _scatterOffsetsL = Array.Empty<int>();
    private int[] _scatterOffsetsR = Array.Empty<int>();
    private uint[] _scatterSeqsL = Array.Empty<uint>();
    private uint[] _scatterSeqsR = Array.Empty<uint>();
    private readonly (byte ViewIndex, byte[] Payload, int Length)[] _foveatedPayloadsScratch = new (byte, byte[], int)[4];
    private volatile FramedTcpDatagramChannel? _tcpChannel;
    private volatile FramedTcpDatagramChannel? _tcpControlChannel;
    private volatile bool _isWiredEthernet;
    private readonly PacedUdpSender _pacedSender;
    public bool IsTcpTransport => _tcpChannel is not null;
    public bool IsUsbTcp => _tcpChannel is { IsLoopbackPeer: true };
    public bool IsEthernetTransport => (_tcpChannel is { IsLoopbackPeer: false }) || (_tcpChannel is null && _isWiredEthernet);
    public bool IsWiredTransport => _tcpChannel is not null || _isWiredEthernet;

    public void AttachControlTcpChannel(FramedTcpDatagramChannel? controlChannel)
    {
        var prev = Interlocked.Exchange(ref _tcpControlChannel, controlChannel);
        if (prev is not null && !ReferenceEquals(prev, controlChannel))
        {
            try { prev.Dispose(); } catch { }
        }
    }

    private void SendControlDatagram(ReadOnlySpan<byte> data)
    {
        var ctrl = _tcpControlChannel;
        if (ctrl is not null && !ctrl.IsClosed)
        {
            ctrl.EnqueueSend(data, isVideo: false);
            return;
        }
        if (_tcpChannel is { IsClosed: false } tcp)
            tcp.EnqueueSend(data, isVideo: false);
        else
            _socket.Send(data);
    }
    private readonly byte[] _datagram = new byte[DatagramHeader.MaxPayloadSize + DatagramHeader.Size + SessionCrypto.TagSize];
    private readonly TrackingReceiver _tracking;
    private readonly byte[] _trackingBuffer = new byte[DatagramHeader.MaxPayloadSize + DatagramHeader.Size + SessionCrypto.TagSize];
    private readonly byte[] _trackingLoopBuffer = new byte[DatagramHeader.MaxPayloadSize + DatagramHeader.Size + SessionCrypto.TagSize];
    // Only in VR mode: hands the headset's pose to the SteamVR driver.
    private readonly IVrPosePublisher? _posePublisher;
    private ulong _lastPublishedPoseId;
    private ulong _lastPublishedBatterySeq;
    private bool _loggedBatteryArrival;
    private bool _disposed;
    private uint _frameIndex;
    // The pose the frame being sent was rendered for. SteamVR samples a pose when it STARTS a
    // frame, so the frame that arrives here was rendered for an older pose than the newest one
    // we have. The client must present it at THAT pose and let the runtime reproject the rest;
    // presenting it at the current pose instead applies the head's motion twice, which reads as
    // the two eyes being pushed apart. The reference carries this as the encoder PTS.
    private ulong _framePoseId;
    private ulong _lastWirePoseId;
    private uint _dupIndex;
    // Last frame index put on the wire, so a frozen pose id cannot freeze the stream.
    private uint _lastWireFrameIndex;
    private readonly object _trackingPumpLock = new();
    private readonly object _wireSendLock = new();
    private readonly object _settingsLock = new();
    private readonly ManualResetEventSlim _viewFinishStart = new(false);
    private readonly ManualResetEventSlim _viewFinishDone = new(true);
    private readonly ManualResetEventSlim _encodersFree = new(true);
    private readonly ManualResetEventSlim _eyePktStart = new(false);
    private readonly ManualResetEventSlim _eyePktDone = new(true);
    private Thread? _viewFinishThread;
    private Thread? _eyePktThread;
    private volatile bool _viewFinishStop;
    private bool _viewFinishPending;
    private Exception? _viewFinishException;
    private int _vfFocusCap, _vfPeriphCap, _vfNominalFocusCap, _vfNominalPeriphCap, _vfFocusFec, _vfPeriphFec, _vfRemDgrams, _vfPayloadSlot;
    private uint _vfWireFrame;
    private long _vfFocusPaceTicks, _vfRemPaceTicks, _vfSubmitStart;
    private ulong _vfZeroCopyFenceVal;
    private bool _vfFocusSaccadeSuppressed;
    private bool _vfHybridMode;
    private HardwareViewEncoder? _vfHybridHwPeriph;
    private uint _hybridPeriphPicSeq;
    private int _vfHybridPeriphW, _vfHybridPeriphH, _vfHybridPeriphBps;
    private bool _vfHybridPeriphTenBit;
    private string? _vfHybridFaultMessage;
    private bool _vfLastHybridOk;
    private long _vfLastHybridWireBytes;
    private int _vfLastHybridFocusDgrams, _vfLastHybridPeriphDgrams;
    private double _vfFocusEncMs, _vfTotalEncMs, _vfFenceWaitMs, _vfSendMs;
    private double _lastFenceWaitMs;
    private IVideoViewEncoder? _eyePktEncoder;
    private int _eyePktNumPackets, _eyePktCapBytes, _eyePktResultBytes;
    private byte[]? _eyePktDest;
    private bool _eyeWorkerEncryptMode;
    private DatagramCodec? _eyeEncWire;
    private byte[]? _eyeEncPayload;
    private int _eyeEncPayloadLen, _eyeEncFecGroup;
    private SecureSession.SendEpochHandle _eyeEncEpochHandle;
    private uint _eyeEncWireFrame;
    private byte _eyeEncViewIdx;
    private byte[]? _eyeEncDest;
    private Exception? _eyePktException;
    private byte[]? _singleViewPayloadBuffer;
    private double _encodeEmaMs;
    private double _pcGpuOverloadHoldSec;
    private double _pcGpuRecoveryHoldSec;
    private bool _pcGpuOverloaded;
    private readonly StreamerScheduling.HalfRateCadenceController _halfRateController = new();
    private int _reprojectionModeInt = -1;
    private int _reprojectionBackendInt = -1;
    private long _lastHalfRateSendTick;
    private double _smoothedBudgetBytes;
    private readonly byte[] _reprojControlPayload = new byte[6];
    private readonly byte[] _reprojControlDatagram = new byte[128];
    private readonly byte[] _handControlPayload = new byte[6];
    private readonly byte[] _handControlDatagram = new byte[128];
    private int _handTrackingModeInt = (int)HandTrackingMode.Off;
    private bool _loggedHandTracking;
    private double _lastFocusEncMs;
    private double _lastTotalEncMs;
    private long _lastPerfStatsTick;
    private int _configuredBitrateMbps;
    private ViewSplitSettings _liveViewSplit;
    private readonly RateController? _rateController;
    private double _minFeedbackRttMs;
    private double _smoothedPcWorkMs;
    private double _smoothedPoseToSubMs;
    private double _recentMaxPcWorkMs;
    private long _pendingResizeApplyTick;
    private long _lastAbrLogTick;
    private long _abrStartedTick = Stopwatch.GetTimestamp();
    private long _lastAbrCutTick;
    private long _abrCutWindowStartTick;
    private int _abrCutWindowCount;
    private int _abrDelayStreak;
    private long _abrWireBytesSum;
    private int _abrWireFrameCount;
    private double _paceScale = StreamerScheduling.DefaultPaceScale;
    private double _paceScaleFloor = StreamerScheduling.MinPaceFloor;
    private int _paceCleanStreak;
    private long _feedbackRejectedReported;
    private int _qosCongestionStreak;
    private int _qosCleanStreak;
    private bool _qosDisabled;
    private StreamerScheduling.WmmQosProber _wmmQosProber;
    private double _emaDrainBytesPerMs;
    private double _emaRxSpanMs;
    private double _lastPlannedPcPaceMs;
    private double _emaExcessSpanMs;
    private long _lastPcStallTick;
    private int _fecGroupSize = DatagramCodec.DefaultFecGroupSize;
    private int _fecCleanStreak;
    private float _latestPhaseErrMs;
    private uint _latestPhaseSeq;
    private double _motionBitrateScale = 1.0;
    private double _motionProactiveFloor = StreamerScheduling.MotionCleanMinScale;
    private int _motionCleanStreak;
    private double _latestFeedbackQDelayMs;
    private long _lastTurnActivityTick;
    private readonly StreamerScheduling.YawRfMap _yawRfMap = new();
    private long _lastMotionTick;
    private bool _adaptiveBitrateEnabled = true;
    private bool _motionBitrateEnabled = true;
    private bool _dynamicPeriphEnabled = true;
    private bool _headsetGpuGovernorEnabled = true;
    private bool _conditionalReplenishmentEnabled = true;
    private bool _activeConditionalReplenishment = true;
    private double _dynamicPeriphScale;
    private double _dynamicPeriphHoldSec;
    private double _dynamicPeriphCooldownSec;
    private double _dynamicPeriphDeferSec;
    private double _smoothedPeriphCap;
    private float _periphCapUtilEma = 1.0f;
    private float _focusCapUtilEma = 1.0f;
    private double _focusQualityCeilingDb = FoveatedGeometry.DefaultFocusQualityCeilingDb;
    private uint _activeFocusMinRdoBucket = 20u;
    private int _focusQualityBucketTrim;
    private double _focusEstPsnrEma;
    private long _focusQualLastTick;
    private int _focusQualInFlight;
    private double _periphEstPsnrEma;
    private long _periphQualLastTick;
    private int _periphQualInFlight;
    private double _latestGpuDecodeMs;
    private double _latestGpuDrawMs;
    private double _latestWaitPeriodRatio = 1.0;
    private StreamerScheduling.ClientGpuGovernor _clientGpuGovernor;
    private volatile bool _clientGpuOverloaded;
    private volatile bool _clientGpuCdf97Overloaded;
    private FoveatedGeometry.GameEyeResolutionFilter _gameEyeFilter;
    private int _latestReportedGameEyeW;
    private int _latestReportedGameEyeH;
    private double _latestFocusBpp;
    private FocusResolutionStatus _latestFocusStatus;
    // THREAD-SAFETY INVARIANT: Granite's Vulkan::Device is initialized with
    // set_num_thread_indices(1). ALL CodecEncoder Create / Warmup / Encode / Dispose
    // calls on _device MUST execute exclusively on the main encode thread (or in
    // Dispose() after the encode loop has exited). Never call them from Task.Run.
    private readonly HashSet<PyrowaveChromaSubsampling> _warmedEncoderChromas = new();

    /// <summary>Latest non-destructive Focus resolution and cap status for UI display.</summary>
    public FocusResolutionStatus LatestFocusStatus
    {
        get { lock (_settingsLock) return _latestFocusStatus; }
    }

    /// <summary>Latest measured Focus quantization quality vs. configured target ceiling for UI display.</summary>
    public FocusQualityStatus LatestFocusQualityStatus
    {
        get
        {
            double psnr, ceiling;
            lock (_settingsLock)
            {
                psnr = _focusEstPsnrEma;
                ceiling = _focusQualityCeilingDb;
            }
            return FocusQualityStatus.Evaluate(psnr, ceiling, Volatile.Read(ref _focusCapUtilEma));
        }
    }

    /// <summary>Latest measured Peripheral quantization quality for UI display.</summary>
    public PeripheralQualityStatus LatestPeripheralQualityStatus
    {
        get
        {
            double psnr;
            lock (_settingsLock)
            {
                psnr = _periphEstPsnrEma;
            }
            return PeripheralQualityStatus.Evaluate(psnr, Volatile.Read(ref _periphCapUtilEma));
        }
    }
    private uint _latestDecodeRepeats;
    private int _decodeEscalationSteps;
    private double _decodeCleanHoldSec;
    private long _lastStatSendTick;
    private double _lastValidGameMs;
    private long _lastGameMsSampleTick;
    private double _statGameMsSum;
    private double _statEncodeMsSum;
    private long _statWireBytesSum;
    private double _statMbpsSum;
    private int _statSamples;
    private uint _statControlFrameIndex;
    private readonly byte[] _statPayload = new byte[76];
    private readonly byte[] _statDatagram = new byte[76 + DatagramHeader.Size + SessionCrypto.TagSize];
    private readonly byte[] _pongDatagram = new byte[64 + DatagramHeader.Size + SessionCrypto.TagSize];
    private readonly byte[] _hapticDatagram = new byte[128 + DatagramHeader.Size + SessionCrypto.TagSize];
    private readonly uint[] _hapticSeq = new uint[2];
    private uint _hapticControlFrameIndex;
    private int _hapticsStrengthPercent = 100;
    private bool _hudOverlayEnabled;
    private int _lastClientHudSeq = -1;
    public event Action<bool>? ClientHudStateChanged;
    private byte _hudCommandSeq;
    private readonly byte[] _hudControlPayload = new byte[6];
    private readonly byte[] _hudControlDatagram = new byte[6 + DatagramHeader.Size + SessionCrypto.TagSize];
    private uint _hudControlFrameIndex;
    private volatile StreamerLogLevel _logLevel;
    private byte _logCommandSeq;
    private readonly byte[] _logControlPayload = new byte[6];
    private readonly byte[] _logControlDatagram = new byte[6 + DatagramHeader.Size + SessionCrypto.TagSize];
    private readonly ClientLogAssembly _clientLog = new();
    private readonly object _clientLogLock = new();
    private readonly object _logAckLock = new();
    private volatile bool _clientLogAbort;
    private readonly byte[] _logRequestPayload = new byte[StreamerScheduling.LogRequestSize];
    private readonly byte[] _logRequestDatagram = new byte[StreamerScheduling.LogRequestSize + DatagramHeader.Size + SessionCrypto.TagSize];
    private readonly byte[] _logAckPayload = new byte[StreamerScheduling.LogAckSize];
    private readonly byte[] _logAckDatagram = new byte[StreamerScheduling.LogAckSize + DatagramHeader.Size + SessionCrypto.TagSize];
    private byte _logRequestSeq;
    private int _logAckAttempt;
    private long _lastOooLogAckTick;
    private bool _compositorFilter = true;
    private bool _clientLumaSharpen = true;
    private bool _smoothJitterBuffer = true;
    private byte _sharpCommandSeq;
    private readonly byte[] _sharpControlPayload = new byte[6];
    private readonly byte[] _sharpControlDatagram = new byte[6 + DatagramHeader.Size + SessionCrypto.TagSize];
    // S1 Tier-1 skip-frame coding state (all-4-views skip on deterministic compositor re-publishes).
    private const int MaxConsecutiveSkipFrames = 30;
    private bool _clientSupportsSkipFrames;
    private bool _clientSupportsHeaderYCoCg;
    private bool _clientSupportsYCoCg;
    private bool _clientSupportsLogQuantCompact1;
    private bool _clientSupportsHybridFocusYCoCg;
    private bool _clientSupportsHybridSkipFrames;
    private bool _useYCoCg;
    private bool _hasEverSeenLiveGaze;
    private (bool Ham, bool Core, float X0, float Y0, float X1, float Y1)? _lastHybridPeriphMask;
    private bool _useLogQuantCompact1;
    public bool UsesYCoCg => _useYCoCg;
    public bool UsesLogQuantCompact1 => _useLogQuantCompact1;
    public bool ActiveFocusChroma444
    {
        get { lock (_settingsLock) return _activeFocusEncoderChroma == PyrowaveChromaSubsampling.Chroma444; }
    }
    private int _clientMaxImageRectWidth;
    private int _clientMaxImageRectHeight;
    private bool _hasSentRealFoveatedFrame;
    private readonly bool _sessionWantsFoveated;
    private readonly ControllerFamily _clientFamily;
    private bool _singleStreamHwWarpActive;
    private int _hwWarpModeInt;
    private float _lastWarpQpLeftAx = -1f, _lastWarpQpLeftAy = -1f, _lastWarpQpRightAx = -1f, _lastWarpQpRightAy = -1f, _lastWarpQpFoveaX = -1f, _lastWarpQpFoveaY = -1f;
    private float _lastPcCasStrength = -1f;
    // Decoupled 2-slot background hardware encode finish + send worker (keeps capture thread non-blocking).
    private readonly byte[]?[] _hwWarpPayloadBufs = new byte[]?[2];
    private int _hwWarpNextSlot;
    private readonly ManualResetEventSlim _hwFinishStart = new(false);
    private readonly ManualResetEventSlim _hwFinishDone = new(true);
    private Thread? _hwFinishThread;
    private volatile bool _hwFinishStop;
    private volatile bool _suppressByeOnDispose;
    private int _clientDisconnected;
    /// <summary>True once the connected headset has sent an authenticated <c>BYE</c> control packet.</summary>
    public bool ClientDisconnected => Volatile.Read(ref _clientDisconnected) != 0;
    private bool _hwFinishPending;
    private HardwareViewEncoder? _hwJobEnc;
    private int _hwJobSlot;
    private int _hwJobBps;
    private uint _hwJobWireFrame;
    private string? _hwJobFenceName;
    private ulong _hwJobFenceVal;
    private int _hwJobFecGroupSize;
    private readonly Action<ReadOnlySpan<byte>> _onTrackingPing;
    private readonly Action<uint, ReadOnlySpan<byte>> _onTrackingAudio;
    private readonly Action<ReadOnlySpan<byte>> _onTrackingClientLog;
    private double _lastHwWarpMs;
    private double _lastHwEncMs;
    private double _lastHwFenceWaitMs;
    private double _lastHwSendMs;
    private long _lastHwTotalBytes;
    private long _lastHwWireBytes;
    private int _lastHwDatagrams;
    private int _hwLowLoadSlowFrames;
    private bool _hwPstateHintLogged;
    private bool _hwFenceDiagLogged;
    private int _consecSkipFrames;
    private int _lastRealPeriphW, _lastRealPeriphH, _lastRealFocusW, _lastRealFocusH;
    private bool _lastRealFocusChroma444;
    private bool _lastRealFocusCdf97;
    private int _lastRealHdrOffLX, _lastRealHdrOffLY, _lastRealHdrOffRX, _lastRealHdrOffRY;
    private int _lastRealHdrCropW, _lastRealHdrCropH;
    private readonly byte[] _skipScratchBuf = new byte[4 * (FoveatedGeometry.FoveatedViewHeaderSize + DatagramHeader.Size + SessionCrypto.TagSize)];
    private readonly int[] _skipScratchLens = new int[4];
    private long _diagFeedbackCount;
    private double _diagQDelaySumMs;
    private double _diagQDelayMaxMs;
    private long _diagLossFrames;
    private long _diagFecRepaired;
    private int _diagMaxBurstLoss;
    private long _diagAbrCuts;
    private long _diagClientRepeats;
    private double _diagRxSpanSumMs;
    private int _diagRxSpanCount;
    private double _diagPktGapMaxMs;
    private readonly IVrFaceEyePublisher? _faceEyePublisher;
    private readonly IVrHandTrackingPublisher? _handTrackingPublisher;

    public void SetVoidHandColor(VoidHandColor color)
    {
        if (_handTrackingPublisher is VrHandTrackingPublisher pub)
            pub.SetVoidHandColor(color);
    }
    private readonly OscFaceEyeSender? _oscSender;
    private ulong _lastPublishedFaceEyePoseId;
    private ulong _lastPublishedGazeOnlyPoseId;
    private bool _loggedFaceEye;
    private double _diagGazeAgeSumMs;
    private double _diagGazeAgeMaxMs;
    private double _diagGazeLagSumNdc;
    private double _diagGazeLagMaxNdc;
    private double _diagGazeLeadSumNdc;
    private double _diagGazeLeadMaxNdc;
    private int _diagGazeLeadFrames;
    private long _lastGazePerfTick;
    private int _diagGazeLiveFrames;
    private int _diagGazeSnaps;
    private int _diagGazeBlinkHolds;
    private int _diagGazeFallbacks;
    private int _diagGazePerEyeFrames;
    private int _diagGazeSettleHeldFrames;
    private int _diagGazeSettleEvents;
    private readonly byte[] _audioDatagram = new byte[DatagramHeader.MaxPayloadSize + DatagramHeader.Size + SessionCrypto.TagSize];
    private uint _audioFrameIndex;
    private readonly object _audioLock = new();
    private IAudioCapture? _audioCapture;
    private AudioOutputMode _audioOutputMode = AudioOutputMode.HeadsetAndPc;
    private string? _audioOutputDeviceId;
    private IAudioRenderer? _micRenderer;
    private int _micGainDb;
    private long _lastMicLogMs;
    private readonly Thread? _trackingThread;
    private volatile bool _stopTracking;

    /// <summary>
    /// Frame rate currently being targeted, in Hz.
    /// </summary>
    /// <remarks>
    /// Starts from the configured value (or the fallback when none was given) and is replaced
    /// by the rate the headset reports with its first pose. Everything derived from the frame
    /// rate — the per-frame byte budget above all — then follows the headset instead of a
    /// constant. A headset set to 80 Hz that is budgeted as 90 Hz gets 12% fewer bytes per
    /// frame than it should, which reads as a soft picture rather than as a misconfiguration.
    /// </remarks>
    private volatile int _targetFps = 90;

    /// <summary>The frame rate currently being targeted, in Hz (the headset's, once known).</summary>
    public int TargetFps => _targetFps;

    public bool IsHalfRateLocked => _halfRateController.IsHalfRateLocked;
    public int ConfiguredBitrateMbps => Volatile.Read(ref _configuredBitrateMbps);
    public ViewSplitSettings CurrentViewSplit
    {
        get
        {
            lock (_settingsLock) return _liveViewSplit;
        }
    }
    /// <summary>Current congestion-ABR bitrate ceiling in Mbps, excluding transient head-turn motion scaling.</summary>
    public double BaseAbrBitrateMbps
    {
        get
        {
            lock (_settingsLock)
            {
                return _rateController is not null ? _rateController.CurrentBps / 1_000_000.0 : _configuredBitrateMbps;
            }
        }
    }

    /// <summary>
    /// Motion bitrate scaling is active only in VR Auto-ABR mode for non-inter-frame/hybrid codecs;
    /// setting Adaptive Bitrate (ABR) to Fixed pins the exact configured ceiling without motion dips.
    /// </summary>
    public static bool ShouldApplyMotionBitrateScaling(
        bool adaptiveBitrateEnabled,
        bool motionBitrateEnabled,
        bool isVrSource,
        bool isInterFrame) =>
        isVrSource && adaptiveBitrateEnabled && motionBitrateEnabled && !isInterFrame;

    public double ActiveBitrateMbps
    {
        get
        {
            lock (_settingsLock)
            {
                var baseMbps = _rateController is not null ? _rateController.CurrentBps / 1_000_000.0 : _configuredBitrateMbps;
                return ShouldApplyMotionBitrateScaling(
                    _adaptiveBitrateEnabled, _motionBitrateEnabled,
                    _options.Source == FrameSource.Vr, _backend.Capabilities.IsInterFrame)
                    ? ComputeEffectiveBitrateMbps(baseMbps, _configuredBitrateMbps, _motionBitrateScale)
                    : baseMbps;
            }
        }
    }

    public static double ComputeEffectiveBitrateMbps(
        double abrBaseMbps,
        double configuredCapMbps,
        double motionScale)
    {
        double clampedScale = Math.Clamp(motionScale, 0.1, 1.0);
        double motionCappedMbps = configuredCapMbps * clampedScale;
        // Never compound motion scaling on top of an active ABR cut:
        // take the lower of the ABR rate and the motion-scaled cap.
        return Math.Min(abrBaseMbps, motionCappedMbps);
    }

    public static int ComputeFocusCeilingPct(
        double frameMotionScale,
        double activeMbps,
        double configuredCapMbps)
    {
        // When ABR has cut bitrate significantly (< 78% of cap or < 380 Mbps),
        // keep focus ceiling at 58% so peripheral views are not starved to ~0.25 bpp.
        bool abrReduced = activeMbps < Math.Min(380.0, configuredCapMbps * 0.78);
        if (abrReduced)
            return 58;
        return frameMotionScale < 0.99 ? 68 : 58;
    }

    public double MotionBitrateScale
    {
        get { lock (_settingsLock) return _motionBitrateScale; }
    }

    /// <summary>
    /// Compensates a hardware encoder's target bitrate when live headset refresh rate diverges
    /// from the encoder's baked-in frame rate so per-frame bits (bps / fps) stay accurate.
    /// </summary>
    public static int ScaleBitrateForHardwareEncoderFps(int targetBps, int liveFps, int encoderConfiguredFps)
    {
        if (targetBps <= 0 || liveFps <= 0 || encoderConfiguredFps <= 0 ||
            Math.Abs(liveFps - encoderConfiguredFps) < 2)
        {
            return targetBps;
        }
        var scaled = (long)Math.Round(targetBps * ((double)encoderConfiguredFps / liveFps));
        return (int)Math.Clamp(scaled, 2_000_000L, 1_000_000_000L);
    }

    public static int ComputeSocketSendBufferBytes(int targetMbps, int refreshHz)
    {
        int hz = Math.Max(refreshHz, 60);
        long frameBytes = (long)Math.Max(targetMbps, 10) * 1_000_000L / 8L / hz;
        long desired = frameBytes * 2L;
        return (int)Math.Clamp(desired, 1 * 1024 * 1024, 16 * 1024 * 1024);
    }

    private void TryGrowSendBuffers(int targetMbps)
    {
        int desired = ComputeSocketSendBufferBytes(targetMbps, _targetFps);
        try
        {
            if (_tcpChannel is null && _socket.Client.SendBufferSize < desired)
            {
                _socket.Client.SendBufferSize = desired;
                Console.WriteLine($"  net         grew UDP SO_SNDBUF -> {desired / (1024 * 1024)} MB ({targetMbps} Mbps)");
            }
        }
        catch { }

        try
        {
            if (_tcpChannel is { } tcp)
            {
                // Keep ADB loopback SO_SNDBUF capped at 1 MB; only grow the user-space video queue cap.
                tcp.EnsureVideoQueueCapBytes(
                    FramedTcpDatagramChannel.ComputeVideoQueueCapBytes(targetMbps, _targetFps));
            }
        }
        catch { }
    }

    public void SetBitrateMbps(int mbps)
    {
        if (mbps <= 0) return;
        lock (_settingsLock)
        {
            Volatile.Write(ref _configuredBitrateMbps, mbps);
            if (_rateController is not null)
            {
                _rateController.SetCeilingBps(Math.Max(100_000_000.0, mbps * 1_000_000.0));
                _abrDelayStreak = 0;
                _abrWireBytesSum = 0;
                _abrWireFrameCount = 0;
            }
        }
        TryGrowSendBuffers(mbps);
    }

    public void SetFocusSection(double? focusX = null, double? focusY = null) =>
        SetViewSplit(focusX: focusX, focusY: focusY);

    public void SetViewSplit(
        double? peripheralScale = null,
        double? focusMultiplier = null,
        double? focusX = null,
        double? focusY = null)
    {
        lock (_settingsLock)
        {
            _liveViewSplit = (_liveViewSplit with
            {
                PeripheralScale = peripheralScale ?? _liveViewSplit.PeripheralScale,
                FocusMultiplier = focusMultiplier ?? _liveViewSplit.FocusMultiplier,
                FocusSectionX = focusX ?? _liveViewSplit.FocusSectionX,
                FocusSectionY = focusY ?? _liveViewSplit.FocusSectionY,
            }).Clamped();
            // Debounce live slider drags (~220 ms) so rapid multi-step drags coalesce into 1-2 clean resizes.
            _pendingResizeApplyTick = Stopwatch.GetTimestamp() + (long)(0.22 * Stopwatch.Frequency);
            if (focusMultiplier.HasValue || focusX.HasValue || focusY.HasValue)
            {
                _clientGpuGovernor.ResetFocusMultiplierCap();
            }
            if (peripheralScale.HasValue)
            {
                _dynamicPeriphScale = _liveViewSplit.PeripheralScale;
                _dynamicPeriphHoldSec = 0.0;
                _dynamicPeriphCooldownSec = 0.0;
                _dynamicPeriphDeferSec = 0.0;
                _latestGpuDecodeMs = 0.0;
                _latestDecodeRepeats = 0;
                _decodeEscalationSteps = 0;
                _decodeCleanHoldSec = 0.0;
            }
        }
    }

    public bool SetAudioOutputMode(AudioOutputMode mode)
    {
        lock (_audioLock)
        {
            if (_disposed || _audioOutputMode == mode) return false;
            _audioCapture?.Dispose();
            _audioCapture = null;
            _audioOutputMode = mode;
            if (_options.EnableAudio && mode != AudioOutputMode.PcOnly)
            {
                _audioCapture = AudioBackendFactory.TryStartCapture(
                    SendAudioChunk, out var audioReason, _audioOutputDeviceId, mode);
                Console.WriteLine(_audioCapture is not null
                    ? $"  audio       output mode -> {AudioOutputModeCodec.ToToken(mode)} ({_audioCapture.Description})"
                    : $"  audio       output mode -> {AudioOutputModeCodec.ToToken(mode)} (disabled: {audioReason})");
            }
            else
            {
                Console.WriteLine($"  audio       output mode -> {AudioOutputModeCodec.ToToken(mode)}");
            }
            return true;
        }
    }

    public bool SetAudioOutputDevice(string? deviceId, out string summary)
    {
        if (!_options.EnableAudio)
        {
            summary = "audio output disabled for this session";
            return false;
        }
        var normalized = string.IsNullOrWhiteSpace(deviceId) ||
                         deviceId.Equals("default", StringComparison.OrdinalIgnoreCase) ||
                         deviceId.Equals("null", StringComparison.OrdinalIgnoreCase)
            ? null
            : deviceId.Trim();
        lock (_audioLock)
        {
            if (_disposed)
            {
                summary = "streamer disposed";
                return false;
            }
            _audioOutputDeviceId = normalized;
            _audioCapture?.Dispose();
            _audioCapture = null;
            if (_audioOutputMode == AudioOutputMode.PcOnly)
            {
                summary = "live        audio_out saved (inactive in PC Only mode)";
                return true;
            }
            _audioCapture = AudioBackendFactory.TryStartCapture(SendAudioChunk, out var audioReason, normalized, _audioOutputMode);
            summary = _audioCapture is not null
                ? $"live        audio_out -> {_audioCapture.Description}"
                : $"live        audio_out disabled ({audioReason})";
            return _audioCapture is not null || normalized is null;
        }
    }

    public bool SetMicTargetDevice(string? deviceId, out string summary)
    {
        if (!_options.EnableAudio)
        {
            summary = "microphone sink disabled for this session";
            return false;
        }
        var normalized = string.IsNullOrWhiteSpace(deviceId) ||
                         deviceId.Equals("none", StringComparison.OrdinalIgnoreCase) ||
                         deviceId.Equals("null", StringComparison.OrdinalIgnoreCase)
            ? null
            : deviceId.Trim();
        lock (_audioLock)
        {
            if (_disposed)
            {
                summary = "streamer disposed";
                return false;
            }
            _micRenderer?.Dispose();
            _micRenderer = null;
            if (normalized is null)
            {
                summary = "live        mic_sink -> disabled";
                return true;
            }
            _micRenderer = AudioBackendFactory.TryStartRenderer(out var micReason, normalized);
            if (_micRenderer is not null)
                _micRenderer.SetGainDb(_micGainDb);
            summary = _micRenderer is not null
                ? $"live        mic_sink -> {_micRenderer.Description} (gain {_micGainDb:+#;-#;0} dB)"
                : $"live        mic_sink disabled ({micReason})";
            return _micRenderer is not null;
        }
    }

    public bool SetMicGainDb(int gainDb, out string summary)
    {
        var clamped = Math.Clamp(gainDb, -12, 24);
        lock (_audioLock)
        {
            _micGainDb = clamped;
            _micRenderer?.SetGainDb(clamped);
        }
        summary = $"live        mic_gain -> {clamped:+#;-#;0} dB";
        return true;
    }

    public MicAudioStats GetMicStats()
    {
        lock (_audioLock)
            return _micRenderer?.GetStats() ?? new MicAudioStats(0, 0, 0, 0, -96.0f);
    }

    public StreamerLogLevel LogLevel => _logLevel;

    private void SendSmallControlPacket(ReadOnlySpan<byte> payload, byte[] datagram)
    {
        if (_disposed || _options.Source != FrameSource.Vr) return;
        SendControlPayload(payload, datagram);
    }

    /// <summary>
    /// Sends a control datagram regardless of the capture source.
    /// </summary>
    /// <remarks>
    /// <see cref="SendSmallControlPacket"/> is gated on <see cref="FrameSource.Vr"/> because
    /// the HUD, log-level and sharpness commands only mean something to a headset that is
    /// rendering a VR view. The log request is not in that category: a desktop-mirror
    /// session has the same client, the same log and the same need to collect it, so it
    /// must not inherit the gate.
    /// </remarks>
    private void SendControlPayload(ReadOnlySpan<byte> payload, byte[] datagram)
    {
        if (_disposed) return;
        int wireLen;
        lock (_wireSendLock)
        {
            if (_disposed) return;
            wireLen = _wire.SingleFragmented(payload, PyrolinkVR.Protocol.Channel.Control, _hudControlFrameIndex++, datagram);
        }
        try { SendControlDatagram(datagram.AsSpan(0, wireLen)); }
        catch { }
    }

    private void OnClientHudStateReported(bool enabled, byte seq)
    {
        bool changed;
        lock (_settingsLock)
        {
            if (seq == _lastClientHudSeq)
                return;
            _lastClientHudSeq = seq;
            changed = (_hudOverlayEnabled != enabled);
            _hudOverlayEnabled = enabled;
        }
        Console.WriteLine($"  hud         headset toggled overlay -> {(enabled ? "ON" : "OFF")} (seq={seq})");
        if (changed)
            ClientHudStateChanged?.Invoke(enabled);
    }

    public void SetHudOverlay(bool enabled)
    {
        byte seq;
        lock (_settingsLock)
        {
            _hudOverlayEnabled = enabled;
            _hudCommandSeq = StreamerScheduling.NextControlCommandSeq(_hudCommandSeq);
            seq = _hudCommandSeq;
        }
        StreamerScheduling.EncodeHudControlPayload(enabled, seq, _hudControlPayload);
        SendSmallControlPacket(_hudControlPayload, _hudControlDatagram);
    }

    public void SetLogLevel(StreamerLogLevel level)
    {
        byte seq;
        lock (_settingsLock)
        {
            _logLevel = level;
            _logCommandSeq = StreamerScheduling.NextControlCommandSeq(_logCommandSeq);
            seq = _logCommandSeq;
        }
        StreamerScheduling.EncodeLogLevelControlPayload(level, seq, _logControlPayload);
        SendSmallControlPacket(_logControlPayload, _logControlDatagram);
    }

    public void SetMotionReprojectionMode(MotionReprojectionMode mode)
    {
        Volatile.Write(ref _reprojectionModeInt, (int)mode);
    }

    public void SetReprojectionBackend(ReprojectionBackend backend)
    {
        Volatile.Write(ref _reprojectionBackendInt, (int)backend);
        SendReprojectionControl(_halfRateController.IsHalfRateLocked, backend);
    }

    private void SendReprojectionControl(bool active, ReprojectionBackend backend)
    {
        lock (_settingsLock)
        {
            "REPR"u8.CopyTo(_reprojControlPayload);
            _reprojControlPayload[4] = active ? (byte)1 : (byte)0;
            _reprojControlPayload[5] = (byte)backend;
            SendSmallControlPacket(_reprojControlPayload, _reprojControlDatagram);
        }
    }

    private void SendHandTrackingControl(HandTrackingMode mode)
    {
        lock (_settingsLock)
        {
            "HNDP"u8.CopyTo(_handControlPayload);
            _handControlPayload[4] = (byte)HeadsetProfileSettings.SanitizeHandTrackingMode(mode);
            _handControlPayload[5] = 0;
            SendSmallControlPacket(_handControlPayload, _handControlDatagram);
        }
    }

    public void SetSharpnessOptions(bool compositorFilter, bool clientLumaSharpen)
    {
        byte seq;
        bool qualityTier;
        bool smoothBuf;
        lock (_settingsLock)
        {
            _compositorFilter = compositorFilter;
            _clientLumaSharpen = clientLumaSharpen;
            smoothBuf = _smoothJitterBuffer;
            _sharpCommandSeq = StreamerScheduling.NextControlCommandSeq(_sharpCommandSeq);
            seq = _sharpCommandSeq;
            var activeMbps = _rateController is not null
                ? _rateController.CurrentBps / 1_000_000.0
                : _configuredBitrateMbps;
            qualityTier = activeMbps >= 100.0;
        }
        StreamerScheduling.EncodeSharpenControlPayload(compositorFilter, clientLumaSharpen, qualityTier, seq, _sharpControlPayload, smoothBuf);
        SendSmallControlPacket(_sharpControlPayload, _sharpControlDatagram);
    }

    public void SetSmoothJitterBuffer(bool smoothJitterBuffer)
    {
        byte seq;
        bool compOn, lumaOn, qualityTier;
        lock (_settingsLock)
        {
            _smoothJitterBuffer = smoothJitterBuffer;
            compOn = _compositorFilter;
            lumaOn = _clientLumaSharpen;
            _sharpCommandSeq = StreamerScheduling.NextControlCommandSeq(_sharpCommandSeq);
            seq = _sharpCommandSeq;
            var activeMbps = _rateController is not null
                ? _rateController.CurrentBps / 1_000_000.0
                : _configuredBitrateMbps;
            qualityTier = activeMbps >= 100.0;
        }
        StreamerScheduling.EncodeSharpenControlPayload(compOn, lumaOn, qualityTier, seq, _sharpControlPayload, smoothJitterBuffer);
        SendSmallControlPacket(_sharpControlPayload, _sharpControlDatagram);
    }

    /// <summary>
    /// Asks the headset for its log and waits for the chunks to arrive.
    /// </summary>
    /// <param name="timeout">How long to wait before giving up.</param>
    /// <param name="maxKb">How much of the log to ask for, from the end.</param>
    /// <returns>The log text, or null when the headset did not answer in time.</returns>
    /// <remarks>
    /// <para>
    /// Blocking on purpose. The only two callers are the end of a session and an explicit
    /// user request, and both need the text before they can write a bundle. The wait is
    /// bounded and the tracking thread keeps pumping throughout, so a headset that has
    /// already gone away costs the timeout and nothing else.
    /// </para>
    /// <para>
    /// Must be called before <c>BYE</c> is sent: the client handles <c>BYE</c> first and
    /// returns, so a request that arrives afterwards is never read.
    /// </para>
    /// <para>
    /// Serialised, because a snapshot request from the UI can overlap the final request at
    /// teardown. The second caller waits for the first rather than interleaving two
    /// transfers on one assembly buffer.
    /// </para>
    /// </remarks>
    public string? RequestClientLog(TimeSpan timeout, ushort maxKb = StreamerScheduling.DefaultLogRequestKb)
    {
        if (_disposed) return null;

        lock (_clientLogLock)
        {
            if (_disposed) return null;
            _clientLogAbort = false;

            byte seq;
            lock (_settingsLock)
            {
                _logRequestSeq = StreamerScheduling.NextControlCommandSeq(_logRequestSeq);
                seq = _logRequestSeq;
                _logAckAttempt = 0;
            }

            _clientLog.Begin(seq);
            StreamerScheduling.EncodeLogRequestPayload(seq, maxKb, _logRequestPayload);
            SendControlPayload(_logRequestPayload, _logRequestDatagram);

            var deadline = Environment.TickCount64 + (long)Math.Max(0, timeout.TotalMilliseconds);
            var lastNudge = Environment.TickCount64;
            var requestRetries = 0;
            while (Environment.TickCount64 < deadline)
            {
                if (_clientLog.IsComplete) break;
                if (_disposed || _clientLogAbort) break;

                // A lost LOGR or lost chunk would otherwise stall the transfer until the timeout.
                // Re-ask every 250 ms, a bounded number of times, so a headset that has genuinely
                // gone away is not spammed.
                var now = Environment.TickCount64;
                if (now - lastNudge >= 250)
                {
                    lastNudge = now;
                    var missing = _clientLog.NextMissing();
                    if (missing is not null && _logAckAttempt < 8)
                    {
                        _logAckAttempt++;
                        SendLogAck(seq, missing.Value, (byte)_logAckAttempt);
                    }
                    else if (_clientLog.ReceivedCount == 0 && requestRetries < 3)
                    {
                        requestRetries++;
                        SendControlPayload(_logRequestPayload, _logRequestDatagram);
                    }
                }
                Thread.Sleep(5);
            }

            var text = _clientLog.TryTakeText();
            if (text is null)
            {
                _clientLog.Fail(_clientLog.ReceivedCount == 0
                    ? "the headset did not send its log"
                    : $"the headset sent {_clientLog.ReceivedCount} of {_clientLog.ChunkCount} log chunks");
                _clientLog.Reset();
            }
            return text;
        }
    }

    /// <summary>
    /// Stops a <see cref="RequestClientLog"/> that is still waiting, so teardown is not held
    /// up by a headset that has already stopped answering.
    /// </summary>
    public void AbortClientLogRequest() => _clientLogAbort = true;

    /// <summary>Why the last <see cref="RequestClientLog"/> produced nothing, or null.</summary>
    public string? ClientLogFailure => _clientLog.Failure;

    /// <summary>
    /// Handles one <c>CLOG</c> chunk from the tracking thread.
    /// </summary>
    internal void HandleClientLogChunk(ReadOnlySpan<byte> payload)
    {
        if (!StreamerScheduling.TryParseLogChunk(payload, out var chunk)) return;
        if (!_clientLog.Accept(chunk, payload)) return;

        // Only speak up when the chunk was not the one we were waiting for. The client
        // paces itself at one chunk per millisecond, and an ack resets that timer, so
        // acknowledging every chunk in order would throttle the transfer to one chunk per
        // frame instead of letting it run at the paced rate.
        var next = _clientLog.NextMissing();
        if (next is not null && next.Value != chunk.ChunkIndex + 1)
        {
            var nowTick = Environment.TickCount64;
            if (nowTick - Interlocked.Read(ref _lastOooLogAckTick) >= 50)
            {
                Interlocked.Exchange(ref _lastOooLogAckTick, nowTick);
                SendLogAck(chunk.RequestSeq, next.Value, attempt: 0);
            }
        }
    }

    private void SendLogAck(byte requestSeq, ushort nextExpected, byte attempt)
    {
        // Called from the tracking thread (a gap was seen) and from the requesting thread
        // (a nudge after 250 ms), so the shared payload buffer needs a lock.
        lock (_logAckLock)
        {
            StreamerScheduling.EncodeLogAckPayload(requestSeq, nextExpected, attempt, _logAckPayload);
            SendControlPayload(_logAckPayload, _logAckDatagram);
        }
    }

    /// <summary>Applies a newline-delimited live control command (e.g. from GUI stdin).</summary>
    public bool ApplyLiveCommand(string? command, out string? summary)
    {        summary = null;
        if (string.IsNullOrWhiteSpace(command)) return false;
        var parts = command.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        switch (parts[0].ToLowerInvariant())
        {
            case "mbps" when int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, inv, out var mbps) && mbps > 0:
                SetBitrateMbps(mbps);
                summary = $"live        bitrate cap -> {mbps} Mbps";
                return true;
            case "periph" when double.TryParse(parts[1], System.Globalization.NumberStyles.Float, inv, out var periph):
                SetViewSplit(peripheralScale: periph);
                summary = $"live        peripheral_multiplier -> {_liveViewSplit.PeripheralScale:0.00}";
                return true;
            case "focus-mult" when double.TryParse(parts[1], System.Globalization.NumberStyles.Float, inv, out var fmult):
                SetViewSplit(focusMultiplier: fmult);
                summary = $"live        focus_multiplier -> {_liveViewSplit.FocusMultiplier:0.00}";
                return true;
            case "focus-x" when double.TryParse(parts[1], System.Globalization.NumberStyles.Float, inv, out var fx):
                SetViewSplit(focusX: fx);
                summary = $"live        horizontal_focus_section -> {_liveViewSplit.FocusSectionX:0.00}";
                return true;
            case "focus-y" when double.TryParse(parts[1], System.Globalization.NumberStyles.Float, inv, out var fy):
                SetViewSplit(focusY: fy);
                summary = $"live        vertical_focus_section -> {_liveViewSplit.FocusSectionY:0.00}";
                return true;
            case "focus" when parts.Length >= 3
                              && double.TryParse(parts[1], System.Globalization.NumberStyles.Float, inv, out var fx2)
                              && double.TryParse(parts[2], System.Globalization.NumberStyles.Float, inv, out var fy2):
                SetViewSplit(focusX: fx2, focusY: fy2);
                summary = $"live        focus_section -> {_liveViewSplit.FocusSectionX:0.00}x{_liveViewSplit.FocusSectionY:0.00}";
                return true;
            case "audio-out":
                return SetAudioOutputDevice(command.Trim()[(parts[0].Length)..].Trim(), out summary);
            case "mic-sink":
                return SetMicTargetDevice(command.Trim()[(parts[0].Length)..].Trim(), out summary);
            case "micgain" when parts.Length >= 2
                                 && int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, inv, out var micGainDb):
                return SetMicGainDb(micGainDb, out summary);
            case "motion" when parts[1].Equals("on", StringComparison.OrdinalIgnoreCase)
                               || parts[1].Equals("off", StringComparison.OrdinalIgnoreCase):
                lock (_settingsLock)
                {
                    _motionBitrateEnabled = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                    if (!_motionBitrateEnabled) _motionBitrateScale = 1.0;
                }
                summary = $"live        motion bitrate scaling -> {(_motionBitrateEnabled ? "on" : "off")}";
                return true;
            case "osc" when parts[1].Equals("on", StringComparison.OrdinalIgnoreCase)
                            || parts[1].Equals("off", StringComparison.OrdinalIgnoreCase):
                if (_oscSender is not null)
                {
                    _oscSender.Enabled = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                    summary = $"live        VRChat native eye OSC -> {(_oscSender.Enabled ? "on" : "off")}";
                    return true;
                }
                return false;
            case "hud" when parts[1].Equals("on", StringComparison.OrdinalIgnoreCase)
                            || parts[1].Equals("off", StringComparison.OrdinalIgnoreCase):
                var showHud = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                SetHudOverlay(showHud);
                summary = $"live        VR performance overlay -> {(showHud ? "on" : "off")}";
                return true;
            case "log" when parts[1].Equals("debug", StringComparison.OrdinalIgnoreCase)
                            || parts[1].Equals("info", StringComparison.OrdinalIgnoreCase):
                var level = parts[1].Equals("debug", StringComparison.OrdinalIgnoreCase)
                    ? StreamerLogLevel.Debug
                    : StreamerLogLevel.Info;
                SetLogLevel(level);
                summary = $"live        log level -> {level}";
                return true;
            case "sharpness" when parts.Length >= 3:
                var compOn = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                var lumaOn = parts[2].Equals("on", StringComparison.OrdinalIgnoreCase);
                SetSharpnessOptions(compOn, lumaOn);
                summary = $"live        sharpness -> compositor={(compOn ? "on" : "off")} luma={(lumaOn ? "on" : "off")}";
                return true;
            case "smooth" when parts[1].Equals("on", StringComparison.OrdinalIgnoreCase)
                               || parts[1].Equals("off", StringComparison.OrdinalIgnoreCase):
                var smoothOn = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                SetSmoothJitterBuffer(smoothOn);
                summary = $"live        jitter buffer -> {(smoothOn ? "smooth (0% reproj)" : "ultra-low latency")}";
                return true;
            case "abr" when parts[1].Equals("on", StringComparison.OrdinalIgnoreCase)
                            || parts[1].Equals("off", StringComparison.OrdinalIgnoreCase):
                var abrOn = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                lock (_settingsLock)
                {
                    _adaptiveBitrateEnabled = abrOn;
                    _abrDelayStreak = 0;
                    _abrCutWindowCount = 0;
                    _abrCutWindowStartTick = 0;
                    if (!abrOn)
                    {
                        _motionBitrateScale = 1.0;
                        if (_rateController is not null)
                            _rateController.SetCeilingBps(_rateController.MaxBps);
                    }
                }
                summary = $"live        adaptive bitrate (ABR) -> {(abrOn ? "auto" : "fixed")}";
                return true;
            case "dynperiph" when parts[1].Equals("on", StringComparison.OrdinalIgnoreCase)
                                  || parts[1].Equals("off", StringComparison.OrdinalIgnoreCase):
                var dynOn = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                lock (_settingsLock)
                {
                    _dynamicPeriphEnabled = dynOn;
                    if (!dynOn)
                        _dynamicPeriphScale = _liveViewSplit.PeripheralScale;
                    _dynamicPeriphHoldSec = 0.0;
                    _dynamicPeriphCooldownSec = 0.0;
                }
                summary = $"live        dynamic peripheral resolution -> {(dynOn ? "on" : "off")}";
                return true;
            case "gpugov" when parts[1].Equals("on", StringComparison.OrdinalIgnoreCase)
                               || parts[1].Equals("off", StringComparison.OrdinalIgnoreCase):
                var govOn = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                lock (_settingsLock)
                {
                    _headsetGpuGovernorEnabled = govOn;
                    if (!govOn)
                    {
                        _clientGpuGovernor.Reset();
                        _clientGpuOverloaded = false;
                        _clientGpuCdf97Overloaded = false;
                        _pcGpuOverloaded = false;
                        _pcGpuOverloadHoldSec = 0.0;
                        _pcGpuRecoveryHoldSec = 0.0;
                        _decodeEscalationSteps = 0;
                        _decodeCleanHoldSec = 0.0;
                        _pendingResizeApplyTick = Stopwatch.GetTimestamp();
                    }
                    else
                    {
                        _clientGpuGovernor.Reset(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
                    }
                }
                summary = $"live        GPU overload protection -> {(govOn ? "on" : "off")}";
                return true;
            case "cr" when parts[1].Equals("on", StringComparison.OrdinalIgnoreCase)
                           || parts[1].Equals("off", StringComparison.OrdinalIgnoreCase):
                var crOn = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                lock (_settingsLock)
                {
                    _conditionalReplenishmentEnabled = crOn;
                }
                summary = $"live        peripheral conditional replenishment -> {(crOn ? "on" : "off")}";
                return true;
            case "codec":
                var targetCodec = VideoCodecCatalog.ParseOrDefault(parts[1], (VideoCodecId)255);
                if (!Enum.IsDefined(targetCodec)) return false;
                SetVideoCodecLive(targetCodec);
                summary = $"live        video codec -> {VideoCodecCatalog.GetCapabilities(targetCodec).DisplayName}";
                return true;
            case "warp":
                var targetWarp = FoveatedGeometry.ParseHardwareWarpMode(parts[1], (HardwareFoveationWarpMode)255);
                if (!Enum.IsDefined(targetWarp)) return false;
                SetHardwareWarpModeLive(targetWarp);
                summary = $"live        hardware foveation warp -> {targetWarp}";
                return true;
            case "chroma444" when parts[1].Equals("on", StringComparison.OrdinalIgnoreCase)
                                  || parts[1].Equals("off", StringComparison.OrdinalIgnoreCase):
                if (!_backend.SupportsGpuEncoding || _foveatedEncoders is null)
                    return false;
                var c444On = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                lock (_settingsLock)
                {
                    _focusChroma = c444On
                        ? PyrowaveChromaSubsampling.Chroma444
                        : PyrowaveChromaSubsampling.Chroma420;
                    _clientGpuGovernor.Reset();
                    _clientGpuOverloaded = false;
                }
                summary = $"live        focus chroma -> {(c444On ? "4:4:4" : "4:2:0")}";
                return true;
            case "focuscdf97" when parts[1].Equals("on", StringComparison.OrdinalIgnoreCase)
                                   || parts[1].Equals("off", StringComparison.OrdinalIgnoreCase):
                if (!_backend.SupportsGpuEncoding || _foveatedEncoders is null)
                    return false;
                var cdf97On = parts[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                lock (_settingsLock)
                {
                    _focusWavelet = cdf97On ? PyrowaveWavelet.Cdf97 : PyrowaveWavelet.Cdf53;
                    _clientGpuGovernor.ResetCdf97Fallback();
                    _clientGpuCdf97Overloaded = false;
                }
                summary = $"live        focus wavelet -> {(cdf97On ? "CDF 9/7" : "CDF 5/3")}";
                return true;
            case "focusqual":
                if (!_backend.SupportsGpuEncoding || _foveatedEncoders is null)
                    return false;
                double parsedQual;
                if (parts[1].Equals("max", StringComparison.OrdinalIgnoreCase) ||
                    parts[1].Equals("uncapped", StringComparison.OrdinalIgnoreCase))
                {
                    parsedQual = FoveatedGeometry.UncappedFocusQualityCeilingDb;
                }
                else if (double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var rawQual))
                {
                    parsedQual = FoveatedGeometry.SanitizeFocusQualityCeilingDb(rawQual);
                }
                else
                {
                    return false;
                }
                lock (_settingsLock)
                {
                    _focusQualityCeilingDb = parsedQual;
                    _focusQualityBucketTrim = 0;
                    _focusEstPsnrEma = 0.0;
                }
                summary = FoveatedGeometry.IsUncappedFocusQuality(parsedQual)
                    ? "live        focus quality ceiling -> Max (uncapped, bucket 20)"
                    : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"live        focus quality ceiling -> {parsedQual:0.0} dB (base bucket {FoveatedGeometry.ComputeBaseFocusMinRdoBucket(parsedQual)})");
                return true;
            case "haptics" when int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var hapticsPct):
                var clampedHaptics = Math.Clamp(hapticsPct, 0, 200);
                Volatile.Write(ref _hapticsStrengthPercent, clampedHaptics);
                _posePublisher?.SetHapticsStrength(clampedHaptics);
                summary = clampedHaptics == 0
                    ? "live        haptics -> off (0%)"
                    : $"live        haptics -> {clampedHaptics}%";
                return true;
            case "handtracking":
                HandTrackingMode parsedHandMode;
                if (parts[1].Equals("off", StringComparison.OrdinalIgnoreCase) || parts[1] == "0")
                    parsedHandMode = HandTrackingMode.Off;
                else if (parts[1].Equals("fingers", StringComparison.OrdinalIgnoreCase) || parts[1] == "1")
                    parsedHandMode = HandTrackingMode.ControllerFingers;
                else if (parts[1].Equals("hands", StringComparison.OrdinalIgnoreCase) || parts[1] == "2")
                    parsedHandMode = HandTrackingMode.HandsAndControllers;
                else if (parts[1].Equals("lighthouse", StringComparison.OrdinalIgnoreCase) || parts[1] == "3")
                    parsedHandMode = HandTrackingMode.LighthouseCameraFingers;
                else
                    return false;
                Volatile.Write(ref _handTrackingModeInt, (int)parsedHandMode);
                _loggedHandTracking = false;
                _handTrackingPublisher?.SetMode((byte)parsedHandMode);
                SendHandTrackingControl(parsedHandMode);
                summary = $"live        hand tracking -> {parsedHandMode}";
                return true;
            case "voidhandcolor":
            {
                if (parts.Length < 2 || !Enum.TryParse<VoidHandColor>(parts[1], ignoreCase: true, out var parsedColor))
                {
                    summary = "live        usage: voidhandcolor <ClassicWhite|StealthCarbon|CyberpunkCyan|AmberGold|Crimson|Emerald|LightSkin|MediumSkin|DeepSkin>";
                    return false;
                }
                var sanitized = HeadsetProfileSettings.SanitizeVoidHandColor(parsedColor);
                _handTrackingPublisher?.SetVoidHandColor(sanitized);
                summary = $"live        void hand color -> {sanitized} ({(uint)sanitized})";
                return true;
            }
            default:
                return false;
        }
    }
    // Send-path accounting: fragments the kernel refused to queue.
    private long _fragmentsSent;
    private long _fragmentsRejected;
    private long _fragmentsRejectedReported;

    public int CanvasWidth => _canvasWidth;

    public int CanvasHeight => _canvasHeight;

    /// <summary>Extent of the coded stream, which the decoder must be created at.</summary>
    /// <remarks>
    /// This is the encoder's extent, not the capture's: with a downscale the two differ, and
    /// sizing a decoder to the captured canvas rejects the bitstream as invalid.
    /// </remarks>
    public int CodedWidth => (_foveatedEncoders is not null || _singleStreamHwWarpActive) ? _canvasWidth : _encoder.Width;

    public int CodedHeight => (_foveatedEncoders is not null || _singleStreamHwWarpActive) ? _canvasHeight : _encoder.Height;

    public int FoveatedPeriphWidth
    {
        get
        {
            lock (_settingsLock)
            {
                if (_foveatedEncoders is { Length: >= 4 })
                    return _backend is HybridFoveatedEncoderBackend ? (_foveatedEncoders[0].Width / 2) : _foveatedEncoders[0].Width;
                if (_singleStreamHwWarpActive && _encoder is HardwareViewEncoder hw) return hw.Width;
                return 0;
            }
        }
    }

    public int FoveatedPeriphHeight
    {
        get
        {
            lock (_settingsLock)
            {
                if (_foveatedEncoders is { Length: >= 4 }) return _foveatedEncoders[0].Height;
                if (_singleStreamHwWarpActive && _encoder is HardwareViewEncoder hw) return hw.Height;
                return 0;
            }
        }
    }

    public int FoveatedFocusWidth
    {
        get
        {
            lock (_settingsLock)
            {
                if (_foveatedEncoders is { Length: >= 4 }) return _foveatedEncoders[2].Width;
                if (_singleStreamHwWarpActive) return _latestFocusStatus.EffectiveFocusW;
                return 0;
            }
        }
    }

    public int FoveatedFocusHeight
    {
        get
        {
            lock (_settingsLock)
            {
                if (_foveatedEncoders is { Length: >= 4 }) return _foveatedEncoders[2].Height;
                if (_singleStreamHwWarpActive) return _latestFocusStatus.EffectiveFocusH;
                return 0;
            }
        }
    }

    /// <summary>
    /// Whether frames are converted and encoded on the GPU.
    /// </summary>
    /// <remarks>
    /// Reported so a timing line can say what it measured: on this path <c>ConvertMs</c> is
    /// the surface upload, not a CPU colour conversion, and labelling it "CPU BGRA→NV12"
    /// would misattribute the cost.
    /// </remarks>
    public bool UsesGpuEncode => _backend.SupportsGpuEncoding;
    public VideoCodecId ActiveVideoCodec => _backend.CodecId;

    /// <summary>
    /// Requests a live mid-session video codec switch (applied safely on the encode thread
    /// before the next frame is encoded, and announced to the headset via a <c>CODC</c> control packet).
    /// </summary>
    public void SetVideoCodecLive(VideoCodecId codecId)
    {
        Interlocked.Exchange(ref _pendingCodecSwitchId, (int)codecId);
    }

    /// <summary>
    /// Updates the single-stream hardware foveation warp mode live (no reconnect needed).
    /// </summary>
    public void SetHardwareWarpModeLive(HardwareFoveationWarpMode mode)
    {
        Volatile.Write(ref _hwWarpModeInt, (int)mode);
    }

    private HardwareFoveationWarpMode ResolveEffectiveHardwareWarpMode()
    {
        var env = Environment.GetEnvironmentVariable("PYROLINKVR_HWENC_WARP");
        if (!string.IsNullOrWhiteSpace(env))
        {
            var parsed = FoveatedGeometry.ParseHardwareWarpMode(env, (HardwareFoveationWarpMode)255);
            if (Enum.IsDefined(parsed)) return parsed;
        }
        var raw = Volatile.Read(ref _hwWarpModeInt);
        return Enum.IsDefined((HardwareFoveationWarpMode)raw)
            ? (HardwareFoveationWarpMode)raw
            : HardwareFoveationWarpMode.Full;
    }

    /// <summary>
    /// Tells the headset to tear down its decoder/presenter cleanly and immediately auto-reconnect
    /// for a codec change, and suppresses the terminal <c>BYE</c> packet on subsequent dispose.
    /// </summary>
    public void RequestClientReconnectForCodecSwitch()
    {
        _suppressByeOnDispose = true;
        SendReconnectNotice();
    }

    /// <summary>
    /// Tells the headset to perform an automatic clean reconnect while the host recycles
    /// capture/encoder (e.g. cold-boot zero-video startup recovery) without dropping to lobby.
    /// </summary>
    public void RequestClientReconnectForRecovery()
    {
        _suppressByeOnDispose = true;
        SendReconnectNotice();
    }

    /// <summary>
    /// Forces an immediate IDR keyframe on all active encoders (used on client <c>KEYR</c>
    /// recovery requests and live codec switches).
    /// </summary>
    public void RequestKeyframeAll()
    {
        if (_foveatedEncoders is { } encoders)
        {
            foreach (var fe in encoders) fe?.RequestKeyframe();
        }
        else
        {
            _encoder?.RequestKeyframe();
        }
    }

    private void SendCodecControlPacket(VideoCodecId codecId)
    {
        if (_disposed) return;
        ushort seq;
        lock (_settingsLock)
        {
            _codecCommandSeq = (ushort)((_codecCommandSeq + 1) & 0xFFFF);
            if (_codecCommandSeq == 0) _codecCommandSeq = 1;
            seq = _codecCommandSeq;
        }
        _codecControlPayload[0] = (byte)'C';
        _codecControlPayload[1] = (byte)'O';
        _codecControlPayload[2] = (byte)'D';
        _codecControlPayload[3] = (byte)'C';
        _codecControlPayload[4] = (byte)codecId;
        _codecControlPayload[5] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(_codecControlPayload.AsSpan(6, 2), seq);
        // Send twice so a single dropped UDP control packet on Wi-Fi never misses a live codec switch.
        SendSmallControlPacket(_codecControlPayload, _codecControlDatagram);
        SendSmallControlPacket(_codecControlPayload, _codecControlDatagram);
    }

    /// <summary>
    /// Requests 10-bit P010 encoding for hardware codecs that support it (HEVC / AV1),
    /// with an instant <c>PYROLINKVR_HWENC_10BIT=0</c> kill-switch for A/B latency testing.
    /// </summary>
    public static bool ShouldUseTenBitHardwareEncode(IVideoEncoderBackend backend)
    {
        if (!backend.Supports10Bit) return false;
        return !string.Equals(Environment.GetEnvironmentVariable("PYROLINKVR_HWENC_10BIT"), "0", StringComparison.Ordinal);
    }

    /// <summary>
    /// Hybrid View 0 HEVC periphery defaults to 10-bit P010 when supported (eliminating
    /// 8-bit micro-OLED gradient shimmer for only ~0.13 ms extra Venus decode).
    /// Set <c>PYROLINKVR_HYBRID_10BIT=0</c> or <c>PYROLINKVR_HWENC_10BIT=0</c> to force 8-bit.
    /// </summary>
    public static bool ShouldUseTenBitHybridPeriph(IVideoEncoderBackend hevcBackend)
    {
        if (!hevcBackend.Supports10Bit) return false;
        if (string.Equals(Environment.GetEnvironmentVariable("PYROLINKVR_HYBRID_10BIT"), "0", StringComparison.Ordinal))
            return false;
        return !string.Equals(Environment.GetEnvironmentVariable("PYROLINKVR_HWENC_10BIT"), "0", StringComparison.Ordinal);
    }

    /// <summary>
    /// Resolves the single-stream hardware stereo pixel budget from optional environment overrides
    /// (<c>PYROLINKVR_HWENC_MAX_PIXELS</c>, <c>PYROLINKVR_HWENC_BUDGET=low|balanced|ultra</c>)
    /// or automatic GPU capability + headset decoder + refresh-rate detection.
    /// </summary>
    public static int ResolveHardwareSingleStreamPixelBudget(
        IVideoEncoderBackend backend,
        int eyeWidth,
        int eyeHeight,
        int targetFps,
        int initialBitrateBps,
        bool tenBit,
        ControllerFamily clientFamily,
        out string budgetSummary)
    {
        _ = eyeWidth; _ = eyeHeight; _ = initialBitrateBps; _ = tenBit;
        var rawPx = Environment.GetEnvironmentVariable("PYROLINKVR_HWENC_MAX_PIXELS");
        if (!string.IsNullOrWhiteSpace(rawPx) && int.TryParse(rawPx.Trim(), out var forcedPx) && forcedPx > 0)
        {
            var clamped = Math.Clamp(forcedPx, 2_500_000, 12_500_000);
            budgetSummary = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"env {clamped / 1e6:F1}Mpx");
            return clamped;
        }
        var rawTier = Environment.GetEnvironmentVariable("PYROLINKVR_HWENC_BUDGET")?.Trim().ToLowerInvariant();
        if (rawTier is "low" or "lowlatency" or "balanced" or "ultra")
        {
            var tierPx = rawTier switch
            {
                "low" or "lowlatency" => 5_200_000,
                "balanced" => 6_200_000,
                _ => 8_000_000,
            };
            budgetSummary = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"preset:{rawTier} {tierPx / 1e6:F1}Mpx");
            return tierPx;
        }
        if (backend is HardwareVideoEncoderBackend hw)
        {
            var hmdCap = FoveatedGeometry.ComputeHeadsetDecodeStereoPixelCap(clientFamily, hw.CodecId, targetFps);
            var capsPx = FoveatedGeometry.ComputeHardwareAutoStereoPixelBudget(
                hw.EncoderEngineCount, hw.SupportsAv1HardwareEncode, hw.IsNvEnc, hw.IsAmf,
                hw.CodecId, targetFps, clientFamily);
            var calibrateEnabled = !string.Equals(
                Environment.GetEnvironmentVariable("PYROLINKVR_HWENC_CALIBRATE"), "0", StringComparison.Ordinal);
            if (calibrateEnabled && eyeWidth >= 256 && eyeHeight >= 256)
            {
                var maxWidth = FoveatedGeometry.ComputeSingleStreamWarpedMaxWidth(hw.CodecId, clientFamily);
                var (probeW, probeH) = FoveatedGeometry.ComputeSingleStreamWarpedStereoExtent(eyeWidth, eyeHeight, hmdCap, maxWidth);
                var srcStereoW = eyeWidth * 2;
                var srcStereoH = eyeHeight;
                // Clamped 5-tap Catmull-Rom already provides crisp foveal reconstruction on PC;
                // keep extra PC pre-encode CAS opt-in via PYROLINKVR_HWENC_PC_CAS=1 to avoid
                // double-sharpening edge shimmer/ringing.
                var pcCasEnv = Environment.GetEnvironmentVariable("PYROLINKVR_HWENC_PC_CAS");
                var probeCas = string.Equals(pcCasEnv, "1", StringComparison.Ordinal) ? 0.18f : 0f;
                if (hw.TryGetOrCalibrateWarmupMedianMs(srcStereoW, srcStereoH, probeW, probeH, targetFps, initialBitrateBps, tenBit, probeCas, out var medMs, out var cached))
                {
                    var calPx = FoveatedGeometry.CalibratePixelBudgetFromWarmupMs(hmdCap, probeW * probeH, medMs, targetFps);
                    var src = cached ? "cached" : "fresh";
                    budgetSummary = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"auto-cal({src} {srcStereoW}x{srcStereoH}->{probeW}x{probeH}={medMs:F1}ms) {calPx / 1e6:F1}Mpx ({clientFamily}@{targetFps}Hz)");
                    return calPx;
                }
            }
            budgetSummary = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"auto-caps {capsPx / 1e6:F1}Mpx (eng={hw.EncoderEngineCount}, av1={(hw.SupportsAv1HardwareEncode ? 1 : 0)}, {clientFamily}@{targetFps}Hz)");
            return capsPx;
        }
        budgetSummary = "default 8.0Mpx";
        return 8_000_000;
    }

    private static int ClampHardwareInterFrameBitrateBps(VideoCodecId codec, double mbps)
    {
        // Cap inter-frame hardware bitrates so switching from 800-1500 Mbps wired PyroWave
        // never saturates mobile MediaCodec hardware decoders (Snapdragon XR2 Gen 2).
        long maxBps = codec switch
        {
            VideoCodecId.H264 => 400_000_000L,
            VideoCodecId.Hevc => 300_000_000L,
            VideoCodecId.Av1  => 200_000_000L,
            _                 => 600_000_000L,
        };
        return (int)Math.Clamp((long)(mbps * 1_000_000.0), 4_000_000L, maxBps);
    }

    private static (int W, int H) CapHardwareViewExtent(int w, int h, int maxPixels)
    {
        var alignedW = Math.Max(64, w & ~7);
        var alignedH = Math.Max(64, h & ~7);
        if ((long)alignedW * alignedH <= maxPixels)
            return (alignedW, alignedH);
        var scale = Math.Sqrt((double)maxPixels / ((long)alignedW * alignedH));
        var cw = Math.Max(64, ((int)Math.Floor(alignedW * scale)) & ~7);
        var ch = Math.Max(64, ((int)Math.Floor(alignedH * scale)) & ~7);
        return (cw, ch);
    }

    private static string FormatHardwareViewSummary(IVideoViewEncoder[]? foveated, IVideoViewEncoder? single)
    {
        if (foveated is { Length: >= 4 } &&
            foveated[0] is HardwareViewEncoder p0 &&
            foveated[1] is HardwareViewEncoder p1 &&
            foveated[2] is HardwareViewEncoder f0 &&
            foveated[3] is HardwareViewEncoder f1)
        {
            if (p0.EncoderInfo == p1.EncoderInfo && p0.EncoderInfo == f0.EncoderInfo && p0.EncoderInfo == f1.EncoderInfo)
                return $"4x {p0.EncoderInfo}";
            return $"p0={p0.EncoderInfo}, p1={p1.EncoderInfo}, f0={f0.EncoderInfo}, f1={f1.EncoderInfo}";
        }
        if (single is HardwareViewEncoder s)
            return s.EncoderInfo;
        return string.Empty;
    }

    private void ApplyPendingCodecSwitch()
    {
        var req = Interlocked.Exchange(ref _pendingCodecSwitchId, -1);
        if (req < 0) return;
        var targetCodec = (VideoCodecId)req;
        if (targetCodec == _backend.CodecId) return;

        double ignoredSendMs = 0.0;
        DrainViewFinish(ref ignoredSendMs);
        DrainHwFinish();
        _vfHybridMode = false;
        _vfHybridHwPeriph = null;
        _hybridPeriphPicSeq = 0;
        _vfHybridFaultMessage = null;
        _vfLastHybridOk = false;

        var prevCodec = _backend.CodecId;
        var wasFoveated = _sessionWantsFoveated || _foveatedEncoders is not null;
        var prevSingleW = _encoder.Width;
        var prevSingleH = _encoder.Height;

        // Release all GPU canvases, fences, and OLD encoder sessions BEFORE creating the new
        // hardware backend. Opening 4 new NVENC sessions while 4 old sessions are still alive
        // hits GeForce's concurrent NVENC session limit and silently drops views onto slow MFTs.
        _canvas?.Dispose();
        _canvas = null;
        _externalFdCanvas?.Dispose();
        _externalFdCanvas = null;
        DisposeZeroCopyCanvases();
        _zeroCopyFence?.Dispose();
        _zeroCopyFence = null;
        _zeroCopyFenceAttempts = 0;
        _lastZeroCopyFenceAttemptTick = 0;
        _consecutiveEncodeFaults = 0;
        Interlocked.Exchange(ref _consecutiveHwFinishFaults, 0);

        if (_foveatedEncoders is not null)
        {
            foreach (var fe in _foveatedEncoders) fe?.Dispose();
            _foveatedEncoders = null;
        }
        else
        {
            _encoder?.Dispose();
        }
        _backend.Dispose();

        (IVideoEncoderBackend Backend, IVideoViewEncoder[]? Foveated, IVideoViewEncoder Single, bool UseYCoCg, bool UseLogQuantCompact1, PyrowaveChromaSubsampling FocusChroma, PyrowaveWavelet FocusWavelet, bool FocusCr, uint FocusBucket) BuildCodecPipeline(VideoCodecId codec)
        {
            IVideoEncoderBackend? b = null;
            IVideoViewEncoder[]? fov = null;
            IVideoViewEncoder? sgl = null;
            try
            {
                var switchAdapterLuid = (_capture as IVrFrameTelemetry)?.AdapterLuid;
                b = VideoEncoderFactory.Create(codec, preferAsyncCompute: true, preferredAdapterLuid: switchAdapterLuid);
                var eyeWidth = Math.Max(2, (_canvasWidth / 2) & ~1);
                var eyeHeight = Math.Max(2, _canvasHeight & ~1);
                var split = _liveViewSplit.Clamped();
                var ycocgEnvEnabled = !string.Equals(
                    Environment.GetEnvironmentVariable("PYROWAVE_YCOCG"), "0", StringComparison.Ordinal);
                var logQuantEnvEnabled = !string.Equals(
                    Environment.GetEnvironmentVariable("PYROWAVE_LOGQUANT_COMPACT1"), "0", StringComparison.Ordinal);
                var pipelineUseYCoCg = ycocgEnvEnabled && _clientSupportsYCoCg &&
                    (codec == VideoCodecId.PyroWave || (codec == VideoCodecId.HybridHevcPyroWave && _clientSupportsHybridFocusYCoCg));
                var pipelineUseLogQuant = logQuantEnvEnabled && _clientSupportsLogQuantCompact1 &&
                    !b.Capabilities.IsInterFrame && b.SupportsLogQuantCompact1;
                var activeFocusChroma = _activeFocusEncoderChroma;
                var activeFocusWavelet = _activeFocusEncoderWavelet;
                var activeFocusCr = _activeConditionalReplenishment;
                var activeFocusBucket = _activeFocusMinRdoBucket;
                if (b is HybridFoveatedEncoderBackend hybridB && _options.Source == FrameSource.Vr && b.SupportsGpuEncoding)
                {
                    var (stereoW, stereoH) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(eyeWidth, eyeHeight, split.PeripheralScale, _clientFamily, _targetFps);
                    var (focusW, focusH) = FoveatedGeometry.ComputeFocusCodedExtent(eyeWidth, eyeHeight, split);
                    bool use444, useCdf97, useCr;
                    double focusQualDb;
                    double initMbps;
                    lock (_settingsLock)
                    {
                        use444 = _focusChroma == PyrowaveChromaSubsampling.Chroma444;
                        useCdf97 = _focusWavelet == PyrowaveWavelet.Cdf97;
                        useCr = _conditionalReplenishmentEnabled;
                        focusQualDb = _focusQualityCeilingDb;
                        initMbps = _configuredBitrateMbps;
                    }
                    var initTotalBps = Math.Clamp((long)(initMbps * 1_000_000.0), 40_000_000L, 4_000_000_000L);
                    var (initPeriphBps, _) = FoveatedGeometry.SplitHybridBitrateBps(initTotalBps, stereoW, stereoH, _targetFps, focusW, focusH);
                    var initFocusBps = (int)Math.Min(initTotalBps, 2_000_000_000L);
                    var useTenBit = ShouldUseTenBitHybridPeriph(hybridB.HevcPeriph);
                    // Use IsFocus: false for Hybrid View 0 so NVENC selects P1 ULL 1pass + multi-engine
                    // split-frame (no Spatial AQ compute pre-pass, no 4-slice overhead).
                    var periphCfg = new VideoViewEncoderConfig(
                        stereoW, stereoH, Chroma444: false, UseCdf97Wavelet: false,
                        UseLogQuantCompact1: false, UseConditionalReplenishment: false,
                        TargetFps: _targetFps, TenBit: useTenBit, InitialBitrateBps: initPeriphBps, IsFocus: false);
                    var focusCfg = new VideoViewEncoderConfig(
                        focusW, focusH, Chroma444: use444, UseCdf97Wavelet: useCdf97,
                        UseLogQuantCompact1: pipelineUseLogQuant,
                        UseConditionalReplenishment: useCr, TargetFps: _targetFps, TenBit: false, InitialBitrateBps: initFocusBps, IsFocus: true);
                    var periphEnc = hybridB.HevcPeriph.CreateViewEncoder(periphCfg);
                    var focusL = hybridB.CreateViewEncoder(focusCfg);
                    var focusR = hybridB.CreateViewEncoder(focusCfg);
                    fov = [periphEnc, null!, focusL, focusR];
                    var initBucket = FoveatedGeometry.ComputeBaseFocusMinRdoBucket(focusQualDb);
                    ApplyVrEfficiencyTuning(focusL, isFocus: true, initBucket);
                    ApplyVrEfficiencyTuning(focusR, isFocus: true, initBucket);
                    var hybridFocusYCoCg = pipelineUseYCoCg && _clientSupportsHybridFocusYCoCg;
                    if (focusL is IPyroWaveViewTuning pwL) pwL.SetYCoCg(hybridFocusYCoCg);
                    if (focusR is IPyroWaveViewTuning pwR) pwR.SetYCoCg(hybridFocusYCoCg);
                    activeFocusChroma = use444 ? PyrowaveChromaSubsampling.Chroma444 : PyrowaveChromaSubsampling.Chroma420;
                    activeFocusWavelet = useCdf97 ? PyrowaveWavelet.Cdf97 : PyrowaveWavelet.Cdf53;
                    activeFocusCr = useCr;
                    activeFocusBucket = initBucket;
                    _lastHybridPeriphMask = null;
                    periphEnc.Warmup();
                    periphEnc.RequestKeyframe();
                    focusL.Warmup();
                    focusR.Warmup();
                    sgl = periphEnc;
                    Console.WriteLine($"  hybrid      periph {stereoW}x{stereoH} HEVC (View 0) + focus {focusW}x{focusH} (x2) PyroWave (Views 2,3) [{FormatHardwareViewSummary(null, periphEnc)}]");
                }
                else if (_options.Source == FrameSource.Vr && b.Capabilities.IsInterFrame)
                {
                    // Single-stream foveation-warped stereo for H.264/HEVC/AV1: 1 NVENC/AMF session
                    // + 1 headset MediaCodec decoder instead of 4, using 100% CBR pool + dual-eye QP map.
                    double initMbps;
                    lock (_settingsLock) initMbps = _configuredBitrateMbps;
                    var initStereoBps = ClampHardwareInterFrameBitrateBps(codec, initMbps);
                    var useTenBit = ShouldUseTenBitHardwareEncode(b);
                    var maxStereoPx = ResolveHardwareSingleStreamPixelBudget(
                        b, eyeWidth, eyeHeight, _targetFps, initStereoBps, useTenBit, _clientFamily, out var budgetNote);
                    var maxStereoW = FoveatedGeometry.ComputeSingleStreamWarpedMaxWidth(codec, _clientFamily);
                    var (stereoW, stereoH) = FoveatedGeometry.ComputeSingleStreamWarpedStereoExtent(eyeWidth, eyeHeight, maxStereoPx, maxStereoW);
                    var warpCfg = new VideoViewEncoderConfig(
                        stereoW, stereoH, Chroma444: false, UseCdf97Wavelet: false,
                        UseLogQuantCompact1: false, UseConditionalReplenishment: false,
                        TargetFps: _targetFps, TenBit: useTenBit,
                        InitialBitrateBps: initStereoBps, IsFocus: true);
                    sgl = b.CreateViewEncoder(warpCfg);
                    if (sgl is HardwareViewEncoder hwWarpInit)
                    {
                        var initRes = FoveatedGeometry.ResolveSingleStreamWarpFromSplit(
                            eyeWidth, eyeHeight, hwWarpInit.Width, hwWarpInit.Height, split, _sessionWantsFoveated);
                        var initAx = 0.5f * (1f - initRes.FoveaX);
                        var initAy = 0.5f * (1f - initRes.FoveaY);
                        hwWarpInit.SetStereoWarpedQpMap(initAx, initAy, initAx, initAy, initRes.FoveaX, initRes.DensityX, initRes.DensityY, maxDelta: -1, foveaFracY: initRes.FoveaY);
                        lock (_settingsLock) _latestFocusStatus = initRes.FocusStatus;
                    }
                    sgl.Warmup();
                    sgl.RequestKeyframe();
                    Console.WriteLine($"  hwcodec     single-stream foveated stereo {stereoW}x{stereoH} ({budgetNote}) [{FormatHardwareViewSummary(null, sgl)}]");
                }
                else if (wasFoveated)
                {
                    var (periphW, periphH) = FoveatedGeometry.ComputePeriphCodedExtent(eyeWidth, eyeHeight, split);
                    var (focusW, focusH) = FoveatedGeometry.ComputeFocusCodedExtent(eyeWidth, eyeHeight, split);
                    bool use444, useCdf97, useCr;
                    double focusQualDb;
                    double initMbps;
                    lock (_settingsLock)
                    {
                        use444 = _focusChroma == PyrowaveChromaSubsampling.Chroma444 && !b.Capabilities.IsInterFrame;
                        useCdf97 = _focusWavelet == PyrowaveWavelet.Cdf97 && !b.Capabilities.IsInterFrame;
                        useCr = _conditionalReplenishmentEnabled && !b.Capabilities.IsInterFrame;
                        focusQualDb = _focusQualityCeilingDb;
                        initMbps = _configuredBitrateMbps;
                    }
                    var (initFocusEyeBps, initPeriphEyeBps) = StreamerScheduling.ComputeHardwareFoveatedEyeBitrates(initMbps);
                    var liveTenBit = ShouldUseTenBitHardwareEncode(b);
                    var periphCfg = new VideoViewEncoderConfig(
                        periphW, periphH, Chroma444: false, UseCdf97Wavelet: false,
                        UseLogQuantCompact1: pipelineUseLogQuant,
                        UseConditionalReplenishment: useCr, TargetFps: _targetFps, TenBit: liveTenBit, InitialBitrateBps: initPeriphEyeBps, IsFocus: false);
                    var focusCfg = new VideoViewEncoderConfig(
                        focusW, focusH, Chroma444: use444, UseCdf97Wavelet: useCdf97,
                        UseLogQuantCompact1: pipelineUseLogQuant,
                        UseConditionalReplenishment: useCr, TargetFps: _targetFps, TenBit: liveTenBit, InitialBitrateBps: initFocusEyeBps, IsFocus: true);
                    fov =
                    [
                        b.CreateViewEncoder(periphCfg),
                        b.CreateViewEncoder(periphCfg),
                        b.CreateViewEncoder(focusCfg),
                        b.CreateViewEncoder(focusCfg),
                    ];
                    var initBucket = FoveatedGeometry.ComputeBaseFocusMinRdoBucket(focusQualDb);
                    ApplyVrEfficiencyTuning(fov[0], isFocus: false);
                    ApplyVrEfficiencyTuning(fov[1], isFocus: false);
                    ApplyVrEfficiencyTuning(fov[2], isFocus: true, initBucket);
                    ApplyVrEfficiencyTuning(fov[3], isFocus: true, initBucket);
                    for (int vi = 0; vi < fov.Length; vi++)
                    {
                        var fe = fov[vi];
                        if (fe is IPyroWaveViewTuning pw) pw.SetYCoCg(pipelineUseYCoCg);
                        if (fe is HardwareViewEncoder hwView)
                        {
                            // Peripheral views spend fewer bits at the outer FOV rim; focus views keep tight center sharpness.
                            hwView.SetFoveatedQpMap(0.5f, 0.5f, vi < 2 ? 0.32f : 0.42f, maxDelta: -1);
                        }
                        fe.Warmup();
                        fe.RequestKeyframe();
                    }
                    activeFocusChroma = use444 ? PyrowaveChromaSubsampling.Chroma444 : PyrowaveChromaSubsampling.Chroma420;
                    activeFocusWavelet = useCdf97 ? PyrowaveWavelet.Cdf97 : PyrowaveWavelet.Cdf53;
                    activeFocusCr = useCr;
                    activeFocusBucket = initBucket;
                    sgl = fov[0];
                }
                else
                {
                    var initSingleBps = ClampHardwareInterFrameBitrateBps(codec, _configuredBitrateMbps);
                    var cfg = new VideoViewEncoderConfig(
                        prevSingleW, prevSingleH,
                        UseLogQuantCompact1: pipelineUseLogQuant,
                        TargetFps: _targetFps, TenBit: ShouldUseTenBitHardwareEncode(b), InitialBitrateBps: initSingleBps);
                    sgl = b.CreateViewEncoder(cfg);
                    if (sgl is IPyroWaveViewTuning pw) pw.SetYCoCg(pipelineUseYCoCg);
                    sgl.Warmup();
                    sgl.RequestKeyframe();
                }
                return (b, fov, sgl, pipelineUseYCoCg, pipelineUseLogQuant, activeFocusChroma, activeFocusWavelet, activeFocusCr, activeFocusBucket);
            }
            catch
            {
                if (fov is not null)
                {
                    foreach (var fe in fov) fe?.Dispose();
                }
                else
                {
                    sgl?.Dispose();
                }
                b?.Dispose();
                throw;
            }
        }

        VideoCodecId activeCodec = targetCodec;
        (IVideoEncoderBackend Backend, IVideoViewEncoder[]? Foveated, IVideoViewEncoder Single, bool UseYCoCg, bool UseLogQuantCompact1, PyrowaveChromaSubsampling FocusChroma, PyrowaveWavelet FocusWavelet, bool FocusCr, uint FocusBucket) created;
        try
        {
            created = BuildCodecPipeline(targetCodec);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  codec       live switch to {targetCodec} failed ({ex.Message}); restoring {prevCodec}");
            try
            {
                activeCodec = prevCodec;
                created = BuildCodecPipeline(prevCodec);
            }
            catch (Exception restoreEx)
            {
                Console.WriteLine($"  codec       restore {prevCodec} failed ({restoreEx.Message}); falling back to PyroWave");
                activeCodec = VideoCodecId.PyroWave;
                created = BuildCodecPipeline(VideoCodecId.PyroWave);
            }
        }

        _backend = created.Backend;
        _device = (created.Backend as PyroWaveEncoderBackend)?.Device
            ?? (created.Backend as HybridFoveatedEncoderBackend)?.Device;
        _foveatedEncoders = created.Foveated;
        _encoder = created.Single;
        _useYCoCg = created.UseYCoCg;
        _useLogQuantCompact1 = created.UseLogQuantCompact1;
        _activeFocusEncoderChroma = created.FocusChroma;
        _activeFocusEncoderWavelet = created.FocusWavelet;
        _activeConditionalReplenishment = created.FocusCr;
        _activeFocusMinRdoBucket = created.FocusBucket;
        _singleStreamHwWarpActive = _options.Source == FrameSource.Vr && _backend.Capabilities.IsInterFrame && _foveatedEncoders is null;
        _lastWarpQpLeftAx = -1f;
        _lastWarpQpFoveaX = -1f;
        _lastWarpQpFoveaY = -1f;
        _hasSentRealFoveatedFrame = false;
        _consecSkipFrames = 0;
        _encodeEmaMs = 0.0;
        _lastFocusEncMs = 0.0;
        _pcGpuOverloaded = false;
        _pcGpuOverloadHoldSec = 0.0;
        _pcGpuRecoveryHoldSec = 0.0;
        if (_backend.Capabilities.IsInterFrame)
        {
            lock (_settingsLock) _motionBitrateScale = 1.0;
        }

        SendCodecControlPacket(activeCodec);
        var hwSummary = FormatHardwareViewSummary(_foveatedEncoders, _encoder);
        var hwSuffix = string.IsNullOrEmpty(hwSummary) ? string.Empty : $" [{hwSummary}]";
        Console.WriteLine($"  codec       live switch -> {_backend.Capabilities.DisplayName} ({_backend.GpuDeviceName ?? "GPU"}){hwSuffix}");
    }

    /// <summary>
    /// The headset's tracking uplink. Poses arrive on the same socket as the handshake, so
    /// this is pumped by <see cref="SendOneFrame"/> and read by the VR bridge.
    /// </summary>
    public TrackingReceiver Tracking => _tracking;

    /// <summary>
    /// Datagrams that arrived on the video socket, whether tracking or not.
    /// </summary>
    /// <remarks>
    /// Separates "nothing arrived" from "arrived but was rejected". A client sending poses to
    /// the handshake port shows zero here, which is a different fault from a key mismatch —
    /// and without this counter both look like "pose none".
    /// </remarks>
    public long TrackingDatagramsSeen { get; private set; }

    /// <summary>Poses handed to the SteamVR driver since the session began.</summary>
    public long PosesPublished { get; private set; }

    private double _poseForwardSumMs;
    private double _poseForwardMaxMs;
    private long _poseForwardReported;

    /// <summary>
    /// Mean and maximum time from a pose arriving on the socket to it reaching the driver,
    /// over the poses published since the last call, then resets.
    /// </summary>
    public (double MeanMs, double MaxMs, long Count) TakePoseForwardStats()
    {
        var count = PosesPublished - _poseForwardReported;
        var result = (count > 0 ? _poseForwardSumMs / count : 0.0, _poseForwardMaxMs, count);
        _poseForwardReported = PosesPublished;
        _poseForwardSumMs = 0;
        _poseForwardMaxMs = 0;
        return result;
    }

    public readonly record struct FeedbackDiagnostics(
        long Count,
        double QDelayMeanMs,
        double QDelayMaxMs,
        long LossFrames,
        long FecRepaired,
        int MaxBurstLoss,
        long AbrCuts,
        double PaceScale,
        double PaceFloor,
        int FecGroupSize,
        double PhaseErrMs,
        uint PhaseSeq,
        double MotionScale,
        double MinRttMs = 0,
        double SmoothedPcWorkMs = 0,
        long ClientRepeats = 0,
        double RxSpanMeanMs = 0,
        double PktGapMaxMs = 0);

    public (PacedUdpSender.DiagnosticsSnapshot Pacer, FeedbackDiagnostics Feedback) TakeDiagnostics()
    {
        var pacer = _pacedSender.TakeDiagnostics();
        FeedbackDiagnostics fb;
        lock (_settingsLock)
        {
            var count = _diagFeedbackCount;
            fb = new FeedbackDiagnostics(
                Count: count,
                QDelayMeanMs: count > 0 ? _diagQDelaySumMs / count : 0.0,
                QDelayMaxMs: _diagQDelayMaxMs,
                LossFrames: _diagLossFrames,
                FecRepaired: _diagFecRepaired,
                MaxBurstLoss: _diagMaxBurstLoss,
                AbrCuts: _diagAbrCuts,
                PaceScale: _paceScale,
                PaceFloor: _paceScaleFloor,
                FecGroupSize: _fecGroupSize,
                PhaseErrMs: _latestPhaseErrMs,
                PhaseSeq: _latestPhaseSeq,
                MotionScale: _motionBitrateScale,
                MinRttMs: _minFeedbackRttMs,
                SmoothedPcWorkMs: _smoothedPcWorkMs,
                ClientRepeats: _diagClientRepeats,
                RxSpanMeanMs: _diagRxSpanCount > 0 ? _diagRxSpanSumMs / _diagRxSpanCount : 0.0,
                PktGapMaxMs: _diagPktGapMaxMs);
            _diagFeedbackCount = 0;
            _diagQDelaySumMs = 0;
            _diagQDelayMaxMs = 0;
            _diagLossFrames = 0;
            _diagFecRepaired = 0;
            _diagMaxBurstLoss = 0;
            _diagAbrCuts = 0;
            _diagClientRepeats = 0;
            _diagRxSpanSumMs = 0;
            _diagRxSpanCount = 0;
            _diagPktGapMaxMs = 0;
        }
        return (pacer, fb);
    }

    /// <summary>Driver frames the capture never read (see <see cref="VrFrameCapture.SkippedFrames"/>).</summary>
    public long DriverFramesSkipped => _capture is IVrFrameTelemetry vr ? vr.SkippedFrames : 0;

    /// <summary>Datagrams that arrived but were not applied as a tracking sample.</summary>
    public long TrackingDatagramsRejected { get; private set; }

    /// <summary>The endpoint video is sent to, and where tracking is expected from.</summary>
    public string ClientEndPoint => _tcpChannel is { } tcp
        ? $"{(tcp.IsLoopbackPeer ? "USB" : "Ethernet")} ({tcp.RemoteEndPoint})"
        : (_isWiredEthernet
            ? $"Ethernet ({(_activeClient ?? _socket.Client.RemoteEndPoint)?.ToString() ?? "(none)"})"
            : (_activeClient ?? _socket.Client.RemoteEndPoint)?.ToString() ?? "(none)");
    public string LocalVideoEndPoint => _socket.Client.LocalEndPoint?.ToString() ?? "(unbound)";

    /// <summary>
    /// Reads every queued datagram and applies any tracking samples. Non-blocking.
    /// </summary>
    /// <remarks>
    /// The socket is connected to the client, so only that peer's datagrams arrive. A
    /// bounded loop keeps a burst from starving the frame loop; anything left is read next
    /// call, and a stale pose is worthless anyway.
    /// </remarks>
    private void PumpTracking()
    {
        lock (_trackingPumpLock)
        {
            DrainAndPublishTrackingLocked();
        }
    }

    private void ProcessTrackingDatagramLocked(int received)
    {
        TrackingDatagramsSeen++;
        if (_tracking.ReceiveClassified(
                _trackingBuffer.AsSpan(0, received),
                NowUs(),
                onPing: _onTrackingPing,
                onAudio: _onTrackingAudio,
                onClientLog: _onTrackingClientLog) == TrackingReceiveResult.Rejected)
        {
            TrackingDatagramsRejected++;
        }
    }

    private void DrainAndPublishTrackingLocked()
    {
        if (_tcpChannel is { } tcpCh)
        {
            if (_tcpControlChannel is { IsClosed: false } tcpCtrl)
            {
                for (var i = 0; i < 256; i++)
                {
                    int received = tcpCtrl.TryReceiveDatagram(_trackingBuffer, timeoutMs: 0);
                    if (received <= 0) break;
                    ProcessTrackingDatagramLocked(received);
                }
            }
            for (var i = 0; i < 256; i++)
            {
                int received = tcpCh.TryReceiveDatagram(_trackingBuffer, timeoutMs: 0);
                if (received <= 0) break;
                ProcessTrackingDatagramLocked(received);
            }
        }
        else
        {
            var socket = _socket.Client;
            for (var i = 0; i < 256; i++)
            {
                if (socket.Available == 0) break;

                int received;
                try
                {
                    received = socket.Receive(_trackingBuffer, SocketFlags.None);
                }
                catch (SocketException)
                {
                    // A connected UDP socket surfaces ICMP port-unreachable as WSAECONNRESET
                    // when the client has gone away. That is not fatal to the stream.
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                if (received <= 0) break;

                ProcessTrackingDatagramLocked(received);
            }
        }

        if (_tracking.TryTakeFeedback(
                out var supDelta, out var dropDelta, out var fbRttMs, out var phaseErrMs,
                out var fecRepairedDelta, out var maxBurstLoss,
                out var clientRepeatsDelta, out var rxSpanMaxMs, out var pktGapMaxMs,
                out var decodeRepeatsDelta, out var gpuDecodeMs, out var pingMinRttMs,
                out var gpuDrawMs, out var waitPeriodRatio))
        {
            var linkRepeatsDelta = clientRepeatsDelta > decodeRepeatsDelta
                ? clientRepeatsDelta - decodeRepeatsDelta
                : 0u;
            var nowTick = Stopwatch.GetTimestamp();
            var elapsedMs = (nowTick - _abrStartedTick) * 1000.0 / Stopwatch.Frequency;
            var lossCount = supDelta + dropDelta;
            var curRejected = _pacedSender.RejectedCount;
            var rejectedDelta = Math.Max(0L, curRejected - _feedbackRejectedReported);
            _feedbackRejectedReported = curRejected;
            var steppedDown = false;
            var activeMbpsAfter = 0.0;
            var qosAction = StreamerScheduling.QosAction.None;
            lock (_settingsLock)
            {
                if (float.IsFinite(phaseErrMs) && MathF.Abs(phaseErrMs) < 100f)
                {
                    _latestPhaseErrMs = phaseErrMs;
                    _latestPhaseSeq++;
                }
                var effFbRttMs = StreamerScheduling.ComputeAdjustedNetworkRttMs(fbRttMs, _smoothedPcWorkMs);
                // Filter single-frame PC game/resize stalls from qDelay so they are not misattributed to router queueing.
                var recentMaxPcWork = _recentMaxPcWorkMs;
                _recentMaxPcWorkMs = 0.0;
                var excessPcStallMs = Math.Max(0.0, recentMaxPcWork - _smoothedPcWorkMs);
                var cleanEffFbRttMs = _minFeedbackRttMs > 0.0
                    ? Math.Max(_minFeedbackRttMs, effFbRttMs - excessPcStallMs)
                    : Math.Max(0.0, effFbRttMs - excessPcStallMs);
                var queueDelay = (cleanEffFbRttMs > 0.0 && _minFeedbackRttMs > 0.0)
                    ? Math.Max(0.0, cleanEffFbRttMs - _minFeedbackRttMs)
                    : 0.0;
                var withinStallCooldown = StreamerScheduling.IsWithinPcStallCooldown(
                    nowTick, Volatile.Read(ref _lastPcStallTick), Stopwatch.Frequency);
                var holdCongestion = StreamerScheduling.ShouldHoldCongestionOnStall(
                    withinStallCooldown, lossCount, fecRepairedDelta, rejectedDelta);
                _paceScale = StreamerScheduling.UpdateAdaptivePaceScale(
                    _paceScale, ref _paceScaleFloor, ref _paceCleanStreak,
                    lossCount, fecRepairedDelta, rejectedDelta, maxBurstLoss,
                    holdCongestion ? 0.0 : queueDelay);
                var nowSec = nowTick / (double)Stopwatch.Frequency;
                if (rxSpanMaxMs > 0f)
                {
                    _emaRxSpanMs = _emaRxSpanMs <= 0.0 ? rxSpanMaxMs : (_emaRxSpanMs * 0.85 + rxSpanMaxMs * 0.15);
                    var excessSpan = Math.Max(0.0, rxSpanMaxMs - _lastPlannedPcPaceMs);
                    _emaExcessSpanMs = _emaExcessSpanMs <= 0.0 ? excessSpan : (_emaExcessSpanMs * 0.80 + excessSpan * 0.20);
                }
                var periodMsFb = 1000.0 / Math.Max(30, _targetFps);
                var meanWireBytesFb = _abrWireFrameCount > 0 ? (double)_abrWireBytesSum / _abrWireFrameCount : 0.0;
                if (meanWireBytesFb > 0.0 && rxSpanMaxMs > 0.5f)
                {
                    _emaDrainBytesPerMs = StreamerScheduling.UpdateEmaDrainBytesPerMs(
                        _emaDrainBytesPerMs, meanWireBytesFb, rxSpanMaxMs);
                }
                if (OperatingSystem.IsWindows() && !IsWiredTransport)
                {
                    qosAction = _wmmQosProber.Step(
                        nowSec, _qosDisabled, queueDelay, periodMsFb, lossCount, holdCongestion, _emaRxSpanMs, rxSpanMaxMs);
                    if (qosAction == StreamerScheduling.QosAction.None && !_wmmQosProber.IsProbing && !_wmmQosProber.InCooldown(nowSec))
                    {
                        qosAction = StreamerScheduling.UpdateQosState(
                            _qosDisabled,
                            ref _qosCongestionStreak,
                            ref _qosCleanStreak,
                            queueDelay,
                            _paceScale,
                            lossCount,
                            fecRepairedDelta,
                            rejectedDelta,
                            holdCongestion);
                    }
                    if (qosAction == StreamerScheduling.QosAction.Release)
                        _qosDisabled = true;
                    else if (qosAction == StreamerScheduling.QosAction.Restore)
                        _qosDisabled = false;
                }

                _fecGroupSize = StreamerScheduling.UpdateFecGroupSize(
                    _fecGroupSize, ref _fecCleanStreak, lossCount, fecRepairedDelta,
                    rejectedDelta, maxBurstLoss);

                if (_rateController is not null && _adaptiveBitrateEnabled)
                {
                    var periodMs = 1000.0 / Math.Max(1, _targetFps);
                    var meanWireBytes = _abrWireFrameCount > 0 ? (double)_abrWireBytesSum / _abrWireFrameCount : 0.0;
                    _abrWireBytesSum = 0;
                    _abrWireFrameCount = 0;
                    var windowActive = _abrCutWindowStartTick > 0 &&
                                       (nowTick - _abrCutWindowStartTick) * 1000.0 / Stopwatch.Frequency <= 30_000.0;
                    if (!windowActive)
                    {
                        _abrCutWindowCount = 0;
                        _abrCutWindowStartTick = 0;
                    }
                    var pcGpuSaturated = _lastValidGameMs > periodMs * 0.85 &&
                                         _lastGameMsSampleTick > 0 &&
                                         (nowTick - _lastGameMsSampleTick) * 1000.0 / Stopwatch.Frequency <= 500.0;
                    var effAirSpanMs = Math.Max(0.0, rxSpanMaxMs - _lastPlannedPcPaceMs * 0.75);
                    // Keep Wi-Fi strictly at 0.65x; relax to 0.85x on Direct USB 3 and wired Ethernet
                    // where wired serialization legitimately spans 7.5-9.0 ms without RF contention.
                    var wiredTransport = IsWiredTransport;
                    var airtimeSatFactor = wiredTransport ? 0.85 : 0.65;
                    var abrAirtimeSat = (effAirSpanMs > periodMs * airtimeSatFactor) || (rxSpanMaxMs > periodMs * 0.85);
                    var abrEffRttMs = StreamerScheduling.ComputeSerializationAdjustedRttMs(
                        cleanEffFbRttMs, _minFeedbackRttMs, lossCount, fecRepairedDelta, abrAirtimeSat,
                        meanWireBytes, _emaDrainBytesPerMs, periodMs);
                    steppedDown = StreamerScheduling.UpdateVrAbrStep(
                        _rateController, ref _minFeedbackRttMs, ref _abrDelayStreak,
                        ref _lastAbrCutTick, nowTick, elapsedMs, (float)abrEffRttMs, lossCount,
                        periodMs, linkRepeatsDelta, rxSpanMaxMs, pktGapMaxMs, withinStallCooldown || pcGpuSaturated,
                        meanWireBytes, pingMinRttMs, repeatedCutsInWindow: _abrCutWindowCount >= 2,
                        lastPlannedPcPaceMs: _lastPlannedPcPaceMs,
                        isWiredTransport: wiredTransport);
                    if (steppedDown)
                    {
                        if (_abrCutWindowCount == 0) _abrCutWindowStartTick = nowTick;
                        _abrCutWindowCount++;
                    }
                    activeMbpsAfter = _rateController.CurrentBps / 1_000_000.0;
                }
                else if (_rateController is not null)
                {
                    _abrWireBytesSum = 0;
                    _abrWireFrameCount = 0;
                    _abrDelayStreak = 0;
                    _abrCutWindowCount = 0;
                    _abrCutWindowStartTick = 0;
                    if (_rateController.CurrentBps < _rateController.MaxBps)
                        _rateController.SetCeilingBps(_rateController.MaxBps);
                    activeMbpsAfter = _rateController.CurrentBps / 1_000_000.0;
                }
                _diagFeedbackCount++;
                _latestFeedbackQDelayMs = queueDelay;
                if (gpuDecodeMs > 0f)
                {
                    _latestGpuDecodeMs = _latestGpuDecodeMs > 0.0
                        ? (_latestGpuDecodeMs * 0.75 + gpuDecodeMs * 0.25)
                        : gpuDecodeMs;
                }
                if (gpuDrawMs > 0f)
                {
                    _latestGpuDrawMs = _latestGpuDrawMs > 0.0
                        ? (_latestGpuDrawMs * 0.75 + gpuDrawMs * 0.25)
                        : gpuDrawMs;
                }
                if (waitPeriodRatio > 0f)
                {
                    _latestWaitPeriodRatio = _latestWaitPeriodRatio * 0.75 + waitPeriodRatio * 0.25;
                }
                _latestDecodeRepeats = decodeRepeatsDelta;
                var curFocusPixels = _foveatedEncoders is not null
                    ? (long)_foveatedEncoders[2].Width * _foveatedEncoders[2].Height
                    : 0L;
                var reqFocusMult = _liveViewSplit.EffectiveFocusMultiplier;
                var curFocusMult = Math.Min(reqFocusMult, _clientGpuGovernor.FocusMultiplierCap);
                var focusIs444 = _activeFocusEncoderChroma == PyrowaveChromaSubsampling.Chroma444;
                var focusIsCdf97 = _activeFocusEncoderWavelet == PyrowaveWavelet.Cdf97;
                if (_headsetGpuGovernorEnabled)
                {
                    _clientGpuOverloaded = _clientGpuGovernor.Step(
                        nowSec, _latestGpuDecodeMs, _latestGpuDrawMs, _latestWaitPeriodRatio, periodMsFb,
                        curFocusPixels, focusIs444, curFocusMult, reqFocusMult, focusIsCdf97);
                    _clientGpuCdf97Overloaded = _clientGpuGovernor.Cdf97Overloaded;
                    switch (_clientGpuGovernor.LastAction)
                    {
                        case StreamerScheduling.ClientGpuGovernorAction.StepDownCdf97:
                            Console.WriteLine($"  gpu gov     headset GPU overloaded on CDF 9/7 (dec={_latestGpuDecodeMs:F1}ms draw={_latestGpuDrawMs:F1}ms wait={_latestWaitPeriodRatio:F2}x); stepping Focus CDF 9/7 -> CDF 5/3");
                            break;
                        case StreamerScheduling.ClientGpuGovernorAction.StepDownChroma444:
                            Console.WriteLine($"  gpu gov     headset GPU overloaded (dec={_latestGpuDecodeMs:F1}ms draw={_latestGpuDrawMs:F1}ms wait={_latestWaitPeriodRatio:F2}x); stepping Focus 4:4:4 -> 4:2:0");
                            break;
                        case StreamerScheduling.ClientGpuGovernorAction.StepDownFocusMultiplier:
                            Volatile.Write(ref _pendingResizeApplyTick, Stopwatch.GetTimestamp() + (long)(0.22 * Stopwatch.Frequency));
                            Console.WriteLine($"  gpu gov     headset GPU overloaded in 4:2:0 (dec={_latestGpuDecodeMs:F1}ms draw={_latestGpuDrawMs:F1}ms wait={_latestWaitPeriodRatio:F2}x); stepping FocusMultiplier -> {_clientGpuGovernor.FocusMultiplierCap:0.00}x");
                            break;
                        case StreamerScheduling.ClientGpuGovernorAction.EscalatePeripheral:
                            Console.WriteLine($"  gpu gov     headset GPU overloaded at FocusMultiplier floor (dec={_latestGpuDecodeMs:F1}ms draw={_latestGpuDrawMs:F1}ms wait={_latestWaitPeriodRatio:F2}x); escalating peripheral scale");
                            break;
                        case StreamerScheduling.ClientGpuGovernorAction.RestoreChroma444:
                            Console.WriteLine("  gpu gov     headset GPU headroom recovered; restoring requested Focus chroma");
                            break;
                        case StreamerScheduling.ClientGpuGovernorAction.RestoreFocusMultiplier:
                            Volatile.Write(ref _pendingResizeApplyTick, Stopwatch.GetTimestamp() + (long)(0.22 * Stopwatch.Frequency));
                            Console.WriteLine($"  gpu gov     headset GPU headroom recovered; restoring FocusMultiplier -> {Math.Min(reqFocusMult, _clientGpuGovernor.FocusMultiplierCap):0.00}x");
                            break;
                        case StreamerScheduling.ClientGpuGovernorAction.ClearPeripheralEscalation:
                            Console.WriteLine("  gpu gov     headset GPU headroom recovered; clearing peripheral escalation");
                            break;
                        case StreamerScheduling.ClientGpuGovernorAction.RestoreCdf97:
                            Console.WriteLine("  gpu gov     headset GPU headroom recovered; restoring requested Focus CDF 9/7 wavelet");
                            break;
                    }
                    StreamerScheduling.UpdateDecodeSaturationLatch(
                        ref _decodeEscalationSteps, ref _decodeCleanHoldSec,
                        _latestGpuDecodeMs, decodeRepeatsDelta, periodMsFb, 0.10, _latestGpuDrawMs);
                }
                else
                {
                    _clientGpuOverloaded = false;
                    _clientGpuCdf97Overloaded = false;
                    _decodeEscalationSteps = 0;
                    _decodeCleanHoldSec = 0.0;
                }
                var recentTurn = _lastTurnActivityTick > 0 &&
                                 (nowTick - _lastTurnActivityTick) * 1000.0 / Stopwatch.Frequency <= 600.0;
                _motionProactiveFloor = StreamerScheduling.UpdateAdaptiveMotionFloor(
                    _motionProactiveFloor,
                    ref _motionCleanStreak,
                    recentTurn,
                    queueDelay,
                    lossCount,
                    linkRepeatsDelta,
                    holdCongestion);
                if (_options.Source == FrameSource.Vr && _tracking.LatestHead is { } fbHead)
                {
                    var fbYaw = StreamerScheduling.ExtractYawRad(
                        fbHead.OrientationX, fbHead.OrientationY, fbHead.OrientationZ, fbHead.OrientationW);
                    _yawRfMap.RecordFeedback(fbYaw, queueDelay, lossCount, linkRepeatsDelta, holdCongestion);
                }
                _diagQDelaySumMs += queueDelay;
                if (queueDelay > _diagQDelayMaxMs) _diagQDelayMaxMs = queueDelay;
                _diagLossFrames += lossCount;
                _diagFecRepaired += fecRepairedDelta;
                if (maxBurstLoss > _diagMaxBurstLoss) _diagMaxBurstLoss = maxBurstLoss;
                if (steppedDown)
                {
                    _diagAbrCuts++;
                    // Cancel any pending dynamic-peripheral upscale hold immediately on an ABR cut
                    // so we never trigger a 30-50 ms peripheral resize UP right as congestion hits.
                    if (_dynamicPeriphHoldSec > 0.0) _dynamicPeriphHoldSec = 0.0;
                }
                _diagClientRepeats += clientRepeatsDelta;
                if (rxSpanMaxMs > 0f)
                {
                    _diagRxSpanSumMs += rxSpanMaxMs;
                    _diagRxSpanCount++;
                }
                if (pktGapMaxMs > _diagPktGapMaxMs) _diagPktGapMaxMs = pktGapMaxMs;
            }
            if (OperatingSystem.IsWindows() && qosAction != StreamerScheduling.QosAction.None)
            {
                var applyLog = false;
                lock (_wireSendLock)
                lock (_settingsLock)
                {
                    if (!_disposed)
                    {
                        if (qosAction == StreamerScheduling.QosAction.Release && _qosDisabled && _socketQos is not null)
                        {
                            _socketQos.Dispose();
                            _socketQos = null;
                            applyLog = true;
                        }
                        else if (qosAction == StreamerScheduling.QosAction.Restore && !_qosDisabled && _socketQos is null)
                        {
                            _socketQos = SocketQos.ApplyVideoDscp(_socket.Client);
                            applyLog = _socketQos is not null;
                            if (!applyLog)
                                _qosDisabled = true;
                        }
                    }
                }
                if (applyLog)
                {
                    Console.WriteLine(qosAction == StreamerScheduling.QosAction.Release
                        ? "  qos         releasing WMM AC_VI flow due to sustained queue delay"
                        : "  qos         restoring WMM AC_VI flow after clean link recovery");
                }
            }
            if (steppedDown && (nowTick - _lastAbrLogTick) > Stopwatch.Frequency)
            {
                _lastAbrLogTick = nowTick;
                var effLogRtt = StreamerScheduling.ComputeAdjustedNetworkRttMs(fbRttMs, _smoothedPcWorkMs);
                var qDelay = effLogRtt > 0.0 ? Math.Max(0.0, effLogRtt - _minFeedbackRttMs) : 0.0;
                Console.WriteLine($"  abr         {activeMbpsAfter:F0} Mbps (delay {qDelay:F1} ms, loss {lossCount} frames)");
            }
        }

        // Publish face/eye updates immediately even if this datagram arrived right after the
        // matching Head PoseFrame (avoid waiting an extra ~12 ms for the next head pose).
        PublishFaceEye(_lastPublishedPoseId);

        // Hand the newest pose to the SteamVR driver, which feeds it to SteamVR so the game
        // renders for the right view. Only in VR mode: a desktop mirror has no driver.
        if (_posePublisher is null) return;
        var head = _tracking.LatestHead;
        if (!head.HasValue || head.Value.PoseId == _lastPublishedPoseId) return;

        float pubPhaseErrMs;
        uint pubPhaseSeq;
        lock (_settingsLock)
        {
            pubPhaseErrMs = _latestPhaseErrMs;
            pubPhaseSeq = _latestPhaseSeq;
        }

        // Forward every received BatteryStatus (including heartbeats) to the pose publisher so
        // the SteamVR driver's staleness timer stays fresh and updates land inside this seqlock.
        var batSeq = _tracking.BatteryStatusSequence;
        if (batSeq != _lastPublishedBatterySeq && _tracking.LatestBatteryStatus is { } batSnap)
        {
            _lastPublishedBatterySeq = batSeq;
            _posePublisher.SetBattery(in batSnap);
            if (!_loggedBatteryArrival)
            {
                _loggedBatteryArrival = true;
                var hmdStr = batSnap.HeadsetPercent <= 100
                    ? $"{batSnap.HeadsetPercent}%{(batSnap.HeadsetCharging ? " (charging)" : "")}"
                    : "unknown";
                Console.WriteLine($"  battery     headset {hmdStr}");
            }
        }

        var s = head.Value;
        // FoV is only meaningful once the headset reported non-zero angles; publishing zeros
        // would make SteamVR render a degenerate projection.
        var fovValid = s.FovRight > s.FovLeft && s.FovUp > s.FovDown;
        if (_posePublisher.Publish(s.PoseId, s.DeviceTimeUs,
                s.PositionX, s.PositionY, s.PositionZ,
                s.OrientationX, s.OrientationY, s.OrientationZ, s.OrientationW,
                s.LinearVelocityX, s.LinearVelocityY, s.LinearVelocityZ,
                s.AngularVelocityX, s.AngularVelocityY, s.AngularVelocityZ,
                s.FovLeft, s.FovRight, s.FovUp, s.FovDown,
                velocityValid: true, fovValid: fovValid,
                fov2Left: s.Fov2Left, fov2Right: s.Fov2Right, fov2Up: s.Fov2Up, fov2Down: s.Fov2Down,
                eyeLeftX: s.EyeLeftX, eyeLeftY: s.EyeLeftY, eyeLeftZ: s.EyeLeftZ,
                eyeRightX: s.EyeRightX, eyeRightY: s.EyeRightY, eyeRightZ: s.EyeRightZ,
                eyesValid: s.EyesValid,
                eyeLeftRotX: s.EyeLeftRotX, eyeLeftRotY: s.EyeLeftRotY,
                eyeLeftRotZ: s.EyeLeftRotZ, eyeLeftRotW: s.EyeLeftRotW,
                eyeRightRotX: s.EyeRightRotX, eyeRightRotY: s.EyeRightRotY,
                eyeRightRotZ: s.EyeRightRotZ, eyeRightRotW: s.EyeRightRotW,
                refreshHz: s.RefreshHz,
                phaseErrMs: pubPhaseErrMs,
                phaseSeq: pubPhaseSeq,
                debugLog: _logLevel == StreamerLogLevel.Debug))
        {
            _lastPublishedPoseId = s.PoseId;
            // How long the pose sat in this process before the driver could see it.
            var forwardMs = Math.Max(0, NowUs() - s.PcRecvTimeUs) / 1000.0;
            PosesPublished++;
            _poseForwardSumMs += forwardMs;
            if (forwardMs > _poseForwardMaxMs) _poseForwardMaxMs = forwardMs;
            // Adopt the headset's own refresh rate. Everything derived from the frame rate —
            // above all the per-frame byte budget — must follow the device, not a constant.
            var hz = (int)Math.Round(s.RefreshHz);
            if (hz >= 50 && hz <= 240 && hz != _targetFps)
            {
                _targetFps = hz;
                Console.WriteLine($"  rate        headset reports {hz} Hz; frame budget now follows it");
            }
        }

        PublishHand(right: false, TrackingSource.LeftController, s.PoseId);
        PublishHand(right: true, TrackingSource.RightController, s.PoseId);
        PumpHaptics();
        PublishFaceEye(s.PoseId);
    }

    public static bool TryScaleHapticAmplitude(float rawAmplitude, int strengthPercent, out float scaledAmplitude)
    {
        var clampedPercent = Math.Clamp(strengthPercent, 0, 200);
        if (clampedPercent == 0 || !float.IsFinite(rawAmplitude) || rawAmplitude <= 0f)
        {
            scaledAmplitude = 0f;
            return false;
        }

        scaledAmplitude = Math.Clamp(rawAmplitude * (clampedPercent / 100f), 0f, 1f);
        return scaledAmplitude > 0f;
    }

    private void PumpHaptics()
    {
        if (_posePublisher is null || _disposed) return;
        var strengthPercent = Volatile.Read(ref _hapticsStrengthPercent);
        for (int hand = 0; hand < 2; hand++)
        {
            if (!_posePublisher.TryPollHapticPulse(hand, ref _hapticSeq[hand], out float dur, out float freq, out float amp))
                continue;
            if (!TryScaleHapticAmplitude(amp, strengthPercent, out float scaledAmp))
                continue;
            var fbb = new Google.FlatBuffers.FlatBufferBuilder(128);
            var src = hand == 0 ? TrackingSource.LeftController : TrackingSource.RightController;
            var hp = HapticPulse.CreateHapticPulse(fbb, src, dur, freq, scaledAmp);
            var msg = ControlMessage.CreateControlMessage(fbb, ControlPayload.HapticPulse, hp.Value);
            fbb.Finish(msg.Value);
            var fbBytes = fbb.SizedByteArray();
            var payload = new byte[4 + fbBytes.Length];
            "PLCM"u8.CopyTo(payload);
            fbBytes.CopyTo(payload.AsSpan(4));
            int wireLen;
            lock (_wireSendLock)
            {
                if (_disposed) return;
                wireLen = _wire.SingleFragmented(payload, PyrolinkVR.Protocol.Channel.Control, _hapticControlFrameIndex++, _hapticDatagram);
            }
            try
            {
                SendControlDatagram(_hapticDatagram.AsSpan(0, wireLen));
            }
            catch
            {
            }
        }
    }

    private static (double X, double Y, double Z, double W) RecombineEyeWithVergence(
        double fx, double fy, double fz, double fw,
        double bx, double by, double bz, double bw,
        double ex, double ey, double ez, double ew)
    {
        var bNorm = bx * bx + by * by + bz * bz + bw * bw;
        var eNorm = ex * ex + ey * ey + ez * ez + ew * ew;
        if (bNorm < 0.25 || eNorm < 0.25) return (fx, fy, fz, fw);
        if (bx * ex + by * ey + bz * ez + bw * ew < 0.0)
        {
            ex = -ex; ey = -ey; ez = -ez; ew = -ew;
        }
        // qRel = conj(qBase) * qEye
        var rx = bw * ex - bx * ew - by * ez + bz * ey;
        var ry = bw * ey + bx * ez - by * ew - bz * ex;
        var rz = bw * ez - bx * ey + by * ex - bz * ew;
        var rw = bw * ew + bx * ex + by * ey + bz * ez;
        // qOut = qFresh * qRel
        var ox = fw * rx + fx * rw + fy * rz - fz * ry;
        var oy = fw * ry - fx * rz + fy * rw + fz * rx;
        var oz = fw * rz + fx * ry - fy * rx + fz * rw;
        var ow = fw * rw - fx * rx - fy * ry - fz * rz;
        var len = Math.Sqrt(ox * ox + oy * oy + oz * oz + ow * ow);
        return len > 1e-6 ? (ox / len, oy / len, oz / len, ow / len) : (fx, fy, fz, fw);
    }

    private void PublishFaceEye(ulong headPoseId)
    {
        if (_options.Source != FrameSource.Vr) return;
        var fe = _tracking.LatestFaceEye;
        if (fe is { } sample && sample.PoseId != _lastPublishedFaceEyePoseId)
        {
            _lastPublishedFaceEyePoseId = sample.PoseId;
            _faceEyePublisher?.PublishRawWirePacket(sample.RawWirePacket360);
            if (!_loggedFaceEye)
            {
                _loggedFaceEye = true;
                Console.WriteLine($"  face/eye    first 'PLFE' sample published (flags=0x{sample.Flags:X}, gaze={sample.HasGaze}, social={sample.HasSocialEyes}, face={sample.HasFace}, open={sample.HasOpenness})");
            }
            if (_oscSender is not null && (sample.HasGaze || sample.HasSocialEyes || sample.HasOpenness))
            {
                Span<float> gazeQ = [sample.GazeX, sample.GazeY, sample.GazeZ, sample.GazeW];
                Span<float> leftQ = [sample.LeftEyeX, sample.LeftEyeY, sample.LeftEyeZ, sample.LeftEyeW];
                Span<float> rightQ = [sample.RightEyeX, sample.RightEyeY, sample.RightEyeZ, sample.RightEyeW];
                _oscSender.SendEyeState(gazeQ, sample.HasSocialEyes, leftQ, rightQ,
                    sample.HasOpenness, sample.LeftBlink, sample.RightBlink);
            }
            return;
        }

        // Mid-pose fresh gaze (or headsets that only send XR_EXT_eye_gaze_interaction via PoseFrame):
        // if a recent PLFE packet exists, patch its gaze quaternion & poseId so PC OpenXR games get
        // 3x-rate gaze updates without losing face blendshapes/openness or sending 360 B PLFE 3x/frame.
        if (_tracking.Latest(TrackingSource.Gaze) is { } gaze && gaze.PoseId != _lastPublishedGazeOnlyPoseId &&
            gaze.PoseId > _lastPublishedFaceEyePoseId &&
            (headPoseId >= gaze.PoseId ? headPoseId - gaze.PoseId : gaze.PoseId - headPoseId) <= 10)
        {
            _lastPublishedGazeOnlyPoseId = gaze.PoseId;
            if (fe is { } baseFe && baseFe.RawWirePacket360.Length >= 360)
            {
                Span<byte> patched = stackalloc byte[360];
                baseFe.RawWirePacket360.AsSpan(0, 360).CopyTo(patched);
                var flags = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(patched.Slice(6, 2)) | 1);
                BinaryPrimitives.WriteUInt16LittleEndian(patched.Slice(6, 2), flags);
                BinaryPrimitives.WriteUInt64LittleEndian(patched.Slice(8, 8), gaze.PoseId);
                BinaryPrimitives.WriteSingleLittleEndian(patched.Slice(16, 4), gaze.OrientationX);
                BinaryPrimitives.WriteSingleLittleEndian(patched.Slice(20, 4), gaze.OrientationY);
                BinaryPrimitives.WriteSingleLittleEndian(patched.Slice(24, 4), gaze.OrientationZ);
                BinaryPrimitives.WriteSingleLittleEndian(patched.Slice(28, 4), gaze.OrientationW);
                if (baseFe.HasSocialEyes && baseFe.HasGaze)
                {
                    var ql = RecombineEyeWithVergence(
                        gaze.OrientationX, gaze.OrientationY, gaze.OrientationZ, gaze.OrientationW,
                        baseFe.GazeX, baseFe.GazeY, baseFe.GazeZ, baseFe.GazeW,
                        baseFe.LeftEyeX, baseFe.LeftEyeY, baseFe.LeftEyeZ, baseFe.LeftEyeW);
                    var qr = RecombineEyeWithVergence(
                        gaze.OrientationX, gaze.OrientationY, gaze.OrientationZ, gaze.OrientationW,
                        baseFe.GazeX, baseFe.GazeY, baseFe.GazeZ, baseFe.GazeW,
                        baseFe.RightEyeX, baseFe.RightEyeY, baseFe.RightEyeZ, baseFe.RightEyeW);
                    BinaryPrimitives.WriteSingleLittleEndian(patched.Slice(32, 4), (float)ql.X);
                    BinaryPrimitives.WriteSingleLittleEndian(patched.Slice(36, 4), (float)ql.Y);
                    BinaryPrimitives.WriteSingleLittleEndian(patched.Slice(40, 4), (float)ql.Z);
                    BinaryPrimitives.WriteSingleLittleEndian(patched.Slice(44, 4), (float)ql.W);
                    BinaryPrimitives.WriteSingleLittleEndian(patched.Slice(48, 4), (float)qr.X);
                    BinaryPrimitives.WriteSingleLittleEndian(patched.Slice(52, 4), (float)qr.Y);
                    BinaryPrimitives.WriteSingleLittleEndian(patched.Slice(56, 4), (float)qr.Z);
                    BinaryPrimitives.WriteSingleLittleEndian(patched.Slice(60, 4), (float)qr.W);
                }
                _faceEyePublisher?.PublishRawWirePacket(patched);
            }
            else
            {
                _faceEyePublisher?.PublishGazeOnly(gaze.PoseId, gaze.OrientationX, gaze.OrientationY, gaze.OrientationZ, gaze.OrientationW);
            }
            if (_oscSender is not null)
            {
                Span<float> gazeQ = [gaze.OrientationX, gaze.OrientationY, gaze.OrientationZ, gaze.OrientationW];
                _oscSender.SendEyeState(gazeQ, false, default, default, false, 0f, 0f);
            }
        }
    }

    private void TrackingLoop()
    {
        try
        {
            _socket.Client.ReceiveTimeout = 25;
        }
        catch
        {
        }
        long lastUnexpectedLogMs = 0;
        while (!_stopTracking && !_disposed)
        {
            try
            {
                var activeTcp = _tcpChannel;
                int received;
                if (activeTcp is not null)
                {
                    if (_tcpControlChannel is { IsClosed: false } ctrlLoop)
                    {
                        received = ctrlLoop.TryReceiveDatagram(_trackingLoopBuffer, timeoutMs: 25);
                        if (received <= 0 && !activeTcp.IsClosed)
                            received = activeTcp.TryReceiveDatagram(_trackingLoopBuffer, timeoutMs: 0);
                    }
                    else
                    {
                        received = activeTcp.TryReceiveDatagram(_trackingLoopBuffer, timeoutMs: 25);
                    }
                }
                else
                {
                    // Poll before Receive so ResumeClient() UDP/TCP hot-swaps never stall or fault.
                    if (!_socket.Client.Poll(25_000, SelectMode.SelectRead))
                        continue;
                    received = _socket.Client.Receive(_trackingLoopBuffer, SocketFlags.None);
                }
                if (activeTcp is not null && received < 0)
                {
                    // Keep TrackingLoop alive across TCP disconnects so ResumeClient() can hot-swap
                    // a fresh USB/Ethernet TCP channel without leaving pose tracking stalled.
                    Thread.Sleep(25);
                    continue;
                }
                if (received > 0)
                {
                    lock (_trackingPumpLock)
                    {
                        TrackingDatagramsSeen++;
                        if (_tracking.ReceiveClassified(
                                _trackingLoopBuffer.AsSpan(0, received),
                                NowUs(),
                                onPing: _onTrackingPing,
                                onAudio: _onTrackingAudio,
                                onClientLog: _onTrackingClientLog) == TrackingReceiveResult.Rejected)
                        {
                            TrackingDatagramsRejected++;
                        }
                        DrainAndPublishTrackingLocked();
                    }
                }
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
            {
                continue;
            }
            catch (SocketException)
            {
                Thread.Sleep(5);
            }
            catch (ObjectDisposedException)
            {
                // Only terminate on shutdown; transient disposals during ResumeClient() hot-swap must keep pumping.
                if (_stopTracking || _disposed) break;
                Thread.Sleep(10);
            }
            catch (Exception ex)
            {
                if (_stopTracking || _disposed) break;
                var nowMs = Environment.TickCount64;
                if (nowMs - lastUnexpectedLogMs >= 5000)
                {
                    lastUnexpectedLogMs = nowMs;
                    Console.WriteLine($"  tracking    loop recovered from {ex.GetType().Name}: {ex.Message}");
                }
                Thread.Sleep(25);
            }
        }
    }

    /// <summary>
    /// Writes one hand's grip/aim poses and buttons into the driver's slot.
    /// </summary>
    /// <remarks>
    /// An absent hand is published as inactive rather than skipped: the driver must be told
    /// the controller went away, or its last pose freezes in mid-air.
    /// </remarks>
    private void PublishHand(bool right, TrackingSource source, ulong poseId)
    {
        if (_posePublisher is null) return;

        var grip = _tracking.Latest(source);
        var aim = _tracking.LatestAim(source);
        var state = _tracking.LatestController(source);
        var g = grip ?? default;
        var a = aim ?? g;

        _posePublisher.PublishController(right, new VrControllerRecord(
            poseId,
            Active: state?.Active ?? false,
            Buttons: state?.Buttons ?? 0,
            g.PositionX, g.PositionY, g.PositionZ,
            g.OrientationX, g.OrientationY, g.OrientationZ, g.OrientationW,
            a.PositionX, a.PositionY, a.PositionZ,
            a.OrientationX, a.OrientationY, a.OrientationZ, a.OrientationW,
            g.LinearVelocityX, g.LinearVelocityY, g.LinearVelocityZ,
            g.AngularVelocityX, g.AngularVelocityY, g.AngularVelocityZ,
            state?.Trigger ?? 0f, state?.Grip ?? 0f,
            state?.ThumbstickX ?? 0f, state?.ThumbstickY ?? 0f));
    }

    /// <summary>Statistics for the most recent window, recomputed each second.</summary>
        /// <param name="GameMs">
        /// SteamVR's own render time for the frame: submit timestamp minus the pose's arrival.
        /// Zero on the desktop path, which has no pose.
        /// </param>
        /// <param name="DriverMs">
        /// The driver's queueing: publish finished minus SteamVR's submit. This is where a
        /// blocking readback shows up, and it is invisible without both timestamps.
        /// </param>
        /// <param name="HandoffMs">
        /// Capture pickup minus the driver's publish: how long the frame waited for this loop.
        /// A large value here means the host loop is the limit, not the GPU.
        /// </param>
    public readonly record struct Stats(
        long Frames,
        long Datagrams,
        long WireBytes,
        double CaptureMs,
            double BlitMs,
            double GetDIBitsMs,
            double ConvertMs,
            double EncodeMs,
            double SendMs,
                int EncodedBytes,
                double GameMs = 0,
                double DriverMs = 0,
                double HandoffMs = 0,
                double PoseAgeCapMs = 0,
                double PoseToSubMs = 0,
                double EncFocusMs = 0,
                int FocusDatagrams = 0,
                int PeriphDatagrams = 0,
                uint WireFrameIndex = 0,
                ulong PoseId = 0,
                bool Skipped = false);

    /// <summary>
        /// Picks a coded size that leaves room for the rest of the frame, from a MEASURED encode cost.
    /// </summary>
    /// <remarks>
    /// <para>
        /// The encode cost varies enormously between machines: an integrated GPU measured ~1.27 ns per
                /// coded pixel at 4K while a high-end desktop GPU reference is ~0.060 ns, a 21× difference. No constant
        /// can serve both — one that fits the slow machine throws away three quarters of the fast
        /// one's resolution for nothing. So with no measurement this returns 1.0 (code everything)
        /// and the caller supplies <paramref name="measuredEncodeMs"/> once it has timed a real
        /// frame at <paramref name="width"/>×<paramref name="height"/>.
        /// </para>
        /// <para>
        /// Cost tracks coded pixel count closely, so a per-pixel figure predicts the scale that
        /// fits. Half the frame period goes to the encode; capture, the hand-off and the send share
        /// the rest, and a pipeline that spends all of it encoding still misses the display deadline.
    /// </para>
    /// </remarks>
    public static double ChooseEncodeScale(int width, int height, int framesPerSecond, bool gpuEncoding,
        double measuredEncodeMs = 0)
    {
        if (!gpuEncoding || width <= 0 || height <= 0 || framesPerSecond <= 0)
            return 1.0;

            // A hardcoded per-pixel cost cannot serve machines as far apart as a high-end desktop GPU
                        // and an integrated one; a constant that fits the slow one caps the fast one at a quarter
            // resolution for no reason. Anonymous probe: full resolution unless the caller has a
            // MEASURED encode time to give us.
            if (measuredEncodeMs <= 0)
                return 1.0;

            // Cost tracks coded pixel count closely, so a measured per-pixel cost predicts the
            // scale that fits. Half the frame period goes to the encode; capture, the hand-off and
            // the send have to fit in the same period.
            var sourcePixels = (double)width * height;
            var nsPerPixel = measuredEncodeMs * 1e6 / sourcePixels;
        var encodeBudgetMs = 0.5 * 1000.0 / framesPerSecond;
        var affordablePixels = encodeBudgetMs * 1e6 / nsPerPixel;
        if (affordablePixels >= sourcePixels)
            return 1.0;

        // Area scales with the square of the linear factor. Snap down to eighths so the
        // coded extent stays stable frame to frame instead of oscillating.
        var linear = Math.Sqrt(affordablePixels / sourcePixels);
        var stepped = Math.Floor(linear * 8.0) / 8.0;
        return Math.Clamp(stepped, 0.25, 1.0);
    }

    private BringUpStreamer(
        StreamerOptions options,
        IScreenCapture capture,
        IVideoEncoderBackend backend,
        IVideoViewEncoder encoder,
        GpuCanvas? canvas,
        SecureSession session,
        DatagramCodec wire,
        UdpClient socket,
        int canvasWidth,
                int canvasHeight,
                int targetFps,
                IVideoViewEncoder[]? foveatedEncoders = null,
                bool clientSupportsSkipFrames = false,
                FramedTcpDatagramChannel? usbTcpChannel = null,
                bool useYCoCg = false,
                int clientMaxImageRectWidth = 0,
                int clientMaxImageRectHeight = 0,
                bool useLogQuantCompact1 = false,
                bool isWiredEthernet = false,
                bool clientSupportsHeaderYCoCg = false,
                ControllerFamily clientFamily = ControllerFamily.Generic,
                bool clientSupportsHybridFocusYCoCg = false,
                bool clientSupportsHybridSkipFrames = false,
                bool? clientSupportsYCoCg = null,
                bool? clientSupportsLogQuantCompact1 = null)
    {
                _onTrackingPing = EchoPing;
        _onTrackingAudio = HandleClientAudio;
        _onTrackingClientLog = HandleClientLogChunk;
        _targetFps = targetFps;
        _clientFamily = clientFamily;
        _clientSupportsSkipFrames = clientSupportsSkipFrames;
        _clientSupportsHeaderYCoCg = clientSupportsHeaderYCoCg;
        _clientSupportsYCoCg = clientSupportsYCoCg ?? useYCoCg;
        _clientSupportsLogQuantCompact1 = clientSupportsLogQuantCompact1 ?? useLogQuantCompact1;
        _clientSupportsHybridFocusYCoCg = clientSupportsHybridFocusYCoCg;
        _clientSupportsHybridSkipFrames = clientSupportsHybridSkipFrames;
        _useYCoCg = useYCoCg;
        _useLogQuantCompact1 = useLogQuantCompact1;
        _clientMaxImageRectWidth = clientMaxImageRectWidth;
        _clientMaxImageRectHeight = clientMaxImageRectHeight;
        _tcpChannel = usbTcpChannel;
        _isWiredEthernet = isWiredEthernet;
        _options = options;
        _capture = capture;
        _backend = backend;
        _device = (backend as PyroWaveEncoderBackend)?.Device
            ?? (backend as HybridFoveatedEncoderBackend)?.Device;
        _encoder = encoder;
        _foveatedEncoders = foveatedEncoders;
        _sessionWantsFoveated = options.FoveatedStreaming && options.Source == FrameSource.Vr && backend.SupportsGpuEncoding;
        _singleStreamHwWarpActive = options.Source == FrameSource.Vr && backend.SupportsGpuEncoding && backend.Capabilities.IsInterFrame && foveatedEncoders is null;
        Volatile.Write(ref _hwWarpModeInt, (int)options.HardwareWarpMode);
        if (_singleStreamHwWarpActive && encoder is HardwareViewEncoder hwCtor)
        {
            var initRes = FoveatedGeometry.ResolveSingleStreamWarpFromSplit(
                Math.Max(2, (canvasWidth / 2) & ~1), Math.Max(2, canvasHeight & ~1),
                hwCtor.Width, hwCtor.Height, _liveViewSplit, _sessionWantsFoveated);
            _latestFocusStatus = initRes.FocusStatus;
        }
        _focusChroma = (backend.SupportsGpuEncoding &&
                        StreamerScheduling.ShouldEnableFocusChroma444(options.Chroma444, options.BitrateMbps))
            ? PyrowaveChromaSubsampling.Chroma444
            : PyrowaveChromaSubsampling.Chroma420;
        _activeFocusEncoderChroma = _focusChroma;
        _focusWavelet = options.FocusCdf97 ? PyrowaveWavelet.Cdf97 : PyrowaveWavelet.Cdf53;
        _activeFocusEncoderWavelet = _focusWavelet;
        _focusQualityCeilingDb = FoveatedGeometry.SanitizeFocusQualityCeilingDb(options.FocusQualityCeilingDb);
        _activeFocusMinRdoBucket = FoveatedGeometry.ComputeBaseFocusMinRdoBucket(_focusQualityCeilingDb);
        if (_foveatedEncoders is not null)
        {
            _warmedEncoderChromas.Add(PyrowaveChromaSubsampling.Chroma420);
            _warmedEncoderChromas.Add(_focusChroma);
        }
        _canvas = canvas;
        _session = session;
        _wire = wire;
        _socket = socket;
        _activeClient = _socket.Client.RemoteEndPoint as IPEndPoint;
        _socketQos = SocketQos.ApplyVideoDscp(_socket.Client);
        _canvasWidth = canvasWidth;
        _canvasHeight = canvasHeight;
        _configuredBitrateMbps = options.BitrateMbps;
        _liveViewSplit = options.EffectiveViewSplit;
        _hudOverlayEnabled = options.ShowHudOverlay;
        _lastClientHudSeq = -1;
        _hudCommandSeq = options.ShowHudOverlay ? (byte)1 : (byte)0;
        _logLevel = options.LogLevel;
        _logCommandSeq = options.LogLevel == StreamerLogLevel.Debug ? (byte)1 : (byte)0;
        _compositorFilter = options.CompositorFilter;
        _clientLumaSharpen = options.ClientLumaSharpen;
        _smoothJitterBuffer = options.SmoothJitterBuffer;
        Volatile.Write(ref _hapticsStrengthPercent, Math.Clamp(options.HapticsStrengthPercent, 0, 200));
        var initialHandMode = HeadsetProfileSettings.SanitizeHandTrackingMode(options.HandTrackingMode);
        Volatile.Write(ref _handTrackingModeInt, (int)initialHandMode);
        _adaptiveBitrateEnabled = options.AdaptiveBitrate;
        _motionBitrateEnabled = options.MotionBitrateScaling;
        _dynamicPeriphEnabled = options.DynamicPeripheralScale;
        _headsetGpuGovernorEnabled = options.HeadsetGpuGovernor;
        _conditionalReplenishmentEnabled = options.ConditionalReplenishment;
        _activeConditionalReplenishment = options.ConditionalReplenishment;
        _dynamicPeriphScale = _liveViewSplit.PeripheralScale;
        _sharpCommandSeq = 1;
        _bgraBuffer = Array.Empty<byte>();
        _pacedSender = new PacedUdpSender(
            (buffer, offset, length) =>
            {
                if (_tcpChannel is { } tcp)
                {
                    tcp.EnqueueSend(buffer.AsSpan(offset, length), isVideo: true);
                    return length;
                }
                return _socket.Client.Send(buffer, offset, length, SocketFlags.None);
            },
            (buffer, offsets, lengths, startIndex, count) =>
            {
                if (_tcpChannel is { } tcp)
                    return tcp.EnqueueSendBatch(buffer, offsets, lengths, startIndex, count, isVideo: true);
                return BatchDatagramSocket.SendConnectedBatch(_socket.Client, buffer, offsets, lengths, startIndex, count);
            },
            OnPacerMessageSizeError);
        _tracking = new TrackingReceiver(wire);
        _tracking.HudStateReported += OnClientHudStateReported;
        if (options.Source == FrameSource.Vr)
        {
            var maxBps = Math.Max(100_000_000.0, options.BitrateMbps * 1_000_000.0);
            _rateController = new RateController
            {
                MaxBps = maxBps,
                MinBps = 100_000_000.0,
                CurrentBps = maxBps,
                DelayThresholdMs = 12.0,
                DecreaseFactor = 0.85,
                AdditiveIncreaseBps = 5_000_000.0,
                IncreaseHoldIntervals = 8,
            };
        }
        _tracking.KeyframeRequested += _ => RequestKeyframeAll();
        _tracking.ClientByeReceived += () =>
        {
            Interlocked.Exchange(ref _clientDisconnected, 1);
            _suppressByeOnDispose = true;
        };
        _posePublisher = options.Source == FrameSource.Vr ? VrPublisherFactory.CreatePose() : null;
        _posePublisher?.SetHapticsStrength(Volatile.Read(ref _hapticsStrengthPercent));
        if (options.Source == FrameSource.Vr)
        {
            _faceEyePublisher = VrPublisherFactory.CreateFaceEye();
            _handTrackingPublisher = VrPublisherFactory.CreateHandTracking();
            _handTrackingPublisher?.SetMode((byte)initialHandMode);
            _handTrackingPublisher?.SetVoidHandColor(HeadsetProfileSettings.SanitizeVoidHandColor(options.VoidHandColor));
            _tracking.SetHandTrackingHandler(packet =>
            {
                if (Volatile.Read(ref _handTrackingModeInt) == (int)HandTrackingMode.Off)
                    return;
                _handTrackingPublisher?.PublishPacket(packet);
                if (!_loggedHandTracking)
                {
                    _loggedHandTracking = true;
                    var rightFlagsOffset = packet.Length == VrHandTrackingPublisher.LegacyWireSize ? 600 : 624;
                    var rFlags = packet.Length > rightFlagsOffset ? packet[rightFlagsOffset] : (byte)0;
                    Console.WriteLine($"  hand track  first 'PLHT' packet published (mode={(HandTrackingMode)packet[6]}, L=0x{packet[24]:X2}, R=0x{rFlags:X2})");
                }
            });
            if (initialHandMode != HandTrackingMode.Off)
                SendHandTrackingControl(initialHandMode);
            _oscSender = new OscFaceEyeSender();
            _trackingThread = new Thread(TrackingLoop)
            {
                IsBackground = true,
                Name = "PyrolinkVR.TrackingPump",
                Priority = ThreadPriority.AboveNormal,
            };
            _trackingThread.Start();
        }
        if (options.EnableAudio)
        {
            _audioOutputMode = options.AudioOutputMode;
            _audioOutputDeviceId = options.AudioOutputDeviceId;
            if (_audioOutputMode != AudioOutputMode.PcOnly)
            {
                _audioCapture = AudioBackendFactory.TryStartCapture(
                    SendAudioChunk, out var audioReason, options.AudioOutputDeviceId, _audioOutputMode);
                Console.WriteLine(_audioCapture is not null
                    ? $"  audio       {AudioFormat.SampleRate} Hz stereo PCM16 via {_audioCapture.Description}"
                    : $"  audio       disabled ({audioReason})");
            }
            else
            {
                Console.WriteLine("  audio       output mode -> pc (headset mic remains independent)");
            }

            _micGainDb = Math.Clamp(options.MicGainDb, -12, 24);
            if (!string.IsNullOrWhiteSpace(options.MicTargetDeviceId))
            {
                _micRenderer = AudioBackendFactory.TryStartRenderer(out var micReason, options.MicTargetDeviceId);
                _micRenderer?.SetGainDb(_micGainDb);
                Console.WriteLine(_micRenderer is not null
                    ? $"  microphone  headset mic -> {_micRenderer.Description} (gain {_micGainDb:+#;-#;0} dB)"
                    : $"  microphone  disabled ({micReason})");
            }
        }
    }

    private void HandleClientAudio(uint chunkSeq, ReadOnlySpan<byte> audioPacket)
    {
        MicAudioStats? logStats = null;
        lock (_audioLock)
        {
            if (_micRenderer is null) return;
            _micRenderer.PushPacket(chunkSeq, audioPacket);
            long nowMs = Environment.TickCount64;
            if (_lastMicLogMs == 0)
            {
                _lastMicLogMs = nowMs;
            }
            else if (nowMs - _lastMicLogMs >= 5000)
            {
                _lastMicLogMs = nowMs;
                logStats = _micRenderer.GetStats();
            }
        }
        if (logStats is { } st)
        {
            Console.WriteLine(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"  mic         rx={st.UniqueRx} dup={st.RedundantRecovered} lost={st.PlcFrames} underrun={st.Underruns} peak={st.PeakDbfs:F1} dBFS"));
        }
    }

    private void SendAudioChunk(ReadOnlySpan<byte> audioPacket)
    {
        if (_disposed) return;
        int wireLen;
        lock (_wireSendLock)
        {
            if (_disposed) return;
            wireLen = _wire.SingleFragmented(audioPacket, PyrolinkVR.Protocol.Channel.Audio, _audioFrameIndex++, _audioDatagram);
        }
        try
        {
            SendControlDatagram(_audioDatagram.AsSpan(0, wireLen));
        }
        catch
        {
            // Ignore transient send errors when session closes.
        }
    }

    /// <summary>
    /// Starts a streamer sending to <paramref name="client"/>.
    /// </summary>
    /// <param name="options">Frame geometry, rate and target port.</param>
    /// <param name="client">Where to send video.</param>
    /// <param name="sessionGuest">
    /// The client's X25519 public key. The streamer generates its own and the caller is
    /// expected to have exchanged them; this is the same key exchange the pairing flow
    /// will do over the network.
    /// </param>
        /// <param name="hostPrivate">This streamer's X25519 private key.</param>
        /// <param name="hostPublic">
        /// This streamer's X25519 public key. Passing the pair in rather than generating it
        /// here matters: the derivation mixes both public keys into the transcript, so a
        /// streamer that invents a keypair the client has never seen derives different keys
        /// and every datagram fails authentication — which presents as a wire-format bug.
        /// </param>
        /// <param name="note">Warnings worth surfacing, e.g. capture fell back to a test pattern.</param>
        public static BringUpStreamer Create(
            StreamerOptions options,
            IPEndPoint client,
            ReadOnlySpan<byte> sessionGuest,
            ReadOnlySpan<byte> hostPrivate,
            ReadOnlySpan<byte> hostPublic,
            out string? note,
            ScreenCaptureSelection? preOpenedSelection = null,
            int videoPayloadSize = DatagramHeader.SafePayloadSize,
            bool clientSupportsSkipFrames = false,
            FramedTcpDatagramChannel? usbTcpChannel = null,
            bool useYCoCg = false,
            int clientMaxImageRectWidth = 0,
            int clientMaxImageRectHeight = 0,
            bool useLogQuantCompact1 = false,
            bool isWiredEthernet = false,
            bool clientSupportsHeaderYCoCg = false,
            ControllerFamily clientFamily = ControllerFamily.Generic,
            bool clientSupportsHybridFocusYCoCg = false,
            bool clientSupportsHybridSkipFrames = false,
            bool? clientSupportsYCoCg = null,
            bool? clientSupportsLogQuantCompact1 = null)
        {
        ArgumentNullException.ThrowIfNull(client);
                                if (options.BitrateMbps <= 0) throw new ArgumentOutOfRangeException(nameof(options), "bitrate must be positive");

                // The target rate comes from the headset, not from a guess: 0 means "adopt the rate the
                        // headset reports with its first pose" (predictedDisplayPeriod). The headset may be set
                        // to 80 Hz while a config or a constant says 90, and pacing at the wrong rate both makes
                        // SteamVR report the wrong refresh rate and skews the bitrate budget.
                        // A fallback keeps the loop alive before the first pose arrives.
                        const int RateUnknownFallback = 90;
                        var targetFps = options.FramesPerSecond > 0 ? options.FramesPerSecond : RateUnknownFallback;

                // Capture: prefer DXGI duplication (no GDI blit), fall back to GDI, then a
                // pattern, and say which happened. The choice and the canvas sizing live in
                // ScreenCaptureFactory so the CLI's --list reports the same thing.
                IScreenCapture capture;
                int canvasWidth, canvasHeight;

                // VR mode takes frames from the SteamVR driver instead of the desktop. It is
                // explicit rather than auto-detected: silently switching a desktop stream to a
                // driver that is not running would look like a broken streamer.
                var selection = preOpenedSelection ?? (options.Source == FrameSource.Vr
                    ? CreateVrSelection()
                    : ScreenCaptureFactory.CreateDesktop());
                capture = selection.Capture;
                canvasWidth = selection.Width;
                canvasHeight = selection.Height;
                note = selection.Note;

                // 4:2:0 needs even extents, and desktops are not always even.
                canvasWidth &= ~1;
                canvasHeight &= ~1;
                if (canvasWidth < 2 || canvasHeight < 2)
                {
                    capture.Dispose();
                    throw new ArgumentOutOfRangeException(nameof(options), $"canvas resolved to {canvasWidth}×{canvasHeight}, which is unusable");
                }

        // Route live GPU encoding onto the Vulkan Async Compute queue (with HIGH global priority
        // on Windows when supported) so heavy VR games on the graphics queue do not stall the encoder.
        var vrAdapterLuid = (capture as IVrFrameTelemetry)?.AdapterLuid;
        var backend = VideoEncoderFactory.Create(options.VideoCodec, preferAsyncCompute: true, preferredAdapterLuid: vrAdapterLuid);
        if (backend.SupportsGpuEncoding)
        {
            Console.WriteLine($"  gpu codec   {backend.GpuDeviceName ?? "Vulkan"} ({backend.Capabilities.ShortName}, AsyncCompute, priority {backend.GlobalComputePriorityName})");
        }
        if (capture is IVrFrameTelemetry vrZeroInit && OperatingSystem.IsLinux())
        {
            var zcOk = vrZeroInit.TryEnableLinuxZeroCopy(backend.SupportsGpuEncoding);
            var zcMsg = zcOk
                ? $"Linux zero-copy ON (semFd={vrZeroInit.LinuxSemaphoreFd})"
                : $"Linux zero-copy OFF (gpu={backend.SupportsGpuEncoding}, sock={VrSharedMemory.LinuxVrTargetSocketPath()})";
            Console.WriteLine($"  vr-zerocopy {zcMsg}");
            note = string.IsNullOrEmpty(selection.Note) ? zcMsg : $"{selection.Note}; {zcMsg}";
        }
        IVideoViewEncoder? encoder = null;
        IVideoViewEncoder[]? foveatedEncoders = null;
        GpuCanvas? canvas = null;
        try
        {
            var useFocus444 = StreamerScheduling.ShouldEnableFocusChroma444(options.Chroma444, options.BitrateMbps);
            var chroma = (backend.SupportsGpuEncoding && useFocus444)
                ? PyrowaveChromaSubsampling.Chroma444
                : PyrowaveChromaSubsampling.Chroma420;
            if (backend is HybridFoveatedEncoderBackend initHybrid && options.Source == FrameSource.Vr && backend.SupportsGpuEncoding)
            {
                var split = options.EffectiveViewSplit;
                var eyeWidth = (canvasWidth / 2) & ~1;
                var eyeHeight = canvasHeight & ~1;
                var (stereoW, stereoH) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(eyeWidth, eyeHeight, split.PeripheralScale, clientFamily, targetFps);
                var (focusW, focusH) = FoveatedGeometry.ComputeFocusCodedExtent(eyeWidth, eyeHeight, split);
                var initTotalBps = Math.Clamp((long)(options.BitrateMbps * 1_000_000.0), 40_000_000L, 4_000_000_000L);
                var (initPeriphBps, _) = FoveatedGeometry.SplitHybridBitrateBps(initTotalBps, stereoW, stereoH, targetFps, focusW, focusH);
                var initFocusBps = (int)Math.Min(initTotalBps, 2_000_000_000L);
                var initTenBit = ShouldUseTenBitHybridPeriph(initHybrid.HevcPeriph);
                var periphCfg = new VideoViewEncoderConfig(stereoW, stereoH, Chroma444: false, UseCdf97Wavelet: false, UseLogQuantCompact1: false, UseConditionalReplenishment: false, TargetFps: targetFps, TenBit: initTenBit, InitialBitrateBps: initPeriphBps, IsFocus: false);
                var focusCfg = new VideoViewEncoderConfig(focusW, focusH, Chroma444: chroma == PyrowaveChromaSubsampling.Chroma444, UseCdf97Wavelet: options.FocusCdf97, UseLogQuantCompact1: useLogQuantCompact1, UseConditionalReplenishment: options.ConditionalReplenishment, TargetFps: targetFps, TenBit: false, InitialBitrateBps: initFocusBps, IsFocus: true);
                var periphEnc = initHybrid.HevcPeriph.CreateViewEncoder(periphCfg);
                var focusL = initHybrid.CreateViewEncoder(focusCfg);
                var focusR = initHybrid.CreateViewEncoder(focusCfg);
                foveatedEncoders = [periphEnc, null!, focusL, focusR];
                var initFocusBucket = FoveatedGeometry.ComputeBaseFocusMinRdoBucket(options.FocusQualityCeilingDb);
                ApplyVrEfficiencyTuning(focusL, isFocus: true, initFocusBucket);
                ApplyVrEfficiencyTuning(focusR, isFocus: true, initFocusBucket);
                var initHybridFocusYCoCg = useYCoCg && clientSupportsHybridFocusYCoCg;
                if (focusL is IPyroWaveViewTuning pwL) pwL.SetYCoCg(initHybridFocusYCoCg);
                if (focusR is IPyroWaveViewTuning pwR) pwR.SetYCoCg(initHybridFocusYCoCg);
                periphEnc.Warmup();
                periphEnc.RequestKeyframe();
                focusL.Warmup();
                focusR.Warmup();
                Console.WriteLine($"  hybrid      periph {stereoW}x{stereoH} HEVC (View 0) + focus {focusW}x{focusH} (x2) PyroWave (Views 2,3) [{FormatHardwareViewSummary(null, periphEnc)}]");
                encoder = periphEnc;
            }
            else if (options.Source == FrameSource.Vr && backend.SupportsGpuEncoding && backend.Capabilities.IsInterFrame)
            {
                var eyeWidth = (canvasWidth / 2) & ~1;
                var eyeHeight = canvasHeight & ~1;
                var initStereoBps = ClampHardwareInterFrameBitrateBps(backend.CodecId, options.BitrateMbps);
                var useTenBit = ShouldUseTenBitHardwareEncode(backend);
                var maxStereoPx = ResolveHardwareSingleStreamPixelBudget(
                    backend, eyeWidth, eyeHeight, targetFps, initStereoBps, useTenBit, clientFamily, out var budgetNote);
                var maxStereoW = FoveatedGeometry.ComputeSingleStreamWarpedMaxWidth(backend.CodecId, clientFamily);
                var (stereoW, stereoH) = FoveatedGeometry.ComputeSingleStreamWarpedStereoExtent(eyeWidth, eyeHeight, maxStereoPx, maxStereoW);
                var warpCfg = new VideoViewEncoderConfig(
                    stereoW, stereoH, Chroma444: false, UseCdf97Wavelet: false,
                    UseLogQuantCompact1: false, UseConditionalReplenishment: false,
                    TargetFps: targetFps, TenBit: useTenBit,
                    InitialBitrateBps: initStereoBps, IsFocus: true);
                encoder = backend.CreateViewEncoder(warpCfg);
                if (encoder is HardwareViewEncoder hwWarpInit)
                {
                    var initRes = FoveatedGeometry.ResolveSingleStreamWarpFromSplit(
                        eyeWidth, eyeHeight, hwWarpInit.Width, hwWarpInit.Height, options.EffectiveViewSplit, options.FoveatedStreaming);
                    var initAx = 0.5f * (1f - initRes.FoveaX);
                    var initAy = 0.5f * (1f - initRes.FoveaY);
                    hwWarpInit.SetStereoWarpedQpMap(initAx, initAy, initAx, initAy, initRes.FoveaX, initRes.DensityX, initRes.DensityY, maxDelta: -1, foveaFracY: initRes.FoveaY);
                }
                encoder.Warmup();
                Console.WriteLine($"  hwcodec     single-stream foveated stereo {stereoW}x{stereoH} ({budgetNote}) [{FormatHardwareViewSummary(null, encoder)}]");
            }
            else if (options.FoveatedStreaming && options.Source == FrameSource.Vr && backend.SupportsGpuEncoding)
            {
                var split = options.EffectiveViewSplit;
                var eyeWidth = (canvasWidth / 2) & ~1;
                var eyeHeight = canvasHeight & ~1;
                var (periphW, periphH) = FoveatedGeometry.ComputePeriphCodedExtent(eyeWidth, eyeHeight, split);
                var (focusW, focusH) = FoveatedGeometry.ComputeFocusCodedExtent(eyeWidth, eyeHeight, split);
                Console.WriteLine(
                    $"  foveated    periph {periphW}x{periphH} (x2) + focus {focusW}x{focusH} (x2) from {eyeWidth}x{eyeHeight}/eye ({(chroma == PyrowaveChromaSubsampling.Chroma444 ? "focus 4:4:4, periph 4:2:0" : "4:2:0")})");
                var (initFocusEyeBps, initPeriphEyeBps) = StreamerScheduling.ComputeHardwareFoveatedEyeBitrates(options.BitrateMbps);
                var initTenBit = ShouldUseTenBitHardwareEncode(backend);
                var periphCfg = new VideoViewEncoderConfig(periphW, periphH, Chroma444: false, UseCdf97Wavelet: false, UseLogQuantCompact1: useLogQuantCompact1, UseConditionalReplenishment: options.ConditionalReplenishment, TargetFps: targetFps, TenBit: initTenBit, InitialBitrateBps: initPeriphEyeBps, IsFocus: false);
                var focusCfg = new VideoViewEncoderConfig(focusW, focusH, Chroma444: chroma == PyrowaveChromaSubsampling.Chroma444, UseCdf97Wavelet: options.FocusCdf97, UseLogQuantCompact1: useLogQuantCompact1, UseConditionalReplenishment: options.ConditionalReplenishment, TargetFps: targetFps, TenBit: initTenBit, InitialBitrateBps: initFocusEyeBps, IsFocus: true);
                foveatedEncoders =
                [
                    backend.CreateViewEncoder(periphCfg),
                    backend.CreateViewEncoder(periphCfg),
                    backend.CreateViewEncoder(focusCfg),
                    backend.CreateViewEncoder(focusCfg),
                ];
                var initFocusBucket = FoveatedGeometry.ComputeBaseFocusMinRdoBucket(options.FocusQualityCeilingDb);
                ApplyVrEfficiencyTuning(foveatedEncoders[0], isFocus: false);
                ApplyVrEfficiencyTuning(foveatedEncoders[1], isFocus: false);
                ApplyVrEfficiencyTuning(foveatedEncoders[2], isFocus: true, initFocusBucket);
                ApplyVrEfficiencyTuning(foveatedEncoders[3], isFocus: true, initFocusBucket);
                for (int vi = 0; vi < foveatedEncoders.Length; vi++)
                {
                    var fe = foveatedEncoders[vi];
                    if (fe is IPyroWaveViewTuning pw) pw.SetYCoCg(useYCoCg);
                    if (fe is HardwareViewEncoder hwView)
                    {
                        hwView.SetFoveatedQpMap(0.5f, 0.5f, vi < 2 ? 0.32f : 0.42f, maxDelta: -1);
                    }
                    fe.Warmup();
                }
                var hwInitSummary = FormatHardwareViewSummary(foveatedEncoders, null);
                if (!string.IsNullOrEmpty(hwInitSummary))
                    Console.WriteLine($"  hwcodec     foveated views ready [{hwInitSummary}]");
                encoder = foveatedEncoders[0];
            }
            else
            {
                var scale = options.EncodeScale > 0
                    ? options.EncodeScale
                    : ChooseEncodeScale(canvasWidth, canvasHeight, targetFps,
                                        backend.SupportsGpuEncoding);
                var codedWidth = Math.Max(2, (int)(canvasWidth * scale) & ~1);
                var codedHeight = Math.Max(2, (int)(canvasHeight * scale) & ~1);
                if (codedWidth != canvasWidth || codedHeight != canvasHeight)
                {
                    Console.WriteLine(
                        $"  coded       {codedWidth}x{codedHeight} (scale {scale:0.##} of {canvasWidth}x{canvasHeight}; " +
                        "GPU convert+scale in one pass)");
                }
                var initSingleBps = ClampHardwareInterFrameBitrateBps(backend.CodecId, options.BitrateMbps);
                var singleCfg = new VideoViewEncoderConfig(codedWidth, codedHeight, Chroma444: chroma == PyrowaveChromaSubsampling.Chroma444, UseCdf97Wavelet: false, UseLogQuantCompact1: useLogQuantCompact1, TargetFps: targetFps, TenBit: ShouldUseTenBitHardwareEncode(backend), InitialBitrateBps: initSingleBps);
                encoder = backend.CreateViewEncoder(singleCfg);
                if (encoder is IPyroWaveViewTuning pwSingle) pwSingle.SetYCoCg(useYCoCg);
                if (backend.SupportsGpuEncoding)
                    encoder.Warmup();
            }

            // A resident canvas is only useful when the same size arrives every frame. The
            // bring-up converts on the CPU, so it encodes through the plane path and does
            // not need one; keeping this branch documents where the zero-copy upload goes.
            _ = canvas;

            var keys = SessionCrypto.DeriveKeys(hostPrivate, sessionGuest, hostPublic, sessionId: 1, SessionRole.Streamer);
                        var session = new SecureSession(keys, sessionId: 1);

            var socket = new UdpClient(AddressFamily.InterNetwork)
            {
                EnableBroadcast = false,
            };
            socket.Client.DontFragment = true;
            socket.Client.SendTimeout = 25;
            socket.Client.ReceiveBufferSize = Math.Max(socket.Client.ReceiveBufferSize, 4 * 1024 * 1024);
            // A ONE-FRAME send buffer, not 1 MB: a single encoded frame at the VR canvas is ~2 MB, so a
            // buffer smaller than a frame cannot hold a frame's burst and the tail of it is dropped in
            // the kernel before it ever reaches the wire. That is what "frame N not ready (2083324
            // bytes)" on the client means — fragments are missing, not late. Still bounded, so a stalled
            // link cannot queue arbitrary latency: the encoder is capped at one frame's worth.
            socket.Client.SendBufferSize = ComputeSocketSendBufferBytes(options.BitrateMbps, targetFps);
            if (usbTcpChannel is not null)
            {
                // Keep ADB loopback SO_SNDBUF capped at 1 MB; only grow user-space video queue cap.
                usbTcpChannel.EnsureVideoQueueCapBytes(
                    FramedTcpDatagramChannel.ComputeVideoQueueCapBytes(options.BitrateMbps, targetFps));
            }
            socket.Connect(client);

            var effectivePayloadSize = usbTcpChannel is not null
                ? DatagramHeader.MaxFramedTcpPayloadSize
                : Math.Clamp(videoPayloadSize, DatagramHeader.SafePayloadSize, DatagramHeader.MaxPayloadSize);
            var streamer = new BringUpStreamer(
                options, capture, backend, encoder, canvas, session,
                            new DatagramCodec(session, effectivePayloadSize, allowLargeFramedPayload: usbTcpChannel is not null),
                            socket, canvasWidth, canvasHeight, targetFps, foveatedEncoders,
                            clientSupportsSkipFrames, usbTcpChannel, useYCoCg,
                            clientMaxImageRectWidth, clientMaxImageRectHeight, useLogQuantCompact1, isWiredEthernet, clientSupportsHeaderYCoCg, clientFamily, clientSupportsHybridFocusYCoCg, clientSupportsHybridSkipFrames, clientSupportsYCoCg, clientSupportsLogQuantCompact1);

            backend = null!;
            encoder = null;
            foveatedEncoders = null;
            return streamer;
        }
        catch
        {
            if (foveatedEncoders is not null)
            {
                foreach (var fe in foveatedEncoders) fe?.Dispose();
            }
            else
            {
                encoder?.Dispose();
            }
            canvas?.Dispose();
            backend.Dispose();
            capture.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Captures, converts and sends one frame. Returns null when no frame was available.
    /// </summary>
    public Stats? SendOneFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ApplyPendingCodecSwitch();
        if (_backend.CodecId != VideoCodecId.PyroWave)
        {
            if (!_sentInitialCodecControl)
            {
                _sentInitialCodecControl = true;
                SendCodecControlPacket(_backend.CodecId);
            }
            else if (_frameIndex == 15 || _frameIndex == 45)
            {
                // Re-send with the same seq so a client that already switched ignores it,
                // while a client still finishing startup handshakes never misses initial CODC.
                SendSmallControlPacket(_codecControlPayload, _codecControlDatagram);
            }
        }

        // Drain tracking on the capture thread only when the dedicated reader thread is absent.
        if (_trackingThread is null)
            PumpTracking();

        var captureStart = Stopwatch.GetTimestamp();
        // In VR mode, wait up to one display period on the driver's frame-ready event so we
        // pick up each published frame immediately instead of polling out of phase.
        var captureTimeoutMs = _capture is IVrFrameTelemetry { IsVr: true } ? Math.Max(1, 1000 / Math.Max(1, _targetFps)) : 0;
        var frame = _capture.TryCapture(captureTimeoutMs);
        if (frame is null) return null;
        var captureMs = Elapsed(captureStart);
                // Which pose this image was rendered for. Only the VR capture knows; a desktop mirror
                // has no pose, so it keeps the frame ordinal and the client presents at the live pose.
                double gameMs = 0, driverMs = 0, handoffMs = 0, poseAgeCapMs = 0, poseToSubMs = 0;
                bool isDriverDuplicate = false;
                if (_capture is IVrFrameTelemetry vrCapture)
                {
                    _framePoseId = vrCapture.LastPoseId;
                    isDriverDuplicate = vrCapture.LastIsDuplicate;
                    _latestReportedGameEyeW = vrCapture.LastActiveGameEyeWidth;
                    _latestReportedGameEyeH = vrCapture.LastActiveGameEyeHeight;
                    long poseRecvUs = 0;
                    if (vrCapture.LastPoseId != 0 &&
                        _tracking.TryGetHeadRecvTimeUs(vrCapture.LastPoseId, out var matchedRecvUs))
                    {
                        poseRecvUs = matchedRecvUs;
                    }
                    else if (_tracking.LatestHead is { } latestPose && latestPose.PcRecvTimeUs > 0)
                    {
                        poseRecvUs = latestPose.PcRecvTimeUs;
                    }
                    if (poseRecvUs > 0)
                    {
                        poseAgeCapMs = Math.Clamp((NowUs() - poseRecvUs) / 1000.0, 0.0, 1500.0);
                        if (vrCapture.LastSubmitTimeUs > 0 && (long)vrCapture.LastSubmitTimeUs >= poseRecvUs)
                        {
                            poseToSubMs = Math.Clamp(((long)vrCapture.LastSubmitTimeUs - poseRecvUs) / 1000.0, 0.0, 500.0);
                        }
                    }
                    // Stage times, all on the PC's steady clock. The driver stamps when SteamVR
                    // submitted the eyes and when it finished publishing; the pose carries when it
                    // arrived from the headset. Together these separate the game's render time from
                    // the driver's queueing and from this loop's pickup delay -- without them a slow
                    // stream can only be guessed at.
                    // Prefer SteamVR's actual application GPU render timing reported by the driver
                    // (matching tools like fpsVR). Only fall back to pose-arrival -> SubmitLayer
                    // wall time when driver frame timings are unavailable, because wall time also
                    // includes VSync and running-start queueing slack.
                    var framePeriodMs = 1000.0 / Math.Max(30, _targetFps);
                    if (double.IsFinite(poseToSubMs) && poseToSubMs >= 0.0 && poseToSubMs < 250.0)
                    {
                        _smoothedPoseToSubMs = _smoothedPoseToSubMs <= 0.0
                            ? poseToSubMs
                            : (_smoothedPoseToSubMs * 0.85) + (poseToSubMs * 0.15);
                    }
                    var isFullRatePresents = vrCapture.LastIsFullRatePresents;
                    var resolvedGameMs = StreamerScheduling.ResolveEffectiveGameMs(
                        vrCapture.LastHasGameGpuMs, vrCapture.LastGameGpuMs, poseToSubMs, framePeriodMs, isFullRatePresents);
                    if (resolvedGameMs > 0.0 || vrCapture.LastHasGameGpuMs)
                    {
                        gameMs = resolvedGameMs;
                        _lastValidGameMs = gameMs;
                        _lastGameMsSampleTick = Stopwatch.GetTimestamp();
                    }
                    else if (vrCapture.LastSubmitTimeUs > 0 && poseRecvUs > 0)
                    {
                        var deltaUs = (long)vrCapture.LastSubmitTimeUs - poseRecvUs;
                        if (deltaUs > 250_000 && _lastGameMsSampleTick > 0 &&
                            (Stopwatch.GetTimestamp() - _lastGameMsSampleTick) * 1000.0 / Stopwatch.Frequency < 1000.0)
                        {
                            gameMs = _lastValidGameMs;
                        }
                    }
                    if (gameMs > framePeriodMs * 1.5 || poseAgeCapMs > 200.0 || (!isFullRatePresents && poseAgeCapMs > framePeriodMs * 2.0))
                    {
                        Volatile.Write(ref _lastPcStallTick, Stopwatch.GetTimestamp());
                    }
                    if (vrCapture.LastRenderTimeUs > 0 && vrCapture.LastSubmitTimeUs > 0)
                    {
                        driverMs = Math.Max(0, (long)vrCapture.LastRenderTimeUs - (long)vrCapture.LastSubmitTimeUs) / 1000.0;
                    }
                    if (vrCapture.LastRenderTimeUs > 0)
                    {
                        handoffMs = Math.Max(0, NowUs() - (long)vrCapture.LastRenderTimeUs) / 1000.0;
                    }
                }

        using (frame)
        {
            var (sourceWidth, sourceHeight) = (frame.Width, frame.Height);
            var nowMotionTick = Stopwatch.GetTimestamp();
            var dtSec = _lastMotionTick > 0
                ? Math.Clamp((nowMotionTick - _lastMotionTick) / (double)Stopwatch.Frequency, 0.002, 0.05)
                : 1.0 / Math.Max(30, _targetFps);
            _lastMotionTick = nowMotionTick;

            var rawReprojMode = Volatile.Read(ref _reprojectionModeInt);
            var activeReprojMode = rawReprojMode >= 0 ? (MotionReprojectionMode)rawReprojMode : _options.MotionReprojectionMode;
            var wasHalfRateLocked = _halfRateController.IsHalfRateLocked;
            var rawReprojBackend = Volatile.Read(ref _reprojectionBackendInt);
            var activeReprojBackend = rawReprojBackend >= 0 ? (ReprojectionBackend)rawReprojBackend : _options.ReprojectionBackend;
            var halfRateLocked = _options.Source == FrameSource.Vr &&
                _halfRateController.Update(activeReprojMode, _targetFps, gameMs, dtSec);
            if (halfRateLocked != wasHalfRateLocked)
            {
                _lastHalfRateSendTick = 0;
                SendReprojectionControl(halfRateLocked, activeReprojBackend);
                Console.WriteLine(halfRateLocked
                    ? $"  half-rate   engaged {_targetFps / 2} FPS lock ({_targetFps} Hz, game {gameMs:0.0} ms, backend={activeReprojBackend}) -> 1.4x bits/frame"
                    : $"  half-rate   disengaged -> full {_targetFps} FPS");
            }
            if (halfRateLocked)
            {
                var displayPeriodMs = 1000.0 / Math.Max(30, _targetFps);
                var sinceHalfRateMs = _lastHalfRateSendTick > 0
                    ? (nowMotionTick - _lastHalfRateSendTick) * 1000.0 / Stopwatch.Frequency
                    : double.PositiveInfinity;
                // Gate at 1.50x display period (e.g. 18.75 ms @ 80 Hz) so a 60 FPS game
                // (16.6 ms) drops 1 frame and snaps cleanly to 2:1 without skipping to 33 ms.
                if (sinceHalfRateMs < displayPeriodMs * 1.50)
                {
                    return null;
                }
                _lastHalfRateSendTick = nowMotionTick;
            }

            double angSpeedRadPerSec = 0.0;
            double headYawRad = 0.0;
            double headYawVelRadPerSec = 0.0;
            var hasMotionHead = false;
            if (_options.Source == FrameSource.Vr && _tracking.LatestHead is { } motionHead)
            {
                hasMotionHead = true;
                angSpeedRadPerSec = Math.Sqrt(
                    (double)motionHead.AngularVelocityX * motionHead.AngularVelocityX +
                    (double)motionHead.AngularVelocityY * motionHead.AngularVelocityY +
                    (double)motionHead.AngularVelocityZ * motionHead.AngularVelocityZ);
                headYawRad = StreamerScheduling.ExtractYawRad(
                    motionHead.OrientationX, motionHead.OrientationY, motionHead.OrientationZ, motionHead.OrientationW);
                headYawVelRadPerSec = motionHead.AngularVelocityY;
            }

            double activeMbps;
            double baseMbpsSnapshot;
            double frameMotionScale;
            ViewSplitSettings split;
            lock (_settingsLock)
            {
                var baseMbps = _rateController is not null ? (_rateController.CurrentBps / 1_000_000.0) : _configuredBitrateMbps;
                baseMbpsSnapshot = baseMbps;
                if (ShouldApplyMotionBitrateScaling(_adaptiveBitrateEnabled, _motionBitrateEnabled, _options.Source == FrameSource.Vr, _backend.Capabilities.IsInterFrame))
                {
                    if (angSpeedRadPerSec > StreamerScheduling.MotionDeadzoneRadPerSec)
                        _lastTurnActivityTick = nowMotionTick;
                    var effectiveFloor = StreamerScheduling.ComputePressureMotionFloor(
                        _motionProactiveFloor, _latestFeedbackQDelayMs);
                    var sectorScale = hasMotionHead
                        ? _yawRfMap.ComputeSectorScale(headYawRad, headYawVelRadPerSec)
                        : 1.0;
                    _motionBitrateScale = StreamerScheduling.UpdateMotionBitrateScale(
                        _motionBitrateScale, angSpeedRadPerSec, dtSec, effectiveFloor, sectorScale);
                    activeMbps = ComputeEffectiveBitrateMbps(baseMbps, _configuredBitrateMbps, _motionBitrateScale);
                }
                else
                {
                    _motionBitrateScale = 1.0;
                    activeMbps = baseMbps;
                }
                frameMotionScale = _motionBitrateScale;
                split = _liveViewSplit;
            }
            int frameFecGroupSize;
            lock (_settingsLock) frameFecGroupSize = IsWiredTransport ? 0 : _fecGroupSize;
            // Reserve honest wire headroom for 64 B headers + active view-aware FEC parity (0% / ~12.5% / ~20%).
            var fecHeadroom = _foveatedEncoders is not null
                ? StreamerScheduling.ComputeFecWireHeadroom(frameFecGroupSize)
                : 0.956;
            // Cap half-rate per-frame budget at 1.40x full-rate frame size so single frames
            // don't bloat to ~900 KB and stretch Wi-Fi rx_span / qDelay.
            // Also apply +/-3% per-frame slew hysteresis so motion-scale & ABR drift do not
            // pump QScale/bitplane truncation frame-to-frame (reduces peripheral shimmering).
            var fullRateFrameBytes = activeMbps * 1_000_000.0 * fecHeadroom / 8.0 / Math.Max(1, _targetFps);
            var rawBudgetBytes = halfRateLocked ? fullRateFrameBytes * 1.40 : fullRateFrameBytes;
            if (_smoothedBudgetBytes <= 0.0 || halfRateLocked != wasHalfRateLocked)
            {
                _smoothedBudgetBytes = rawBudgetBytes;
            }
            else
            {
                var minStep = _smoothedBudgetBytes * 0.97;
                var maxStep = _smoothedBudgetBytes * 1.03;
                _smoothedBudgetBytes = Math.Clamp(rawBudgetBytes, minStep, maxStep);
            }
            var budgetBytes = (long)_smoothedBudgetBytes;
            var cap = (int)Math.Min(budgetBytes, int.MaxValue);

            double convertMs;
            double encodeMs;
            double sendMs = 0;
            EncodedFrame? encoded = null;
            int streamedFoveatedDatagrams = -1;
            long totalEncodedBytes = 0;

            var zeroCopySlot = (_capture is IVrFrameTelemetry { LastIsZeroCopy: true } vrZero && _backend.SupportsGpuEncoding)
                ? vrZero.LastZeroCopySlot
                : -1;
            var zeroCopyFenceVal = (_capture is IVrFrameTelemetry { LastIsZeroCopy: true } vrZeroF)
                ? vrZeroF.LastFenceValue
                : 0UL;
            if (_backend is HardwareVideoEncoderBackend)
            {
                return SendHardwareEncodedFrame(
                    frame, sourceWidth, sourceHeight, zeroCopySlot, zeroCopyFenceVal,
                    cap, activeMbps, frameFecGroupSize,
                    captureMs, gameMs, driverMs, handoffMs, poseAgeCapMs, poseToSubMs);
            }
            if (zeroCopySlot >= 0 && zeroCopyFenceVal > 0 && _zeroCopyFence is null && _device is not null)
            {
                var nowFenceTick = Stopwatch.GetTimestamp();
                if (ShouldRetryZeroCopyFenceImport(_zeroCopyFenceAttempts, _lastZeroCopyFenceAttemptTick, nowFenceTick))
                {
                    _zeroCopyFenceAttempts++;
                    _lastZeroCopyFenceAttemptTick = nowFenceTick;
                    if (OperatingSystem.IsWindows())
                    {
                        _zeroCopyFence = _device.TryImportD3D11Fence(VrZeroCopy.FenceHandleName);
                    }
                    else if (OperatingSystem.IsLinux() && _capture is IVrFrameTelemetry { LinuxSemaphoreFd: >= 0 } vrSem)
                    {
                        _zeroCopyFence = _device.TryImportOpaqueFdSemaphore(vrSem.LinuxSemaphoreFd);
                    }
                    if (_zeroCopyFence is not null && _zeroCopyFenceAttempts > 1)
                    {
                        Console.WriteLine($"  zero-copy   imported shared fence on retry attempt {_zeroCopyFenceAttempts}/{MaxZeroCopyFenceAttempts}");
                    }
                }
            }
            GpuCanvas? activeGpuCanvas = null;
            if (zeroCopySlot >= 0 && zeroCopySlot < VrZeroCopy.TargetHandleNames.Length && OperatingSystem.IsWindows() && _device is not null)
            {
                var importStart = Stopwatch.GetTimestamp();
                _zeroCopyCanvases ??= new GpuCanvas?[VrZeroCopy.TargetHandleNames.Length];
                _zeroCopyHandleNames ??= new string?[VrZeroCopy.TargetHandleNames.Length];
                var handleName = VrZeroCopy.TargetHandleNames[zeroCopySlot];
                var existing = _zeroCopyCanvases[zeroCopySlot];
                if (existing is null
                    || !string.Equals(_zeroCopyHandleNames[zeroCopySlot], handleName, StringComparison.Ordinal)
                    || existing.Width != sourceWidth
                    || existing.Height != sourceHeight)
                {
                    // Drain any in-flight GPU finish worker before disposing a cached slot canvas.
                    if (existing is not null && _viewFinishPending)
                    {
                        try { double ignored = 0.0; DrainViewFinish(ref ignored); } catch { }
                    }
                    existing?.Dispose();
                    _zeroCopyCanvases[zeroCopySlot] = null;
                    _zeroCopyHandleNames[zeroCopySlot] = null;
                    existing = null;
                    try
                    {
                        var expectedLuid = (_capture as IVrFrameTelemetry)?.AdapterLuid;
                        existing = GpuCanvas.ImportD3D11Texture(
                            _device, sourceWidth, sourceHeight, handleName,
                            sourceIsSrgb: false,
                            expectedAdapterLuid: expectedLuid);
                        _zeroCopyCanvases[zeroCopySlot] = existing;
                        _zeroCopyHandleNames[zeroCopySlot] = handleName;
                        if (_zeroCopyImportFailures > 0)
                        {
                            Console.WriteLine($"  zero-copy   D3D11 import recovered on slot {zeroCopySlot} ({sourceWidth}x{sourceHeight}) after {_zeroCopyImportFailures} failure(s)");
                            _zeroCopyImportFailures = 0;
                        }
                    }
                    catch (Exception ex) when (ex is PyrowaveException or PlatformNotSupportedException or ArgumentException)
                    {
                        // MSFS 2024 or an OpenXR API layer can transiently recreate/resize D3D11 swapchain
                        // textures or spike VRAM during VR entry. Evict the slot and fall back to CPU upload
                        // (or drop the frame within a bounded fault threshold) instead of crashing the stream.
                        _zeroCopyCanvases[zeroCopySlot]?.Dispose();
                        _zeroCopyCanvases[zeroCopySlot] = null;
                        _zeroCopyHandleNames[zeroCopySlot] = null;
                        existing = null;
                        _zeroCopyImportFailures++;
                        if (_zeroCopyImportFailures <= 3 || (_zeroCopyImportFailures % 60) == 0)
                        {
                            Console.WriteLine(
                                $"  zero-copy   D3D11 import failed on slot {zeroCopySlot} ({sourceWidth}x{sourceHeight}, " +
                                $"count={_zeroCopyImportFailures}): {ex.Message}; " +
                                (frame.Codec is not null ? "falling back to CPU upload" : "dropping GPU-only frame"));
                        }
                        if (frame.Codec is null)
                        {
                            _consecutiveEncodeFaults++;
                            if (ShouldFaultAfterConsecutiveErrors(_consecutiveEncodeFaults))
                                throw;
                            Thread.Sleep(15);
                            return null;
                        }
                    }
                }
                convertMs = Elapsed(importStart);
                activeGpuCanvas = existing;
            }
            else if (zeroCopySlot >= 0 && zeroCopySlot < VrZeroCopy.TargetHandleNames.Length
                     && OperatingSystem.IsLinux() && frame.ExternalFd is { Fd: >= 0 } vrLinuxFd && !_linuxDmaBufDisabled && _device is not null)
            {
                var importStart = Stopwatch.GetTimestamp();
                _zeroCopyCanvases ??= new GpuCanvas?[VrZeroCopy.TargetHandleNames.Length];
                var existing = _zeroCopyCanvases[zeroCopySlot];
                if (existing is null || existing.Width != sourceWidth || existing.Height != sourceHeight)
                {
                    try
                    {
                        existing?.Dispose();
                        existing = GpuCanvas.ImportLinuxFdTexture(
                            _device,
                            sourceWidth,
                            sourceHeight,
                            vrLinuxFd.Fd,
                            vrLinuxFd.IsDmaBuf,
                            vrLinuxFd.DrmModifier,
                            vrLinuxFd.Offset,
                            vrLinuxFd.RowPitch,
                            vrLinuxFd.IsRgbOrder,
                            vrLinuxFd.SourceIsSrgb,
                            acquireFence: _zeroCopyFence,
                            acquireFenceValue: zeroCopyFenceVal);
                        _zeroCopyCanvases[zeroCopySlot] = existing;
                    }
                    catch (Exception ex) when (ex is PyrowaveException or PlatformNotSupportedException)
                    {
                        _zeroCopyCanvases[zeroCopySlot]?.Dispose();
                        _zeroCopyCanvases[zeroCopySlot] = null;
                        existing = null;
                        _linuxDmaBufDisabled = true;
                        if (_capture is IVrFrameTelemetry vrZeroDisable)
                            _ = vrZeroDisable.TryEnableLinuxZeroCopy(false);
                        Console.WriteLine($"  vr-zerocopy linux FD import disabled ({ex.Message}); falling back to CPU upload");
                        if (frame.Codec is null)
                            return null;
                    }
                }
                convertMs = Elapsed(importStart);
                activeGpuCanvas = existing;
            }
            else if (zeroCopySlot < 0 && OperatingSystem.IsLinux()
                     && frame.ExternalFd is { Fd: >= 0 } desktopLinuxFd
                     && _device is { SupportsGpuEncoding: true } && !_linuxDmaBufDisabled)
            {
                var importStart = Stopwatch.GetTimestamp();
                try
                {
                    _externalFdCanvas?.Dispose();
                    _externalFdCanvas = null;
                    _externalFdCanvas = GpuCanvas.ImportLinuxFdTexture(
                        _device,
                        sourceWidth,
                        sourceHeight,
                        desktopLinuxFd.Fd,
                        desktopLinuxFd.IsDmaBuf,
                        desktopLinuxFd.DrmModifier,
                        desktopLinuxFd.Offset,
                        desktopLinuxFd.RowPitch,
                        desktopLinuxFd.IsRgbOrder,
                        desktopLinuxFd.SourceIsSrgb);
                    activeGpuCanvas = _externalFdCanvas;
                }
                catch (Exception ex) when (frame.Codec is not null && ex is PyrowaveException or PlatformNotSupportedException)
                {
                    _externalFdCanvas?.Dispose();
                    _externalFdCanvas = null;
                    _linuxDmaBufDisabled = true;
                    Console.WriteLine($"  capture     linux DMA-BUF import disabled ({ex.Message}); using CPU upload");
                }
                convertMs = Elapsed(importStart);
            }
            else
            {
                convertMs = 0;
            }

            if (activeGpuCanvas is null)
            {
                if (frame.Codec is null)
                {
                    throw new InvalidOperationException(
                        "the capture backend returned a GPU-only frame, but GPU encoding is not available on the codec device");
                }

                var source = frame.Codec;
                if (_device is { SupportsGpuEncoding: true })
                {
                    var uploadStart = Stopwatch.GetTimestamp();
                    if (_canvas is null)
                    {
                        _canvas = GpuCanvas.UploadBgra(_device, sourceWidth, sourceHeight, source);
                    }
                    else if (_canvas.Width == sourceWidth && _canvas.Height == sourceHeight)
                    {
                        _canvas.UpdateRgb(source, bgra: false);
                    }
                    else
                    {
                        _canvas.Dispose();
                        _canvas = GpuCanvas.UploadBgra(_device, sourceWidth, sourceHeight, source);
                    }
                    convertMs = Elapsed(uploadStart);
                    activeGpuCanvas = _canvas;
                }
                else
                {
                    _planes ??= [new byte[_canvasWidth * _canvasHeight], new byte[_canvasWidth * _canvasHeight / 2]];

                    var convertStart = Stopwatch.GetTimestamp();
                    BgraToNv12Converter.Convert(
                        source, sourceWidth, sourceHeight,
                        _planes[0], _planes[1],
                        _canvasWidth, _canvasHeight);
                    convertMs = Elapsed(convertStart);

                    var encodeStart = Stopwatch.GetTimestamp();
                    encoded = _encoder.Encode(_planes[0], _planes[1], cap, _wire.PayloadSize);
                    encodeMs = Elapsed(encodeStart);
                    totalEncodedBytes = encoded.TotalBytes;
                    var cpuSendStart = Stopwatch.GetTimestamp();
                    var cpuDatagrams = Send(encoded);
                    var cpuSendMs = Elapsed(cpuSendStart);
                    var cpuWireBytes = totalEncodedBytes + (long)cpuDatagrams * (DatagramHeader.Size + SessionCrypto.TagSize);
                    MaybeSendTelemetryStat(gameMs, convertMs + encodeMs, activeMbps,
                        poseAgeCapMs > 0.0 ? (poseAgeCapMs + convertMs + encodeMs) : (gameMs + driverMs + handoffMs + convertMs + encodeMs),
                        cpuWireBytes);
                    _frameIndex++;
                    return new Stats(
                        Frames: 1,
                        Datagrams: cpuDatagrams,
                        WireBytes: cpuWireBytes,
                        CaptureMs: captureMs,
                        BlitMs: _capture.BlitMs,
                        GetDIBitsMs: _capture.ReadbackMs,
                        ConvertMs: convertMs,
                        EncodeMs: encodeMs,
                        SendMs: cpuSendMs,
                        EncodedBytes: (int)totalEncodedBytes,
                        GameMs: gameMs,
                        DriverMs: driverMs,
                        HandoffMs: handoffMs,
                        PoseAgeCapMs: poseAgeCapMs,
                        PoseToSubMs: poseToSubMs,
                        WireFrameIndex: _lastWireFrameIndex,
                        PoseId: _framePoseId);
                }
            }

            double encFocusMs = 0;
            int focusDatagrams = 0, periphDatagrams = 0;
            try
            {
            if (_backend is HybridFoveatedEncoderBackend hybridBackend
                && _foveatedEncoders is { Length: >= 4 }
                && _foveatedEncoders[0] is HardwareViewEncoder hwHybridPeriph
                && _foveatedEncoders[2] is not null
                && _foveatedEncoders[3] is not null
                && activeGpuCanvas is not null)
            {
                return SendHybridFoveatedFrame(
                    hybridBackend, hwHybridPeriph, _foveatedEncoders[2], _foveatedEncoders[3],
                    frame, sourceWidth, sourceHeight, zeroCopySlot, zeroCopyFenceVal,
                    activeGpuCanvas, cap, activeMbps, frameFecGroupSize, isDriverDuplicate,
                    captureMs, convertMs, gameMs, driverMs, handoffMs, poseAgeCapMs, poseToSubMs);
            }
            if (_foveatedEncoders is not null && activeGpuCanvas is not null)
            {
                var encodeStart = Stopwatch.GetTimestamp();
                // Wait only until frame N-1's GPU fence + CPU packetize have released all 4 encoders;
                // frame N-1's peripheral FEC/crypto/UDP send continues in parallel while frame N
                // latches gaze, configures ROI, and submits GPU encode into the alternate payload slot.
                WaitEncodersFree();

                static (double X, double Y) ToNdc(double tx, double ty, float fl, float fr, float fu, float fd)
                {
                    var l = Math.Tan(fl);
                    var r = Math.Tan(fr);
                    var d = Math.Tan(fd);
                    var u = Math.Tan(fu);
                    if (r - l <= 1e-4 || u - d <= 1e-4) return (0.0, 0.0);
                    return (2.0 * (tx - l) / (r - l) - 1.0, 2.0 * (ty - d) / (u - d) - 1.0);
                }
                static (double X, double Y, double Z) RotateQuat(
                    double qx, double qy, double qz, double qw, double vx, double vy, double vz)
                {
                    var tx = 2.0 * (qy * vz - qz * vy);
                    var ty = 2.0 * (qz * vx - qx * vz);
                    var tz = 2.0 * (qx * vy - qy * vx);
                    return (
                        vx + qw * tx + (qy * tz - qz * ty),
                        vy + qw * ty + (qz * tx - qx * tz),
                        vz + qw * tz + (qx * ty - qy * tx));
                }
                static (double X, double Y, double Z) QuatForward(double qx, double qy, double qz, double qw) =>
                    (-2.0 * (qx * qz + qw * qy),
                     -2.0 * (qy * qz - qw * qx),
                     -(1.0 - 2.0 * (qx * qx + qy * qy)));
                static (double X, double Y, double Z) ToEyeLocalDir(
                    double dx, double dy, double dz,
                    TrackingReceiver.Sample headSample, bool rightEye)
                {
                    if (!headSample.EyesValid) return (dx, dy, dz);
                    var ex = (double)(rightEye ? headSample.EyeRightRotX : headSample.EyeLeftRotX);
                    var ey = (double)(rightEye ? headSample.EyeRightRotY : headSample.EyeLeftRotY);
                    var ez = (double)(rightEye ? headSample.EyeRightRotZ : headSample.EyeLeftRotZ);
                    var ew = (double)(rightEye ? headSample.EyeRightRotW : headSample.EyeLeftRotW);
                    if (ex * ex + ey * ey + ez * ez + ew * ew < 0.25) return (dx, dy, dz);
                    // Rotate head-space ray into world (head_rot * dir), then into eye-local (inv(eye_rot) * world_dir).
                    var w = RotateQuat(headSample.OrientationX, headSample.OrientationY, headSample.OrientationZ, headSample.OrientationW, dx, dy, dz);
                    return RotateQuat(-ex, -ey, -ez, ew, w.X, w.Y, w.Z);
                }
                double? gazeXL = null, gazeYL = null, gazeXR = null, gazeYR = null;
                double staticXL = 0.0, staticYL = 0.0, staticXR = 0.0, staticYR = 0.0;
                var latestHead = _tracking.LatestHead;
                bool hasLiveGaze = false;
                bool usedPerEyeGaze = false;
                long gazeRecvTimeUs = 0;
                static bool PoseWithinWindow(ulong a, ulong b) => (a >= b ? a - b : b - a) <= 10;
                if (latestHead is { } head)
                {
                    if (head.FovRight - head.FovLeft > 1e-4f && head.FovUp - head.FovDown > 1e-4f)
                    {
                        // Center static focus on straight-ahead optical axis (nasal binocular overlap)
                        // rather than texture center (0,0), which is shifted outward on canted/asymmetric optics.
                        var sdl = ToEyeLocalDir(0.0, 0.0, -1.0, head, rightEye: false);
                        var sdr = ToEyeLocalDir(0.0, 0.0, -1.0, head, rightEye: true);
                        var stxL = sdl.Z < -0.05 ? sdl.X / -sdl.Z : 0.0;
                        var styL = sdl.Z < -0.05 ? sdl.Y / -sdl.Z : 0.0;
                        var stxR = sdr.Z < -0.05 ? sdr.X / -sdr.Z : 0.0;
                        var styR = sdr.Z < -0.05 ? sdr.Y / -sdr.Z : 0.0;
                        (staticXL, staticYL) = ToNdc(stxL, styL, head.FovLeft, head.FovRight, head.FovUp, head.FovDown);
                        var useRightFovS = head.Fov2Right - head.Fov2Left > 1e-4f && head.Fov2Up - head.Fov2Down > 1e-4f;
                        (staticXR, staticYR) = useRightFovS
                            ? ToNdc(stxR, styR, head.Fov2Left, head.Fov2Right, head.Fov2Up, head.Fov2Down)
                            : ToNdc(stxR, styR, head.FovLeft, head.FovRight, head.FovUp, head.FovDown);
                    }

                    var sampleGaze = _tracking.Latest(TrackingSource.Gaze);
                    var faceEyeGaze = _tracking.LatestFaceEye;
                    bool haveSample = sampleGaze is { } sg && PoseWithinWindow(head.PoseId, sg.PoseId);
                    bool haveFace = faceEyeGaze is { HasGaze: true } fe && PoseWithinWindow(head.PoseId, fe.PoseId);
                    bool haveSocial = faceEyeGaze is { HasSocialEyes: true } feS && PoseWithinWindow(head.PoseId, feS.PoseId);

                    double? lqx = null, lqy = null, lqz = null, lqw = null;
                    double? rqx = null, rqy = null, rqz = null, rqw = null;
                    // Prefer per-eye social rays when available and at least as fresh as PoseFrame gaze
                    // so near-field vergence stays centered on each eye's true fovea.
                    if (haveSocial && (!haveSample || faceEyeGaze!.Value.PoseId >= sampleGaze!.Value.PoseId))
                    {
                        var fev = faceEyeGaze!.Value;
                        lqx = fev.LeftEyeX; lqy = fev.LeftEyeY; lqz = fev.LeftEyeZ; lqw = fev.LeftEyeW;
                        rqx = fev.RightEyeX; rqy = fev.RightEyeY; rqz = fev.RightEyeZ; rqw = fev.RightEyeW;
                        gazeRecvTimeUs = fev.PcRecvTimeUs;
                        usedPerEyeGaze = true;
                    }
                    else if (haveSample && (!haveFace || sampleGaze!.Value.PoseId >= faceEyeGaze!.Value.PoseId))
                    {
                        var sgv = sampleGaze!.Value;
                        gazeRecvTimeUs = sgv.PcRecvTimeUs;
                        // Recombine 3x fresh mid-pose direction with 1x PLFE per-eye vergence offset
                        // so both eyes get 3x freshness AND accurate near-field vergence.
                        if (haveSocial && haveFace)
                        {
                            var fev = faceEyeGaze!.Value;
                            var ql = RecombineEyeWithVergence(
                                sgv.OrientationX, sgv.OrientationY, sgv.OrientationZ, sgv.OrientationW,
                                fev.GazeX, fev.GazeY, fev.GazeZ, fev.GazeW,
                                fev.LeftEyeX, fev.LeftEyeY, fev.LeftEyeZ, fev.LeftEyeW);
                            var qr = RecombineEyeWithVergence(
                                sgv.OrientationX, sgv.OrientationY, sgv.OrientationZ, sgv.OrientationW,
                                fev.GazeX, fev.GazeY, fev.GazeZ, fev.GazeW,
                                fev.RightEyeX, fev.RightEyeY, fev.RightEyeZ, fev.RightEyeW);
                            lqx = ql.X; lqy = ql.Y; lqz = ql.Z; lqw = ql.W;
                            rqx = qr.X; rqy = qr.Y; rqz = qr.Z; rqw = qr.W;
                            usedPerEyeGaze = true;
                        }
                        else
                        {
                            lqx = rqx = sgv.OrientationX; lqy = rqy = sgv.OrientationY;
                            lqz = rqz = sgv.OrientationZ; lqw = rqw = sgv.OrientationW;
                        }
                    }
                    else if (haveFace)
                    {
                        var fev = faceEyeGaze!.Value;
                        lqx = rqx = fev.GazeX; lqy = rqy = fev.GazeY;
                        lqz = rqz = fev.GazeZ; lqw = rqw = fev.GazeW;
                        gazeRecvTimeUs = fev.PcRecvTimeUs;
                    }

                    // 1. Per-eye openness handling (for headsets that report HasOpenness, e.g. Quest Pro):
                    //    If only one eye is squinting/closed, mirror the clean open eye instead of dropping gaze.
                    const float SingleEyeSquintThreshold = 0.55f;
                    bool hasFreshOpenness =
                        faceEyeGaze is { HasOpenness: true } feBlinkCheck &&
                        PoseWithinWindow(head.PoseId, feBlinkCheck.PoseId);
                    bool leftLidOccluded = hasFreshOpenness && faceEyeGaze!.Value.LeftBlink > SingleEyeSquintThreshold;
                    bool rightLidOccluded = hasFreshOpenness && faceEyeGaze!.Value.RightBlink > SingleEyeSquintThreshold;

                    if (leftLidOccluded && !rightLidOccluded && rqx.HasValue && rqy.HasValue && rqz.HasValue && rqw.HasValue)
                    {
                        lqx = rqx; lqy = rqy; lqz = rqz; lqw = rqw;
                    }
                    else if (rightLidOccluded && !leftLidOccluded && lqx.HasValue && lqy.HasValue && lqz.HasValue && lqw.HasValue)
                    {
                        rqx = lqx; rqy = lqy; rqz = lqz; rqw = lqw;
                    }

                    bool eyelidClosing =
                        (leftLidOccluded && rightLidOccluded) ||
                        (leftLidOccluded && !rqx.HasValue) ||
                        (rightLidOccluded && !lqx.HasValue);

                    if (!eyelidClosing &&
                        lqx is { } lx && lqy is { } ly && lqz is { } lz && lqw is { } lw &&
                        rqx is { } rx && rqy is { } ry && rqz is { } rz && rqw is { } rw)
                    {
                        var dirL = QuatForward(lx, ly, lz, lw);
                        var dirR = usedPerEyeGaze ? QuatForward(rx, ry, rz, rw) : dirL;
                        if (dirL.Z < -0.05 && dirR.Z < -0.05)
                        {
                            hasLiveGaze = true;
                            var dl = ToEyeLocalDir(dirL.X, dirL.Y, dirL.Z, head, rightEye: false);
                            var dr = ToEyeLocalDir(dirR.X, dirR.Y, dirR.Z, head, rightEye: true);
                            var tanXL = dl.Z < -0.05 ? dl.X / -dl.Z : dirL.X / -dirL.Z;
                            var tanYL = dl.Z < -0.05 ? dl.Y / -dl.Z : dirL.Y / -dirL.Z;
                            var tanXR = dr.Z < -0.05 ? dr.X / -dr.Z : dirR.X / -dirR.Z;
                            var tanYR = dr.Z < -0.05 ? dr.Y / -dr.Z : dirR.Y / -dirR.Z;
                            (gazeXL, gazeYL) = ToNdc(tanXL, tanYL, head.FovLeft, head.FovRight, head.FovUp, head.FovDown);
                            var useRightFov = head.Fov2Right - head.Fov2Left > 1e-4f && head.Fov2Up - head.Fov2Down > 1e-4f;
                            (gazeXR, gazeYR) = useRightFov
                                ? ToNdc(tanXR, tanYR, head.Fov2Left, head.Fov2Right, head.Fov2Up, head.Fov2Down)
                                : ToNdc(tanXR, tanYR, head.FovLeft, head.FovRight, head.FovUp, head.FovDown);

                            // 2. Binocular vertical-divergence squint guard (works on ALL headsets, including open=False):
                            //    Healthy human eyes are vertically yoked; if one eye suddenly droops > 0.12 NDC away
                            //    from the other, mirror the eye closer to the previous stabilized vertical gaze.
                            if (usedPerEyeGaze &&
                                gazeXL is { } glx && gazeYL is { } gly &&
                                gazeXR is { } grx && gazeYR is { } gry &&
                                Math.Abs(gly - gry) > 0.12)
                            {
                                var refY = _focusStabilizer.HasState ? _focusStabilizer.CenterY : 0.0;
                                if (Math.Abs(gly - refY) <= Math.Abs(gry - refY))
                                {
                                    gazeXR = glx;
                                    gazeYR = gly;
                                }
                                else
                                {
                                    gazeXL = grx;
                                    gazeYL = gry;
                                }
                            }
                        }
                    }
                }

                bool gpuGovEnabled;
                lock (_settingsLock) gpuGovEnabled = _headsetGpuGovernorEnabled;
                bool fastLinearPeriph;
                if (gpuGovEnabled)
                {
                    var wasPcGpuOverloaded = _pcGpuOverloaded;
                    fastLinearPeriph = StreamerScheduling.UpdatePcGpuLoadState(
                        _lastFocusEncMs, gameMs, Math.Max(30, _targetFps), dtSec,
                        ref _encodeEmaMs, ref _pcGpuOverloadHoldSec, ref _pcGpuRecoveryHoldSec, ref _pcGpuOverloaded);
                    if (_pcGpuOverloaded != wasPcGpuOverloaded)
                    {
                        Console.WriteLine(_pcGpuOverloaded
                            ? $"  gpu load    PC GPU overloaded (encEMA {_encodeEmaMs:0.0} ms, game {gameMs:0.0} ms) -> fast-linear periph & 4:2:0 focus"
                            : $"  gpu load    PC GPU recovered (encEMA {_encodeEmaMs:0.0} ms) -> restoring quality scaler & focus chroma");
                    }
                }
                else
                {
                    fastLinearPeriph = false;
                    _pcGpuOverloaded = false;
                    _pcGpuOverloadHoldSec = 0.0;
                    _pcGpuRecoveryHoldSec = 0.0;
                }

                // Adapt saccade lead to actual game frame cadence + encode/network/gaze-age pipeline
                // latency; FocusStabilizer still hard-caps lead to <= 38% (45% half-rate) of tile width.
                var meanGazeAgeMs = _diagGazeLiveFrames > 0 ? (_diagGazeAgeSumMs / _diagGazeLiveFrames) : 4.0;
                var saccadeLeadSec = StreamerScheduling.ComputeSaccadeLeadSec(
                    _targetFps,
                    gameMs,
                    _encodeEmaMs > 0.0 ? _encodeEmaMs : _lastFocusEncMs,
                    _minFeedbackRttMs,
                    halfRateLocked,
                    gazeAgeMs: meanGazeAgeMs);
                var layout = _focusStabilizer.UpdateLayoutAdaptive(
                    hasLiveGaze, gazeXL, gazeYL, gazeXR, gazeYR,
                    staticXL, staticYL, staticXR, staticYR, split, dtSec,
                    deadbandNdc: 0.018,
                    saccadeJumpNdc: 0.055,
                    saccadeSpeedNdcPerSec: 1.8,
                    saccadeLeadSec: saccadeLeadSec,
                    maxLeadNdc: halfRateLocked ? 0.22 : 0.16,
                    tileSafeFraction: halfRateLocked ? 0.45 : 0.38,
                    gazeTimestampUs: gazeRecvTimeUs);

                RecordAndMaybeLogGazePerf(hasLiveGaze, usedPerEyeGaze, gazeXL, gazeYL, gazeRecvTimeUs, layout);
                var nowPerfTick = Stopwatch.GetTimestamp();

                // Periodically log per-stage GPU timestamps in Debug mode.
                if (_logLevel == StreamerLogLevel.Debug)
                {
                    if (_lastPerfStatsTick == 0)
                    {
                        _lastPerfStatsTick = nowPerfTick;
                    }
                    else if ((nowPerfTick - _lastPerfStatsTick) * 1000.0 / Stopwatch.Frequency >= 5000.0)
                    {
                        _lastPerfStatsTick = nowPerfTick;
                        foreach (var statLine in _backend.ReportPerformanceStats(reset: true))
                            Console.WriteLine($"  gpu perf    {statLine}");
                    }
                }
                var eyeW = (sourceWidth / 2) & ~1;
                var eyeH = sourceHeight & ~1;
                var cropW = Math.Max(2, (int)Math.Round(eyeW * split.FocusSectionX) & ~1);
                var cropH = Math.Max(2, (int)Math.Round(eyeH * split.FocusSectionY) & ~1);
                var effectiveFocusSplit = split;
                double govFocusMultCap;
                bool govPeriphEscalate;
                lock (_settingsLock)
                {
                    govFocusMultCap = _clientGpuGovernor.FocusMultiplierCap;
                    govPeriphEscalate = _clientGpuGovernor.PeriphEscalationActive;
                }
                var nowFocusSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                var (focusSrcEyeW, focusSrcEyeH) = _gameEyeFilter.Resolve(
                    eyeW, eyeH, _latestReportedGameEyeW, _latestReportedGameEyeH, nowFocusSec);
                var canvasEyeW = (CodedWidth / 2) & ~1;
                var canvasEyeH = CodedHeight & ~1;
                var runtimeMaxFocusW = _clientMaxImageRectWidth > 0
                    ? Math.Min(canvasEyeW, _clientMaxImageRectWidth & ~1)
                    : canvasEyeW;
                var runtimeMaxFocusH = _clientMaxImageRectHeight > 0
                    ? Math.Min(canvasEyeH, _clientMaxImageRectHeight & ~1)
                    : canvasEyeH;
                var updatedFocusStatus = FocusResolutionStatus.Resolve(
                    canvasEyeW: eyeW,
                    canvasEyeH: eyeH,
                    settledGameEyeW: (focusSrcEyeW < eyeW || focusSrcEyeH < eyeH) ? focusSrcEyeW : 0,
                    settledGameEyeH: (focusSrcEyeW < eyeW || focusSrcEyeH < eyeH) ? focusSrcEyeH : 0,
                    requestedSplit: split,
                    gpuGovernorMultCap: govFocusMultCap,
                    runtimeMaxFocusW: runtimeMaxFocusW,
                    runtimeMaxFocusH: runtimeMaxFocusH);
                var desiredFocusW = updatedFocusStatus.EffectiveFocusW;
                var desiredFocusH = updatedFocusStatus.EffectiveFocusH;
                if (cropW > desiredFocusW && (cropW - desiredFocusW) <= 64)
                    cropW = desiredFocusW;
                if (cropH > desiredFocusH && (cropH - desiredFocusH) <= 64)
                    cropH = desiredFocusH;
                effectiveFocusSplit = split with { FocusMultiplier = updatedFocusStatus.EffectiveMultiplier };
                lock (_settingsLock) _latestFocusStatus = updatedFocusStatus;
                PyrowaveChromaSubsampling requestedFocusChroma;
                PyrowaveWavelet requestedFocusWavelet;
                lock (_settingsLock)
                {
                    requestedFocusChroma = _focusChroma;
                    requestedFocusWavelet = _focusWavelet;
                }
                var desiredFocusChroma = (requestedFocusChroma == PyrowaveChromaSubsampling.Chroma444 && !_pcGpuOverloaded && !_clientGpuOverloaded)
                    ? PyrowaveChromaSubsampling.Chroma444
                    : PyrowaveChromaSubsampling.Chroma420;
                var desiredFocusWavelet = (requestedFocusWavelet == PyrowaveWavelet.Cdf97 && !_clientGpuCdf97Overloaded)
                    ? PyrowaveWavelet.Cdf97
                    : PyrowaveWavelet.Cdf53;
                var focusChromaChanged = desiredFocusChroma != _activeFocusEncoderChroma;
                var focusWaveletChanged = desiredFocusWavelet != _activeFocusEncoderWavelet;
                var resizeDebounceReady = Volatile.Read(ref _pendingResizeApplyTick) == 0 ||
                                          Stopwatch.GetTimestamp() >= Volatile.Read(ref _pendingResizeApplyTick);
                const int FocusResizeDeadbandPx = 4;
                var focusDimChanged =
                    Math.Abs(desiredFocusW - _foveatedEncoders[2].Width) > FocusResizeDeadbandPx ||
                    Math.Abs(desiredFocusH - _foveatedEncoders[2].Height) > FocusResizeDeadbandPx;
                if (focusChromaChanged || focusWaveletChanged || (focusDimChanged && resizeDebounceReady))
                {
                    if (focusDimChanged) Volatile.Write(ref _pendingResizeApplyTick, 0L);
                    var chromaLabel = desiredFocusChroma == PyrowaveChromaSubsampling.Chroma444 ? "4:4:4" : "4:2:0";
                    var waveletLabel = desiredFocusWavelet == PyrowaveWavelet.Cdf97 ? "CDF9/7" : "CDF5/3";
                    var (_, estFocusCap) = FoveatedGeometry.ComputeFoveatedCaps(
                        cap, _foveatedEncoders[0].Width, _foveatedEncoders[0].Height, desiredFocusW, desiredFocusH);
                    var estFocusBpp = (desiredFocusW > 0 && desiredFocusH > 0)
                        ? (estFocusCap * 8.0) / ((double)desiredFocusW * desiredFocusH)
                        : 0.0;
                    var srcNote = (focusSrcEyeW < eyeW || focusSrcEyeH < eyeH)
                        ? $" [L0 {focusSrcEyeW}x{focusSrcEyeH}]"
                        : string.Empty;
                    ResizeFoveatedEncoders(
                        2, desiredFocusW, desiredFocusH, desiredFocusChroma,
                        $"focus resized -> {desiredFocusW}x{desiredFocusH} (x2, {chromaLabel}, {waveletLabel}) for {effectiveFocusSplit.FocusSectionX:0.00}x{effectiveFocusSplit.FocusSectionY:0.00} @ {effectiveFocusSplit.EffectiveFocusMultiplier:0.00}x{srcNote} focusBpp={estFocusBpp:0.00}",
                        forceRecreate: focusChromaChanged || focusWaveletChanged,
                        wavelet: desiredFocusWavelet);
                    _activeFocusEncoderChroma = desiredFocusChroma;
                    _activeFocusEncoderWavelet = desiredFocusWavelet;
                    Volatile.Write(ref _focusCapUtilEma, 1.0f);
                    lock (_settingsLock)
                    {
                        _focusQualityBucketTrim = 0;
                        _focusEstPsnrEma = 0.0;
                        _activeFocusMinRdoBucket = FoveatedGeometry.ComputeBaseFocusMinRdoBucket(_focusQualityCeilingDb);
                        _clientGpuGovernor.NotifyResize(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
                    }
                }
                uint desiredFocusBucket;
                bool focusSaccadeSuppressed = false;
                lock (_settingsLock)
                {
                    var isUncapped = FoveatedGeometry.IsUncappedFocusQuality(_focusQualityCeilingDb);
                    var baseBucket = FoveatedGeometry.ComputeBaseFocusMinRdoBucket(_focusQualityCeilingDb);
                    // Include IsHoldingBlink even when hasLiveGaze is false (eyelids closed during blink).
                    var saccadeOffset = (hasLiveGaze || _focusStabilizer.IsHoldingBlink)
                        ? FoveatedGeometry.ComputeSaccadeSuppressionBucketOffset(
                            _focusStabilizer.IsInSaccadeFlight,
                            _focusStabilizer.IsHoldingBlink,
                            _focusStabilizer.IsHoldingPostBlinkSettle,
                            isUncapped)
                        : 0;
                    focusSaccadeSuppressed = saccadeOffset > 0;
                    var rawBucket = (isUncapped ? 20 : (int)baseBucket + _focusQualityBucketTrim) + saccadeOffset;
                    desiredFocusBucket = (uint)Math.Clamp(rawBucket, 20, 68);
                }
                if (desiredFocusBucket != _activeFocusMinRdoBucket)
                {
                    ApplyVrEfficiencyTuning(_foveatedEncoders[2], isFocus: true, desiredFocusBucket);
                    ApplyVrEfficiencyTuning(_foveatedEncoders[3], isFocus: true, desiredFocusBucket);
                    _activeFocusMinRdoBucket = desiredFocusBucket;
                }
                bool desiredCr;
                lock (_settingsLock) desiredCr = _conditionalReplenishmentEnabled;
                if (desiredCr != _activeConditionalReplenishment)
                {
                    foreach (var fe in _foveatedEncoders)
                        if (fe is IPyroWaveViewTuning pw) pw.SetConditionalReplenishment(desiredCr);
                    _activeConditionalReplenishment = desiredCr;
                }
                var effectivePeriphSplit = split;
                var dynScaled = false;
                var deferDynamicPeriphResize = false;
                lock (_settingsLock)
                {
                    if (_dynamicPeriphEnabled)
                    {
                        var effDecodeSteps = govPeriphEscalate ? Math.Max(_decodeEscalationSteps, 1) : _decodeEscalationSteps;
                        var targetDynScale = StreamerScheduling.ComputeTargetDynamicPeripheralScale(
                            baseMbpsSnapshot, fecHeadroom, Math.Max(30, _targetFps),
                            eyeW, eyeH, desiredFocusW, desiredFocusH, split.PeripheralScale,
                            _latestGpuDecodeMs, _latestDecodeRepeats, effDecodeSteps,
                            gpuEncodeMs: _encodeEmaMs);
                        var prevDynScale = _dynamicPeriphScale > 0.0 ? _dynamicPeriphScale : split.PeripheralScale;
                        var savedHold = _dynamicPeriphHoldSec;
                        var savedCooldown = _dynamicPeriphCooldownSec;
                        var nextDynScale = StreamerScheduling.UpdateDynamicPeripheralScale(
                            prevDynScale,
                            targetDynScale, split.PeripheralScale, dtSec,
                            ref _dynamicPeriphHoldSec, ref _dynamicPeriphCooldownSec);
                        var headTurningFast = _lastTurnActivityTick > 0 &&
                            (Stopwatch.GetTimestamp() - _lastTurnActivityTick) * 1000.0 / Stopwatch.Frequency <= 350.0;
                        if (Math.Abs(nextDynScale - prevDynScale) >= 0.001 &&
                            headTurningFast && _dynamicPeriphDeferSec < 2.5)
                        {
                            // Defer live peripheral Vulkan plane/decoder rebuilds while the head is
                            // turning fast so a 30-50 ms resize barrier never fires mid-turn.
                            // Preserve hold/cooldown so the resize applies immediately once the turn settles.
                            _dynamicPeriphHoldSec = savedHold;
                            _dynamicPeriphCooldownSec = savedCooldown;
                            _dynamicPeriphDeferSec += Math.Clamp(dtSec, 0.0, 0.25);
                            deferDynamicPeriphResize = true;
                        }
                        else
                        {
                            _dynamicPeriphScale = nextDynScale;
                            _dynamicPeriphDeferSec = 0.0;
                        }
                        effectivePeriphSplit = split with { PeripheralScale = _dynamicPeriphScale };
                        dynScaled = _dynamicPeriphScale < split.PeripheralScale - 0.001;
                    }
                    else
                    {
                        _dynamicPeriphScale = split.PeripheralScale;
                        _dynamicPeriphDeferSec = 0.0;
                    }
                }
                var (desiredPeriphW, desiredPeriphH) = FoveatedGeometry.ComputePeriphCodedExtent(eyeW, eyeH, effectivePeriphSplit);
                if (!deferDynamicPeriphResize &&
                    (desiredPeriphW != _foveatedEncoders[0].Width || desiredPeriphH != _foveatedEncoders[0].Height))
                {
                    if (resizeDebounceReady || dynScaled)
                    {
                        if (!dynScaled) Volatile.Write(ref _pendingResizeApplyTick, 0L);
                        ResizeFoveatedEncoders(
                            0, desiredPeriphW, desiredPeriphH, PyrowaveChromaSubsampling.Chroma420,
                            $"periph resized -> {desiredPeriphW}x{desiredPeriphH} (x2) @ {effectivePeriphSplit.PeripheralScale:0.00}x" +
                            (dynScaled ? $" (dynamic @ {baseMbpsSnapshot:0} Mbps)" : string.Empty));
                        Volatile.Write(ref _periphCapUtilEma, 1.0f);
                        lock (_settingsLock)
                        {
                            _periphEstPsnrEma = 0.0;
                            _clientGpuGovernor.NotifyResize(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
                        }
                    }
                }
                var periphW = _foveatedEncoders[0].Width;
                var periphH = _foveatedEncoders[0].Height;
                var focusW = _foveatedEncoders[2].Width;
                var focusH = _foveatedEncoders[2].Height;

                // Weight peripheral vs focus by their actual coded extents, protecting the focus stream's
                // configured bitrate first whenever ABR or motion scaling trims active throughput.
                // During fast head turns, raise the focus share ceiling (68% vs 58%) so the peripheral
                // donut absorbs the motion cut first while center sharpness stays locked in.
                var configuredCapMbpsVal = Volatile.Read(ref _configuredBitrateMbps);
                var configuredBudgetBytes = (long)(configuredCapMbpsVal * 1_000_000.0 * fecHeadroom / 8.0 / Math.Max(1, _targetFps));
                var configuredCap = (int)Math.Min(configuredBudgetBytes, int.MaxValue);
                var focusCeilingPct = ComputeFocusCeilingPct(frameMotionScale, activeMbps, configuredCapMbpsVal);
                var (rawPeriphCap, focusCap) = FoveatedGeometry.ComputeFoveatedCapsFocusFirst(
                    cap, configuredCap, periphW, periphH, focusW, focusH, focusCeilingPct);
                // Smooth small peripheral byte-cap wiggles so RDO cutoffs stay temporally stable
                // (never exceeding the current frame's remaining per-eye budget).
                var maxSafePeriphCap = Math.Max(4096, ((cap / 2 - focusCap) & ~3));
                if (_smoothedPeriphCap <= 0.0 ||
                    rawPeriphCap < _smoothedPeriphCap * 0.92 ||
                    rawPeriphCap > _smoothedPeriphCap * 1.12)
                {
                    _smoothedPeriphCap = rawPeriphCap;
                }
                else
                {
                    _smoothedPeriphCap += (rawPeriphCap - _smoothedPeriphCap) * 0.18;
                }
                var periphCap = Math.Clamp(((int)Math.Round(_smoothedPeriphCap)) & ~3, 4096, maxSafePeriphCap);
                var nominalPeriphCap = periphCap;
                var nominalFocusCap = focusCap;
                // Reclaim consistently unused VBR headroom bidirectionally between Periphery and Focus
                // (e.g. Focus hitting its quality ceiling shifts surplus to Periphery; donut
                // core-zeroing surplus shifts to Focus) while keeping total frame budget identical.
                (periphCap, focusCap) = FoveatedGeometry.ApplyBidirectionalHeadroomReclaim(
                    periphCap, focusCap, Volatile.Read(ref _periphCapUtilEma), Volatile.Read(ref _focusCapUtilEma));
                if (focusW > 0 && focusH > 0)
                {
                    Volatile.Write(ref _latestFocusBpp, (focusCap * 8.0) / ((double)focusW * focusH));
                }
                var focusOffLX = Math.Clamp((int)Math.Round((layout.FocusLeft.Left + 1.0) * 0.5 * eyeW), 0, Math.Max(0, eyeW - cropW)) & ~1;
                var focusOffLY = Math.Clamp((int)Math.Round((1.0 - layout.FocusLeft.Top) * 0.5 * eyeH), 0, Math.Max(0, eyeH - cropH)) & ~1;
                var focusOffRX = Math.Clamp((int)Math.Round((layout.FocusRight.Left + 1.0) * 0.5 * eyeW), 0, Math.Max(0, eyeW - cropW)) & ~1;
                var focusOffRY = Math.Clamp((int)Math.Round((1.0 - layout.FocusRight.Top) * 0.5 * eyeH), 0, Math.Max(0, eyeH - cropH)) & ~1;

                static void ConfigurePeripheralRoi(IVideoViewEncoder encoder, int focusOffX, int focusOffY, int cw, int ch, int ew, int eh)
                {
                    if (encoder is not IPyroWaveViewTuning pw) return;
                    // 3-zone peripheral RDO distribution:
                    // 1) Focus-covered core: hard-zeroed by 0017 (coreWeight 0.02f), inset to the
                    //    inscribed square (margin 0.31) of Layer 1's elliptical alpha==1.0 core (r<=0.55)
                    //    so the outer radial feather ring and focus corners keep full borderWeight (1.00f).
                    // 2) Border directly around focus: highest (1.00f)
                    // 3) Outer edge: smooth gradual taper to 0.22f across outerSpan 0.30f to soften mid-periphery
                    // RDO cliffs and suppress fine-grid tile shimmer while Zone 2 still leads the budget.
                    const float coreInset = 0.31f;
                    pw.SetPeripheralDonutRoi(
                        (focusOffX + coreInset * cw) / ew,
                        (focusOffY + coreInset * ch) / eh,
                        (focusOffX + (1.0f - coreInset) * cw) / ew,
                        (focusOffY + (1.0f - coreInset) * ch) / eh,
                        coreWeight: 0.02f,
                        borderWeight: 1.00f,
                        outerWeight: 0.22f,
                        outerSpan: 0.30f);
                }

                ConfigurePeripheralRoi(_foveatedEncoders[0], focusOffLX, focusOffLY, cropW, cropH, eyeW, eyeH);
                ConfigurePeripheralRoi(_foveatedEncoders[1], focusOffRX, focusOffRY, cropW, cropH, eyeW, eyeH);
                ConfigureFocusRoi(_foveatedEncoders[2], hasLiveGaze, layout.FocusLeft.CenterX, layout.FocusLeft.CenterY, focusOffLX, focusOffLY, cropW, cropH, eyeW, eyeH, effectiveFocusSplit.FocusSectionX, effectiveFocusSplit.FocusSectionY);
                ConfigureFocusRoi(_foveatedEncoders[3], hasLiveGaze, layout.FocusRight.CenterX, layout.FocusRight.CenterY, focusOffRX, focusOffRY, cropW, cropH, eyeW, eyeH, effectiveFocusSplit.FocusSectionX, effectiveFocusSplit.FocusSectionY);

                var focusIsChroma444 = _activeFocusEncoderChroma == PyrowaveChromaSubsampling.Chroma444;
                var focusIsCdf97 = _activeFocusEncoderWavelet == PyrowaveWavelet.Cdf97;
                var hdrEyeW = Math.Max(2, (_canvasWidth / 2) & ~1);
                var hdrEyeH = Math.Max(2, _canvasHeight & ~1);
                var hdrOffLX = eyeW == hdrEyeW ? focusOffLX : (int)Math.Round(focusOffLX * (double)hdrEyeW / eyeW);
                var hdrOffLY = eyeH == hdrEyeH ? focusOffLY : (int)Math.Round(focusOffLY * (double)hdrEyeH / eyeH);
                var hdrOffRX = eyeW == hdrEyeW ? focusOffRX : (int)Math.Round(focusOffRX * (double)hdrEyeW / eyeW);
                var hdrOffRY = eyeH == hdrEyeH ? focusOffRY : (int)Math.Round(focusOffRY * (double)hdrEyeH / eyeH);
                var hdrCropW = eyeW == hdrEyeW ? cropW : Math.Max(2, (int)Math.Round(cropW * (double)hdrEyeW / eyeW));
                var hdrCropH = eyeH == hdrEyeH ? cropH : Math.Max(2, (int)Math.Round(cropH * (double)hdrEyeH / eyeH));

                // S1 Tier-1 all-4-views skip-frame coding: when the driver verified this slot is a
                // deterministic single-layer compositor re-publish of identical eye textures/bounds/pose,
                // and view extents/chroma/focus-crop rects have not moved, skip GPU encode & packetize
                // entirely and emit 4 tiny header-only skip datagrams (~192 B total vs ~700 KB).
                var canTier1Skip =
                    _clientSupportsSkipFrames &&
                    _hasSentRealFoveatedFrame &&
                    isDriverDuplicate &&
                    _consecSkipFrames < MaxConsecutiveSkipFrames &&
                    periphW == _lastRealPeriphW && periphH == _lastRealPeriphH &&
                    focusW == _lastRealFocusW && focusH == _lastRealFocusH &&
                    focusIsChroma444 == _lastRealFocusChroma444 &&
                    focusIsCdf97 == _lastRealFocusCdf97 &&
                    hdrOffLX == _lastRealHdrOffLX && hdrOffLY == _lastRealHdrOffLY &&
                    hdrOffRX == _lastRealHdrOffRX && hdrOffRY == _lastRealHdrOffRY &&
                    hdrCropW == _lastRealHdrCropW && hdrCropH == _lastRealHdrCropH;
                if (canTier1Skip)
                {
                    DrainViewFinish(ref sendMs);
                    var skipWireFrame = WireFrameIndex.NextWireFrameIndex(_framePoseId, _frameIndex, ref _lastWirePoseId, ref _dupIndex);
                    _lastWireFrameIndex = skipWireFrame;
                    var skipSendStart = Stopwatch.GetTimestamp();
                    var skipDatagrams = SendFoveatedSkipFrame(
                        skipWireFrame,
                        (ushort)periphW, (ushort)periphH,
                        (ushort)hdrOffLX, (ushort)hdrOffLY,
                        (ushort)hdrOffRX, (ushort)hdrOffRY,
                        (ushort)hdrCropW, (ushort)hdrCropH,
                        (ushort)focusW, (ushort)focusH,
                        focusIsChroma444,
                        focusIsCdf97);
                    sendMs += Elapsed(skipSendStart);
                    _consecSkipFrames++;
                    const int skipPayloadBytes = 4 * FoveatedGeometry.FoveatedViewHeaderSize;
                    var skipWireBytes = skipPayloadBytes + (long)skipDatagrams * (DatagramHeader.Size + SessionCrypto.TagSize);
                    MaybeSendTelemetryStat(gameMs, 0.0, activeMbps,
                        poseAgeCapMs > 0.0 ? poseAgeCapMs : (gameMs + driverMs + handoffMs),
                        skipWireBytes);
                    _frameIndex++;
                    return new Stats(
                        Frames: 1,
                        Datagrams: skipDatagrams,
                        WireBytes: skipWireBytes,
                        CaptureMs: captureMs,
                        BlitMs: _capture.BlitMs,
                        GetDIBitsMs: _capture.ReadbackMs,
                        ConvertMs: convertMs,
                        EncodeMs: 0.0,
                        SendMs: sendMs,
                        EncodedBytes: skipPayloadBytes,
                        GameMs: gameMs,
                        DriverMs: driverMs,
                        HandoffMs: handoffMs,
                        PoseAgeCapMs: poseAgeCapMs,
                        PoseToSubMs: poseToSubMs,
                        EncFocusMs: 0.0,
                        FocusDatagrams: 2,
                        PeriphDatagrams: 2,
                        WireFrameIndex: skipWireFrame,
                        PoseId: _framePoseId,
                        Skipped: true);
                }

                _hasSentRealFoveatedFrame = true;
                _consecSkipFrames = 0;
                _lastRealPeriphW = periphW;
                _lastRealPeriphH = periphH;
                _lastRealFocusW = focusW;
                _lastRealFocusH = focusH;
                _lastRealFocusChroma444 = focusIsChroma444;
                _lastRealFocusCdf97 = focusIsCdf97;
                _lastRealHdrOffLX = hdrOffLX;
                _lastRealHdrOffLY = hdrOffLY;
                _lastRealHdrOffRX = hdrOffRX;
                _lastRealHdrOffRY = hdrOffRY;
                _lastRealHdrCropW = hdrCropW;
                _lastRealHdrCropH = hdrCropH;

                var nextPayloadSlot = _activePayloadSlot ^ 1;
                var nextSlotBuffers = _foveatedPayloadBuffers[nextPayloadSlot];
                bool? headerYCoCg = _clientSupportsHeaderYCoCg ? _useYCoCg : null;
                FoveatedGeometry.EnsureFoveatedPayloadCapacity(ref nextSlotBuffers[0], FoveatedGeometry.FoveatedViewHeaderSize + periphCap, 0, 0, (ushort)periphW, (ushort)periphH, (ushort)periphW, (ushort)periphH, ycocg: headerYCoCg);
                FoveatedGeometry.EnsureFoveatedPayloadCapacity(ref nextSlotBuffers[1], FoveatedGeometry.FoveatedViewHeaderSize + periphCap, 0, 0, (ushort)periphW, (ushort)periphH, (ushort)periphW, (ushort)periphH, ycocg: headerYCoCg);
                FoveatedGeometry.EnsureFoveatedPayloadCapacity(ref nextSlotBuffers[2], FoveatedGeometry.FoveatedViewHeaderSize + focusCap, (ushort)hdrOffLX, (ushort)hdrOffLY, (ushort)hdrCropW, (ushort)hdrCropH, (ushort)focusW, (ushort)focusH, chroma444: focusIsChroma444, cdf97: focusIsCdf97, ycocg: headerYCoCg);
                FoveatedGeometry.EnsureFoveatedPayloadCapacity(ref nextSlotBuffers[3], FoveatedGeometry.FoveatedViewHeaderSize + focusCap, (ushort)hdrOffRX, (ushort)hdrOffRY, (ushort)hdrCropW, (ushort)hdrCropH, (ushort)focusW, (ushort)focusH, chroma444: focusIsChroma444, cdf97: focusIsCdf97, ycocg: headerYCoCg);

                // Batch focus views (2, 3) into Submit #1 and peripheral views (0, 1) into Submit #2
                // so WDDM/AMDGPU queue submission overhead is halved while focus views still finish
                // and hit the wire before peripheral views complete.
                Span<VideoGpuViewBatchItem> focusBatch =
                [
                    new(_foveatedEncoders[2], focusOffLX, focusOffLY, focusCap, cropW, cropH),
                    new(_foveatedEncoders[3], eyeW + focusOffRX, focusOffRY, focusCap, cropW, cropH),
                ];
                _backend.StartEncodeGpuViewBatch(
                    activeGpuCanvas, focusBatch, acquireFence: _zeroCopyFence, acquireFenceValue: zeroCopyFenceVal);
                Span<VideoGpuViewBatchItem> periphBatch =
                [
                    new(_foveatedEncoders[0], 0, 0, periphCap, eyeW, eyeH, ForceLinearFiltering: fastLinearPeriph),
                    new(_foveatedEncoders[1], eyeW, 0, periphCap, eyeW, eyeH, ForceLinearFiltering: fastLinearPeriph),
                ];
                _backend.StartEncodeGpuViewBatch(activeGpuCanvas, periphBatch);

                var wireFrameIndex = WireFrameIndex.NextWireFrameIndex(_framePoseId, _frameIndex, ref _lastWirePoseId, ref _dupIndex);
                if (_logLevel == StreamerLogLevel.Debug && _frameIndex % 120 == 0)
                {
                    Console.WriteLine($"  pose id     framePose {_framePoseId} frameIndex {_frameIndex} wire {wireFrameIndex} " +
                                      $"unpacked {WireFrameIndex.UnpackWirePoseId(wireFrameIndex)} (last wire {_lastWireFrameIndex})");
                }
                _lastWireFrameIndex = wireFrameIndex;

                // Rush focus views (2, 3) onto the wire unpaced so center arrives ahead of peripheral
                // and starts decoding in overlap while peripheral packets are still in transit; apply
                // the pacing budget strictly to peripheral views (0, 1).
                var wirePayload = _wire.PayloadSize;
                var periphTotalBytesBudget = Math.Max(1, periphCap * 2);
                var periphEstData = Math.Max(1, (periphTotalBytesBudget + wirePayload - 1) / wirePayload);
                var effectiveFecGroupSize = IsWiredTransport ? 0 : frameFecGroupSize;
                var periphFecGroupCopy = StreamerScheduling.ComputeViewFecGroupSize(effectiveFecGroupSize, isFocusView: false);
                var periphEstTotal = periphFecGroupCopy >= 2
                    ? periphEstData + (periphEstData + periphFecGroupCopy - 1) / periphFecGroupCopy
                    : periphEstData;
                var focusTotalBytesBudget = Math.Max(1, focusCap * 2);
                var focusEstData = Math.Max(1, (focusTotalBytesBudget + wirePayload - 1) / wirePayload);
                var focusFecGroupCopy = StreamerScheduling.ComputeViewFecGroupSize(effectiveFecGroupSize, isFocusView: true);
                var focusEstTotal = focusFecGroupCopy >= 2
                    ? focusEstData + (focusEstData + focusFecGroupCopy - 1) / focusFecGroupCopy
                    : focusEstData;
                double paceScaleSnapshot;
                double qDelaySnapshot;
                double excessSpanSnapshot;
                lock (_settingsLock)
                {
                    paceScaleSnapshot = _paceScale;
                    qDelaySnapshot = _latestFeedbackQDelayMs;
                    excessSpanSnapshot = _emaExcessSpanMs;
                }
                var framePeriodMs = 1000.0 / Math.Max(30, _targetFps);
                long focusTailPaceTicks = 0L;
                long remainingFramePaceTicks = 0L;
                double plannedPaceMs = 0.0;
                if (_tcpChannel is null)
                {
                    var estFocusTailBytes = (int)(focusTotalBytesBudget * 0.85);
                    var estPeriphBytes = periphEstTotal * wirePayload;
                    (focusTailPaceTicks, remainingFramePaceTicks, plannedPaceMs) =
                        StreamerScheduling.ComputeUnifiedFramePaceTicks(
                            estFocusTailBytes, estPeriphBytes, framePeriodMs,
                            paceScaleSnapshot, excessSpanSnapshot, qDelaySnapshot);
                }
                lock (_settingsLock) _lastPlannedPcPaceMs = plannedPaceMs;
                var remainingFrameDatagrams = periphEstTotal;

                // Ensure frame N-1's peripheral wire send has completed before overwriting _vf* job
                // fields and starting frame N's finish worker (preserves strict wire ordering while
                // frame N's GPU encode has already been running concurrently on the GPU).
                DrainViewFinish(ref sendMs);

                // Offload focus + peripheral fence wait, parallel L+R CPU packetize, and UDP submit
                // onto dedicated AboveNormal worker threads (zero ThreadPool wakeup jitter or closure allocs)
                // so the frame loop returns immediately to capture frame N+1.
                EnsureViewFinishWorkersStarted();
                _vfHybridMode = false;
                _vfHybridHwPeriph = null;
                _activePayloadSlot = nextPayloadSlot;
                _vfPayloadSlot = nextPayloadSlot;
                _vfFocusCap = focusCap;
                _vfPeriphCap = periphCap;
                _vfNominalFocusCap = nominalFocusCap;
                _vfNominalPeriphCap = nominalPeriphCap;
                _vfWireFrame = wireFrameIndex;
                _vfFocusFec = focusFecGroupCopy;
                _vfPeriphFec = periphFecGroupCopy;
                _vfFocusPaceTicks = focusTailPaceTicks;
                _vfRemPaceTicks = remainingFramePaceTicks;
                _vfRemDgrams = remainingFrameDatagrams;
                _vfSubmitStart = encodeStart;
                _vfZeroCopyFenceVal = zeroCopyFenceVal;
                _vfFocusSaccadeSuppressed = focusSaccadeSuppressed;
                _viewFinishPending = true;
                _encodersFree.Reset();
                _viewFinishDone.Reset();
                _viewFinishStart.Set();
                focusDatagrams = focusEstTotal;
                periphDatagrams = periphEstTotal;
                var lastActualBytes = Volatile.Read(ref _vfLastEncodedBytes);
                totalEncodedBytes = lastActualBytes > 0
                    ? lastActualBytes
                    : (long)focusCap * 2 + (long)periphCap * 2;
                streamedFoveatedDatagrams = focusDatagrams + periphDatagrams;
                encFocusMs = _lastFocusEncMs > 0.0 ? _lastFocusEncMs : Elapsed(encodeStart);
                encodeMs = _lastTotalEncMs > 0.0 ? _lastTotalEncMs : Elapsed(encodeStart);
            }
            else
            {
                var encodeStart = Stopwatch.GetTimestamp();
                if (_singleViewPayloadBuffer is null || _singleViewPayloadBuffer.Length < cap)
                    _singleViewPayloadBuffer = new byte[Math.Max(cap, 65536)];
                var encBytes = _encoder.EncodeGpuViewInto(activeGpuCanvas!, 0, 0, cap, _wire.PayloadSize,
                    _singleViewPayloadBuffer, 0,
                    sourceWidth: activeGpuCanvas!.Width & ~1, sourceHeight: activeGpuCanvas.Height & ~1,
                    acquireFence: _zeroCopyFence, acquireFenceValue: zeroCopyFenceVal);
                encodeMs = Elapsed(encodeStart);
                totalEncodedBytes = encBytes;
                var sendStart = Stopwatch.GetTimestamp();
                streamedFoveatedDatagrams = Send(_singleViewPayloadBuffer.AsSpan(0, encBytes));
                sendMs = Elapsed(sendStart);
            }
            if (_consecutiveEncodeFaults > 0)
            {
                Console.WriteLine($"  encode      recovered after {_consecutiveEncodeFaults} transient GPU frame fault(s)");
                _consecutiveEncodeFaults = 0;
            }
            }
            catch (PyrowaveException ex) when (IsRecoverableEncodeFault(ex))
            {
                _consecutiveEncodeFaults++;
                Console.WriteLine(
                    $"  encode      transient GPU fault ({_consecutiveEncodeFaults}/{MaxConsecutiveEncodeFaults}): " +
                    $"{ex.Result} — {ex.Message}; flushing zero-copy cache and dropping frame");

                if (_viewFinishPending)
                {
                    try { double ignored = 0.0; DrainViewFinish(ref ignored); } catch { }
                }
                // Only flush D3D11/Vulkan zero-copy canvases on actual GPU/interop faults;
                // tearing down shared textures on a software bitstream-cap overrun can race
                // against queued compute work and trigger VK_ERROR_DEVICE_LOST (-4).
                if (!ex.Message.Contains("exceeded the requested bitstream cap", StringComparison.Ordinal))
                {
                    DisposeZeroCopyCanvases();
                }

                if (ShouldFaultAfterConsecutiveErrors(_consecutiveEncodeFaults))
                {
                    throw;
                }

                Thread.Sleep(15);
                return null;
            }

            int datagrams;
            if (streamedFoveatedDatagrams >= 0)
            {
                datagrams = streamedFoveatedDatagrams;
            }
            else
            {
                var sendStart = Stopwatch.GetTimestamp();
                datagrams = Send(encoded!);
                sendMs = Elapsed(sendStart);
            }

            var frameWireBytes = totalEncodedBytes + (long)datagrams * (DatagramHeader.Size + SessionCrypto.TagSize);
            lock (_settingsLock)
            {
                _abrWireBytesSum += frameWireBytes;
                _abrWireFrameCount++;
            }

            MaybeSendTelemetryStat(gameMs, convertMs + encodeMs, activeMbps,
                poseAgeCapMs > 0.0
                    ? (poseAgeCapMs + _lastFenceWaitMs + convertMs + encodeMs)
                    : ((_smoothedPoseToSubMs > gameMs ? _smoothedPoseToSubMs : gameMs) + driverMs + handoffMs + convertMs + encodeMs),
                frameWireBytes);

            _frameIndex++;

            return new Stats(
                Frames: 1,
                Datagrams: datagrams,
                WireBytes: frameWireBytes,
                CaptureMs: captureMs,
                                            BlitMs: _capture.BlitMs,
                                            GetDIBitsMs: _capture.ReadbackMs,
                            ConvertMs: convertMs,
                            EncodeMs: encodeMs,
                            SendMs: sendMs,
                                                        EncodedBytes: (int)totalEncodedBytes,
                                                        GameMs: gameMs,
                                                        DriverMs: driverMs,
                                                        HandoffMs: handoffMs,
                                                        PoseAgeCapMs: poseAgeCapMs,
                                                        PoseToSubMs: poseToSubMs,
                                                        EncFocusMs: encFocusMs,
                                                        FocusDatagrams: focusDatagrams,
                                                        PeriphDatagrams: periphDatagrams,
                                                        WireFrameIndex: _lastWireFrameIndex,
                                                        PoseId: _framePoseId);
        }
    }

    private int Send(EncodedFrame encoded) => Send(encoded.Bytes.AsSpan());

    private int Send(ReadOnlySpan<byte> payload, byte viewIndex = 0)
    {
        var wireFrameIndex = WireFrameIndex.NextWireFrameIndex(_framePoseId, _frameIndex, ref _lastWirePoseId, ref _dupIndex);
        if (_logLevel == StreamerLogLevel.Debug && _frameIndex % 120 == 0)
        {
            Console.WriteLine($"  pose id     framePose {_framePoseId} frameIndex {_frameIndex} wire {wireFrameIndex} " +
                              $"unpacked {WireFrameIndex.UnpackWirePoseId(wireFrameIndex)} (last wire {_lastWireFrameIndex})");
        }
        _lastWireFrameIndex = wireFrameIndex;
        return SendWithWireFrameIndex(wireFrameIndex, payload, viewIndex);
    }

    private static void ConfigureFocusRoi(
        IVideoViewEncoder encoder, bool liveGaze, double targetNdcX, double targetNdcY,
        int focusOffX, int focusOffY, int cw, int ch, int ew, int eh,
        double focusSectionX, double focusSectionY)
    {
        if (encoder is not IPyroWaveViewTuning pw) return;
        var (dynRadius, dynEdgeWeight) = FoveatedGeometry.ComputeDynamicFocusRoi(
            focusSectionX, focusSectionY, liveGaze);
        if (liveGaze && cw > 0 && ch > 0)
        {
            // Center the 1.00 RDO peak on the stabilized/led focus target (rather than raw gaze)
            // and taper radius/edgeWeight as FocusSection widens so the foveal peak keeps
            // a consistent angular footprint.
            var imgX = (targetNdcX + 1.0) * 0.5;
            var imgY = (1.0 - targetNdcY) * 0.5;
            var u = Math.Clamp((float)((imgX * ew - focusOffX) / cw), 0.0f, 1.0f);
            var v = Math.Clamp((float)((imgY * eh - focusOffY) / ch), 0.0f, 1.0f);
            pw.SetFocusRoi(u, v, radiusX: dynRadius, radiusY: dynRadius, centerWeight: 1.00f, edgeWeight: dynEdgeWeight);
        }
        else
        {
            pw.SetFocusRoi(0.5f, 0.5f, radiusX: dynRadius, radiusY: dynRadius, centerWeight: 1.00f, edgeWeight: dynEdgeWeight);
        }
    }

    private int SendWithWireFrameIndex(uint wireFrameIndex, ReadOnlySpan<byte> payload, byte viewIndex = 0, long? overridePaceTicks = null, int fecGroupSize = 0) =>
        SendWithWireFrameIndex(wireFrameIndex, payload, out _, viewIndex, overridePaceTicks, fecGroupSize);

    private int SendWithWireFrameIndex(uint wireFrameIndex, ReadOnlySpan<byte> payload, out long wireBytes, byte viewIndex = 0, long? overridePaceTicks = null, int fecGroupSize = 0)
    {
        var useFec = fecGroupSize >= 2 && _wire.FragmentCount(payload.Length) >= 2;
        var needed = useFec
            ? _wire.FragmentedSizeWithFec(payload.Length, fecGroupSize)
            : _wire.FragmentedSize(payload.Length);
        var count = useFec
            ? _wire.FragmentCountWithFec(payload.Length, fecGroupSize)
            : _wire.FragmentCount(payload.Length);
        var slot = _pacedSender.AcquireSlot(needed, count);
        int written;
        if (useFec)
        {
            lock (_wireSendLock)
            {
                written = _wire.FragmentsWithFec(
                    payload, PyrolinkVR.Protocol.Channel.Video, wireFrameIndex, viewIndex,
                    slot.Buffer, slot.PacketLengths, 0, fecGroupSize);
            }
        }
        else
        {
            lock (_wireSendLock)
            {
                written = _wire.Fragments(payload, PyrolinkVR.Protocol.Channel.Video, wireFrameIndex, viewIndex, slot.Buffer);
            }
            for (var i = 0; i < written; i++)
            {
                slot.PacketLengths[i] = _wire.FragmentLength(payload.Length, i) + DatagramHeader.Size + SessionCrypto.TagSize;
            }
        }
        long totalWireBytes = 0;
        for (var i = 0; i < written; i++)
            totalWireBytes += slot.PacketLengths[i];
        wireBytes = totalWireBytes;
        long paceTicks;
        if (overridePaceTicks.HasValue)
        {
            paceTicks = Math.Max(0L, overridePaceTicks.Value);
        }
        else
        {
            double paceScale;
            lock (_settingsLock) paceScale = _paceScale;
            paceTicks = StreamerScheduling.ComputeAdaptivePaceTicks(written, _targetFps, paceScale);
        }
        _pacedSender.Submit(slot, written, _tcpChannel is not null ? 0L : paceTicks);
        _fragmentsSent = _pacedSender.SentCount;
        _fragmentsRejected = _pacedSender.RejectedCount;
        return written;
    }

    private static void ApplyVrEfficiencyTuning(IVideoViewEncoder encoder, bool isFocus, uint focusMinRdoBucket = 20u)
    {
        if (encoder is not IPyroWaveViewTuning pw) return;
        if (isFocus)
        {
            // User-configurable Focus quality ceiling (20 = Max/Uncapped, 55 ~ 44.5 dB Balanced, up to 68) +
            // gentle level-0 HF dead-zone to drop imperceptible TAA/dither noise without softening real edges.
            pw.SetEfficiencyTuning(
                minRdoBucket: Math.Clamp(focusMinRdoBucket, 20u, 68u),
                level0HfDeadzone: 0.22f,
                periphHfOuterScale: 1.0f,
                periphChromaOuterScale: 1.0f);
        }
        else
        {
            // Concentrate peripheral RDO budget right around the focus border while tapering HF/chroma
            // smoothly toward the outer edge (periphHfOuterScale < 0.99f keeps 0017's hard-zero
            // hidden focus core + radial HAM lens-corner mask active).
            pw.SetEfficiencyTuning(
                minRdoBucket: 28,
                level0HfDeadzone: 0.28f,
                periphHfOuterScale: 0.75f,
                periphChromaOuterScale: 0.45f);
        }
    }

    private void ResizeFoveatedEncoders(
        int startViewIndex,
        int newWidth,
        int newHeight,
        PyrowaveChromaSubsampling chroma,
        string logDetail,
        bool forceRecreate = false,
        PyrowaveWavelet wavelet = PyrowaveWavelet.Cdf53)
    {
        if (_foveatedEncoders is null || startViewIndex + 1 >= _foveatedEncoders.Length) return;
        if (!forceRecreate && _foveatedEncoders[startViewIndex].Width == newWidth && _foveatedEncoders[startViewIndex].Height == newHeight) return;
        // Retire any in-flight GPU work referencing the old encoders before creating/disposing on _backend.
        WaitEncodersFree();
        var isFocus = startViewIndex >= 2;
        var needWarmup = _warmedEncoderChromas.Add(chroma) || wavelet == PyrowaveWavelet.Cdf97;
        uint focusBucket = 20u;
        if (isFocus)
        {
            lock (_settingsLock)
                focusBucket = FoveatedGeometry.ComputeBaseFocusMinRdoBucket(_focusQualityCeilingDb);
        }
        bool crEnabledForResize;
        lock (_settingsLock) crEnabledForResize = _conditionalReplenishmentEnabled;
        var cfg = new VideoViewEncoderConfig(
            newWidth, newHeight,
            Chroma444: chroma == PyrowaveChromaSubsampling.Chroma444,
            UseCdf97Wavelet: wavelet == PyrowaveWavelet.Cdf97,
            UseLogQuantCompact1: _useLogQuantCompact1,
            UseConditionalReplenishment: crEnabledForResize,
            TargetFps: _targetFps);
        var nextL = _backend.CreateViewEncoder(cfg);
        IVideoViewEncoder? nextR = null;
        try
        {
            var effectiveYCoCg = _backend is HybridFoveatedEncoderBackend
                ? (isFocus && _useYCoCg && _clientSupportsHybridFocusYCoCg)
                : _useYCoCg;
            ApplyVrEfficiencyTuning(nextL, isFocus, focusBucket);
            if (nextL is IPyroWaveViewTuning pwL) pwL.SetYCoCg(effectiveYCoCg);
            if (needWarmup) nextL.Warmup();
            nextR = _backend.CreateViewEncoder(cfg);
            ApplyVrEfficiencyTuning(nextR, isFocus, focusBucket);
            if (nextR is IPyroWaveViewTuning pwR) pwR.SetYCoCg(effectiveYCoCg);
            if (needWarmup) nextR.Warmup();
            IVideoViewEncoder oldL;
            IVideoViewEncoder oldR;
            lock (_settingsLock)
            {
                oldL = _foveatedEncoders[startViewIndex];
                oldR = _foveatedEncoders[startViewIndex + 1];
                _foveatedEncoders[startViewIndex] = nextL;
                _foveatedEncoders[startViewIndex + 1] = nextR;
            }
            oldL.Dispose();
            oldR.Dispose();
            Console.WriteLine($"  foveated    {logDetail}");
        }
        catch
        {
            nextR?.Dispose();
            nextL.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Shared wire-ordering planner for foveated peripheral L/R datagrams (used by both live
    /// scatter-encryption and <see cref="InterleavePeripheralDatagrams"/> so unit tests stay in sync):
    /// - Framed TCP: all of Periph L then all of Periph R (enabling Android Stage 1b overlapped decode).
    /// - Wi-Fi UDP: (1) both eyes' unpaced coarse LL prefixes (<= 6 pkts/eye), (2) L/R interleave up
    ///   to 20% of each eye so both eyes clear the client's 20% partial-decode threshold on mid-frame
    ///   Wi-Fi stalls, (3) remainder of Periph L (Stage 1b overlap), (4) remainder of Periph R.
    /// </summary>
    public static int PlanPeripheralScatterOrder(
        int[] leftLens, int leftCount, int unpacedL,
        int[] rightLens, int rightCount, int unpacedR,
        bool isFramedTcp,
        uint baseSeq,
        int[] scatterOffsetsL, uint[] scatterSeqsL,
        int[] scatterOffsetsR, uint[] scatterSeqsR,
        int[] destLens,
        out int unpacedPrefix)
    {
        int dOff = 0, dIdx = 0, iL = 0, iR = 0;
        void PlaceL(int idx)
        {
            var len = leftLens[idx];
            scatterOffsetsL[idx] = dOff;
            scatterSeqsL[idx] = baseSeq + (uint)dIdx;
            destLens[dIdx++] = len;
            dOff += len;
        }
        void PlaceR(int idx)
        {
            var len = rightLens[idx];
            scatterOffsetsR[idx] = dOff;
            scatterSeqsR[idx] = baseSeq + (uint)dIdx;
            destLens[dIdx++] = len;
            dOff += len;
        }

        if (isFramedTcp)
        {
            unpacedPrefix = 0;
            while (iL < leftCount) PlaceL(iL++);
            while (iR < rightCount) PlaceR(iR++);
            return dIdx;
        }

        var pL = Math.Clamp(unpacedL, 0, Math.Min(6, leftCount / 4));
        var pR = Math.Clamp(unpacedR, 0, Math.Min(6, rightCount / 4));
        var targetL = Math.Min(leftCount, Math.Max(pL, (leftCount * 20 + 99) / 100));
        var targetR = Math.Min(rightCount, Math.Max(pR, (rightCount * 20 + 99) / 100));

        while (iL < pL) PlaceL(iL++);
        while (iR < pR) PlaceR(iR++);
        unpacedPrefix = pL + pR;

        while (iL < targetL || iR < targetR)
        {
            if (iL < targetL) PlaceL(iL++);
            if (iR < targetR) PlaceR(iR++);
        }
        while (iL < leftCount) PlaceL(iL++);
        while (iR < rightCount) PlaceR(iR++);
        return dIdx;
    }

    /// <summary>
    /// Shared wire-ordering planner for foveated focus L/R datagrams:
    /// - Framed TCP: all of Focus L then all of Focus R so Android Stage 1a starts Focus L GPU decode
    ///   while Focus R is still crossing the wire.
    /// - Wi-Fi UDP: round-robin interleave the unpaced critical LL prefix (~15%, up to 8 pkts/eye)
    ///   for symmetric partial-focus rescue, then finish Focus L before Focus R for overlapped decode.
    /// </summary>
    public static int PlanFocusScatterOrder(
        int[] leftLens, int leftCount,
        int[] rightLens, int rightCount,
        bool isFramedTcp,
        uint baseSeq,
        int[] scatterOffsetsL, uint[] scatterSeqsL,
        int[] scatterOffsetsR, uint[] scatterSeqsR,
        int[] destLens,
        out int unpacedPrefix)
    {
        int dOff = 0, dIdx = 0, iL = 0, iR = 0;
        void PlaceL(int idx)
        {
            var len = leftLens[idx];
            scatterOffsetsL[idx] = dOff;
            scatterSeqsL[idx] = baseSeq + (uint)dIdx;
            destLens[dIdx++] = len;
            dOff += len;
        }
        void PlaceR(int idx)
        {
            var len = rightLens[idx];
            scatterOffsetsR[idx] = dOff;
            scatterSeqsR[idx] = baseSeq + (uint)dIdx;
            destLens[dIdx++] = len;
            dOff += len;
        }

        if (isFramedTcp)
        {
            unpacedPrefix = 0;
            while (iL < leftCount) PlaceL(iL++);
            while (iR < rightCount) PlaceR(iR++);
            return dIdx;
        }

        var totalCount = leftCount + rightCount;
        var prefixTarget = totalCount > 12
            ? Math.Clamp((totalCount * 15) / 100, 4, Math.Min(16, totalCount - 4))
            : totalCount;
        var pL = Math.Min(leftCount, (prefixTarget + 1) / 2);
        var pR = Math.Min(rightCount, prefixTarget - pL);
        while (iL < pL || iR < pR)
        {
            if (iL < pL) PlaceL(iL++);
            if (iR < pR) PlaceR(iR++);
        }
        unpacedPrefix = dIdx;
        while (iL < leftCount) PlaceL(iL++);
        while (iR < rightCount) PlaceR(iR++);
        return dIdx;
    }

    /// <summary>
    /// Combines encrypted Left and Right peripheral datagram streams using <see cref="PlanPeripheralScatterOrder"/>.
    /// </summary>
    public static int InterleavePeripheralDatagrams(
        byte[] leftBuf, int[] leftLens, int leftCount, int unpacedL,
        byte[] rightBuf, int[] rightLens, int rightCount, int unpacedR,
        byte[] destBuf, int[] destLens, out int unpacedPrefix)
    {
        var offsetsL = new int[leftCount];
        var offsetsR = new int[rightCount];
        var seqsL = new uint[leftCount];
        var seqsR = new uint[rightCount];
        var dIdx = PlanPeripheralScatterOrder(
            leftLens, leftCount, unpacedL,
            rightLens, rightCount, unpacedR,
            isFramedTcp: false, baseSeq: 0u,
            offsetsL, seqsL, offsetsR, seqsR, destLens, out unpacedPrefix);
        int lOff = 0;
        for (int i = 0; i < leftCount; i++)
        {
            Buffer.BlockCopy(leftBuf, lOff, destBuf, offsetsL[i], leftLens[i]);
            lOff += leftLens[i];
        }
        int rOff = 0;
        for (int i = 0; i < rightCount; i++)
        {
            Buffer.BlockCopy(rightBuf, rOff, destBuf, offsetsR[i], rightLens[i]);
            rOff += rightLens[i];
        }
        return dIdx;
    }

    /// <summary>
    /// Combines encrypted Focus L and Focus R datagrams using <see cref="PlanFocusScatterOrder"/>.
    /// </summary>
    public static int InterleaveFocusDatagrams(
        byte[] leftBuf, int[] leftLens, int leftCount,
        byte[] rightBuf, int[] rightLens, int rightCount,
        byte[] destBuf, int[] destLens)
    {
        var offsetsL = new int[leftCount];
        var offsetsR = new int[rightCount];
        var seqsL = new uint[leftCount];
        var seqsR = new uint[rightCount];
        var dIdx = PlanFocusScatterOrder(
            leftLens, leftCount, rightLens, rightCount,
            isFramedTcp: false, baseSeq: 0u,
            offsetsL, seqsL, offsetsR, seqsR, destLens, out _);
        int lOff = 0;
        for (int i = 0; i < leftCount; i++)
        {
            Buffer.BlockCopy(leftBuf, lOff, destBuf, offsetsL[i], leftLens[i]);
            lOff += leftLens[i];
        }
        int rOff = 0;
        for (int i = 0; i < rightCount; i++)
        {
            Buffer.BlockCopy(rightBuf, rOff, destBuf, offsetsR[i], rightLens[i]);
            rOff += rightLens[i];
        }
        return dIdx;
    }

    private int SendFoveatedSkipFrame(
        uint wireFrameIndex,
        ushort periphW, ushort periphH,
        ushort focusOffLX, ushort focusOffLY,
        ushort focusOffRX, ushort focusOffRY,
        ushort focusCropW, ushort focusCropH,
        ushort focusW, ushort focusH,
        bool focusChroma444,
        bool focusCdf97 = false) =>
        SendFoveatedSkipFrame(
            wireFrameIndex, periphW, periphH, focusOffLX, focusOffLY, focusOffRX, focusOffRY,
            focusCropW, focusCropH, focusW, focusH, focusChroma444, focusCdf97,
            isHybrid: false, periphHeaderYCoCg: _clientSupportsHeaderYCoCg ? _useYCoCg : null,
            focusHeaderYCoCg: _clientSupportsHeaderYCoCg ? _useYCoCg : null, out _);

    private int SendFoveatedSkipFrame(
        uint wireFrameIndex,
        ushort periphW, ushort periphH,
        ushort focusOffLX, ushort focusOffLY,
        ushort focusOffRX, ushort focusOffRY,
        ushort focusCropW, ushort focusCropH,
        ushort focusW, ushort focusH,
        bool focusChroma444,
        bool focusCdf97,
        bool isHybrid,
        bool? periphHeaderYCoCg,
        bool? focusHeaderYCoCg,
        out long wireBytes)
    {
        Span<byte> hdr = stackalloc byte[FoveatedGeometry.FoveatedViewHeaderSize];
        var dOff = 0;
        var dIdx = 0;
        var viewCount = isHybrid ? 3 : 4;
        var slot = _pacedSender.AcquireSlot(_skipScratchBuf.Length, viewCount);
        lock (_wireSendLock)
        {
            // Pure PyroWave: focus L (2), focus R (3), periph L (0), periph R (1).
            // Hybrid: periph (0), focus L (2), focus R (3) — View 1 is unused.
            for (var step = 0; step < viewCount; step++)
            {
                byte viewIdx = isHybrid
                    ? step switch { 0 => (byte)0, 1 => (byte)2, _ => (byte)3 }
                    : step switch { 0 => (byte)2, 1 => (byte)3, 2 => (byte)0, _ => (byte)1 };
                if (viewIdx < 2)
                {
                    FoveatedGeometry.WriteFoveatedHeader(
                        hdr, 0, 0, periphW, periphH, periphW, periphH, chroma444: false, skip: true, ycocg: periphHeaderYCoCg);
                }
                else
                {
                    var ox = viewIdx == 2 ? focusOffLX : focusOffRX;
                    var oy = viewIdx == 2 ? focusOffLY : focusOffRY;
                    FoveatedGeometry.WriteFoveatedHeader(
                        hdr, ox, oy, focusCropW, focusCropH, focusW, focusH, chroma444: focusChroma444, skip: true, cdf97: focusCdf97, ycocg: focusHeaderYCoCg);
                }
                var cnt = _wire.FragmentsWithFec(
                    hdr,
                    PyrolinkVR.Protocol.Channel.Video,
                    wireFrameIndex, viewIdx,
                    _skipScratchBuf, _skipScratchLens, 0, 0);
                if (cnt == 1)
                {
                    var len = _skipScratchLens[0];
                    Buffer.BlockCopy(_skipScratchBuf, 0, slot.Buffer, dOff, len);
                    dOff += len;
                    slot.PacketLengths[dIdx++] = len;
                }
            }
        }
        wireBytes = dOff;
        _pacedSender.Submit(slot, dIdx, 0L, 0);
        _fragmentsSent = _pacedSender.SentCount;
        _fragmentsRejected = _pacedSender.RejectedCount;
        return dIdx;
    }

    private void EnsureScatterScratch(int countL, int countR)
    {
        if (_periphScratchLensL.Length < countL) _periphScratchLensL = new int[countL];
        if (_periphScratchLensR.Length < countR) _periphScratchLensR = new int[countR];
        if (_scatterOffsetsL.Length < countL) _scatterOffsetsL = new int[countL];
        if (_scatterOffsetsR.Length < countR) _scatterOffsetsR = new int[countR];
        if (_scatterSeqsL.Length < countL) _scatterSeqsL = new uint[countL];
        if (_scatterSeqsR.Length < countR) _scatterSeqsR = new uint[countR];
    }

    private void EncryptPairParallelIntoSlot(
        DatagramCodec wire,
        uint wireFrameIndex,
        byte leftViewIdx, byte[] leftPayload, int leftPayloadLength,
        byte rightViewIdx, byte[] rightPayload, int rightPayloadLength,
        byte[] destBuffer,
        int fecGroupSize,
        SecureSession.SendEpochHandle epochHandle)
    {
        // Dispatch Right-eye AES-256-GCM + SIMD XOR-FEC onto the persistent EyePacketize worker
        // thread while encrypting Left-eye concurrently on this thread directly into disjoint
        // interleaved offsets in destBuffer (zero intermediate copy, zero _wireSendLock hold).
        _eyeWorkerEncryptMode = true;
        _eyeEncWire = wire;
        _eyeEncPayload = rightPayload;
        _eyeEncPayloadLen = rightPayloadLength;
        _eyeEncWireFrame = wireFrameIndex;
        _eyeEncViewIdx = rightViewIdx;
        _eyeEncDest = destBuffer;
        _eyeEncFecGroup = fecGroupSize;
        EnsureViewFinishWorkersStarted();
        _eyeEncEpochHandle = epochHandle;
        _eyePktDone.Reset();
        _eyePktStart.Set();

        wire.FragmentsWithFecAtOffsets(
            leftPayload.AsSpan(0, leftPayloadLength),
            PyrolinkVR.Protocol.Channel.Video,
            wireFrameIndex, leftViewIdx,
            destBuffer, _scatterOffsetsL, _scatterSeqsL, fecGroupSize, epochHandle);

        _eyePktDone.Wait();
        if (_eyePktException is { } rex)
        {
            _eyePktException = null;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(rex).Throw();
        }
    }

    private int SendFoveatedFocusPair(
        uint wireFrameIndex,
        byte[] leftPayload, int leftPayloadLength,
        byte[] rightPayload, int rightPayloadLength,
        int fecGroupSize,
        long focusTailPaceTicks) =>
        SendFoveatedFocusPair(wireFrameIndex, leftPayload, leftPayloadLength, rightPayload, rightPayloadLength, fecGroupSize, focusTailPaceTicks, out _);

    private int SendFoveatedFocusPair(
        uint wireFrameIndex,
        byte[] leftPayload, int leftPayloadLength,
        byte[] rightPayload, int rightPayloadLength,
        int fecGroupSize,
        long focusTailPaceTicks,
        out long wireBytes)
    {
        var wire = Volatile.Read(ref _wire);
        var maxFragsL = wire.FragmentCountWithFec(leftPayloadLength, fecGroupSize);
        var maxFragsR = wire.FragmentCountWithFec(rightPayloadLength, fecGroupSize);
        EnsureScatterScratch(maxFragsL, maxFragsR);

        var countL = wire.ComputePacketLengthsWithFec(leftPayloadLength, fecGroupSize, _periphScratchLensL);
        var countR = wire.ComputePacketLengthsWithFec(rightPayloadLength, fecGroupSize, _periphScratchLensR);
        var totalCount = countL + countR;
        var totalBytes = wire.FragmentedSizeWithFec(leftPayloadLength, fecGroupSize) +
                         wire.FragmentedSizeWithFec(rightPayloadLength, fecGroupSize);

        var slot = _pacedSender.AcquireSlot(totalBytes, totalCount);
        var baseSeq = _session.ReserveSequenceRange(PyrolinkVR.Protocol.Channel.Video, totalCount, out var epochHandle);

        var dIdx = PlanFocusScatterOrder(
            _periphScratchLensL, countL,
            _periphScratchLensR, countR,
            isFramedTcp: _tcpChannel is not null,
            baseSeq,
            _scatterOffsetsL, _scatterSeqsL,
            _scatterOffsetsR, _scatterSeqsR,
            slot.PacketLengths,
            out var plannedUnpacedPrefix);

        EncryptPairParallelIntoSlot(
            wire, wireFrameIndex,
            2, leftPayload, leftPayloadLength,
            3, rightPayload, rightPayloadLength,
            slot.Buffer, fecGroupSize, epochHandle);

        // Keep the coarse LL critical prefix (~15% of Focus) unpaced for immediate Stage-1
        // arrival, and apply the unified frame-wide Focus tail pacing share over Wi-Fi.
        long focusPaceTicks = 0L;
        int unpacedPrefixCount = 0;
        if (_tcpChannel is null && focusTailPaceTicks > 0L && dIdx > 12)
        {
            unpacedPrefixCount = plannedUnpacedPrefix;
            focusPaceTicks = focusTailPaceTicks;
        }

        long focusWireSum = 0;
        for (var i = 0; i < dIdx; i++)
            focusWireSum += slot.PacketLengths[i];
        wireBytes = focusWireSum;
        _pacedSender.Submit(slot, dIdx, focusPaceTicks, unpacedPrefixCount);
        _fragmentsSent = _pacedSender.SentCount;
        _fragmentsRejected = _pacedSender.RejectedCount;
        return dIdx;
    }

    private int SendFoveatedPeripheralPair(
        uint wireFrameIndex,
        byte[] leftPayload, int leftPayloadLength, int critLeftPackets,
        byte[] rightPayload, int rightPayloadLength, int critRightPackets,
        int fecGroupSize,
        ref long remainingFramePaceTicks,
        ref int remainingFrameDatagrams)
    {
        var wire = Volatile.Read(ref _wire);
        var maxFragsL = wire.FragmentCountWithFec(leftPayloadLength, fecGroupSize);
        var maxFragsR = wire.FragmentCountWithFec(rightPayloadLength, fecGroupSize);
        EnsureScatterScratch(maxFragsL, maxFragsR);

        var countL = wire.ComputePacketLengthsWithFec(leftPayloadLength, fecGroupSize, _periphScratchLensL);
        var countR = wire.ComputePacketLengthsWithFec(rightPayloadLength, fecGroupSize, _periphScratchLensR);
        var totalCount = countL + countR;
        var totalBytes = wire.FragmentedSizeWithFec(leftPayloadLength, fecGroupSize) +
                         wire.FragmentedSizeWithFec(rightPayloadLength, fecGroupSize);

        var slot = _pacedSender.AcquireSlot(totalBytes, totalCount);
        var baseSeq = _session.ReserveSequenceRange(PyrolinkVR.Protocol.Channel.Video, totalCount, out var epochHandle);

        var critLWithFec = critLeftPackets + (fecGroupSize > 0 ? critLeftPackets / fecGroupSize : 0);
        var critRWithFec = critRightPackets + (fecGroupSize > 0 ? critRightPackets / fecGroupSize : 0);
        var dIdx = PlanPeripheralScatterOrder(
            _periphScratchLensL, countL, critLWithFec,
            _periphScratchLensR, countR, critRWithFec,
            isFramedTcp: _tcpChannel is not null,
            baseSeq,
            _scatterOffsetsL, _scatterSeqsL,
            _scatterOffsetsR, _scatterSeqsR,
            slot.PacketLengths,
            out var unpacedPrefix);

        EncryptPairParallelIntoSlot(
            wire, wireFrameIndex,
            0, leftPayload, leftPayloadLength,
            1, rightPayload, rightPayloadLength,
            slot.Buffer, fecGroupSize, epochHandle);

        var denom = Math.Max(dIdx, remainingFrameDatagrams);
        var paceTicks = StreamerScheduling.ComputeRemainingFramePaceTicks(
            remainingFramePaceTicks, 0L, dIdx, denom);
        remainingFramePaceTicks = Math.Max(0L, remainingFramePaceTicks - paceTicks);
        remainingFrameDatagrams = Math.Max(0, remainingFrameDatagrams - dIdx);

        _pacedSender.Submit(slot, dIdx, _tcpChannel is not null ? 0L : paceTicks, unpacedPrefix);
        _fragmentsSent = _pacedSender.SentCount;
        _fragmentsRejected = _pacedSender.RejectedCount;
        return dIdx;
    }

    /// <summary>Fragments the kernel refused to queue since the last report, then resets.</summary>
    /// <remarks>
    /// A non-zero value here is direct proof that the send path, not the codec, is losing
    /// frames: the client's "frame N not ready" messages name exactly this failure, but from
    /// the receiving side where it is indistinguishable from network loss.
    /// </remarks>
    public long TakeRejectedFragments()
    {
        var current = _pacedSender.RejectedCount;
        var rejected = Math.Max(0, current - _fragmentsRejectedReported);
        _fragmentsRejectedReported = current;
        _fragmentsRejected = 0;
        _fragmentsSent = 0;
        return rejected;
    }

    public static long TicksToUs(long ticks, long frequency) =>
        (ticks / frequency) * 1_000_000L + (ticks % frequency) * 1_000_000L / frequency;

    private static long NowUs() => TicksToUs(Stopwatch.GetTimestamp(), Stopwatch.Frequency);

    /// <summary>
    /// Opens the SteamVR driver's frame source, or explains why it cannot be opened here.
    /// </summary>
    private static ScreenCaptureSelection CreateVrSelection()
    {
        var vr = ScreenCaptureFactory.TryCreateVr(out var reason);
        if (vr is null)
        {
            throw new PlatformNotSupportedException(
                $"{reason} Start SteamVR with the PyrolinkVR driver installed, or use desktop mode.");
        }

        return new ScreenCaptureSelection(
            vr, vr.Width, vr.Height,
            $"VR source: SteamVR driver, side-by-side {vr.Width}x{vr.Height}");
    }

    private static double Elapsed(long startTicks) =>
        (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;

    /// <summary>
    /// Re-targets the active host stream to a newly handshaken client endpoint and session keypair
    /// without restarting encoders, capture, or SteamVR.
    /// </summary>
    public void ResumeClient(
        IPEndPoint newClient,
        ReadOnlySpan<byte> clientPublicKey,
        ReadOnlySpan<byte> hostPrivate,
        ReadOnlySpan<byte> hostPublic,
        int videoPayloadSize = DatagramHeader.SafePayloadSize,
        bool clientSupportsSkipFrames = false,
        bool useYCoCg = false,
        int clientMaxImageRectWidth = 0,
        int clientMaxImageRectHeight = 0,
        bool useLogQuantCompact1 = false,
        bool isWiredEthernet = false,
        FramedTcpDatagramChannel? newTcpChannel = null,
        FramedTcpDatagramChannel? newControlTcpChannel = null,
        bool clientSupportsHeaderYCoCg = false,
        bool clientSupportsHybridFocusYCoCg = false,
        bool clientSupportsHybridSkipFrames = false)
    {
        ArgumentNullException.ThrowIfNull(newClient);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var nextKeys = SessionCrypto.DeriveKeys(hostPrivate, clientPublicKey, hostPublic, sessionId: 1, SessionRole.Streamer);
        var nextSession = new SecureSession(nextKeys, sessionId: 1);
        var useTcp = newTcpChannel is not null;
        var effectivePayloadSize = useTcp
            ? DatagramHeader.MaxFramedTcpPayloadSize
            : Math.Clamp(videoPayloadSize, DatagramHeader.SafePayloadSize, DatagramHeader.MaxPayloadSize);
        var nextWire = new DatagramCodec(nextSession, effectivePayloadSize, allowLargeFramedPayload: useTcp);
        if (newTcpChannel is not null)
        {
            newTcpChannel.EnsureVideoQueueCapBytes(
                FramedTcpDatagramChannel.ComputeVideoQueueCapBytes(Volatile.Read(ref _configuredBitrateMbps), _targetFps));
        }

        double ignoredSendMs = 0.0;
        DrainViewFinish(ref ignoredSendMs);
        DrainHwFinish();
        _pacedSender.Flush(100);
        FramedTcpDatagramChannel? oldTcp = null;
        FramedTcpDatagramChannel? oldCtrlTcp = null;
        lock (_trackingPumpLock)
        lock (_wireSendLock)
        {
            if (_disposed)
            {
                nextSession.Dispose();
                newTcpChannel?.Dispose();
                newControlTcpChannel?.Dispose();
                return;
            }
            var oldSession = _session;
            oldTcp = _tcpChannel;
            oldCtrlTcp = _tcpControlChannel;
            _tcpChannel = newTcpChannel;
            _tcpControlChannel = newControlTcpChannel;
            _isWiredEthernet = isWiredEthernet;
            _socketQos?.Dispose();
            _socket.Connect(newClient);
            _activeClient = newClient;
            _socketQos = SocketQos.ApplyVideoDscp(_socket.Client);
            _session = nextSession;
            _wire = nextWire;
            _tracking.ResetCodec(nextWire);
            Interlocked.Exchange(ref _clientDisconnected, 0);
            _suppressByeOnDispose = false;
            _lastPublishedPoseId = 0;
            _lastWirePoseId = 0;
            _lastWireFrameIndex = 0;
            _dupIndex = 0;
            _clientSupportsSkipFrames = clientSupportsSkipFrames;
            _clientSupportsHeaderYCoCg = clientSupportsHeaderYCoCg;
            _clientSupportsHybridFocusYCoCg = clientSupportsHybridFocusYCoCg;
            _clientSupportsHybridSkipFrames = clientSupportsHybridSkipFrames;
            _useYCoCg = useYCoCg;
            _hasEverSeenLiveGaze = false;
            _lastHybridPeriphMask = null;
            _vfHybridMode = false;
            _vfHybridHwPeriph = null;
            _hybridPeriphPicSeq = 0;
            _vfHybridFaultMessage = null;
            _vfLastHybridOk = false;
            _useLogQuantCompact1 = useLogQuantCompact1;
            _clientMaxImageRectWidth = clientMaxImageRectWidth;
            _clientMaxImageRectHeight = clientMaxImageRectHeight;
            if (_foveatedEncoders is not null)
            {
                bool crOnReconnect;
                lock (_settingsLock) crOnReconnect = _conditionalReplenishmentEnabled;
                var reconnectYCoCg = _backend is HybridFoveatedEncoderBackend
                    ? (useYCoCg && clientSupportsHybridFocusYCoCg)
                    : useYCoCg;
                foreach (var fe in _foveatedEncoders)
                {
                    if (fe is IPyroWaveViewTuning pw)
                    {
                        pw.SetYCoCg(reconnectYCoCg);
                        pw.SetLogQuantCompact1(useLogQuantCompact1);
                        pw.SetConditionalReplenishment(crOnReconnect);
                    }
                    fe?.RequestKeyframe();
                }
                _activeConditionalReplenishment = crOnReconnect;
            }
            else
            {
                if (_encoder is IPyroWaveViewTuning pw)
                {
                    pw.SetYCoCg(useYCoCg);
                    pw.SetLogQuantCompact1(useLogQuantCompact1);
                }
                _encoder.RequestKeyframe();
            }
            _hasSentRealFoveatedFrame = false;
            _consecSkipFrames = 0;
            lock (_settingsLock)
            {
                _minFeedbackRttMs = 0;
                _smoothedPcWorkMs = 0;
                _smoothedPoseToSubMs = 0;
                _recentMaxPcWorkMs = 0;
                _abrDelayStreak = 0;
                _abrWireBytesSum = 0;
                _abrWireFrameCount = 0;
                _lastAbrCutTick = 0;
                _abrCutWindowStartTick = 0;
                _abrCutWindowCount = 0;
                _paceScale = StreamerScheduling.DefaultPaceScale;
                _paceScaleFloor = StreamerScheduling.MinPaceFloor;
                _wmmQosProber.Reset();
                _clientGpuGovernor.Reset(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
                _clientGpuOverloaded = false;
                _clientGpuCdf97Overloaded = false;
                _latestGpuDrawMs = 0.0;
                _latestWaitPeriodRatio = 1.0;
                _emaDrainBytesPerMs = 0.0;
                _emaRxSpanMs = 0.0;
                _lastPlannedPcPaceMs = 0.0;
                _emaExcessSpanMs = 0.0;
                _paceCleanStreak = 0;
                _feedbackRejectedReported = _pacedSender.RejectedCount;
                _qosCongestionStreak = 0;
                _qosCleanStreak = 0;
                _qosDisabled = false;
                Volatile.Write(ref _lastPcStallTick, 0L);
                _fecGroupSize = DatagramCodec.DefaultFecGroupSize;
                _fecCleanStreak = 0;
                _latestPhaseErrMs = 0f;
                _latestPhaseSeq = 0;
                _abrStartedTick = Stopwatch.GetTimestamp();
                _motionBitrateScale = 1.0;
                _motionProactiveFloor = StreamerScheduling.MotionCleanMinScale;
                _motionCleanStreak = 0;
                _latestFeedbackQDelayMs = 0.0;
                _lastTurnActivityTick = 0;
                _yawRfMap.Reset();
                _dynamicPeriphScale = _liveViewSplit.PeripheralScale;
                _dynamicPeriphHoldSec = 0.0;
                _dynamicPeriphCooldownSec = 0.0;
                _dynamicPeriphDeferSec = 0.0;
                _latestGpuDecodeMs = 0.0;
                _latestDecodeRepeats = 0;
                _decodeEscalationSteps = 0;
                _decodeCleanHoldSec = 0.0;
                _lastMotionTick = 0;
                _lastStatSendTick = 0;
                _statGameMsSum = 0;
                _statEncodeMsSum = 0;
                _statWireBytesSum = 0;
                _statMbpsSum = 0;
                _statSamples = 0;
                _diagFeedbackCount = 0;
                _diagQDelaySumMs = 0;
                _diagQDelayMaxMs = 0;
                _diagLossFrames = 0;
                _diagFecRepaired = 0;
                _diagMaxBurstLoss = 0;
                _diagAbrCuts = 0;
                if (_rateController is not null)
                    _rateController.SetCeilingBps(_rateController.MaxBps);
            }
            oldSession.Dispose();
        }
        lock (_audioLock)
        {
            _micRenderer?.Reset();
        }
        if (oldCtrlTcp is not null && !ReferenceEquals(oldCtrlTcp, newControlTcpChannel))
        {
            try { oldCtrlTcp.Dispose(); } catch { }
        }
        if (oldTcp is not null && !ReferenceEquals(oldTcp, newTcpChannel))
        {
            try { oldTcp.Dispose(); } catch { }
        }
        if (_options.Source == FrameSource.Vr)
        {
            bool hudEnabled;
            byte hudSeq;
            StreamerLogLevel logLevel;
            byte logSeq;
            lock (_settingsLock)
            {
                hudEnabled = _hudOverlayEnabled;
                _lastClientHudSeq = -1;
                _hudCommandSeq = StreamerScheduling.NextControlCommandSeq(_hudCommandSeq);
                hudSeq = _hudCommandSeq;
                logLevel = _logLevel;
                _logCommandSeq = StreamerScheduling.NextControlCommandSeq(_logCommandSeq);
                logSeq = _logCommandSeq;
            }
            StreamerScheduling.EncodeHudControlPayload(hudEnabled, hudSeq, _hudControlPayload);
            SendSmallControlPacket(_hudControlPayload, _hudControlDatagram);
            StreamerScheduling.EncodeLogLevelControlPayload(logLevel, logSeq, _logControlPayload);
            SendSmallControlPacket(_logControlPayload, _logControlDatagram);
            bool compOn, lumaOn, qualityTier, smoothBuf;
            byte sharpSeq;
            lock (_settingsLock)
            {
                compOn = _compositorFilter;
                lumaOn = _clientLumaSharpen;
                smoothBuf = _smoothJitterBuffer;
                _sharpCommandSeq = StreamerScheduling.NextControlCommandSeq(_sharpCommandSeq);
                sharpSeq = _sharpCommandSeq;
                var activeMbps = _rateController is not null
                    ? _rateController.CurrentBps / 1_000_000.0
                    : _configuredBitrateMbps;
                qualityTier = activeMbps >= 100.0;
            }
            StreamerScheduling.EncodeSharpenControlPayload(compOn, lumaOn, qualityTier, sharpSeq, _sharpControlPayload, smoothBuf);
            SendSmallControlPacket(_sharpControlPayload, _sharpControlDatagram);
            SendCodecControlPacket(_backend.CodecId);
        }
    }

    private void EchoPing(ReadOnlySpan<byte> payload)
    {
        if (_disposed || payload.IsEmpty || payload.Length > 64) return;
        int wireLen;
        lock (_wireSendLock)
        {
            if (_disposed) return;
            wireLen = _wire.SingleFragmented(payload, PyrolinkVR.Protocol.Channel.Ping, 0, _pongDatagram);
        }
        try
        {
            SendControlDatagram(_pongDatagram.AsSpan(0, wireLen));
        }
        catch
        {
        }
    }

    internal static float ComputeMeasuredWireMbps(long wireBytes, double elapsedSec, double fallbackMbps)
    {
        if (wireBytes > 0 && elapsedSec > 0.001)
            return (float)(wireBytes * 8.0 / elapsedSec / 1e6);
        return (float)Math.Max(0.0, fallbackMbps);
    }

    private void MaybeSendTelemetryStat(double gameMs, double encodeMs, double effectiveMbps, double rttPcWorkMs = -1.0, long wireBytes = 0)
    {
        if (_options.Source != FrameSource.Vr || _disposed) return;
        _statGameMsSum += gameMs;
        _statEncodeMsSum += encodeMs;
        _statWireBytesSum += wireBytes;
        _statMbpsSum += effectiveMbps;
        _statSamples++;

        // Allow tracking full PC frame-production latency (including heavy DX12/OpenXR mods and
        // level-load hitches up to the 500 ms poseAge clamp) so PC stalls do not leak into Wi-Fi qDelay.
        const double maxPcWorkMs = 1500.0;
        var totalWork = Math.Clamp(rttPcWorkMs >= 0.0 ? rttPcWorkMs : (gameMs + encodeMs), 0.0, maxPcWorkMs);
        lock (_settingsLock)
        {
            if (totalWork > _recentMaxPcWorkMs)
                _recentMaxPcWorkMs = totalWork;
            if (_smoothedPcWorkMs <= 0.0)
            {
                _smoothedPcWorkMs = totalWork;
            }
            else
            {
                // Track large compositor/pipeline depth transitions quickly in both directions
                // (and decay promptly once a stall clears) so scene transitions never corrupt
                // _minFeedbackRttMs or manufacture phantom Wi-Fi qDelay.
                var delta = totalWork - _smoothedPcWorkMs;
                var alpha = delta < -2.5 ? 0.45 : (delta > 2.5 ? 0.35 : 0.15);
                _smoothedPcWorkMs = _smoothedPcWorkMs * (1.0 - alpha) + totalWork * alpha;
            }
        }

        var nowTick = Stopwatch.GetTimestamp();
        var prevTick = _lastStatSendTick;
        var elapsedSec = prevTick != 0 ? (nowTick - prevTick) / (double)Stopwatch.Frequency : 0.0;
        if (prevTick != 0 && elapsedSec < 0.250)
            return;
        _lastStatSendTick = nowTick;

        var n = Math.Max(1, _statSamples);
        var avgGame = (float)(_statGameMsSum / n);
        var avgEncode = (float)(_statEncodeMsSum / n);
        var fallbackMbps = _statMbpsSum / n;
        var avgMbps = ComputeMeasuredWireMbps(_statWireBytesSum, elapsedSec, fallbackMbps);
        _statGameMsSum = 0;
        _statEncodeMsSum = 0;
        _statWireBytesSum = 0;
        _statMbpsSum = 0;
        _statSamples = 0;

        byte flags = 0;
        byte motionPct;
        byte hudSeq;
        byte logSeq;
        int targetFps;
        int cfgMbps;
        double focusPsnrDb;
        double periphPsnrDb;
        lock (_settingsLock)
        {
            if (_foveatedEncoders is not null || _singleStreamHwWarpActive) flags |= 1 << 0;
            if (_motionBitrateEnabled) flags |= 1 << 1;
            if (_focusChroma == PyrowaveChromaSubsampling.Chroma444)
                flags |= 1 << 2;
            if (_hudOverlayEnabled) flags |= 1 << 3;
            if (_logLevel == StreamerLogLevel.Debug) flags |= 1 << 4;
            var rawReprojMode = Volatile.Read(ref _reprojectionModeInt);
            var statReprojMode = rawReprojMode >= 0 ? (MotionReprojectionMode)rawReprojMode : _options.MotionReprojectionMode;
            flags |= (byte)((((int)statReprojMode) & 0x03) << 5);
            if (_halfRateController.IsHalfRateLocked) flags |= 1 << 7;
            hudSeq = _hudCommandSeq;
            logSeq = _logCommandSeq;
            motionPct = (byte)Math.Clamp((int)Math.Round(_motionBitrateScale * 100.0), 0, 100);
            targetFps = _targetFps;
            cfgMbps = _configuredBitrateMbps;
            focusPsnrDb = _focusEstPsnrEma;
            periphPsnrDb = _periphEstPsnrEma;
        }

        _statPayload.AsSpan().Clear();
        "STAT"u8.CopyTo(_statPayload);
        BinaryPrimitives.WriteSingleLittleEndian(_statPayload.AsSpan(4, 4), avgGame);
        BinaryPrimitives.WriteSingleLittleEndian(_statPayload.AsSpan(8, 4), avgEncode);
        BinaryPrimitives.WriteSingleLittleEndian(_statPayload.AsSpan(12, 4), avgMbps);
        BinaryPrimitives.WriteUInt16LittleEndian(_statPayload.AsSpan(16, 2), (ushort)Math.Clamp(targetFps, 0, ushort.MaxValue));
        _statPayload[18] = flags;
        _statPayload[19] = motionPct;
        BinaryPrimitives.WriteUInt16LittleEndian(_statPayload.AsSpan(20, 2), (ushort)Math.Clamp(cfgMbps, 0, ushort.MaxValue));
        _statPayload[22] = hudSeq;
        _statPayload[23] = logSeq;
        var gpu = _backend.GpuDeviceName;
        if (!string.IsNullOrWhiteSpace(gpu))
        {
            var utf8Len = System.Text.Encoding.UTF8.GetBytes(gpu.AsSpan(), _statPayload.AsSpan(24, 47));
            _statPayload[24 + utf8Len] = 0;
        }
        static ushort EncodePsnrX10(double db) =>
            (double.IsFinite(db) && db > 0.0) ? (ushort)Math.Clamp((int)Math.Round(db * 10.0), 1, 999) : (ushort)0;
        BinaryPrimitives.WriteUInt16LittleEndian(_statPayload.AsSpan(72, 2), EncodePsnrX10(focusPsnrDb));
        BinaryPrimitives.WriteUInt16LittleEndian(_statPayload.AsSpan(74, 2), EncodePsnrX10(periphPsnrDb));

        int wireLen;
        lock (_wireSendLock)
        {
            if (_disposed) return;
            wireLen = _wire.SingleFragmented(_statPayload, PyrolinkVR.Protocol.Channel.Control, _statControlFrameIndex++, _statDatagram);
        }
        try
        {
            SendControlDatagram(_statDatagram.AsSpan(0, wireLen));
        }
        catch
        {
        }
    }

    private int _mtuFallbackLogged;

    private void OnPacerMessageSizeError()
    {
        lock (_wireSendLock)
        {
            if (_disposed || _wire.PayloadSize <= DatagramHeader.SafePayloadSize) return;
            _wire = new DatagramCodec(_session, DatagramHeader.SafePayloadSize);
        }
        if (Interlocked.Exchange(ref _mtuFallbackLogged, 1) == 0)
        {
            Console.WriteLine($"  mtu         local EMSGSIZE on >{DatagramHeader.SafePayloadSize} B payload; fell back to {DatagramHeader.SafePayloadSize} B");
        }
    }

    private void SendReconnectNotice()
    {
        try
        {
            if (_disposed) return;
            var rcon = "RCON"u8;
            var needed = _wire.FragmentedSize(rcon.Length);
            var packet = new byte[needed];
            lock (_wireSendLock)
            {
                if (_disposed) return;
                _wire.Fragments(rcon, PyrolinkVR.Protocol.Channel.Control, (uint)_frameIndex, 0, packet);
            }
            for (var i = 0; i < 3; i++)
            {
                SendControlDatagram(packet);
                if (i < 2) Thread.Sleep(5);
            }
            // Give the async USB/Ethernet TCP send thread a brief moment to flush RCON
            // before HostSessionService cancels the loop and disposes the control socket.
            if (_tcpControlChannel is not null || _tcpChannel is not null)
            {
                Thread.Sleep(30);
            }
        }
        catch { /* best-effort */ }
    }

    private void SendBye()
    {
        try
        {
            if (_disposed || _suppressByeOnDispose) return;
            var bye = "BYE"u8;
            var needed = _wire.FragmentedSize(bye.Length);
            var packet = new byte[needed];
            lock (_wireSendLock)
            {
                if (_disposed) return;
                _wire.Fragments(bye, PyrolinkVR.Protocol.Channel.Control, (uint)_frameIndex, 0, packet);
            }
            for (var i = 0; i < 3; i++)
            {
                SendControlDatagram(packet);
                if (i < 2) Thread.Sleep(5);
            }
        }
        catch { /* best-effort */ }
    }

    // E0 codec byte accounting (debug log level only). Once a second per view class the finished
    // peripheral/focus bitstreams are copied and parsed on the thread pool, entirely off the frame
    // path, so the log shows where real-game bytes go and what a per-sub-block adaptive entropy
    // coder would save. Read-only: nothing here touches the bitstream.
    private readonly PyrolinkVR.Codec.BitstreamAccount _codecAcctPeriph = new();
    private readonly PyrolinkVR.Codec.BitstreamAccount _codecAcctFocus = new();
    private readonly object _codecAcctLock = new();
    private long _vfLastEncodedBytes;
    private readonly long[] _codecAcctLastTick = new long[2];
    private int _codecAcctInFlight;

    private void SampleFocusQualityControl(int encLeft, byte[]? leftBuf)
    {
        if (leftBuf is null || encLeft <= 0 || Volatile.Read(ref _focusQualInFlight) != 0)
            return;
        var now = Stopwatch.GetTimestamp();
        if (_focusQualLastTick != 0 &&
            (now - _focusQualLastTick) * 1000.0 / Stopwatch.Frequency < 500.0)
            return;
        _focusQualLastTick = now;
        var useV2 = _useLogQuantCompact1;
        var pool = System.Buffers.ArrayPool<byte>.Shared;
        var copy = pool.Rent(encLeft);
        Buffer.BlockCopy(leftBuf, FoveatedGeometry.FoveatedViewHeaderSize, copy, 0, encLeft);
        Interlocked.Exchange(ref _focusQualInFlight, 1);
        _ = Task.Run(() =>
        {
            try
            {
                if (PyrolinkVR.Codec.BitstreamAccount.TryEstimateStreamLumaHfPsnrDb(copy.AsSpan(0, encLeft), out var psnrDb, out _, logQuantCompact1: useV2))
                {
                    lock (_settingsLock)
                    {
                        _focusEstPsnrEma = _focusEstPsnrEma <= 0.0
                            ? psnrDb
                            : _focusEstPsnrEma + 0.25 * (psnrDb - _focusEstPsnrEma);
                        _focusQualityBucketTrim = FoveatedGeometry.UpdateFocusQualityBucketTrim(
                            _focusQualityBucketTrim, _focusEstPsnrEma, _focusQualityCeilingDb);
                    }
                }
            }
            catch
            {
                // Best-effort closed-loop trim.
            }
            finally
            {
                pool.Return(copy);
                Interlocked.Exchange(ref _focusQualInFlight, 0);
            }
        });
    }

    private void SamplePeripheralQuality(int encLeft, byte[]? leftBuf)
    {
        if (leftBuf is null || encLeft <= 0 || Volatile.Read(ref _periphQualInFlight) != 0)
            return;
        var now = Stopwatch.GetTimestamp();
        if (_periphQualLastTick != 0 &&
            (now - _periphQualLastTick) * 1000.0 / Stopwatch.Frequency < 500.0)
            return;
        _periphQualLastTick = now;
        var useV2 = _useLogQuantCompact1;
        var pool = System.Buffers.ArrayPool<byte>.Shared;
        var copy = pool.Rent(encLeft);
        Buffer.BlockCopy(leftBuf, FoveatedGeometry.FoveatedViewHeaderSize, copy, 0, encLeft);
        Interlocked.Exchange(ref _periphQualInFlight, 1);
        _ = Task.Run(() =>
        {
            try
            {
                if (PyrolinkVR.Codec.BitstreamAccount.TryEstimateStreamLumaHfPsnrDb(copy.AsSpan(0, encLeft), out var psnrDb, out _, logQuantCompact1: useV2))
                {
                    lock (_settingsLock)
                    {
                        _periphEstPsnrEma = _periphEstPsnrEma <= 0.0
                            ? psnrDb
                            : _periphEstPsnrEma + 0.25 * (psnrDb - _periphEstPsnrEma);
                    }
                }
            }
            catch
            {
                // Best-effort UI telemetry.
            }
            finally
            {
                pool.Return(copy);
                Interlocked.Exchange(ref _periphQualInFlight, 0);
            }
        });
    }

    private void SampleCodecAccounting(byte leftIdx, byte rightIdx, int encLeft, int encRight, byte[]?[] slotBuffers)
    {
        if (_logLevel != StreamerLogLevel.Debug || Volatile.Read(ref _codecAcctInFlight) != 0)
            return;
        var cls = leftIdx < 2 ? 0 : 1;
        var now = Stopwatch.GetTimestamp();
        if (_codecAcctLastTick[cls] != 0 &&
            (now - _codecAcctLastTick[cls]) * 1000.0 / Stopwatch.Frequency < 1000.0)
            return;
        var left = slotBuffers[leftIdx];
        var right = slotBuffers[rightIdx];
        if (left is null || right is null || encLeft <= 0 || encRight <= 0)
            return;
        _codecAcctLastTick[cls] = now;

        var pool = System.Buffers.ArrayPool<byte>.Shared;
        var lbuf = pool.Rent(encLeft);
        var rbuf = pool.Rent(encRight);
        Buffer.BlockCopy(left, FoveatedGeometry.FoveatedViewHeaderSize, lbuf, 0, encLeft);
        Buffer.BlockCopy(right, FoveatedGeometry.FoveatedViewHeaderSize, rbuf, 0, encRight);
        var useV2 = _useLogQuantCompact1;
        var account = cls == 0 ? _codecAcctPeriph : _codecAcctFocus;
        Interlocked.Exchange(ref _codecAcctInFlight, 1);
        _ = Task.Run(() =>
        {
            try
            {
                lock (_codecAcctLock)
                {
                    account.Add(lbuf.AsSpan(0, encLeft), logQuantCompact1: useV2);
                    account.Add(rbuf.AsSpan(0, encRight), logQuantCompact1: useV2);
                }
            }
            catch
            {
                // Diagnostics only.
            }
            finally
            {
                pool.Return(lbuf);
                pool.Return(rbuf);
                Interlocked.Exchange(ref _codecAcctInFlight, 0);
            }
        });
    }

    /// <summary>
    /// Returns the accumulated codec byte-accounting report for the peripheral and focus views and
    /// resets the counters, or an empty list when nothing was sampled (not at debug log level).
    /// </summary>
    public IReadOnlyList<string> TakeCodecAccountingReport()
    {
        var lines = new List<string>(2);
        lock (_codecAcctLock)
        {
            if (_codecAcctPeriph.Streams > 0)
            {
                lines.Add(_codecAcctPeriph.FormatReport("periph"));
                _codecAcctPeriph.Reset();
            }
            if (_codecAcctFocus.Streams > 0)
            {
                var focusBpp = Volatile.Read(ref _latestFocusBpp);
                var pUtil = Volatile.Read(ref _periphCapUtilEma) * 100.0f;
                var fUtil = Volatile.Read(ref _focusCapUtilEma) * 100.0f;
                var fBucket = _activeFocusMinRdoBucket;
                var bppSuffix = focusBpp > 0.0
                    ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $" focusBpp={focusBpp:0.00} pUtil={pUtil:0.0}% fUtil={fUtil:0.0}% fBucket={fBucket}")
                    : string.Empty;
                lines.Add(_codecAcctFocus.FormatReport("focus") + bppSuffix);
                _codecAcctFocus.Reset();
            }
        }
        return lines;
    }

    private void EnsureViewFinishWorkersStarted()
    {
        if (_viewFinishThread is not null)
            return;
        _eyePktThread = new Thread(EyePacketizeWorkerLoop)
        {
            Name = "PyrolinkVR-EyePacketize",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
        };
        _eyePktThread.Start();
        _viewFinishThread = new Thread(ViewFinishWorkerLoop)
        {
            Name = "PyrolinkVR-ViewFinish",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
        };
        _viewFinishThread.Start();
    }

    private void WaitEncodersFree()
    {
        if (!_viewFinishPending)
            return;
        _encodersFree.Wait();
    }

    private void DrainViewFinish(ref double sendMs)
    {
        if (!_viewFinishPending)
            return;
        _viewFinishDone.Wait();
        _viewFinishPending = false;
        if (_viewFinishException is { } ex)
        {
            _viewFinishException = null;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
        }
        _lastFocusEncMs = _vfFocusEncMs;
        _lastTotalEncMs = _vfTotalEncMs;
        _lastFenceWaitMs = _vfFenceWaitMs;
        sendMs += _vfSendMs;
    }

    private void EyePacketizeWorkerLoop()
    {
        while (true)
        {
            _eyePktStart.Wait();
            _eyePktStart.Reset();
            if (_viewFinishStop)
                return;
            try
            {
                _eyePktException = null;
                if (_eyeWorkerEncryptMode)
                {
                    _eyePktResultBytes = _eyeEncWire!.FragmentsWithFecAtOffsets(
                        _eyeEncPayload.AsSpan(0, _eyeEncPayloadLen),
                        PyrolinkVR.Protocol.Channel.Video,
                        _eyeEncWireFrame,
                        _eyeEncViewIdx,
                        _eyeEncDest!,
                        _scatterOffsetsR,
                        _scatterSeqsR,
                        _eyeEncFecGroup,
                        _eyeEncEpochHandle);
                }
                else
                {
                    _eyePktResultBytes = _eyePktEncoder!.PacketizePreparedInto(
                        _eyePktNumPackets,
                        _eyePktCapBytes,
                        _wire.PayloadSize,
                        _eyePktDest!,
                        FoveatedGeometry.FoveatedViewHeaderSize);
                }
            }
            catch (Exception ex)
            {
                _eyePktException = ex;
            }
            finally
            {
                _eyePktDone.Set();
            }
        }
    }

    private void ViewFinishWorkerLoop()
    {
        while (true)
        {
            _viewFinishStart.Wait();
            _viewFinishStart.Reset();
            if (_viewFinishStop)
                return;
            try
            {
                _viewFinishException = null;
                double tSendMs = 0.0;
                var focusPace = _vfFocusPaceTicks;
                var remPace = _vfRemPaceTicks;
                var remDgrams = _vfRemDgrams;
                var wireFrame = _vfWireFrame;
                var submitStart = _vfSubmitStart;
                var fenceVal = _vfZeroCopyFenceVal;
                var slotBuffers = _foveatedPayloadBuffers[_vfPayloadSlot];
                var encoders = _foveatedEncoders!;

                // Wait on the zero-copy acquire fence concurrently with the GPU (which is already
                // queued on the exact same fence, so zero latency is added) so encode timing starts
                // when the game's GPU render actually finishes rather than billing unfinished game
                // GPU render time to `enc` and falsely tripping the PC GPU load governor.
                var encClockStart = submitStart;
                if (_zeroCopyFence is not null && fenceVal != 0 &&
                    _zeroCopyFence.Wait(fenceVal, 50_000_000))
                {
                    encClockStart = Stopwatch.GetTimestamp();
                }
                _vfFenceWaitMs = Math.Max(0.0, (encClockStart - submitStart) * 1000.0 / Stopwatch.Frequency);

                if (_vfHybridMode)
                {
                    var hwPeriph = _vfHybridHwPeriph!;
                    var focusCap = _vfFocusCap;
                    var focusFec = _vfFocusFec;
                    var periphFec = _vfPeriphFec;
                    var periphBps = _vfHybridPeriphBps;
                    var periphW = _vfHybridPeriphW;
                    var periphH = _vfHybridPeriphH;
                    var periphTenBit = _vfHybridPeriphTenBit;
                    var payloadSlot = _vfPayloadSlot;
                    var wirePayload = _wire.PayloadSize;

                    // 1. Wait & parallel-packetize PyroWave Focus L+R while NVENC View 0 finishes in parallel.
                    var nLeft = encoders[2].WaitAndPreparePacketize(wirePayload);
                    var nRight = encoders[3].WaitAndPreparePacketize(wirePayload);
                    int lenF0 = 0, lenF1 = 0;
                    if (nRight > 0)
                    {
                        _eyeWorkerEncryptMode = false;
                        _eyePktEncoder = encoders[3];
                        _eyePktNumPackets = nRight;
                        _eyePktCapBytes = focusCap;
                        _eyePktDest = slotBuffers[3]!;
                        _eyePktDone.Reset();
                        _eyePktStart.Set();
                    }
                    if (nLeft > 0)
                    {
                        lenF0 = encoders[2].PacketizePreparedInto(
                            nLeft, focusCap, wirePayload,
                            slotBuffers[2]!, FoveatedGeometry.FoveatedViewHeaderSize);
                    }
                    if (nRight > 0)
                    {
                        _eyePktDone.Wait();
                        if (_eyePktException is { } rex)
                        {
                            _eyePktException = null;
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(rex).Throw();
                        }
                        lenF1 = _eyePktResultBytes;
                    }
                    _vfFocusEncMs = Elapsed(encClockStart);

                    // 2. Collect View 0 HEVC bitstream from ping-pong NVENC slot (fence already waited above).
                    var lenP0 = hwPeriph.FinishAsync(
                        payloadSlot, periphBps, null, 0,
                        slotBuffers[0]!, FoveatedGeometry.FoveatedViewHeaderSize,
                        out _, out _, out _, out var hwEncMs);
                    _vfTotalEncMs = Elapsed(encClockStart);

                    if (lenP0 <= 0 || lenF0 <= 0 || lenF1 <= 0)
                    {
                        // Advance pic_seq so the client detects a gap if NVENC advanced its DPB.
                        FoveatedGeometry.NextHybridPeriphPicSeq(ref _hybridPeriphPicSeq);
                        hwPeriph.RequestKeyframe();
                        _vfLastHybridOk = false;
                        _vfHybridFaultMessage =
                            $"hybrid async encode non-positive (p0={lenP0}, f0={lenF0}, f1={lenF1}, " +
                            $"hwEnc={hwEncMs:0.0}ms, focus={_vfFocusEncMs:0.0}ms, wall={_vfTotalEncMs:0.0}ms)";
                        _vfSendMs = 0.0;
                        // Publish fault state BEFORE releasing capture thread so Frame N handles recovery
                        // prior to submitting new GPU work against zero-copy canvases/fences.
                        _encodersFree.Set();
                    }
                    else
                    {
                        _vfLastHybridOk = true;
                        // Both Focus encoders and NVENC slot are now idle: release capture thread for Frame N+1.
                        _encodersFree.Set();
                        Volatile.Write(ref _focusCapUtilEma, FoveatedGeometry.UpdateFocusCapUtilEma(
                            Volatile.Read(ref _focusCapUtilEma), lenF0, lenF1, focusCap, focusCap));
                        if (!_vfFocusSaccadeSuppressed)
                            SampleFocusQualityControl(lenF0, slotBuffers[2]);
                        SampleCodecAccounting(2, 3, lenF0, lenF1, slotBuffers);
                        var periphNominalBytes = Math.Max(4096.0, periphBps / 8.0 / Math.Max(1, _targetFps));
                        var periphUtilSample = (float)Math.Clamp(lenP0 / periphNominalBytes, 0.0, 1.05);
                        var prevPeriphUtil = Volatile.Read(ref _periphCapUtilEma);
                        Volatile.Write(ref _periphCapUtilEma, prevPeriphUtil <= 0.0f ? periphUtilSample : prevPeriphUtil + 0.20f * (periphUtilSample - prevPeriphUtil));
                        var hevcPeriphPsnrDb = FoveatedGeometry.EstimateHevcPeripheralPsnrDb(
                            lenP0, periphW, periphH, tenBit: periphTenBit);
                        if (hevcPeriphPsnrDb > 0.0)
                        {
                            lock (_settingsLock)
                            {
                                _periphEstPsnrEma = _periphEstPsnrEma <= 0.0
                                    ? hevcPeriphPsnrDb
                                    : _periphEstPsnrEma + 0.15 * (hevcPeriphPsnrDb - _periphEstPsnrEma);
                            }
                        }

                        var f0Total = FoveatedGeometry.FoveatedViewHeaderSize + lenF0;
                        var f1Total = FoveatedGeometry.FoveatedViewHeaderSize + lenF1;
                        var p0Total = FoveatedGeometry.FoveatedViewHeaderSize + lenP0;
                        var picSeq = FoveatedGeometry.NextHybridPeriphPicSeq(ref _hybridPeriphPicSeq);
                        FoveatedGeometry.WriteHybridPeriphPicSeq(
                            slotBuffers[0]!.AsSpan(0, FoveatedGeometry.FoveatedViewHeaderSize), picSeq);
                        var sendT = Stopwatch.GetTimestamp();
                        var pDgrams = SendWithWireFrameIndex(
                            wireFrame, slotBuffers[0]!.AsSpan(0, p0Total), out var periphWireBytes,
                            viewIndex: 0, overridePaceTicks: 0L, fecGroupSize: periphFec);
                        var fDgrams = SendFoveatedFocusPair(
                            wireFrame, slotBuffers[2]!, f0Total, slotBuffers[3]!, f1Total,
                            focusFec, focusPace, out var focusWireBytes);
                        tSendMs = Elapsed(sendT);

                        var totalWire = periphWireBytes + focusWireBytes;
                        lock (_settingsLock)
                        {
                            _abrWireBytesSum += totalWire;
                            _abrWireFrameCount++;
                        }
                        Volatile.Write(ref _vfLastEncodedBytes, (long)f0Total + f1Total + p0Total);
                        Volatile.Write(ref _vfLastHybridWireBytes, totalWire);
                        Volatile.Write(ref _vfLastHybridFocusDgrams, fDgrams);
                        Volatile.Write(ref _vfLastHybridPeriphDgrams, pDgrams);
                        _vfLastHybridOk = true;
                        _vfHybridFaultMessage = null;
                        _vfSendMs = tSendMs;
                    }
                }
                else
                {
                long frameEncodedBytes = 0;
                void finishPair(byte leftIdx, byte rightIdx, int capBytes, int nominalCapBytes, int fecGroup)
                {
                    var wirePayload = _wire.PayloadSize;
                    // Wait & release the shared batch fence sequentially on this thread so both
                    // encoders have zero shared fence state before parallel CPU packetize.
                    var nLeft = encoders[leftIdx].WaitAndPreparePacketize(wirePayload);
                    var nRight = encoders[rightIdx].WaitAndPreparePacketize(wirePayload);
                    var critLeft = leftIdx < 2 ? encoders[leftIdx].ComputeCriticalPackets(1, wirePayload) : 0;
                    var critRight = rightIdx < 2 ? encoders[rightIdx].ComputeCriticalPackets(1, wirePayload) : 0;

                    // Dispatch right-eye CPU packetize onto the persistent helper thread while
                    // this thread packetizes the left eye concurrently.
                    _eyeWorkerEncryptMode = false;
                    _eyePktEncoder = encoders[rightIdx];
                    _eyePktNumPackets = nRight;
                    _eyePktCapBytes = capBytes;
                    _eyePktDest = slotBuffers[rightIdx]!;
                    _eyePktDone.Reset();
                    _eyePktStart.Set();

                    var encLeft = encoders[leftIdx].PacketizePreparedInto(
                        nLeft, capBytes, wirePayload,
                        slotBuffers[leftIdx]!, FoveatedGeometry.FoveatedViewHeaderSize);

                    if (leftIdx < 2)
                    {
                        // Wait for right-eye packetize (~0.1 ms, already running in parallel) so we can
                        // interleave both peripheral eyes' coarse bands ahead of the paced HF tail.
                        _eyePktDone.Wait();
                        if (_eyePktException is { } rex)
                        {
                            _eyePktException = null;
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(rex).Throw();
                        }
                        var encRight = _eyePktResultBytes;
                        frameEncodedBytes += encLeft + encRight;
                        Volatile.Write(ref _periphCapUtilEma, FoveatedGeometry.UpdatePeripheralCapUtilEma(
                            Volatile.Read(ref _periphCapUtilEma), encLeft, encRight, capBytes, nominalCapBytes));
                        SamplePeripheralQuality(encLeft, slotBuffers[leftIdx]);
                        SampleCodecAccounting(leftIdx, rightIdx, encLeft, encRight, slotBuffers);
                        // All 4 _foveatedEncoders have finished GPU fence wait + CPU readback:
                        // release the main loop so frame N+1 can configure ROI and submit GPU encode
                        // while we finish peripheral fragmentation, FEC, AES-GCM, and paced UDP send.
                        _encodersFree.Set();
                        var sendT = Stopwatch.GetTimestamp();
                        SendFoveatedPeripheralPair(
                            wireFrame,
                            slotBuffers[leftIdx]!, FoveatedGeometry.FoveatedViewHeaderSize + encLeft, critLeft,
                            slotBuffers[rightIdx]!, FoveatedGeometry.FoveatedViewHeaderSize + encRight, critRight,
                            fecGroup, ref remPace, ref remDgrams);
                        tSendMs += Elapsed(sendT);
                    }
                    else
                    {
                        // Wait for right-eye parallel packetize (~0.08 ms) so Focus L+R can be
                        // interleaved round-robin into one unpaced slot, keeping both focus eyes
                        // symmetric if a mid-focus Wi-Fi stall hits.
                        _eyePktDone.Wait();
                        if (_eyePktException is { } rex)
                        {
                            _eyePktException = null;
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(rex).Throw();
                        }
                        var encRight = _eyePktResultBytes;
                        frameEncodedBytes += encLeft + encRight;
                        Volatile.Write(ref _focusCapUtilEma, FoveatedGeometry.UpdateFocusCapUtilEma(
                            Volatile.Read(ref _focusCapUtilEma), encLeft, encRight, capBytes, nominalCapBytes));
                        if (!_vfFocusSaccadeSuppressed)
                            SampleFocusQualityControl(encLeft, slotBuffers[leftIdx]);
                        SampleCodecAccounting(leftIdx, rightIdx, encLeft, encRight, slotBuffers);
                        var sendT = Stopwatch.GetTimestamp();
                        SendFoveatedFocusPair(
                            wireFrame,
                            slotBuffers[leftIdx]!, FoveatedGeometry.FoveatedViewHeaderSize + encLeft,
                            slotBuffers[rightIdx]!, FoveatedGeometry.FoveatedViewHeaderSize + encRight,
                            fecGroup,
                            focusPace);
                        tSendMs += Elapsed(sendT);
                    }
                }

                finishPair(2, 3, _vfFocusCap, _vfNominalFocusCap, _vfFocusFec);
                _vfFocusEncMs = Math.Max(0.0, Elapsed(encClockStart) - tSendMs);
                finishPair(0, 1, _vfPeriphCap, _vfNominalPeriphCap, _vfPeriphFec);
                Volatile.Write(ref _vfLastEncodedBytes, frameEncodedBytes);
                _vfTotalEncMs = Math.Max(0.0, Elapsed(encClockStart) - tSendMs);
                _vfSendMs = tSendMs;
                }
            }
            catch (Exception ex)
            {
                _viewFinishException = ex;
            }
            finally
            {
                _encodersFree.Set();
                _viewFinishDone.Set();
            }
        }
    }

    private void EnsureHwFinishWorkerStarted()
    {
        if (_hwFinishThread is not null) return;
        _hwFinishStop = false;
        _hwFinishThread = new Thread(HwFinishWorkerLoop)
        {
            IsBackground = true,
            Name = "PyrolinkVR-HwEncodeFinish",
            Priority = ThreadPriority.AboveNormal,
        };
        _hwFinishThread.Start();
    }

    private void DrainHwFinish()
    {
        if (!_hwFinishPending) return;
        _hwFinishDone.Wait();
        _hwFinishPending = false;
    }

    private void HwFinishWorkerLoop()
    {
        using var mmcss = MmcssScope.Enter("Games");
        while (true)
        {
            _hwFinishStart.Wait();
            _hwFinishStart.Reset();
            if (_hwFinishStop) return;
            try
            {
                var enc = _hwJobEnc;
                var slot = _hwJobSlot;
                var bps = _hwJobBps;
                var wireFrame = _hwJobWireFrame;
                var fenceName = _hwJobFenceName;
                var fenceVal = _hwJobFenceVal;
                var hwFecGroup = _hwJobFecGroupSize;
                var buf = _hwWarpPayloadBufs[slot];
                if (enc is not null && buf is not null)
                {
                    var encBytes = enc.FinishAsync(
                        slot, bps, fenceName, fenceVal,
                        buf, FoveatedGeometry.SingleStreamWarpHeaderSize,
                        out _, out var fenceWaitMs, out var trueWarpMs, out var trueEncMs);
                    if (encBytes > 0)
                    {
                        var totalBytes = FoveatedGeometry.SingleStreamWarpHeaderSize + encBytes;
                        var sendStart = Stopwatch.GetTimestamp();
                        var dgrams = SendWithWireFrameIndex(
                            wireFrame, buf.AsSpan(0, totalBytes), out var hwWireBytes,
                            FoveatedGeometry.SingleStreamWarpViewIndex,
                            fecGroupSize: hwFecGroup);
                        var sendElapsed = Elapsed(sendStart);
                        _lastHwFenceWaitMs = fenceWaitMs;
                        _lastHwWarpMs = trueWarpMs;
                        _lastHwEncMs = trueEncMs;
                        _lastHwSendMs = sendElapsed;
                        Volatile.Write(ref _lastHwTotalBytes, totalBytes);
                        Volatile.Write(ref _lastHwWireBytes, hwWireBytes);
                        Volatile.Write(ref _lastHwDatagrams, dgrams);
                        Interlocked.Exchange(ref _consecutiveHwFinishFaults, 0);
                    }
                    else
                    {
                        var ff = Interlocked.Increment(ref _consecutiveHwFinishFaults);
                        if (ff <= 6 || (ff % 15) == 0)
                            Console.WriteLine($"  hwcodec     async finish non-positive (rc={encBytes}, slot={slot}, enc={trueEncMs:0.0}ms, count={ff})");
                    }
                }
            }
            catch (Exception ex)
            {
                var ff = Interlocked.Increment(ref _consecutiveHwFinishFaults);
                if (ff <= 6 || (ff % 15) == 0)
                    Console.WriteLine($"  hwcodec     async finish worker error (count={ff}): {ex.Message}");
            }
            finally
            {
                _hwFinishDone.Set();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        try { double ignored = 0.0; DrainViewFinish(ref ignored); } catch { }
        try { DrainHwFinish(); } catch { }
        _viewFinishStop = true;
        _hwFinishStop = true;
        _viewFinishStart.Set();
        _hwFinishStart.Set();
        _eyePktStart.Set();
        _viewFinishThread?.Join(500);
        _hwFinishThread?.Join(500);
        _eyePktThread?.Join(500);
        _viewFinishThread = null;
        _hwFinishThread = null;
        _eyePktThread = null;
        _viewFinishStart.Dispose();
        _viewFinishDone.Dispose();
        _hwFinishStart.Dispose();
        _hwFinishDone.Dispose();
        _encodersFree.Dispose();
        _eyePktStart.Dispose();
        _eyePktDone.Dispose();
        SendBye();
        _disposed = true;
        lock (_audioLock)
        {
            _audioCapture?.Dispose();
            _audioCapture = null;
            _micRenderer?.Dispose();
            _micRenderer = null;
        }
        _stopTracking = true;
        _pacedSender.Dispose();
        Interlocked.Exchange(ref _tcpControlChannel, null)?.Dispose();
        Interlocked.Exchange(ref _tcpChannel, null)?.Dispose();
        _socketQos?.Dispose();
        _socketQos = null;
        _socket.Dispose();
        _trackingThread?.Join(500);
        _session.Dispose();
        if (_foveatedEncoders is not null)
        {
            foreach (var fe in _foveatedEncoders) fe?.Dispose();
        }
        else
        {
            _encoder.Dispose();
        }
        _canvas?.Dispose();
        _externalFdCanvas?.Dispose();
        DisposeZeroCopyCanvases();
        _zeroCopyFence?.Dispose();
        _backend.Dispose();
        _capture.Dispose();
        _oscSender?.Dispose();
        _faceEyePublisher?.Dispose();
        _handTrackingPublisher?.Dispose();
        _posePublisher?.Dispose();
    }

    private bool HasActiveEyeTracking()
    {
        if (_tracking.LatestHead is not { } head) return false;
        static bool PoseClose(ulong a, ulong b) => (a >= b ? a - b : b - a) <= 10;
        var sampleGaze = _tracking.Latest(TrackingSource.Gaze);
        var faceEyeGaze = _tracking.LatestFaceEye;
        return (sampleGaze is { } sg && PoseClose(head.PoseId, sg.PoseId))
            || (faceEyeGaze is { HasGaze: true } fe && PoseClose(head.PoseId, fe.PoseId))
            || (faceEyeGaze is { HasSocialEyes: true } feS && PoseClose(head.PoseId, feS.PoseId));
    }

    private ViewLayout ResolveHardwareGazeLayout(ViewSplitSettings split) =>
        ResolveHardwareGazeLayout(split, out _);

    private ViewLayout ResolveHardwareGazeLayout(ViewSplitSettings split, out bool hasLiveGaze)
    {
        // Track live eye-tracking gaze (with optical-axis static fallback) via _focusStabilizer
        // so eye-tracked headsets (e.g. Play For Dream MR) steer the focus region on H.264/HEVC/AV1 too.
        var dtSec = 1.0 / Math.Max(30, _targetFps);
        static (double X, double Y) ToNdcHw(double tx, double ty, float fl, float fr, float fu, float fd)
        {
            var tl = Math.Tan(fl); var tr = Math.Tan(fr);
            var tu = Math.Tan(fu); var td = Math.Tan(fd);
            var nx = (tr > tl + 1e-4) ? ((tx - tl) / (tr - tl)) * 2.0 - 1.0 : 0.0;
            var ny = (tu > td + 1e-4) ? ((ty - td) / (tu - td)) * 2.0 - 1.0 : 0.0;
            return (Math.Clamp(nx, -1.0, 1.0), Math.Clamp(ny, -1.0, 1.0));
        }
        static (double X, double Y, double Z) RotateQuatHw(double qx, double qy, double qz, double qw, double vx, double vy, double vz)
        {
            var tx = 2.0 * (qy * vz - qz * vy);
            var ty = 2.0 * (qz * vx - qx * vz);
            var tz = 2.0 * (qx * vy - qy * vx);
            return (vx + qw * tx + (qy * tz - qz * ty),
                    vy + qw * ty + (qz * tx - qx * tz),
                    vz + qw * tz + (qx * ty - qy * tx));
        }
        static (double X, double Y, double Z) QuatForwardHw(double qx, double qy, double qz, double qw) =>
            (-2.0 * (qx * qz + qw * qy), -2.0 * (qy * qz - qw * qx), -(1.0 - 2.0 * (qx * qx + qy * qy)));
        static (double X, double Y, double Z) ToEyeLocalDirHw(double dx, double dy, double dz, TrackingReceiver.Sample hs, bool rightEye)
        {
            var ex = (double)(rightEye ? hs.EyeRightRotX : hs.EyeLeftRotX);
            var ey = (double)(rightEye ? hs.EyeRightRotY : hs.EyeLeftRotY);
            var ez = (double)(rightEye ? hs.EyeRightRotZ : hs.EyeLeftRotZ);
            var ew = (double)(rightEye ? hs.EyeRightRotW : hs.EyeLeftRotW);
            if (ex * ex + ey * ey + ez * ez + ew * ew < 0.25) return (dx, dy, dz);
            var w = RotateQuatHw(hs.OrientationX, hs.OrientationY, hs.OrientationZ, hs.OrientationW, dx, dy, dz);
            return RotateQuatHw(-ex, -ey, -ez, ew, w.X, w.Y, w.Z);
        }
        double? gazeXL = null, gazeYL = null, gazeXR = null, gazeYR = null;
        double staticXL = 0.0, staticYL = 0.0, staticXR = 0.0, staticYR = 0.0;
        hasLiveGaze = false;
        bool usedPerEyeGaze = false;
        long gazeRecvTimeUs = 0;
        var latestHead = _tracking.LatestHead;
        if (latestHead is { } head)
        {
            if (head.FovRight - head.FovLeft > 1e-4f && head.FovUp - head.FovDown > 1e-4f)
            {
                var sdl = ToEyeLocalDirHw(0.0, 0.0, -1.0, head, rightEye: false);
                var sdr = ToEyeLocalDirHw(0.0, 0.0, -1.0, head, rightEye: true);
                var stxL = sdl.Z < -0.05 ? sdl.X / -sdl.Z : 0.0;
                var styL = sdl.Z < -0.05 ? sdl.Y / -sdl.Z : 0.0;
                var stxR = sdr.Z < -0.05 ? sdr.X / -sdr.Z : 0.0;
                var styR = sdr.Z < -0.05 ? sdr.Y / -sdr.Z : 0.0;
                (staticXL, staticYL) = ToNdcHw(stxL, styL, head.FovLeft, head.FovRight, head.FovUp, head.FovDown);
                var useRightFovS = head.Fov2Right - head.Fov2Left > 1e-4f && head.Fov2Up - head.Fov2Down > 1e-4f;
                (staticXR, staticYR) = useRightFovS
                    ? ToNdcHw(stxR, styR, head.Fov2Left, head.Fov2Right, head.Fov2Up, head.Fov2Down)
                    : ToNdcHw(stxR, styR, head.FovLeft, head.FovRight, head.FovUp, head.FovDown);
            }

            static bool PoseClose(ulong a, ulong b) => (a >= b ? a - b : b - a) <= 10;
            var sampleGaze = _tracking.Latest(TrackingSource.Gaze);
            var faceEyeGaze = _tracking.LatestFaceEye;
            bool haveSample = sampleGaze is { } sg && PoseClose(head.PoseId, sg.PoseId);
            bool haveFace = faceEyeGaze is { HasGaze: true } fe && PoseClose(head.PoseId, fe.PoseId);
            bool haveSocial = faceEyeGaze is { HasSocialEyes: true } feS && PoseClose(head.PoseId, feS.PoseId);

            double? lqx = null, lqy = null, lqz = null, lqw = null;
            double? rqx = null, rqy = null, rqz = null, rqw = null;
            if (haveSocial && (!haveSample || faceEyeGaze!.Value.PoseId >= sampleGaze!.Value.PoseId))
            {
                var fev = faceEyeGaze!.Value;
                lqx = fev.LeftEyeX; lqy = fev.LeftEyeY; lqz = fev.LeftEyeZ; lqw = fev.LeftEyeW;
                rqx = fev.RightEyeX; rqy = fev.RightEyeY; rqz = fev.RightEyeZ; rqw = fev.RightEyeW;
                gazeRecvTimeUs = fev.PcRecvTimeUs;
                usedPerEyeGaze = true;
            }
            else if (haveSample && (!haveFace || sampleGaze!.Value.PoseId >= faceEyeGaze!.Value.PoseId))
            {
                var sgv = sampleGaze!.Value;
                gazeRecvTimeUs = sgv.PcRecvTimeUs;
                if (haveSocial && haveFace)
                {
                    var fev = faceEyeGaze!.Value;
                    var ql = RecombineEyeWithVergence(
                        sgv.OrientationX, sgv.OrientationY, sgv.OrientationZ, sgv.OrientationW,
                        fev.GazeX, fev.GazeY, fev.GazeZ, fev.GazeW,
                        fev.LeftEyeX, fev.LeftEyeY, fev.LeftEyeZ, fev.LeftEyeW);
                    var qr = RecombineEyeWithVergence(
                        sgv.OrientationX, sgv.OrientationY, sgv.OrientationZ, sgv.OrientationW,
                        fev.GazeX, fev.GazeY, fev.GazeZ, fev.GazeW,
                        fev.RightEyeX, fev.RightEyeY, fev.RightEyeZ, fev.RightEyeW);
                    lqx = ql.X; lqy = ql.Y; lqz = ql.Z; lqw = ql.W;
                    rqx = qr.X; rqy = qr.Y; rqz = qr.Z; rqw = qr.W;
                    usedPerEyeGaze = true;
                }
                else
                {
                    lqx = rqx = sgv.OrientationX; lqy = rqy = sgv.OrientationY;
                    lqz = rqz = sgv.OrientationZ; lqw = rqw = sgv.OrientationW;
                }
            }
            else if (haveFace)
            {
                var fev = faceEyeGaze!.Value;
                lqx = rqx = fev.GazeX; lqy = rqy = fev.GazeY;
                lqz = rqz = fev.GazeZ; lqw = rqw = fev.GazeW;
                gazeRecvTimeUs = fev.PcRecvTimeUs;
            }

            if (lqx is { } lx && lqy is { } ly && lqz is { } lz && lqw is { } lw &&
                rqx is { } rx && rqy is { } ry && rqz is { } rz && rqw is { } rw)
            {
                var dirL = QuatForwardHw(lx, ly, lz, lw);
                var dirR = usedPerEyeGaze ? QuatForwardHw(rx, ry, rz, rw) : dirL;
                if (dirL.Z < -0.05 && dirR.Z < -0.05)
                {
                    hasLiveGaze = true;
                    var dl = ToEyeLocalDirHw(dirL.X, dirL.Y, dirL.Z, head, rightEye: false);
                    var dr = ToEyeLocalDirHw(dirR.X, dirR.Y, dirR.Z, head, rightEye: true);
                    var tanXL = dl.Z < -0.05 ? dl.X / -dl.Z : dirL.X / -dirL.Z;
                    var tanYL = dl.Z < -0.05 ? dl.Y / -dl.Z : dirL.Y / -dirL.Z;
                    var tanXR = dr.Z < -0.05 ? dr.X / -dr.Z : dirR.X / -dirR.Z;
                    var tanYR = dr.Z < -0.05 ? dr.Y / -dr.Z : dirR.Y / -dirR.Z;
                    (gazeXL, gazeYL) = ToNdcHw(tanXL, tanYL, head.FovLeft, head.FovRight, head.FovUp, head.FovDown);
                    var useRightFov = head.Fov2Right - head.Fov2Left > 1e-4f && head.Fov2Up - head.Fov2Down > 1e-4f;
                    (gazeXR, gazeYR) = useRightFov
                        ? ToNdcHw(tanXR, tanYR, head.Fov2Left, head.Fov2Right, head.Fov2Up, head.Fov2Down)
                        : ToNdcHw(tanXR, tanYR, head.FovLeft, head.FovRight, head.FovUp, head.FovDown);
                }
            }
        }
        var layout = _focusStabilizer.UpdateLayoutAdaptive(
            hasLiveGaze, gazeXL, gazeYL, gazeXR, gazeYR,
            staticXL, staticYL, staticXR, staticYR, split, dtSec,
            deadbandNdc: 0.018,
            saccadeJumpNdc: 0.055,
            saccadeSpeedNdcPerSec: 1.8,
            saccadeLeadSec: 0.025,
            maxLeadNdc: 0.16,
            tileSafeFraction: 0.38,
            gazeTimestampUs: gazeRecvTimeUs);
        RecordAndMaybeLogGazePerf(hasLiveGaze, usedPerEyeGaze, gazeXL, gazeYL, gazeRecvTimeUs, layout);
        return layout;
    }

    private void RecordAndMaybeLogGazePerf(
        bool hasLiveGaze,
        bool usedPerEyeGaze,
        double? gazeXL,
        double? gazeYL,
        long gazeRecvTimeUs,
        ViewLayout layout)
    {
        if (hasLiveGaze && gazeXL.HasValue && gazeYL.HasValue)
        {
            _hasEverSeenLiveGaze = true;
            _diagGazeLiveFrames++;
            if (usedPerEyeGaze) _diagGazePerEyeFrames++;
            if (_focusStabilizer.LastFrameSnapped) _diagGazeSnaps++;
            if (_focusStabilizer.IsHoldingPostBlinkSettle) _diagGazeSettleHeldFrames++;
            if (_focusStabilizer.StartedPostBlinkSettleThisFrame) _diagGazeSettleEvents++;
            if (_focusStabilizer.LastLeadNdc > 0.0)
            {
                _diagGazeLeadFrames++;
                _diagGazeLeadSumNdc += _focusStabilizer.LastLeadNdc;
                if (_focusStabilizer.LastLeadNdc > _diagGazeLeadMaxNdc)
                    _diagGazeLeadMaxNdc = _focusStabilizer.LastLeadNdc;
            }
            if (gazeRecvTimeUs > 0)
            {
                var ageMs = Math.Clamp((NowUs() - gazeRecvTimeUs) / 1000.0, 0.0, 200.0);
                _diagGazeAgeSumMs += ageMs;
                if (ageMs > _diagGazeAgeMaxMs) _diagGazeAgeMaxMs = ageMs;
            }
            var lagX = gazeXL.Value - layout.FocusLeft.CenterX;
            var lagY = gazeYL.Value - layout.FocusLeft.CenterY;
            var lagNdc = Math.Sqrt(lagX * lagX + lagY * lagY);
            _diagGazeLagSumNdc += lagNdc;
            if (lagNdc > _diagGazeLagMaxNdc) _diagGazeLagMaxNdc = lagNdc;
        }
        else if (_focusStabilizer.IsHoldingBlink)
        {
            _diagGazeBlinkHolds++;
        }
        else
        {
            _diagGazeFallbacks++;
        }

        var nowPerfTick = Stopwatch.GetTimestamp();
        // Emit gaze tracking health at Info (every 10 s) and Debug (every 5 s) when eye tracking is active.
        var gazeLogIntervalMs = _logLevel == StreamerLogLevel.Debug ? 5000.0 : 10000.0;
        if (_lastGazePerfTick == 0)
        {
            _lastGazePerfTick = nowPerfTick;
        }
        else if ((nowPerfTick - _lastGazePerfTick) * 1000.0 / Stopwatch.Frequency >= gazeLogIntervalMs)
        {
            _lastGazePerfTick = nowPerfTick;
            if (_diagGazeLiveFrames > 0 || _diagGazeBlinkHolds > 0)
            {
                var meanAge = _diagGazeLiveFrames > 0 ? _diagGazeAgeSumMs / _diagGazeLiveFrames : 0.0;
                var meanLag = _diagGazeLiveFrames > 0 ? _diagGazeLagSumNdc / _diagGazeLiveFrames : 0.0;
                var meanLead = _diagGazeLeadFrames > 0 ? _diagGazeLeadSumNdc / _diagGazeLeadFrames : 0.0;
                Console.WriteLine(
                    $"  gaze perf   live={_diagGazeLiveFrames} perEye={_diagGazePerEyeFrames} " +
                    $"age={meanAge:0.0}ms(max {_diagGazeAgeMaxMs:0.0}) " +
                    $"lag={meanLag:0.000}(max {_diagGazeLagMaxNdc:0.000}) " +
                    $"lead={meanLead:0.000}(max {_diagGazeLeadMaxNdc:0.000},n={_diagGazeLeadFrames}) " +
                    $"snaps={_diagGazeSnaps} blinks={_diagGazeBlinkHolds} settle={_diagGazeSettleHeldFrames}(n={_diagGazeSettleEvents}) static={_diagGazeFallbacks}");
            }
            _diagGazeAgeSumMs = 0; _diagGazeAgeMaxMs = 0;
            _diagGazeLagSumNdc = 0; _diagGazeLagMaxNdc = 0;
            _diagGazeLeadSumNdc = 0; _diagGazeLeadMaxNdc = 0; _diagGazeLeadFrames = 0;
            _diagGazeLiveFrames = 0; _diagGazeSnaps = 0;
            _diagGazeBlinkHolds = 0; _diagGazeFallbacks = 0; _diagGazePerEyeFrames = 0;
            _diagGazeSettleHeldFrames = 0; _diagGazeSettleEvents = 0;
        }
    }

    private Stats? SendHardwareEncodedFrame(
        CapturedFrame frame,
        int sourceWidth,
        int sourceHeight,
        int zeroCopySlot,
        ulong zeroCopyFenceVal,
        int cap,
        double activeMbps,
        int frameFecGroupSize,
        double captureMs,
        double gameMs,
        double driverMs,
        double handoffMs,
        double poseAgeCapMs,
        double poseToSubMs)
    {
        var encodeStart = Stopwatch.GetTimestamp();
        var useZeroCopy = zeroCopySlot >= 0
            && zeroCopySlot < VrZeroCopy.TargetHandleNames.Length
            && OperatingSystem.IsWindows();
        var sharedHandleName = useZeroCopy ? VrZeroCopy.TargetHandleNames[zeroCopySlot] : null;
        var fenceHandleName = (useZeroCopy && zeroCopyFenceVal > 0) ? VrZeroCopy.FenceHandleName : null;

        if (!useZeroCopy && frame.Codec is null)
            return null;

        var wireFrameIndex = WireFrameIndex.NextWireFrameIndex(_framePoseId, _frameIndex, ref _lastWirePoseId, ref _dupIndex);
        _lastWireFrameIndex = wireFrameIndex;

        double convertMs = 0.0;
        double encodeMs;
        double sendMs;
        long totalEncodedBytes;
        long measuredWireBytes = 0;
        int datagrams;
        int focusDatagrams = 0;
        int periphDatagrams = 0;
        double encFocusMs = 0;

        if (_foveatedEncoders is not null
            && _foveatedEncoders[0] is HardwareViewEncoder hwP0
            && _foveatedEncoders[1] is HardwareViewEncoder hwP1
            && _foveatedEncoders[2] is HardwareViewEncoder hwF0
            && _foveatedEncoders[3] is HardwareViewEncoder hwF1)
        {
            var eyeW = (sourceWidth / 2) & ~1;
            var eyeH = sourceHeight & ~1;
            var periphW = hwP0.Width;
            var periphH = hwP0.Height;
            var focusW = hwF0.Width;
            var focusH = hwF0.Height;

            var split = _liveViewSplit.Clamped();
            var cropW = Math.Clamp((int)Math.Round(eyeW * split.FocusSectionX) & ~1, 64, eyeW);
            var cropH = Math.Clamp((int)Math.Round(eyeH * split.FocusSectionY) & ~1, 64, eyeH);
            var layout = ResolveHardwareGazeLayout(split);
            var focusOffLX = Math.Clamp((int)Math.Round((layout.FocusLeft.Left + 1.0) * 0.5 * eyeW), 0, Math.Max(0, eyeW - cropW)) & ~1;
            var focusOffLY = Math.Clamp((int)Math.Round((1.0 - layout.FocusLeft.Top) * 0.5 * eyeH), 0, Math.Max(0, eyeH - cropH)) & ~1;
            var focusOffRX = Math.Clamp((int)Math.Round((layout.FocusRight.Left + 1.0) * 0.5 * eyeW), 0, Math.Max(0, eyeW - cropW)) & ~1;
            var focusOffRY = Math.Clamp((int)Math.Round((1.0 - layout.FocusRight.Top) * 0.5 * eyeH), 0, Math.Max(0, eyeH - cropH)) & ~1;

            // FoveatedViewHeader crop offset & size MUST be in full eye canvas coordinates
            // (hdrEyeW x hdrEyeH), matching ClientEngine::PushAndRecordDecode!
            var hdrEyeW = Math.Max(2, (_canvasWidth / 2) & ~1);
            var hdrEyeH = Math.Max(2, _canvasHeight & ~1);
            var hdrOffLX = eyeW == hdrEyeW ? focusOffLX : (int)Math.Round(focusOffLX * (double)hdrEyeW / eyeW);
            var hdrOffLY = eyeH == hdrEyeH ? focusOffLY : (int)Math.Round(focusOffLY * (double)hdrEyeH / eyeH);
            var hdrOffRX = eyeW == hdrEyeW ? focusOffRX : (int)Math.Round(focusOffRX * (double)hdrEyeW / eyeW);
            var hdrOffRY = eyeH == hdrEyeH ? focusOffRY : (int)Math.Round(focusOffRY * (double)hdrEyeH / eyeH);
            var hdrCropW = eyeW == hdrEyeW ? cropW : Math.Max(2, (int)Math.Round(cropW * (double)hdrEyeW / eyeW));
            var hdrCropH = eyeH == hdrEyeH ? cropH : Math.Max(2, (int)Math.Round(cropH * (double)hdrEyeH / eyeH));

            // Split bitrate: 70% to focus pair, 30% to peripheral pair (per eye = half of each).
            var (focusEyeBps, periphEyeBps) = StreamerScheduling.ComputeHardwareFoveatedEyeBitrates(activeMbps);

            // Reserve generous headroom (at least 1.5 MB/view) so large IDR keyframes never fail with -7 (buffer too small).
            var maxViewPayload = Math.Max(cap * 2, 1_572_864);
            var slotBuffers = _foveatedPayloadBuffers[0];
            bool? headerYCoCg = _clientSupportsHeaderYCoCg ? false : null;
            FoveatedGeometry.EnsureFoveatedPayloadCapacity(ref slotBuffers[0], FoveatedGeometry.FoveatedViewHeaderSize + maxViewPayload, 0, 0, (ushort)periphW, (ushort)periphH, (ushort)periphW, (ushort)periphH, ycocg: headerYCoCg);
            FoveatedGeometry.EnsureFoveatedPayloadCapacity(ref slotBuffers[1], FoveatedGeometry.FoveatedViewHeaderSize + maxViewPayload, 0, 0, (ushort)periphW, (ushort)periphH, (ushort)periphW, (ushort)periphH, ycocg: headerYCoCg);
            FoveatedGeometry.EnsureFoveatedPayloadCapacity(ref slotBuffers[2], FoveatedGeometry.FoveatedViewHeaderSize + maxViewPayload, (ushort)hdrOffLX, (ushort)hdrOffLY, (ushort)hdrCropW, (ushort)hdrCropH, (ushort)focusW, (ushort)focusH, chroma444: false, cdf97: false, ycocg: headerYCoCg);
            FoveatedGeometry.EnsureFoveatedPayloadCapacity(ref slotBuffers[3], FoveatedGeometry.FoveatedViewHeaderSize + maxViewPayload, (ushort)hdrOffRX, (ushort)hdrOffRY, (ushort)hdrCropW, (ushort)hdrCropH, (ushort)focusW, (ushort)focusH, chroma444: false, cdf97: false, ycocg: headerYCoCg);

            int lenF0 = 0, lenF1 = 0, lenP0 = 0, lenP1 = 0;
            if (useZeroCopy && _backend is HardwareVideoEncoderBackend hwBackend)
            {
                // Prepare all 4 views under a SINGLE D3D11 lock, fence wait, KeyedMutex acquire/release,
                // and GPU Flush(), then run all 4 hardware encodes in parallel with zero lock contention.
                _hwBatchPrep[0] = new HardwareBatchViewPrep(hwF0, focusOffLX, focusOffLY, cropW, cropH);
                _hwBatchPrep[1] = new HardwareBatchViewPrep(hwF1, eyeW + focusOffRX, focusOffRY, cropW, cropH);
                _hwBatchPrep[2] = new HardwareBatchViewPrep(hwP0, 0, 0, eyeW, eyeH);
                _hwBatchPrep[3] = new HardwareBatchViewPrep(hwP1, eyeW, 0, eyeW, eyeH);
                var prepRc = hwBackend.PrepareD3D11SharedBatch(
                    sharedHandleName!, fenceHandleName, zeroCopyFenceVal, _hwBatchPrep);
                if (!_hwFenceDiagLogged && fenceHandleName is not null)
                {
                    var fdiag = hwBackend.GetSharedFenceDiagnostic();
                    if (!string.IsNullOrEmpty(fdiag))
                    {
                        _hwFenceDiagLogged = true;
                        Console.WriteLine($"  hwcodec     shared fence: {fdiag}");
                    }
                }
                if (prepRc == 0)
                {
                    Parallel.Invoke(
                        () => lenF0 = hwF0.EncodePrepared(focusEyeBps, slotBuffers[2]!, FoveatedGeometry.FoveatedViewHeaderSize, out _),
                        () => lenF1 = hwF1.EncodePrepared(focusEyeBps, slotBuffers[3]!, FoveatedGeometry.FoveatedViewHeaderSize, out _),
                        () => lenP0 = hwP0.EncodePrepared(periphEyeBps, slotBuffers[0]!, FoveatedGeometry.FoveatedViewHeaderSize, out _),
                        () => lenP1 = hwP1.EncodePrepared(periphEyeBps, slotBuffers[1]!, FoveatedGeometry.FoveatedViewHeaderSize, out _));
                }
                else
                {
                    lenF0 = lenF1 = lenP0 = lenP1 = prepRc;
                }
                encFocusMs = Elapsed(encodeStart);
            }
            else
            {
                var bgra = frame.Codec!;
                var stride = sourceWidth * 4;
                Parallel.Invoke(
                    () => lenF0 = hwF0.EncodeBgra(bgra, sourceWidth, sourceHeight, stride, focusOffLX, focusOffLY, cropW, cropH, focusEyeBps, slotBuffers[2]!, FoveatedGeometry.FoveatedViewHeaderSize, out _),
                    () => lenF1 = hwF1.EncodeBgra(bgra, sourceWidth, sourceHeight, stride, eyeW + focusOffRX, focusOffRY, cropW, cropH, focusEyeBps, slotBuffers[3]!, FoveatedGeometry.FoveatedViewHeaderSize, out _),
                    () => lenP0 = hwP0.EncodeBgra(bgra, sourceWidth, sourceHeight, stride, 0, 0, eyeW, eyeH, periphEyeBps, slotBuffers[0]!, FoveatedGeometry.FoveatedViewHeaderSize, out _),
                    () => lenP1 = hwP1.EncodeBgra(bgra, sourceWidth, sourceHeight, stride, eyeW, 0, eyeW, eyeH, periphEyeBps, slotBuffers[1]!, FoveatedGeometry.FoveatedViewHeaderSize, out _));
                encFocusMs = Elapsed(encodeStart);
            }

            encodeMs = Elapsed(encodeStart);
            if (lenF0 <= 0 || lenF1 <= 0 || lenP0 <= 0 || lenP1 <= 0)
            {
                HandleHwEncodeFailure($"hwcodec foveated encode non-positive (codec={_backend.CodecId}, f0={lenF0}, f1={lenF1}, p0={lenP0}, p1={lenP1}, zc={useZeroCopy}, elapsed={encodeMs:0.0}ms)");
                // Hardware MFT may return 0 bytes while priming on early frames; wait until recovery/fault threshold.
                return null;
            }
            _consecutiveEncodeFaults = 0;

            var sendStart = Stopwatch.GetTimestamp();
            var effectiveFec = IsWiredTransport ? 0 : frameFecGroupSize;
            var focusFec = StreamerScheduling.ComputeViewFecGroupSize(effectiveFec, isFocusView: true);
            var periphFec = StreamerScheduling.ComputeViewFecGroupSize(effectiveFec, isFocusView: false);
            var f0Total = FoveatedGeometry.FoveatedViewHeaderSize + lenF0;
            var f1Total = FoveatedGeometry.FoveatedViewHeaderSize + lenF1;
            var p0Total = FoveatedGeometry.FoveatedViewHeaderSize + lenP0;
            var p1Total = FoveatedGeometry.FoveatedViewHeaderSize + lenP1;

            long focusTailPaceTicks = 0L;
            long remPace = 0L;
            int remDgrams = 0;
            if (_tcpChannel is null)
            {
                double paceScaleSnapshot, qDelaySnapshot, excessSpanSnapshot;
                lock (_settingsLock)
                {
                    paceScaleSnapshot = _paceScale;
                    qDelaySnapshot = _latestFeedbackQDelayMs;
                    excessSpanSnapshot = _emaExcessSpanMs;
                }
                var framePeriodMs = 1000.0 / Math.Max(30, _targetFps);
                var estFocusTailBytes = (int)((f0Total + f1Total) * 0.85);
                var estPeriphBytes = p0Total + p1Total;
                (focusTailPaceTicks, remPace, _) = StreamerScheduling.ComputeUnifiedFramePaceTicks(
                    estFocusTailBytes, estPeriphBytes, framePeriodMs,
                    paceScaleSnapshot, excessSpanSnapshot, qDelaySnapshot);
                var wirePayload = Math.Max(1, _wire.PayloadSize);
                remDgrams = Math.Max(1, (estPeriphBytes + wirePayload - 1) / wirePayload);
            }

            focusDatagrams = SendFoveatedFocusPair(wireFrameIndex, slotBuffers[2]!, f0Total, slotBuffers[3]!, f1Total, focusFec, focusTailPaceTicks);
            periphDatagrams = SendFoveatedPeripheralPair(wireFrameIndex, slotBuffers[0]!, p0Total, 0, slotBuffers[1]!, p1Total, 0, periphFec, ref remPace, ref remDgrams);
            sendMs = Elapsed(sendStart);
            datagrams = focusDatagrams + periphDatagrams;
            totalEncodedBytes = f0Total + f1Total + p0Total + p1Total;
            _hasSentRealFoveatedFrame = true;
        }
        else if (_singleStreamHwWarpActive && _encoder is HardwareViewEncoder hwWarp)
        {
            ViewSplitSettings liveSplit;
            lock (_settingsLock) liveSplit = _liveViewSplit.Clamped();
            int eyeW = Math.Max(2, (_canvasWidth / 2) & ~1);
            int eyeH = Math.Max(2, _canvasHeight & ~1);
            var hwRes = FoveatedGeometry.ResolveSingleStreamWarpFromSplit(
                eyeW, eyeH, hwWarp.Width, hwWarp.Height, liveSplit, _sessionWantsFoveated);
            float foveaX = hwRes.FoveaX;
            float foveaY = hwRes.FoveaY;
            float densityX = hwRes.DensityX;
            float densityY = hwRes.DensityY;
            var envWarp = Environment.GetEnvironmentVariable("PYROLINKVR_HWENC_WARP");
            if (!string.IsNullOrWhiteSpace(envWarp))
            {
                var parsedWarp = FoveatedGeometry.ParseHardwareWarpMode(envWarp, (HardwareFoveationWarpMode)255);
                if (Enum.IsDefined(parsedWarp))
                {
                    var (ef, edx, edy) = FoveatedGeometry.ComputeSingleStreamWarpParams(HasActiveEyeTracking(), parsedWarp);
                    foveaX = ef; foveaY = ef; densityX = edx; densityY = edy;
                }
            }
            lock (_settingsLock) _latestFocusStatus = hwRes.FocusStatus;
            var split = liveSplit with { FocusSectionX = foveaX, FocusSectionY = foveaY };
            var layout = ResolveHardwareGazeLayout(split);
            float leftAx = Math.Clamp((float)((layout.FocusLeft.Left + 1.0) * 0.5), 0f, 1f - foveaX);
            float leftAy = Math.Clamp((float)((1.0 - layout.FocusLeft.Top) * 0.5), 0f, 1f - foveaY);
            float rightAx = Math.Clamp((float)((layout.FocusRight.Left + 1.0) * 0.5), 0f, 1f - foveaX);
            float rightAy = Math.Clamp((float)((1.0 - layout.FocusRight.Top) * 0.5), 0f, 1f - foveaY);
            if (_lastWarpQpLeftAx < 0f ||
                MathF.Abs(leftAx - _lastWarpQpLeftAx) > 0.015f || MathF.Abs(leftAy - _lastWarpQpLeftAy) > 0.015f ||
                MathF.Abs(rightAx - _lastWarpQpRightAx) > 0.015f || MathF.Abs(rightAy - _lastWarpQpRightAy) > 0.015f ||
                MathF.Abs(foveaX - _lastWarpQpFoveaX) > 0.005f || MathF.Abs(foveaY - _lastWarpQpFoveaY) > 0.005f)
            {
                hwWarp.SetStereoWarpedQpMap(leftAx, leftAy, rightAx, rightAy, foveaX, densityX, densityY, maxDelta: -1, foveaFracY: foveaY);
                _lastWarpQpLeftAx = leftAx; _lastWarpQpLeftAy = leftAy;
                _lastWarpQpRightAx = rightAx; _lastWarpQpRightAy = rightAy;
                _lastWarpQpFoveaX = foveaX; _lastWarpQpFoveaY = foveaY;
            }

            // Clamped 5-tap Catmull-Rom handles foveal detail cleanly on PC without stacking
            // a second pre-encode CAS pass; keep PC CAS strictly opt-in (PYROLINKVR_HWENC_PC_CAS=1)
            // so post-decode sharpening stays controlled cleanly in one place on the headset.
            var pcCasEnv = Environment.GetEnvironmentVariable("PYROLINKVR_HWENC_PC_CAS");
            float pcCasStrength = (string.Equals(pcCasEnv, "1", StringComparison.Ordinal) && _clientLumaSharpen)
                ? 0.18f
                : 0f;
            if (MathF.Abs(pcCasStrength - _lastPcCasStrength) > 0.005f)
            {
                hwWarp.SetPreEncodeSharpen(pcCasStrength);
                _lastPcCasStrength = pcCasStrength;
            }
            var pcCasApplied = pcCasStrength > 0.001f;

            var maxWarpPayload = Math.Max(cap * 2, 2_097_152);
            var neededBuf = FoveatedGeometry.SingleStreamWarpHeaderSize + maxWarpPayload;
            var bps = ScaleBitrateForHardwareEncoderFps(
                ClampHardwareInterFrameBitrateBps(_backend.CodecId, activeMbps), _targetFps, hwWarp.ConfiguredFps);
            if (useZeroCopy)
            {
                // Recover from any Frame N-1 async finish fault BEFORE submitting Frame N to NVENC
                // so ResetZeroCopyResourcesForRecovery() never disposes live GPU resources in flight.
                var prevAsyncFaults = Volatile.Read(ref _consecutiveHwFinishFaults);
                if (ShouldResetSharedHandlesForRecovery(prevAsyncFaults) ||
                    ShouldFaultAfterConsecutiveErrors(prevAsyncFaults, MaxConsecutiveHwEncodeFaults))
                {
                    DrainHwFinish();
                    prevAsyncFaults = Volatile.Read(ref _consecutiveHwFinishFaults);
                    if (ShouldResetSharedHandlesForRecovery(prevAsyncFaults))
                    {
                        ResetZeroCopyResourcesForRecovery();
                        hwWarp.RequestKeyframe();
                    }
                    if (ShouldFaultAfterConsecutiveErrors(prevAsyncFaults, MaxConsecutiveHwEncodeFaults))
                    {
                        throw new InvalidOperationException(
                            $"Hardware async encoder produced {prevAsyncFaults} consecutive non-positive frames (codec={_backend.CodecId}).");
                    }
                }
                // Decoupled 2-slot async pipeline: prepare & submit frame N on ping-pong slot
                // while frame N-1 finishes & transmits concurrently, then hand off finish/send
                // to _hwFinishThread so the capture thread returns immediately to TryCapture().
                var slot = _hwWarpNextSlot & 1;
                if (_hwWarpPayloadBufs[slot] is null || _hwWarpPayloadBufs[slot]!.Length < neededBuf)
                    _hwWarpPayloadBufs[slot] = new byte[neededBuf];
                FoveatedGeometry.WriteSingleStreamWarpHeader(
                    _hwWarpPayloadBufs[slot]!.AsSpan(0, FoveatedGeometry.SingleStreamWarpHeaderSize),
                    (ushort)hwWarp.Width, (ushort)hwWarp.Height,
                    leftAx, leftAy, rightAx, rightAy, foveaX, densityX, densityY, ycocg: false, pcCasApplied: pcCasApplied, foveaFracY: foveaY);

                var prepStart = Stopwatch.GetTimestamp();
                var prepRc = hwWarp.PrepareD3D11FoveatedStereoSlot(
                    slot, sharedHandleName!, fenceHandleName, zeroCopyFenceVal,
                    leftAx, leftAy, rightAx, rightAy, foveaX, densityX, densityY, foveaFracY: foveaY);
                convertMs = Elapsed(prepStart);
                if (!_hwFenceDiagLogged && fenceHandleName is not null && _backend is HardwareVideoEncoderBackend hwFenceBackend)
                {
                    var fdiag = hwFenceBackend.GetSharedFenceDiagnostic();
                    if (!string.IsNullOrEmpty(fdiag))
                    {
                        _hwFenceDiagLogged = true;
                        Console.WriteLine($"  hwcodec     shared fence: {fdiag}");
                    }
                }
                if (prepRc != 0)
                {
                    HandleHwEncodeFailure($"hwcodec single-stream warped prepare failed (codec={_backend.CodecId}, rc={prepRc})");
                    return null;
                }
                var subRc = hwWarp.SubmitPreparedAsync(slot, bps);
                if (subRc < 0)
                {
                    HandleHwEncodeFailure($"hwcodec single-stream async submit failed (codec={_backend.CodecId}, rc={subRc})");
                    return null;
                }
                _consecutiveEncodeFaults = 0;

                // Drain frame N-1's finish/send right before handing off frame N so P-frames
                // always hit the wire in strict presentation order while GPU/NVENC overlapped.
                DrainHwFinish();
                EnsureHwFinishWorkerStarted();
                _hwWarpNextSlot = slot ^ 1;
                _hwJobEnc = hwWarp;
                _hwJobSlot = slot;
                _hwJobBps = bps;
                _hwJobWireFrame = wireFrameIndex;
                _hwJobFenceName = fenceHandleName;
                _hwJobFenceVal = zeroCopyFenceVal;
                _hwJobFecGroupSize = StreamerScheduling.ComputeHardwareSingleStreamFecGroupSize(frameFecGroupSize, IsWiredTransport);
                _hwFinishPending = true;
                _hwFinishDone.Reset();
                _hwFinishStart.Set();

                if (_lastHwWarpMs > 0.0) convertMs = _lastHwWarpMs;
                encodeMs = _lastHwEncMs > 0.0 ? _lastHwEncMs : Elapsed(encodeStart);
                sendMs = _lastHwSendMs;
                var prevBytes = Volatile.Read(ref _lastHwTotalBytes);
                totalEncodedBytes = prevBytes > 0 ? prevBytes : cap;
                var prevDgrams = Volatile.Read(ref _lastHwDatagrams);
                datagrams = prevDgrams > 0 ? prevDgrams : Math.Max(1, (int)(totalEncodedBytes / Math.Max(1, _wire.PayloadSize)));
                measuredWireBytes = Volatile.Read(ref _lastHwWireBytes);
            }
            else
            {
                if (_singleViewPayloadBuffer is null || _singleViewPayloadBuffer.Length < neededBuf)
                    _singleViewPayloadBuffer = new byte[neededBuf];
                FoveatedGeometry.WriteSingleStreamWarpHeader(
                    _singleViewPayloadBuffer.AsSpan(0, FoveatedGeometry.SingleStreamWarpHeaderSize),
                    (ushort)hwWarp.Width, (ushort)hwWarp.Height,
                    leftAx, leftAy, rightAx, rightAy, foveaX, densityX, densityY, ycocg: false, pcCasApplied: pcCasApplied, foveaFracY: foveaY);
                var encBytes = hwWarp.EncodeBgraFoveatedStereo(
                    frame.Codec!, sourceWidth, sourceHeight, sourceWidth * 4,
                    leftAx, leftAy, rightAx, rightAy, foveaX, densityX, densityY,
                    bps, _singleViewPayloadBuffer, FoveatedGeometry.SingleStreamWarpHeaderSize, out _, foveaFracY: foveaY);
                encodeMs = Elapsed(encodeStart);
                if (encBytes <= 0)
                {
                    HandleHwEncodeFailure($"hwcodec single-stream warped encode non-positive (codec={_backend.CodecId}, rc={encBytes}, zc=False, elapsed={encodeMs:0.0}ms)");
                    return null;
                }
                _consecutiveEncodeFaults = 0;
                totalEncodedBytes = FoveatedGeometry.SingleStreamWarpHeaderSize + encBytes;
                var hwSingleFec = StreamerScheduling.ComputeHardwareSingleStreamFecGroupSize(frameFecGroupSize, IsWiredTransport);
                var sendStart = Stopwatch.GetTimestamp();
                datagrams = SendWithWireFrameIndex(
                    wireFrameIndex, _singleViewPayloadBuffer.AsSpan(0, (int)totalEncodedBytes),
                    out measuredWireBytes,
                    FoveatedGeometry.SingleStreamWarpViewIndex, fecGroupSize: hwSingleFec);
                sendMs = Elapsed(sendStart);
            }
        }
        else if (_encoder is HardwareViewEncoder hwSingle)
        {
            var singleCap = Math.Max(cap, 524_288);
            if (_singleViewPayloadBuffer is null || _singleViewPayloadBuffer.Length < singleCap)
                _singleViewPayloadBuffer = new byte[singleCap];
            var bps = ScaleBitrateForHardwareEncoderFps(
                ClampHardwareInterFrameBitrateBps(_backend.CodecId, activeMbps), _targetFps, hwSingle.ConfiguredFps);
            var encBytes = useZeroCopy
                ? hwSingle.EncodeD3D11Shared(sharedHandleName!, fenceHandleName, zeroCopyFenceVal, 0, 0, sourceWidth, sourceHeight, bps, _singleViewPayloadBuffer, 0, out _)
                : hwSingle.EncodeBgra(frame.Codec!, sourceWidth, sourceHeight, sourceWidth * 4, 0, 0, sourceWidth, sourceHeight, bps, _singleViewPayloadBuffer, 0, out _);
            encodeMs = Elapsed(encodeStart);
            if (encBytes <= 0)
            {
                HandleHwEncodeFailure($"hwcodec single-stream encode non-positive (codec={_backend.CodecId}, rc={encBytes}, zc={useZeroCopy})");
                return null;
            }
            _consecutiveEncodeFaults = 0;
            totalEncodedBytes = encBytes;
            var hwSingleFec = StreamerScheduling.ComputeHardwareSingleStreamFecGroupSize(frameFecGroupSize, IsWiredTransport);
            var sendStart = Stopwatch.GetTimestamp();
            datagrams = SendWithWireFrameIndex(
                wireFrameIndex, _singleViewPayloadBuffer.AsSpan(0, encBytes),
                out measuredWireBytes, viewIndex: 0, fecGroupSize: hwSingleFec);
            sendMs = Elapsed(sendStart);
        }
        else
        {
            return null;
        }

        var frameWireBytes = measuredWireBytes > 0
            ? measuredWireBytes
            : totalEncodedBytes + (long)datagrams * (DatagramHeader.Size + SessionCrypto.TagSize);
        lock (_settingsLock)
        {
            _abrWireBytesSum += frameWireBytes;
            _abrWireFrameCount++;
        }
        var totalHostEncMs = convertMs + encodeMs;
        if (_singleStreamHwWarpActive && !_hwPstateHintLogged && gameMs > 0.0 && gameMs < 2.5 && totalHostEncMs > 6.5)
        {
            if (++_hwLowLoadSlowFrames >= 180)
            {
                _hwPstateHintLogged = true;
                Console.WriteLine($"  hwcodec     tip: GPU looks nearly idle (game {gameMs:F1}ms) while warp+encode took {convertMs:F1}+{encodeMs:F1}ms — set NVIDIA Control Panel 'Power management mode' to 'Prefer maximum performance' for PyrolinkVR to avoid P-state downclocking");
            }
        }
        else if (_hwLowLoadSlowFrames > 0 && totalHostEncMs <= 5.5)
        {
            _hwLowLoadSlowFrames = 0;
        }
        var fenceWaitOffset = _singleStreamHwWarpActive ? _lastHwFenceWaitMs : 0.0;
        MaybeSendTelemetryStat(gameMs, totalHostEncMs, activeMbps,
            poseAgeCapMs > 0.0 ? (poseAgeCapMs + fenceWaitOffset + totalHostEncMs) : (gameMs + driverMs + handoffMs + totalHostEncMs),
            frameWireBytes);
        _frameIndex++;
        return new Stats(
            Frames: 1,
            Datagrams: datagrams,
            WireBytes: frameWireBytes,
            CaptureMs: captureMs,
            BlitMs: _capture.BlitMs,
            GetDIBitsMs: _capture.ReadbackMs,
            ConvertMs: convertMs,
            EncodeMs: encodeMs,
            SendMs: sendMs,
            EncodedBytes: (int)totalEncodedBytes,
            GameMs: gameMs,
            DriverMs: driverMs,
            HandoffMs: handoffMs,
            PoseAgeCapMs: poseAgeCapMs,
            PoseToSubMs: poseToSubMs,
            EncFocusMs: encFocusMs,
            FocusDatagrams: focusDatagrams,
            PeriphDatagrams: periphDatagrams,
            WireFrameIndex: wireFrameIndex,
            PoseId: _framePoseId);
    }

    /// <summary>
    /// Encodes and transmits one Hybrid Foveated frame:
    ///   - View 0: packed side-by-side stereo unwarped HEVC periphery (D3D11 + NVENC/AMF/MFT)
    ///   - Views 2 &amp; 3: eye-tracked PyroWave wavelet focus tiles (Vulkan AsyncCompute)
    /// Both branches run in parallel on separate GPU engines and share the exact same
    /// <c>wireFrameIndex</c> for strict pose lock-step. View 1 is intentionally unused/not sent.
    /// </summary>
    private Stats? SendHybridFoveatedFrame(
        HybridFoveatedEncoderBackend hybridBackend,
        HardwareViewEncoder hwPeriph,
        IVideoViewEncoder focusL,
        IVideoViewEncoder focusR,
        CapturedFrame frame,
        int sourceWidth,
        int sourceHeight,
        int zeroCopySlot,
        ulong zeroCopyFenceVal,
        GpuCanvas activeGpuCanvas,
        int cap,
        double activeMbps,
        int frameFecGroupSize,
        bool isDriverDuplicate,
        double captureMs,
        double convertMs,
        double gameMs,
        double driverMs,
        double handoffMs,
        double poseAgeCapMs,
        double poseToSubMs)
    {
        var encodeStart = Stopwatch.GetTimestamp();
        double sendMs = 0.0;
        // Wait only until Frame N-1's GPU readbacks have released Focus + NVENC slot;
        // Frame N-1's FEC/AES-GCM/UDP send continues in parallel on _viewFinishThread.
        WaitEncodersFree();
        // Handle any Frame N-1 async encode fault BEFORE submitting Frame N so recovery
        // (ResetZeroCopyResourcesForRecovery) never disposes live Vulkan canvases/fences in flight.
        if (_vfHybridFaultMessage is { } preSubmitFault)
        {
            DrainViewFinish(ref sendMs);
            _vfHybridFaultMessage = null;
            _hasSentRealFoveatedFrame = false;
            HandleHwEncodeFailure(preSubmitFault);
        }
        else if (_vfLastHybridOk)
        {
            _consecutiveEncodeFaults = 0;
        }
        var useZeroCopy = zeroCopySlot >= 0
            && zeroCopySlot < VrZeroCopy.TargetHandleNames.Length
            && OperatingSystem.IsWindows();
        var sharedHandleName = useZeroCopy ? VrZeroCopy.TargetHandleNames[zeroCopySlot] : null;
        var fenceHandleName = (useZeroCopy && zeroCopyFenceVal > 0) ? VrZeroCopy.FenceHandleName : null;
        if (!useZeroCopy && frame.Codec is null)
            return null;

        var eyeW = (sourceWidth / 2) & ~1;
        var eyeH = sourceHeight & ~1;
        var periphW = hwPeriph.Width;
        var periphH = hwPeriph.Height;
        var focusW = focusL.Width;
        var focusH = focusL.Height;

        var split = _liveViewSplit.Clamped();
        var hdrEyeW = Math.Max(2, (_canvasWidth / 2) & ~1);
        var hdrEyeH = Math.Max(2, _canvasHeight & ~1);
        var layout = ResolveHardwareGazeLayout(split, out var hasLiveGaze);

        PyrowaveChromaSubsampling requestedFocusChroma;
        PyrowaveWavelet requestedFocusWavelet;
        double govFocusMultCap;
        lock (_settingsLock)
        {
            requestedFocusChroma = _focusChroma;
            requestedFocusWavelet = _focusWavelet;
            govFocusMultCap = _clientGpuGovernor.FocusMultiplierCap;
        }
        var desiredFocusChroma = (requestedFocusChroma == PyrowaveChromaSubsampling.Chroma444 && !_pcGpuOverloaded && !_clientGpuOverloaded)
            ? PyrowaveChromaSubsampling.Chroma444
            : PyrowaveChromaSubsampling.Chroma420;
        var desiredFocusWavelet = (requestedFocusWavelet == PyrowaveWavelet.Cdf97 && !_clientGpuCdf97Overloaded)
            ? PyrowaveWavelet.Cdf97
            : PyrowaveWavelet.Cdf53;
        var totalBps = Math.Clamp((long)(activeMbps * 1_000_000.0), 40_000_000L, 4_000_000_000L);
        var resizeDebounceReady = Volatile.Read(ref _pendingResizeApplyTick) == 0 ||
                                  Stopwatch.GetTimestamp() >= Volatile.Read(ref _pendingResizeApplyTick);
        var (desiredPeriphW, desiredPeriphH) = FoveatedGeometry.ComputeHybridPeriphStereoExtent(hdrEyeW, hdrEyeH, split.PeripheralScale, _clientFamily, _targetFps);
        var periphDimChanged = Math.Abs(desiredPeriphW - periphW) >= 64 || Math.Abs(desiredPeriphH - periphH) >= 64;
        var periphFpsChanged = hwPeriph.ConfiguredFps > 0 && Math.Abs(_targetFps - hwPeriph.ConfiguredFps) >= 2;
        var nowFocusSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        var (focusSrcEyeW, focusSrcEyeH) = _gameEyeFilter.Resolve(
            hdrEyeW, hdrEyeH, _latestReportedGameEyeW, _latestReportedGameEyeH, nowFocusSec);
        var runtimeMaxFocusW = _clientMaxImageRectWidth > 0
            ? Math.Min(hdrEyeW, _clientMaxImageRectWidth & ~1)
            : hdrEyeW;
        var runtimeMaxFocusH = _clientMaxImageRectHeight > 0
            ? Math.Min(hdrEyeH, _clientMaxImageRectHeight & ~1)
            : hdrEyeH;
        var updatedFocusStatus = FocusResolutionStatus.Resolve(
            canvasEyeW: hdrEyeW,
            canvasEyeH: hdrEyeH,
            settledGameEyeW: (focusSrcEyeW < hdrEyeW || focusSrcEyeH < hdrEyeH) ? focusSrcEyeW : 0,
            settledGameEyeH: (focusSrcEyeW < hdrEyeW || focusSrcEyeH < hdrEyeH) ? focusSrcEyeH : 0,
            requestedSplit: split,
            gpuGovernorMultCap: govFocusMultCap,
            runtimeMaxFocusW: runtimeMaxFocusW,
            runtimeMaxFocusH: runtimeMaxFocusH);
        lock (_settingsLock) _latestFocusStatus = updatedFocusStatus;
        var desiredFocusW = updatedFocusStatus.EffectiveFocusW;
        var desiredFocusH = updatedFocusStatus.EffectiveFocusH;
        var cropW = Math.Clamp((int)Math.Round(eyeW * split.FocusSectionX) & ~1, 64, eyeW);
        var cropH = Math.Clamp((int)Math.Round(eyeH * split.FocusSectionY) & ~1, 64, eyeH);
        // Snap fractional <=64 px crops to the 32-px aligned encoder extent for true 1:1 texel sampling
        // (eliminates subtle 1.003x bilinear blur & moire energy on 1-pixel text, matching pure PyroWave).
        if (cropW > desiredFocusW && (cropW - desiredFocusW) <= 64)
            cropW = desiredFocusW;
        if (cropH > desiredFocusH && (cropH - desiredFocusH) <= 64)
            cropH = desiredFocusH;
        var focusOffLX = Math.Clamp((int)Math.Round((layout.FocusLeft.Left + 1.0) * 0.5 * eyeW), 0, Math.Max(0, eyeW - cropW)) & ~1;
        var focusOffLY = Math.Clamp((int)Math.Round((1.0 - layout.FocusLeft.Top) * 0.5 * eyeH), 0, Math.Max(0, eyeH - cropH)) & ~1;
        var focusOffRX = Math.Clamp((int)Math.Round((layout.FocusRight.Left + 1.0) * 0.5 * eyeW), 0, Math.Max(0, eyeW - cropW)) & ~1;
        var focusOffRY = Math.Clamp((int)Math.Round((1.0 - layout.FocusRight.Top) * 0.5 * eyeH), 0, Math.Max(0, eyeH - cropH)) & ~1;
        var hdrOffLX = eyeW == hdrEyeW ? focusOffLX : (int)Math.Round(focusOffLX * (double)hdrEyeW / eyeW);
        var hdrOffLY = eyeH == hdrEyeH ? focusOffLY : (int)Math.Round(focusOffLY * (double)hdrEyeH / eyeH);
        var hdrOffRX = eyeW == hdrEyeW ? focusOffRX : (int)Math.Round(focusOffRX * (double)hdrEyeW / eyeW);
        var hdrOffRY = eyeH == hdrEyeH ? focusOffRY : (int)Math.Round(focusOffRY * (double)hdrEyeH / eyeH);
        var hdrCropW = eyeW == hdrEyeW ? cropW : Math.Max(2, (int)Math.Round(cropW * (double)hdrEyeW / eyeW));
        var hdrCropH = eyeH == hdrEyeH ? cropH : Math.Max(2, (int)Math.Round(cropH * (double)hdrEyeH / eyeH));

        var focusChromaChanged = desiredFocusChroma != _activeFocusEncoderChroma;
        var focusWaveletChanged = desiredFocusWavelet != _activeFocusEncoderWavelet;
        var focusDimChanged = Math.Abs(desiredFocusW - focusW) > 4 || Math.Abs(desiredFocusH - focusH) > 4;
        if (resizeDebounceReady && (periphDimChanged || focusDimChanged))
            Volatile.Write(ref _pendingResizeApplyTick, 0L);

        if ((periphDimChanged && resizeDebounceReady) || periphFpsChanged)
        {
            DrainViewFinish(ref sendMs);
            var (nextPeriphInitBps, _) = FoveatedGeometry.SplitHybridBitrateBps(
                totalBps, desiredPeriphW, desiredPeriphH, _targetFps, desiredFocusW, desiredFocusH);
            var periphTenBit = ShouldUseTenBitHybridPeriph(hybridBackend.HevcPeriph);
            var nextPeriphCfg = new VideoViewEncoderConfig(
                desiredPeriphW, desiredPeriphH,
                Chroma444: false, UseCdf97Wavelet: false,
                UseLogQuantCompact1: false, UseConditionalReplenishment: false,
                TargetFps: _targetFps, TenBit: periphTenBit,
                InitialBitrateBps: nextPeriphInitBps, IsFocus: false);
            var nextPeriph = (HardwareViewEncoder)hybridBackend.HevcPeriph.CreateViewEncoder(nextPeriphCfg);
            nextPeriph.Warmup();
            nextPeriph.RequestKeyframe();
            IVideoViewEncoder oldPeriph;
            lock (_settingsLock)
            {
                oldPeriph = _foveatedEncoders![0];
                _foveatedEncoders[0] = nextPeriph;
                _encoder = nextPeriph;
                _periphEstPsnrEma = 0.0;
            }
            oldPeriph.Dispose();
            hwPeriph = nextPeriph;
            // Only reset pic_seq when dimensions changed (which triggers client NeedsFoveatedResize ->
            // hybrid_periph_guard_.Reset()); on FPS-only recreates keeping pic_seq monotonic avoids
            // dropping the new IDR as "out-of-order" and forcing an extra KEYR round-trip.
            if (periphDimChanged)
            {
                _hybridPeriphPicSeq = 0;
            }
            _lastHybridPeriphMask = null;
            periphW = hwPeriph.Width;
            periphH = hwPeriph.Height;
            var periphReason = periphDimChanged ? "resized" : $"fps -> {_targetFps} Hz";
            Console.WriteLine($"  hybrid      periph {periphReason} -> {periphW}x{periphH}@{hwPeriph.ConfiguredFps}Hz HEVC (View 0, {split.PeripheralScale:0.00}x) [{FormatHardwareViewSummary(null, hwPeriph)}]");
        }

        var focusRecreated = focusChromaChanged || focusWaveletChanged || (focusDimChanged && resizeDebounceReady);
        if (focusRecreated)
        {
            DrainViewFinish(ref sendMs);
            var chromaLabel = desiredFocusChroma == PyrowaveChromaSubsampling.Chroma444 ? "4:4:4" : "4:2:0";
            var waveletLabel = desiredFocusWavelet == PyrowaveWavelet.Cdf97 ? "CDF9/7" : "CDF5/3";
            ResizeFoveatedEncoders(
                2, desiredFocusW, desiredFocusH, desiredFocusChroma,
                $"hybrid focus resized -> {desiredFocusW}x{desiredFocusH} (x2, {chromaLabel}, {waveletLabel})",
                forceRecreate: focusChromaChanged || focusWaveletChanged,
                wavelet: desiredFocusWavelet);
            _activeFocusEncoderChroma = desiredFocusChroma;
            _activeFocusEncoderWavelet = desiredFocusWavelet;
            focusL = _foveatedEncoders![2];
            focusR = _foveatedEncoders![3];
            focusW = focusL.Width;
            focusH = focusL.Height;
            Volatile.Write(ref _focusCapUtilEma, 1.0f);
            lock (_settingsLock)
            {
                _focusQualityBucketTrim = 0;
                _focusEstPsnrEma = 0.0;
                _activeFocusMinRdoBucket = FoveatedGeometry.ComputeBaseFocusMinRdoBucket(_focusQualityCeilingDb);
                _clientGpuGovernor.NotifyResize(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
            }
        }
        var focus444 = _activeFocusEncoderChroma == PyrowaveChromaSubsampling.Chroma444;
        var focusCdf97 = _activeFocusEncoderWavelet == PyrowaveWavelet.Cdf97;
        uint desiredFocusBucket;
        bool focusSaccadeSuppressed = false;
        lock (_settingsLock)
        {
            var isUncapped = FoveatedGeometry.IsUncappedFocusQuality(_focusQualityCeilingDb);
            var baseBucket = FoveatedGeometry.ComputeBaseFocusMinRdoBucket(_focusQualityCeilingDb);
            // Include IsHoldingBlink even when hasLiveGaze is false (eyelids closed during blink).
            var saccadeOffset = (hasLiveGaze || _focusStabilizer.IsHoldingBlink)
                ? FoveatedGeometry.ComputeSaccadeSuppressionBucketOffset(
                    _focusStabilizer.IsInSaccadeFlight,
                    _focusStabilizer.IsHoldingBlink,
                    _focusStabilizer.IsHoldingPostBlinkSettle,
                    isUncapped)
                : 0;
            focusSaccadeSuppressed = saccadeOffset > 0;
            var rawBucket = (isUncapped ? 20 : (int)baseBucket + _focusQualityBucketTrim) + saccadeOffset;
            desiredFocusBucket = (uint)Math.Clamp(rawBucket, 20, 68);
        }
        if (desiredFocusBucket != _activeFocusMinRdoBucket || focusRecreated)
        {
            ApplyVrEfficiencyTuning(focusL, isFocus: true, desiredFocusBucket);
            ApplyVrEfficiencyTuning(focusR, isFocus: true, desiredFocusBucket);
            _activeFocusMinRdoBucket = desiredFocusBucket;
        }
        bool desiredCr;
        lock (_settingsLock) desiredCr = _conditionalReplenishmentEnabled;
        if (desiredCr != _activeConditionalReplenishment || focusRecreated)
        {
            if (focusL is IPyroWaveViewTuning pwL) pwL.SetConditionalReplenishment(desiredCr);
            if (focusR is IPyroWaveViewTuning pwR) pwR.SetConditionalReplenishment(desiredCr);
            _activeConditionalReplenishment = desiredCr;
        }
        ConfigureFocusRoi(focusL, hasLiveGaze, layout.FocusLeft.CenterX, layout.FocusLeft.CenterY, focusOffLX, focusOffLY, cropW, cropH, eyeW, eyeH, split.FocusSectionX, split.FocusSectionY);
        ConfigureFocusRoi(focusR, hasLiveGaze, layout.FocusRight.CenterX, layout.FocusRight.CenterY, focusOffRX, focusOffRY, cropW, cropH, eyeW, eyeH, split.FocusSectionX, split.FocusSectionY);
        var desiredPeriphMask = FoveatedGeometry.ComputeHybridPeriphMask(
            _clientFamily, _hasEverSeenLiveGaze || hasLiveGaze,
            focusOffLX, focusOffLY, focusOffRX, focusOffRY, cropW, cropH, eyeW, eyeH);
        if (_lastHybridPeriphMask is not { } prevMask ||
            prevMask.Ham != desiredPeriphMask.EnableHam ||
            prevMask.Core != desiredPeriphMask.EnableCore ||
            MathF.Abs(prevMask.X0 - desiredPeriphMask.CoreX0) > 0.002f ||
            MathF.Abs(prevMask.Y0 - desiredPeriphMask.CoreY0) > 0.002f ||
            MathF.Abs(prevMask.X1 - desiredPeriphMask.CoreX1) > 0.002f ||
            MathF.Abs(prevMask.Y1 - desiredPeriphMask.CoreY1) > 0.002f)
        {
            hwPeriph.SetHybridPeriphMask(
                desiredPeriphMask.EnableHam, desiredPeriphMask.EnableCore,
                desiredPeriphMask.CoreX0, desiredPeriphMask.CoreY0,
                desiredPeriphMask.CoreX1, desiredPeriphMask.CoreY1);
            _lastHybridPeriphMask = (desiredPeriphMask.EnableHam, desiredPeriphMask.EnableCore,
                desiredPeriphMask.CoreX0, desiredPeriphMask.CoreY0,
                desiredPeriphMask.CoreX1, desiredPeriphMask.CoreY1);
        }
        var (rawPeriphHevcBps, focusPyroWaveBps) = FoveatedGeometry.SplitHybridBitrateBps(
            totalBps, periphW, periphH, _targetFps, focusW, focusH);
        var periphHevcBps = ScaleBitrateForHardwareEncoderFps(rawPeriphHevcBps, _targetFps, hwPeriph.ConfiguredFps);
        var focusCapPerEye = Math.Clamp(
            ((int)Math.Round((focusPyroWaveBps / 8.0 / Math.Max(1, _targetFps)) * 0.5)) & ~3,
            8192,
            Math.Max(16384, cap));

        var hybridFocusYCoCg = _useYCoCg && _clientSupportsHybridFocusYCoCg;
        bool? periphHeaderYCoCg = _clientSupportsHeaderYCoCg ? false : null;
        bool? focusHeaderYCoCg = _clientSupportsHeaderYCoCg ? hybridFocusYCoCg : null;

        // Hybrid Tier-1 duplicate skip (capability-gated via DEV1 +7 bit 1): when the driver
        // confirms a deterministic re-publish with unchanged extents/chroma/focus-crop, skip
        // both NVENC and PyroWave encode and emit 3 tiny header-only skip datagrams (~144 B).
        // Neither NVENC nor MediaCodec advances its DPB on a skipped duplicate.
        var canHybridTier1Skip =
            _clientSupportsSkipFrames &&
            _clientSupportsHybridSkipFrames &&
            _hasSentRealFoveatedFrame &&
            isDriverDuplicate &&
            _consecSkipFrames < MaxConsecutiveSkipFrames &&
            periphW == _lastRealPeriphW && periphH == _lastRealPeriphH &&
            focusW == _lastRealFocusW && focusH == _lastRealFocusH &&
            focus444 == _lastRealFocusChroma444 &&
            focusCdf97 == _lastRealFocusCdf97 &&
            hdrOffLX == _lastRealHdrOffLX && hdrOffLY == _lastRealHdrOffLY &&
            hdrOffRX == _lastRealHdrOffRX && hdrOffRY == _lastRealHdrOffRY &&
            hdrCropW == _lastRealHdrCropW && hdrCropH == _lastRealHdrCropH;
        if (canHybridTier1Skip)
        {
            DrainViewFinish(ref sendMs);
            if (_vfHybridFaultMessage is { } prevFault)
            {
                _vfHybridFaultMessage = null;
                _hasSentRealFoveatedFrame = false;
                HandleHwEncodeFailure(prevFault);
            }
            else
            {
                if (_vfLastHybridOk) _consecutiveEncodeFaults = 0;
                var skipWireFrame = WireFrameIndex.NextWireFrameIndex(_framePoseId, _frameIndex, ref _lastWirePoseId, ref _dupIndex);
                _lastWireFrameIndex = skipWireFrame;
                var skipSendStart = Stopwatch.GetTimestamp();
                var skipDatagrams = SendFoveatedSkipFrame(
                    skipWireFrame,
                    (ushort)periphW, (ushort)periphH,
                    (ushort)hdrOffLX, (ushort)hdrOffLY,
                    (ushort)hdrOffRX, (ushort)hdrOffRY,
                    (ushort)hdrCropW, (ushort)hdrCropH,
                    (ushort)focusW, (ushort)focusH,
                    focus444,
                    focusCdf97,
                    isHybrid: true,
                    periphHeaderYCoCg: periphHeaderYCoCg,
                    focusHeaderYCoCg: focusHeaderYCoCg,
                    out var skipWireBytes);
                sendMs += Elapsed(skipSendStart);
                _consecSkipFrames++;
                const int skipPayloadBytes = 3 * FoveatedGeometry.FoveatedViewHeaderSize;
                MaybeSendTelemetryStat(gameMs, 0.0, activeMbps,
                    poseAgeCapMs > 0.0 ? poseAgeCapMs : (gameMs + driverMs + handoffMs),
                    skipWireBytes);
                _frameIndex++;
                return new Stats(
                    Frames: 1,
                    Datagrams: skipDatagrams,
                    WireBytes: skipWireBytes,
                    CaptureMs: captureMs,
                    BlitMs: _capture.BlitMs,
                    GetDIBitsMs: _capture.ReadbackMs,
                    ConvertMs: convertMs,
                    EncodeMs: 0.0,
                    SendMs: sendMs,
                    EncodedBytes: skipPayloadBytes,
                    GameMs: gameMs,
                    DriverMs: driverMs,
                    HandoffMs: handoffMs,
                    PoseAgeCapMs: poseAgeCapMs,
                    PoseToSubMs: poseToSubMs,
                    EncFocusMs: 0.0,
                    FocusDatagrams: 2,
                    PeriphDatagrams: 1,
                    WireFrameIndex: skipWireFrame,
                    PoseId: _framePoseId,
                    Skipped: true);
            }
        }

        // Keep a 2 MB floor (matching single-stream hardware HEVC) so large 4288x1728 10-bit
        // IDR/scene-cut frames never overflow with rc=-7 and desynchronize NVENC's DPB.
        var maxPeriphPayload = Math.Max(2_097_152, (int)((periphHevcBps / 8.0 / Math.Max(1, _targetFps)) * 4.0));
        var maxFocusPayload = Math.Max(focusCapPerEye + 4096, 262_144);
        var effectiveFec = IsWiredTransport ? 0 : frameFecGroupSize;
        var periphFec = StreamerScheduling.ComputeHybridPeriphFecGroupSize(frameFecGroupSize, IsWiredTransport);
        var focusFec = StreamerScheduling.ComputeViewFecGroupSize(effectiveFec, isFocusView: true);
        var wireFrameIndex = WireFrameIndex.NextWireFrameIndex(_framePoseId, _frameIndex, ref _lastWirePoseId, ref _dupIndex);
        _lastWireFrameIndex = wireFrameIndex;

        if (useZeroCopy)
        {
            // Pipelined async Hybrid zero-copy path: submit Frame N to both D3D11/NVENC (slot)
            // and Vulkan AsyncCompute Focus, drain Frame N-1's wire send (guaranteeing strict
            // HEVC P-frame wire order), then hand Frame N finish/packetize/crypto/UDP off to
            // _viewFinishThread so the capture thread returns immediately to TryCapture().
            var nextPayloadSlot = _activePayloadSlot ^ 1;
            var nextSlotBuffers = _foveatedPayloadBuffers[nextPayloadSlot];
            FoveatedGeometry.EnsureFoveatedPayloadCapacity(
                ref nextSlotBuffers[0], FoveatedGeometry.FoveatedViewHeaderSize + maxPeriphPayload,
                0, 0, (ushort)periphW, (ushort)periphH, (ushort)periphW, (ushort)periphH,
                chroma444: false, cdf97: false, ycocg: periphHeaderYCoCg);
            FoveatedGeometry.EnsureFoveatedPayloadCapacity(
                ref nextSlotBuffers[2], FoveatedGeometry.FoveatedViewHeaderSize + maxFocusPayload,
                (ushort)hdrOffLX, (ushort)hdrOffLY, (ushort)hdrCropW, (ushort)hdrCropH,
                (ushort)focusW, (ushort)focusH,
                chroma444: focus444, cdf97: focusCdf97, ycocg: focusHeaderYCoCg);
            FoveatedGeometry.EnsureFoveatedPayloadCapacity(
                ref nextSlotBuffers[3], FoveatedGeometry.FoveatedViewHeaderSize + maxFocusPayload,
                (ushort)hdrOffRX, (ushort)hdrOffRY, (ushort)hdrCropW, (ushort)hdrCropH,
                (ushort)focusW, (ushort)focusH,
                chroma444: focus444, cdf97: focusCdf97, ycocg: focusHeaderYCoCg);

            var prepRc = hwPeriph.PrepareD3D11FoveatedStereoSlot(
                nextPayloadSlot, sharedHandleName!, fenceHandleName, zeroCopyFenceVal,
                0.0f, 0.0f, 0.0f, 0.0f,
                foveaFrac: 1.0f, densityX: 1.0f, densityY: 1.0f, foveaFracY: 1.0f);
            if (!_hwFenceDiagLogged && fenceHandleName is not null)
            {
                var fenceDiag = hybridBackend.HevcPeriph.GetSharedFenceDiagnostic();
                if (!string.IsNullOrEmpty(fenceDiag))
                {
                    _hwFenceDiagLogged = true;
                    Console.WriteLine($"  hwcodec     shared fence: {fenceDiag}");
                }
            }
            var subRc = prepRc == 0 ? hwPeriph.SubmitPreparedAsync(nextPayloadSlot, periphHevcBps) : prepRc;
            if (prepRc != 0 || subRc < 0)
            {
                DrainViewFinish(ref sendMs);
                hwPeriph.RequestKeyframe();
                _hasSentRealFoveatedFrame = false;
                HandleHwEncodeFailure($"hybrid async prepare/submit failed (prep={prepRc}, sub={subRc})");
                return null;
            }
            ReadOnlySpan<VideoGpuViewBatchItem> focusBatch =
            [
                new(focusL, focusOffLX, focusOffLY, focusCapPerEye, cropW, cropH),
                new(focusR, eyeW + focusOffRX, focusOffRY, focusCapPerEye, cropW, cropH),
            ];
            hybridBackend.StartEncodeGpuViewBatch(
                activeGpuCanvas, focusBatch,
                acquireFence: _zeroCopyFence, acquireFenceValue: zeroCopyFenceVal);

            // Compute unified pacing from current Focus + Periph bitrate budgets.
            long focusTailPaceTicks = 0L;
            long periphPaceTicks = 0L;
            double plannedPaceMs = 0.0;
            if (_tcpChannel is null)
            {
                double paceScaleSnapshot, qDelaySnapshot, excessSpanSnapshot;
                lock (_settingsLock)
                {
                    paceScaleSnapshot = _paceScale;
                    qDelaySnapshot = _latestFeedbackQDelayMs;
                    excessSpanSnapshot = _emaExcessSpanMs;
                }
                var framePeriodMs = 1000.0 / Math.Max(30, _targetFps);
                var focusUtil = Math.Clamp(Volatile.Read(ref _focusCapUtilEma), 0.15f, 1.0f);
                var periphUtil = Math.Clamp(Volatile.Read(ref _periphCapUtilEma), 0.15f, 1.0f);
                var estFocusTailBytes = (int)(focusCapPerEye * 2.0 * focusUtil * 0.85);
                var estPeriphBytes = (int)Math.Max(4096.0, (periphHevcBps / 8.0 / Math.Max(1, _targetFps)) * periphUtil);
                (focusTailPaceTicks, periphPaceTicks, plannedPaceMs) =
                    StreamerScheduling.ComputeUnifiedFramePaceTicks(
                        estFocusTailBytes, estPeriphBytes, framePeriodMs,
                        paceScaleSnapshot, excessSpanSnapshot, qDelaySnapshot);
            }
            lock (_settingsLock) _lastPlannedPcPaceMs = plannedPaceMs;

            // Drain Frame N-1's wire send while Frame N executes on NVENC + Vulkan GPU.
            DrainViewFinish(ref sendMs);
            if (_vfHybridFaultMessage is { } postDrainFault)
            {
                // Frame N-1 failed after Frame N was submitted to both NVENC and Vulkan AsyncCompute;
                // drain both before recovery so HandleHwEncodeFailure never disposes live GPU resources
                // in flight and no orphaned P-frame referencing N-1 is transmitted.
                _vfHybridFaultMessage = null;
                try { focusL.WaitAndPreparePacketize(_wire.PayloadSize); } catch { }
                try { focusR.WaitAndPreparePacketize(_wire.PayloadSize); } catch { }
                hwPeriph.FinishAsync(
                    nextPayloadSlot, periphHevcBps, null, 0,
                    nextSlotBuffers[0]!, FoveatedGeometry.FoveatedViewHeaderSize,
                    out _, out _, out _, out _);
                FoveatedGeometry.NextHybridPeriphPicSeq(ref _hybridPeriphPicSeq);
                hwPeriph.RequestKeyframe();
                _hasSentRealFoveatedFrame = false;
                HandleHwEncodeFailure(postDrainFault);
                return null;
            }
            if (_vfLastHybridOk)
            {
                _consecutiveEncodeFaults = 0;
            }

            _hasSentRealFoveatedFrame = true;
            _consecSkipFrames = 0;
            _lastRealPeriphW = periphW;
            _lastRealPeriphH = periphH;
            _lastRealFocusW = focusW;
            _lastRealFocusH = focusH;
            _lastRealFocusChroma444 = focus444;
            _lastRealFocusCdf97 = focusCdf97;
            _lastRealHdrOffLX = hdrOffLX;
            _lastRealHdrOffLY = hdrOffLY;
            _lastRealHdrOffRX = hdrOffRX;
            _lastRealHdrOffRY = hdrOffRY;
            _lastRealHdrCropW = hdrCropW;
            _lastRealHdrCropH = hdrCropH;

            EnsureViewFinishWorkersStarted();
            _activePayloadSlot = nextPayloadSlot;
            _vfPayloadSlot = nextPayloadSlot;
            _vfHybridMode = true;
            _vfHybridHwPeriph = hwPeriph;
            _vfHybridPeriphW = periphW;
            _vfHybridPeriphH = periphH;
            _vfHybridPeriphBps = periphHevcBps;
            _vfHybridPeriphTenBit = ShouldUseTenBitHybridPeriph(hybridBackend.HevcPeriph);
            _vfFocusCap = focusCapPerEye;
            _vfWireFrame = wireFrameIndex;
            _vfFocusFec = focusFec;
            _vfPeriphFec = periphFec;
            _vfFocusPaceTicks = focusTailPaceTicks + periphPaceTicks;
            _vfSubmitStart = encodeStart;
            _vfZeroCopyFenceVal = zeroCopyFenceVal;
            _vfFocusSaccadeSuppressed = focusSaccadeSuppressed;
            _viewFinishPending = true;
            _encodersFree.Reset();
            _viewFinishDone.Reset();
            _viewFinishStart.Set();

            var prevEncBytes = Volatile.Read(ref _vfLastEncodedBytes);
            var asyncTotalEncoded = prevEncBytes > 0 ? prevEncBytes : ((long)focusCapPerEye * 2 + (long)(periphHevcBps / 8 / Math.Max(1, _targetFps)));
            var prevWire = Volatile.Read(ref _vfLastHybridWireBytes);
            var asyncWireBytes = prevWire > 0 ? prevWire : asyncTotalEncoded;
            var asyncFocusDgrams = Volatile.Read(ref _vfLastHybridFocusDgrams);
            var asyncPeriphDgrams = Volatile.Read(ref _vfLastHybridPeriphDgrams);
            if (asyncFocusDgrams <= 0) asyncFocusDgrams = Math.Max(2, (int)((focusCapPerEye * 2L) / Math.Max(1, _wire.PayloadSize)));
            if (asyncPeriphDgrams <= 0) asyncPeriphDgrams = Math.Max(1, (int)((periphHevcBps / 8 / Math.Max(1, _targetFps)) / Math.Max(1, _wire.PayloadSize)));
            var asyncFocusEncMs = _lastFocusEncMs > 0.0 ? _lastFocusEncMs : Elapsed(encodeStart);
            var asyncEncodeMs = _lastTotalEncMs > 0.0 ? _lastTotalEncMs : Elapsed(encodeStart);
            var asyncTotalHostEncMs = driverMs + handoffMs + asyncEncodeMs;
            MaybeSendTelemetryStat(gameMs, asyncTotalHostEncMs, activeMbps,
                poseAgeCapMs > 0.0 ? (poseAgeCapMs + _lastFenceWaitMs + asyncTotalHostEncMs) : (gameMs + asyncTotalHostEncMs),
                asyncWireBytes);
            _frameIndex++;
            return new Stats(
                Frames: 1,
                Datagrams: asyncFocusDgrams + asyncPeriphDgrams,
                WireBytes: asyncWireBytes,
                CaptureMs: captureMs,
                BlitMs: _capture.BlitMs,
                GetDIBitsMs: _capture.ReadbackMs,
                ConvertMs: convertMs,
                EncodeMs: asyncEncodeMs,
                SendMs: sendMs,
                EncodedBytes: (int)asyncTotalEncoded,
                GameMs: gameMs,
                DriverMs: driverMs,
                HandoffMs: handoffMs,
                PoseAgeCapMs: poseAgeCapMs,
                PoseToSubMs: poseToSubMs,
                EncFocusMs: asyncFocusEncMs,
                FocusDatagrams: asyncFocusDgrams,
                PeriphDatagrams: asyncPeriphDgrams,
                WireFrameIndex: wireFrameIndex,
                PoseId: _framePoseId);
        }

        // Non-zero-copy CPU BGRA fallback: drain any prior async work and run synchronously.
        DrainViewFinish(ref sendMs);
        var slotBuffers = _foveatedPayloadBuffers[0];
        FoveatedGeometry.EnsureFoveatedPayloadCapacity(
            ref slotBuffers[0], FoveatedGeometry.FoveatedViewHeaderSize + maxPeriphPayload,
            0, 0, (ushort)periphW, (ushort)periphH, (ushort)periphW, (ushort)periphH,
            chroma444: false, cdf97: false, ycocg: periphHeaderYCoCg);
        FoveatedGeometry.EnsureFoveatedPayloadCapacity(
            ref slotBuffers[2], FoveatedGeometry.FoveatedViewHeaderSize + maxFocusPayload,
            (ushort)hdrOffLX, (ushort)hdrOffLY, (ushort)hdrCropW, (ushort)hdrCropH,
            (ushort)focusW, (ushort)focusH,
            chroma444: focus444, cdf97: focusCdf97, ycocg: focusHeaderYCoCg);
        FoveatedGeometry.EnsureFoveatedPayloadCapacity(
            ref slotBuffers[3], FoveatedGeometry.FoveatedViewHeaderSize + maxFocusPayload,
            (ushort)hdrOffRX, (ushort)hdrOffRY, (ushort)hdrCropW, (ushort)hdrCropH,
            (ushort)focusW, (ushort)focusH,
            chroma444: focus444, cdf97: focusCdf97, ycocg: focusHeaderYCoCg);

        int lenP0 = 0, lenF0 = 0, lenF1 = 0;
        double encFocusMs = 0.0;
        double encPeriphMs = 0.0;
        var packetSize = _wire.PayloadSize;

        Parallel.Invoke(
            () =>
            {
                var pStart = Stopwatch.GetTimestamp();
                lenP0 = hwPeriph.EncodeBgraFoveatedStereo(
                    frame.Codec!, sourceWidth, sourceHeight, sourceWidth * 4,
                    0.0f, 0.0f, 0.0f, 0.0f,
                    foveaFrac: 1.0f, densityX: 1.0f, densityY: 1.0f,
                    periphHevcBps, slotBuffers[0]!, FoveatedGeometry.FoveatedViewHeaderSize, out _, foveaFracY: 1.0f);
                encPeriphMs = Elapsed(pStart);
            },
            () =>
            {
                var fStart = Stopwatch.GetTimestamp();
                ReadOnlySpan<VideoGpuViewBatchItem> focusBatch =
                [
                    new(focusL, focusOffLX, focusOffLY, focusCapPerEye, cropW, cropH),
                    new(focusR, eyeW + focusOffRX, focusOffRY, focusCapPerEye, cropW, cropH),
                ];
                hybridBackend.StartEncodeGpuViewBatch(
                    activeGpuCanvas, focusBatch,
                    acquireFence: _zeroCopyFence, acquireFenceValue: zeroCopyFenceVal);
                var pktsL = focusL.WaitAndPreparePacketize(packetSize);
                var pktsR = focusR.WaitAndPreparePacketize(packetSize);
                lenF0 = pktsL > 0
                    ? focusL.PacketizePreparedInto(pktsL, focusCapPerEye, packetSize, slotBuffers[2]!, FoveatedGeometry.FoveatedViewHeaderSize)
                    : 0;
                lenF1 = pktsR > 0
                    ? focusR.PacketizePreparedInto(pktsR, focusCapPerEye, packetSize, slotBuffers[3]!, FoveatedGeometry.FoveatedViewHeaderSize)
                    : 0;
                encFocusMs = Elapsed(fStart);
            });

        _lastFenceWaitMs = 0.0;
        var encodeMs = Elapsed(encodeStart);
        if (lenP0 <= 0 || lenF0 <= 0 || lenF1 <= 0)
        {
            FoveatedGeometry.NextHybridPeriphPicSeq(ref _hybridPeriphPicSeq);
            hwPeriph.RequestKeyframe();
            _hasSentRealFoveatedFrame = false;
            HandleHwEncodeFailure(
                $"hybrid encode non-positive (p0={lenP0}, f0={lenF0}, f1={lenF1}, " +
                $"periph={encPeriphMs:0.0}ms, focus={encFocusMs:0.0}ms, wall={encodeMs:0.0}ms)");
            return null;
        }
        _consecutiveEncodeFaults = 0;

        Volatile.Write(ref _focusCapUtilEma, FoveatedGeometry.UpdateFocusCapUtilEma(
            Volatile.Read(ref _focusCapUtilEma), lenF0, lenF1, focusCapPerEye, focusCapPerEye));
        if (!focusSaccadeSuppressed)
            SampleFocusQualityControl(lenF0, slotBuffers[2]);
        SampleCodecAccounting(2, 3, lenF0, lenF1, slotBuffers);
        var periphNominalBytes = Math.Max(4096.0, periphHevcBps / 8.0 / Math.Max(1, _targetFps));
        var periphUtilSample = (float)Math.Clamp(lenP0 / periphNominalBytes, 0.0, 1.05);
        var prevPeriphUtil = Volatile.Read(ref _periphCapUtilEma);
        Volatile.Write(ref _periphCapUtilEma, prevPeriphUtil <= 0.0f ? periphUtilSample : prevPeriphUtil + 0.20f * (periphUtilSample - prevPeriphUtil));
        var hevcPeriphPsnrDb = FoveatedGeometry.EstimateHevcPeripheralPsnrDb(
            lenP0, periphW, periphH, tenBit: ShouldUseTenBitHybridPeriph(hybridBackend.HevcPeriph));
        if (hevcPeriphPsnrDb > 0.0)
        {
            lock (_settingsLock)
            {
                _periphEstPsnrEma = _periphEstPsnrEma <= 0.0
                    ? hevcPeriphPsnrDb
                    : _periphEstPsnrEma + 0.15 * (hevcPeriphPsnrDb - _periphEstPsnrEma);
            }
        }

        var sendStart = Stopwatch.GetTimestamp();
        var f0Total = FoveatedGeometry.FoveatedViewHeaderSize + lenF0;
        var f1Total = FoveatedGeometry.FoveatedViewHeaderSize + lenF1;
        var p0Total = FoveatedGeometry.FoveatedViewHeaderSize + lenP0;

        long syncFocusTailPaceTicks = 0L;
        long syncPeriphPaceTicks = 0L;
        double syncPlannedPaceMs = 0.0;
        if (_tcpChannel is null)
        {
            double paceScaleSnapshot, qDelaySnapshot, excessSpanSnapshot;
            lock (_settingsLock)
            {
                paceScaleSnapshot = _paceScale;
                qDelaySnapshot = _latestFeedbackQDelayMs;
                excessSpanSnapshot = _emaExcessSpanMs;
            }
            var framePeriodMs = 1000.0 / Math.Max(30, _targetFps);
            var estFocusTailBytes = (int)((f0Total + f1Total) * 0.85);
            (syncFocusTailPaceTicks, syncPeriphPaceTicks, syncPlannedPaceMs) =
                StreamerScheduling.ComputeUnifiedFramePaceTicks(
                    estFocusTailBytes, p0Total, framePeriodMs,
                    paceScaleSnapshot, excessSpanSnapshot, qDelaySnapshot);
        }
        lock (_settingsLock) _lastPlannedPcPaceMs = syncPlannedPaceMs;

        var syncPicSeq = FoveatedGeometry.NextHybridPeriphPicSeq(ref _hybridPeriphPicSeq);
        FoveatedGeometry.WriteHybridPeriphPicSeq(
            slotBuffers[0]!.AsSpan(0, FoveatedGeometry.FoveatedViewHeaderSize), syncPicSeq);
        var periphDatagrams = SendWithWireFrameIndex(
            wireFrameIndex, slotBuffers[0]!.AsSpan(0, p0Total), out var periphWireBytes,
            viewIndex: 0, overridePaceTicks: 0L, fecGroupSize: periphFec);
        var focusDatagrams = SendFoveatedFocusPair(
            wireFrameIndex, slotBuffers[2]!, f0Total, slotBuffers[3]!, f1Total,
            focusFec, syncFocusTailPaceTicks + syncPeriphPaceTicks, out var focusWireBytes);
        sendMs += Elapsed(sendStart);

        var datagrams = focusDatagrams + periphDatagrams;
        var totalEncodedBytes = (long)f0Total + f1Total + p0Total;
        _hasSentRealFoveatedFrame = true;
        _consecSkipFrames = 0;
        _lastRealPeriphW = periphW;
        _lastRealPeriphH = periphH;
        _lastRealFocusW = focusW;
        _lastRealFocusH = focusH;
        _lastRealFocusChroma444 = focus444;
        _lastRealFocusCdf97 = focusCdf97;
        _lastRealHdrOffLX = hdrOffLX;
        _lastRealHdrOffLY = hdrOffLY;
        _lastRealHdrOffRX = hdrOffRX;
        _lastRealHdrOffRY = hdrOffRY;
        _lastRealHdrCropW = hdrCropW;
        _lastRealHdrCropH = hdrCropH;

        var frameWireBytes = periphWireBytes + focusWireBytes;
        lock (_settingsLock)
        {
            _abrWireBytesSum += frameWireBytes;
            _abrWireFrameCount++;
        }
        var totalHostEncMs = driverMs + handoffMs + encodeMs;
        MaybeSendTelemetryStat(gameMs, totalHostEncMs, activeMbps,
            poseAgeCapMs > 0.0 ? (poseAgeCapMs + totalHostEncMs) : (gameMs + totalHostEncMs),
            frameWireBytes);
        _frameIndex++;
        return new Stats(
            Frames: 1,
            Datagrams: datagrams,
            WireBytes: frameWireBytes,
            CaptureMs: captureMs,
            BlitMs: _capture.BlitMs,
            GetDIBitsMs: _capture.ReadbackMs,
            ConvertMs: convertMs,
            EncodeMs: encodeMs,
            SendMs: sendMs,
            EncodedBytes: (int)totalEncodedBytes,
            GameMs: gameMs,
            DriverMs: driverMs,
            HandoffMs: handoffMs,
            PoseAgeCapMs: poseAgeCapMs,
            PoseToSubMs: poseToSubMs,
            EncFocusMs: encFocusMs,
            FocusDatagrams: focusDatagrams,
            PeriphDatagrams: periphDatagrams,
            WireFrameIndex: wireFrameIndex,
            PoseId: _framePoseId);
    }

    public static bool IsRecoverableEncodeFault(PyrowaveException ex) =>
        ex.Result is PyrowaveResult.ErrorOutOfDeviceMemory
                  or PyrowaveResult.ErrorGeneric
                  or PyrowaveResult.ErrorFailedExternalHandle;

    public static bool ShouldFaultAfterConsecutiveErrors(int consecutiveFaults, int maxAllowed = MaxConsecutiveEncodeFaults) =>
        consecutiveFaults >= maxAllowed;

    public static bool ShouldResetSharedHandlesForRecovery(int consecutiveFaults, int resetThreshold = HwSharedCacheResetThreshold) =>
        resetThreshold > 0 && consecutiveFaults == resetThreshold;

    public static bool ShouldRetryZeroCopyFenceImport(
        int attempts,
        long lastAttemptTick,
        long nowTick,
        int maxAttempts = MaxZeroCopyFenceAttempts,
        int retryIntervalMs = ZeroCopyFenceRetryIntervalMs,
        long tickFrequency = 0)
    {
        if (attempts < 0 || attempts >= maxAttempts) return false;
        if (attempts == 0 || lastAttemptTick <= 0) return true;
        var freq = tickFrequency > 0 ? tickFrequency : Stopwatch.Frequency;
        if (freq <= 0) return true;
        var elapsedMs = (nowTick - lastAttemptTick) * 1000.0 / freq;
        return elapsedMs >= Math.Max(0, retryIntervalMs);
    }

    private void ResetZeroCopyResourcesForRecovery()
    {
        if (_viewFinishPending)
        {
            try { double ignored = 0.0; DrainViewFinish(ref ignored); } catch { }
        }
        DisposeZeroCopyCanvases();
        _zeroCopyFence?.Dispose();
        _zeroCopyFence = null;
        _zeroCopyFenceAttempts = 0;
        _lastZeroCopyFenceAttemptTick = 0;
        if (_backend is HardwareVideoEncoderBackend hwBackend)
        {
            hwBackend.InvalidateSharedCache();
        }
        else if (_backend is HybridFoveatedEncoderBackend hybridBackend)
        {
            hybridBackend.HevcPeriph.InvalidateSharedCache();
        }
        Console.WriteLine("  zero-copy   invalidated cached D3D11 shared textures and fence for recovery");
    }

    private void HandleHwEncodeFailure(string stageDescription)
    {
        _consecutiveEncodeFaults++;
        if (_consecutiveEncodeFaults <= 6 || (_consecutiveEncodeFaults % 15) == 0)
        {
            Console.WriteLine($"  {stageDescription} (fault {_consecutiveEncodeFaults}/{MaxConsecutiveHwEncodeFaults})");
        }
        if (ShouldResetSharedHandlesForRecovery(_consecutiveEncodeFaults))
        {
            ResetZeroCopyResourcesForRecovery();
        }
        if (ShouldFaultAfterConsecutiveErrors(_consecutiveEncodeFaults, MaxConsecutiveHwEncodeFaults))
        {
            throw new InvalidOperationException(
                $"Sustained hardware/hybrid encode failure ({_consecutiveEncodeFaults} consecutive frames): {stageDescription}");
        }
    }

    private void DisposeZeroCopyCanvases()
    {
        if (_zeroCopyCanvases is not null)
        {
            for (var i = 0; i < _zeroCopyCanvases.Length; i++)
            {
                _zeroCopyCanvases[i]?.Dispose();
                _zeroCopyCanvases[i] = null;
            }
        }
        if (_zeroCopyHandleNames is not null)
        {
            Array.Clear(_zeroCopyHandleNames);
        }
    }
}