# Client present path

How a decoded frame reaches the panel without adding a frame of latency.

Implemented in [native/](./native) (`client_engine.*`, `decode/decode_worker.*`,
`presenter.*`, `openxr/xr_session.*`, `net/feedback_sender.*`) as part of the
Android/OpenXR C++ hot path.

---

## 1. The latency chain, and where the budget actually goes

At 90 Hz the frame interval is 11.11 ms. To hit a sub-45 ms p50 motion-to-photon
latency across four frame intervals, the pipeline cannot run frame-by-frame
serial. The stage breakdown:

| Stage | Typical | Notes |
|---|---:|---|
| Game render (PC) | 8–11 ms | pipelined by compositor |
| Encode (PC) | 5–10 ms | pipelined against capture/render |
| Packetise + send | <1 ms | paced off the critical path |
| Network transit | 2–5 ms | Wi-Fi 6/7 on a clean link |
| Reassembly | <1 ms | background RX thread |
| Decode (headset) | 3–8 ms | tracks coded coefficient count; overlaps frame sleep |
| Composite + present | 1–3 ms | |
| Panel scan-out | up to 11.11 ms | quantised to the vsync grid |

The last row is the one easily overlooked: present lands on a vsync boundary, so
there is up to a full frame of quantisation that no amount of render optimisation
removes. Phase steering (§5) converts that quantisation into a controlled lead margin.

### Margin across the chain

Summing best and worst cases across all stages against a 45 ms p50 target:

| Case | Sum before scan-out | + scan-out (up to 11.11) | Target (≤45 ms) |
|---|---:|---:|---|
| Best | 8+5+0.5+2+0.5+3+1 = 20.0 ms | 31.1 ms | met, 13.9 ms margin |
| Worst | 11+10+1+5+1+8+3 = 39.0 ms | 50.1 ms | over by 5.1 ms |

Two architectural rules follow from that:

1. **All stages must stay pipelined** (plus pre-decode during the pre-wait
   window on the headset so Adreno GPU decode overlaps the display sleep).
2. **Decode-while-streaming (§2) and phase steering (§5) are load-bearing**:
   newest-frame selection avoids waiting on late frames, and phase steering aims
   frame arrival just ahead of each display period wakeup.

## 2. Decode-while-streaming

Frames are organised by coded packets/stripes so packets never merge unrelated
stripes, allowing reassembly and partial/per-view handling before the entire
frame finishes arriving:

1. **The encoder reports packet boundaries** along with bytes written.
2. **The transport paces fragments smoothly** as views finish encoding.
3. **The reassembler tracks a completeness frontier** per view so a late packet
   does not needlessly stall unaffected work, while XOR FEC recovers single or
   short-burst packet losses without waiting for retransmission.

## 3. Presentation and synchronization

Decoding and drawing run on separate threads sharing one Vulkan queue safely:

1. **Async decode worker (`decode_worker.*`):** wakes as soon as a complete frame is
   reassembled (taking the newest frame if a burst arrived), records GPU wavelet
   decode into its own `VkCommandPool`/fence against the free double-buffered plane
   slot, and publishes the decoded slot + per-frame focus rects via a single-entry
   mailbox with slot backpressure.
2. **Render thread:** paces mid-period (`~0.48 * period`) tracking and HUD refreshes
   before `xrWaitFrame`, then consumes the mailbox frame cleanly without post-wakeup
   decode recording, submits both eyes against a monotonic draw-sequence timeline
   semaphore, and calls OpenXR queue-touching swapchain/frame APIs (`xrBeginFrame`,
   `xrAcquireSwapchainImage`, `xrReleaseSwapchainImage`, `xrEndFrame`) under the same
   short `VkQueue` mutex that serializes `VkQueue` submissions.
3. Submit OpenXR projection layers using the rendered pose (`pose_ring_`) matched
   to the wire frame index so the runtime reprojects only the residual delta.

### Hybrid Foveated Mode (`HybridHevcPyroWave`)

In **Hybrid Foveated Mode**, `HybridVideoDecoderBackend` splits decode across separate
headset silicon while keeping both layers locked to the same `wireFrameIndex` / pose:

