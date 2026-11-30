# Codec interface contract

What PyrolinkVR needs from the codec, expressed as interfaces and binding
constraints for the streamer encoder host, bandwidth control, and client decoder.

This sits on top of the pinned upstream codec under `vendor/`. Anything
requiring modifications to the codec itself is tracked as explicit patches
rather than hidden divergence.

## 0. The managed binding (`PyrolinkVR.Codec`)

[PyrolinkVR.Codec](./PyrolinkVR.Codec) wraps the vendored C ABI (`pyrowave.h`)
over P/Invoke, verified by interop tests against `libpyrowave-shared-0.dll`.
It exposes both the CPU-staging upload path (`CodecDevice.CreateDefault()`) and
the GPU-resident encoding path (`CodecDevice.CreateForGpuEncoding()` with
`GpuCanvas` / `EncodeGpu` / `EncodeGpuView` for cropped multi-view regions),
preserving packet boundaries emitted by the encoder.

---

## 1. The frame in, bytes out boundary

```
Frame            →  Encoder  →  FrameBitstream
FrameBitstream   →  Decoder  →  Frame
```

Core non-negotiable constraints:

| Constraint | Consequence for the interface |
|---|---|
| Intra-only, independently decodable | No frame carries temporal state from a previous frame. The decoder can always jump cleanly to the newest complete frame. |
| Packet/stripe boundaries preserved | The bitstream preserves encoder packet boundaries so transport fragmentation never re-chunks encoded packets. |
| Hard per-frame byte budget | The encoder takes a **budget in bytes** and must honour it, not a quality target it hopes lands under a ceiling. |
| Multi-view (foveated streaming) | The encoder accepts cropped rectangles per eye (focus and peripheral) and codes each under its allocated share of the byte budget. |
| Bounded cross-platform precision | Quantised integers or closely aligned float paths so Windows x64 and Android arm64 stay visually and numerically aligned. |

## 2. Encoder interface shape

```csharp
// Conceptual shape matching ViewBudget + StereoEncodePipeline.
public interface IFrameEncoder
{
    void Configure(in CodecConfig config);

    EncodeResult Encode(
        ReadOnlySpan<PlaneView> input,
        int budgetBytes,
        Span<byte> destination);
}

public readonly struct EncodeResult
{
    public int BytesWritten { get; }
    public bool BudgetRespected { get; }
    // Telemetry reported to rate control and the UI/HUD:
    public float QuantisationStep { get; }
    public int CodedCoefficients { get; }
    public int BytesPerStripe { get; }
}
```

**Why `budgetBytes` rather than a quality parameter:** every downstream decision
(ABR, foveated allocation, Wi-Fi bitrate limits) depends on each frame actually
landing under its byte budget. A quality-target API forces guess-and-retry loops
that cannot fit an 11.11 ms display period.

**With foveated streaming, encode is invoked per view:** four encodes per stereo frame
(left/right peripheral + left/right focus), each with its cropped rectangle and
allocated budget share (`ViewBudget.Plan` computes the split).

## 3. Decoder interface shape

```csharp
public interface IFrameDecoder
{
    void Configure(in CodecConfig config);

    // Decodes one independently decodable frame; never blocks on a prior frame.
    DecodeResult Decode(ReadOnlySpan<byte> bitstream, Span<PlaneView> output);
}

public readonly struct DecodeResult
{
    public bool Success { get; }
    public float TransformMs { get; }
    public float EntropyMs { get; }
    public int CodedCoefficients { get; }
}
```

Reporting both decode GPU duration and dropped/superseded counts feeds back
into the client's 10 Hz feedback loop so the streamer can throttle bitrate or
adapt FEC cleanly if the decoder falls behind.

## 4. The foveated streaming split

Instead of encoding one uniform full canvas, the encoder receives **two regions
per eye** (focus + peripheral) and codes each to its allocated byte cap:

```csharp
// Implemented in PyrolinkVR.Video: ViewLayout, ViewSplitSettings.
public readonly record struct ViewLayout(ViewRect FocusLeft, ViewRect FocusRight, ViewRect Peripheral);

// Rectangles are in normalised tangent space, -1..+1, where the canvas spans the
// whole range. Tangent space is used because pixel count scales linearly with it.
public readonly record struct ViewRect(double Left, double Bottom, double Right, double Top);
```

Properties enforced by `PyrolinkVR.Video`:

1. **Focus rectangles follow eye gaze** (moving an asymmetric window rather than
   re-rendering camera projection).
2. **Clamping translates rather than shrinks**, preserving focus field size at
   edges.
3. **Damping runs upstream of encoding** in `FocusStabilizer` so prediction and
   hysteresis tuning stay independent of codec calls.

## 5. Determinism boundary

```
float pipeline  →  quantise to int  →  entropy coder  →  bytes
```

Floating-point stages before quantisation must stay close enough across Windows
x64 and Android arm64 that coefficients rarely flip across rounding boundaries.
See [conformance/README.md](./conformance/README.md) for cross-platform numeric
hazards (FMA contraction, fast-math, denormals/FTZ).

## 6. Temporal constraint

**No temporal inter-frame prediction:** there must never be a `previousFrame`
parameter or inter-frame reference state across video frames. Intra-only
independence is what guarantees instant recovery from packet loss and zero
frame-queue buildup.