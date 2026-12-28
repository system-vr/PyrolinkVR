# Rate control design

The three-loop design that keeps the video stream inside its Wi-Fi and decoder
budget without visible quality pumping. The underlying wavelet codec uses fixed
per-frame byte caps (`maximum_bitstream_size`), so outer bitrate control, view
scaling, and per-frame budget smoothing live on the streamer side.

---

## 1. Three loops, three timescales

The mistake to avoid is a single loop. There are three distinct control problems,
and they must not interfere:

| Loop | Timescale | Inputs | Output | Owner |
|---|---|---|---|---|
| **ABR** | ~100-500 ms | `LinkStats` (loss, RTT, queueing delay), client feedback | target bitrate + motion scale | transport / scheduler |
| **View allocation** | ~100-500 ms, or on ABR step | target bitrate, canvas size | focus section, peripheral scale | encoder host |
| **Frame budget** | one frame (11.11 ms at 90 Hz) | the allocation, per-frame complexity | quantisation step / byte cap per view | encoder |

**ABR never writes a per-frame number; the frame loop never reads raw packet loss.**
If the frame loop reacted to loss directly, a single dropped datagram would cause a
visible quality dip in the *next* frame (visible pumping). Loss and delay are ABR
inputs averaged over hundreds of milliseconds; the per-frame loop knows only its
byte budget and optional motion bitrate scaling.

**View allocation sits between them.** Changing the split is cheap to reason
about because peripheral scale affects pixel count quadratically, making the
target scale a closed-form square root (`PyrolinkVR.Video.ViewBudget.Plan`).

## 2. Deriving the per-frame budget

The budget comes from the configured **wire** rate, not from what the codec
produced on the previous frame:

```
available_payload_bps = (target_wire_bps - side_channel_bps)
                        / (1 + fec_ratio)        // parity consumes wire capacity
                        / header_factor          // 64 B of headers per 1400 B
budget_bytes(frame)   = available_payload_bps / refresh_hz / 8
```

Worked at a 500 Mbps wire operating point (4:1 FEC, 64 B headers, 2.5 Mbps side
channels, 90 Hz):

| Term | Value | Direction |
|---|---|---|
| Target wire rate | 500 Mbps | given |
| Minus side channels (tracking, audio, feedback, ping) | -2.5 Mbps | wire |
| Usable video wire rate | 497.5 Mbps | wire |
| / FEC 1.25 (4 data + 1 parity) | 398 Mbps | payload |
| / header factor 1.046 (64 B per 1400 B) | 380.6 Mbps | payload |
| / 90 Hz | 4.23 Mbit | payload/frame |
| | **529 kB** | payload/frame |

`RateController.FrameBudgetBytes` implements this formula and unit tests verify it.

### Why the budget comes from the link, not the codec

Feeding back the codec's actual output creates a slow ratchet: one temporary
overshoot permanently lowers the budget, and the loop never recovers. The budget
is what the link can carry; the encoder's byte cap adapts to it.

## 3. What "the budget" means with four views

`ViewBudget.Plan(budgetBytes, canvasPxPerEye, desiredSettings)` returns the split
that fits, degrading the **peripheral scale** first:

1. **Each view is coded to a bpp-scaled budget, not an equal split.** The
   focus views use the higher bpp reference (0.45 bpp) while peripheral views
   use the peripheral floor (0.25 bpp).
2. **Peripheral scale degrades before focus acuity.** Lowering peripheral scale
   is far less noticeable than starving the focus views.

### Hybrid Foveated Mode (`HybridHevcPyroWave`)

In **Hybrid Foveated Mode** (3-view layout: View 0 = packed side-by-side stereo HEVC
periphery, Views 2 & 3 = eye-tracked PyroWave focus tiles; View 1 unused),
`FoveatedGeometry.SplitHybridBitrateBps` splits the active link budget cleanly across
both encoders:

- **View 0 (HEVC periphery):** `25%` of total bitrate, clamped to **`25–50 Mbps`** (at
  up to `3200×1280` / `4.2 MP`, 64-px CTU aligned, unwarped static full-FOV).
- **Views 2 & 3 (PyroWave focus):** Remaining **`75%+`** (minimum `15 Mbps`), split
  evenly between Left and Right focus tiles and encoded on Vulkan AsyncCompute in
  parallel with NVENC/AMF/MFT.

## 4. Per-frame variance, and the sliding budget window

In an intra-only wavelet codec, natural scene size varies by texture complexity.
A strict fixed ceiling on every single frame creates beat-frequency quality
oscillations (pumping). Enforcing the budget over a **sliding window**
(`FrameBudgetWindow`) avoids this:

- **Hard ceiling** = 1.15 x nominal budget, never exceeded so transport pacing
  never stalls or bursts.
- **Window budget** = rolling average over N frames stays <= nominal budget.
- **Bounded borrowing**: an expensive frame can borrow credit up to the hard
  ceiling and repay gradually across subsequent frames.

## 5. Stability guards & motion scaling

- **Focus stabilisation (`FocusStabilizer`):** damps gaze centre movement and
  applies a hysteresis dead-band to section changes so focus regions glide
  without frame-rate shimmer.
- **Motion bitrate scaling (`StreamerScheduling`):** when head velocity spikes,
  bitrate target scales down smoothly (fast attack, slow recovery) to reduce
  encode/transit tails without stalling static scenes.
- **Decode-time constraint:** total coded pixel budget stays bounded so headset
  GPU decode finishes inside the frame interval.

## 6. Adaptive feedback loop

The Android client's `FeedbackSender` reports superseded frames, dropped frames,
delivery RTT (excluding client display-wait lead), VSync phase error, FEC repairs,
and max burst packet-loss runs every 100 ms so streamer ABR (`RateController`),
VSync phase pacing, and XOR FEC group sizes stay locked to real Wi-Fi conditions.