- **View 0 (packed stereo HEVC periphery):** Decoded asynchronously on Qualcomm Venus
  via a single `MediaCodecDecoderBackend` session (dedicated `output_thread` +
  `ahb_to_yuv.comp` into `view_planes_[slot][0]`), then sampled per eye on Layer 0
  (`periph_offset = 0.0 / 0.5`, `periph_scale = 0.5`, Layer 0 sharpening off).
- **Views 2 & 3 (PyroWave focus):** Decoded in parallel on Adreno Vulkan compute via
  `PyroWaveDecoderBackend` into `view_planes_[slot][2..3]` and presented on Layer 1
  with smooth edge alpha feathering.
- **Decoupled loss recovery:** Packet loss on Views 2 & 3 recovers intra-frame without
  requesting an HEVC IDR; only View 0 loss triggers an HEVC IDR request.

**Never reuse stale poses across a reference-space change:** when OpenXR signals
a recenter/space change (`space_generation()`), the pose ring is cleared so
submitted layers never mix old and new tracking origins.

**Never discard un-signalled Vulkan flight slots on timeout:** `VK_TIMEOUT` on a
draw or decode fence leaves that slot's in-flight state intact until the fence
completes, and session teardown uses bounded fence waits before `vkDeviceWaitIdle`
so a wedged GPU never blocks OS lifecycle shutdown.

## 4. Newest-frame selection

At 80–90+ Hz over Wi-Fi, occasional frames arrive late. Two policies:

| Policy | Behaviour | Verdict |
|---|---|---|
| Show in order | Presents every frame eventually | **Wrong** — a late frame is stale; showing it adds latency debt that never unwinds |
| Newest-wins | Presents the newest complete frame, discards older ones | **Correct** — minimises motion-to-photon latency under jitter |

The tracking channel is also latest-wins for consistency, and every video frame
is stamped with the pose index it was rendered from so pose and image always agree.

## 5. Phase steering

Present quantises to the vsync grid, so a frame arriving just after a vsync
wakeup would wait nearly a full period. **Phase steering** measures the arrival
lead time before `xrWaitFrame` wakeup in the render loop and adjusts a small
phase-error term sent every 100 ms (`FeedbackSender` in
`native/net/feedback_sender.cpp`), smoothly shifting PC cadence so frames land
just ahead of headset consumption (`target_lead_ms`). Adjustments are intentionally
small and clamped so the control loop does not oscillate.

## 6. Foveated Streaming decode budget

Decode cost tracks **coded coefficient count, not canvas pixels**. With the
four-view split (focus + peripheral per eye), peripheral areas run at reduced
linear scale while focus cutouts carry full detail:

1. **Four independent coded views per frame**, decoded and composited into each
   eye's OpenXR swapchain without extra intermediate full-canvas copies.
2. **Foveated density keeps coded pixels compact** (~21% of a full mono+stereo
   canvas at default 0.35×0.35 focus / 0.30 peripheral scale).
3. **Never substitute coarse full-canvas upscaling silently** — the focus view
   is dedicated high-density codec input; shrinking decode cost is done through
   peripheral scaling and bitrate headroom rather than cutting focus acuity.

## 7. Failure & recovery rules

| Condition | Required behaviour |
|---|---|
| Gaze data stale or absent | Fall back to centred focus views automatically; keep streaming four views |
| Frame incomplete past deadline | Present newest complete frame (or repeat previous frame without consuming stale state) |
| Frame/session timeout or XR exit | Cleanly tear down decoder/presenter Vulkan state before re-entering the VR lobby or exiting |
| Decode / Wi-Fi slower than budget | Report actual delivery RTT, drops, superseded frames, and burst loss in 10 Hz feedback so PC ABR and adaptive FEC react immediately |

## 8. Cross-device OpenXR notes

Runtime-detected traits (`openxr/device_traits.*`) handle device differences across
standalone Android XR headsets cleanly inside one APK:

1. **Reference spaces and floor origins** (`LOCAL_FLOOR` vs `STAGE`) are selected per
   runtime/headset trait rather than compile flags.
2. **Velocity fallback**: runtimes that omit or mis-frame OpenXR space velocities
   fall back to finite-differencing `view_space_` locations across predicted display periods.
3. **Pre-decode gating**: pre-decode only runs when the OpenXR session is active and
   running (`xr_.IsRunning() && !xr_.session_lost()`) so sleeping/unmounted transitions
   never race torn-down swapchains.