# Changelog

All notable changes to PyrolinkVR are documented in this file. Tagged releases are also
published as [GitHub Releases](https://github.com/system-vr/PyrolinkVR/releases), which
carry the full auto-generated change lists; the entries below are the curated highlights.

## 0.95

Low-latency eye tracking, SteamVR headset/controller icon reuse, live battery reporting, YVR floor-height stability, and dashboard polish.

- **Low-latency adaptive eye tracking:**
  - Replaced `FocusStabilizer`'s fixed EMA lag with a fixation deadband (`0.025` NDC), One-Euro velocity-adaptive smooth pursuit, instant saccade snapping (`alpha = 1.0`), 220 ms blink hold (prevents center-snapping during blinks), and a period-scaled bounded saccade-lead predictor (capped at 35% of the focus tile width and zeroed on deceleration for zero overshoot).
  - Recombined 3× mid-pose gaze direction with 1× `XR_FB_eye_tracking_social` per-eye vergence offsets for both foveated streaming crops and PC OpenXR shared memory (`Local\PyrolinkVR.FaceEye`), delivering 3×-rate per-eye updates without extra bandwidth.
  - Stopped re-sending unchanged 360-byte `PLFE` packets 3×/frame (~70–110 KB/s saved), added mid-pose `XR_FB_eye_tracking_social` fallback sampling, moved streamer gaze latching after `DrainViewFinish`, removed the unnecessary Vulkan queue lock around `xrBeginFrame`, and added periodic `gaze perf` telemetry (`age`, `lag`, `lead`, `snaps`, `blinks`, `perEye`).
- **SteamVR headset & controller icons:** automatically resolves matching headset and left/right controller status icons from installed SteamVR vendor drivers (`{vrlink_pfd_mr}`, `{oculus}`, `{vrlink}`), including full OpenVR property-key `driver.vrresources` parsing for Play For Dream MR.
- **Live headset battery telemetry:** reports headset battery percentage and charging state from Android over a new `BatteryStatus` control message and Pose Channel v8 (with automatic v7 downgrade compatibility) into SteamVR status icons and the PC dashboard status bar.
- **YVR / Play For Dream MR floor-height guard:** automatically corrects implausibly high initial `LOCAL_FLOOR` wake heights (`> 2.05 m`) back to standing height and clears the offset once the headset floor settles (via recenter or single-frame floor snap, without false triggers on crouching).
- **Peripheral anti-aliasing & focus-border clarity at low scales (`0.30×`):** upgraded `0019-staged-downscale.patch` to stage through a single half-resolution `R8G8B8A8_UNORM` RGB intermediate with Stage-1 dithering disabled, a dedicated `scaler_stage2` instance (0 weight-table re-uploads/frame), 1 single 3-plane RGB→YCbCr Stage-2 dispatch per eye with 8-tap Hann-windowed sinc filtering and 2×2 quad chroma, pre-warmed staged pipeline variants, and hardware texture-unit sRGB decode on imported Win32 D3D11 textures (with UNORM fallback) — removing moiré/dashing on thin-line and dark-blue grid patterns like the SteamVR void floor while keeping encode wall time at ~0.8–0.9 ms. Also tuned the 3-zone peripheral donut RDO gradient (`coreWeight 0.02` + hard-zeroed core, `borderWeight 1.00`, smooth taper `outerWeight 0.12` over `outerSpan 0.30`, `minRdoBucket 28`) to concentrate peripheral bits directly around the focus border.
- **Resumable streaming across crashes & SteamVR restarts:**
  - Hardened the Windows handshake UDP socket (`SIO_UDP_CONNRESET` disabled + `ConnectionReset` handling), added per-iteration fault containment (`HostSessionState.Recovering`) with backoff so transient errors return to standby instead of stopping broadcast, and added a 10 s client-silence standby timeout that leaves SteamVR running.
  - Made the SteamVR restart prompt non-blocking (8 s auto-default to "Keep it running", only prompted on real optics/device changes) and enabled restart recovery whenever SteamVR is already running without the PyrolinkVR driver.
  - Added automatic client reconnect on unexpected stream drops (4 s video timeout) with a 60 s handshake deadline, while respecting intentional `BYE` shutdowns (such as selecting "Exit VR" in SteamVR) without relaunching SteamVR.
- **90 Hz compositor headroom & lower motion-to-photon latency:**
  - Stripped `XR_COMPOSITION_LAYER_SETTINGS_QUALITY_SUPER_SAMPLING_BIT_FB` / `NORMAL_SUPER_SAMPLING_BIT_FB` from the full-FOV peripheral Layer 0 while keeping full quality supersampling + sharpening on the Layer 1 focus quad, preventing Adreno compositor saturation at 90 Hz without any visual quality loss in the focus region.
  - Added a client-side focus-layer compositor filter auto-governor (`quality → normal → off` with hysteresis recovery) as a safety net against sustained GPU overload or thermal throttling.
  - Deferred vortex GPU teardown (`vortex_.WaitIdle() / Shutdown()`) until after `present 1`'s `xrEndFrame` to eliminate the first-frame stall, added per-phase OpenXR `slack-trace` telemetry, tuned the phase-lock jitter cushion (`1.45×`, capped at `1.8 ms`), and increased tracking pose uplink from 3× to 5× per display period (~400 Hz @ 80 Hz).
  - **Smoothness (Jitter Buffer) dashboard toggle:** added a live, per-headset-profile **Smoothness (Jitter Buffer)** switch (default **Smooth**) allowing instant switching between **Smooth** (~0% reprojection on Wi-Fi via 1-frame adaptive jitter buffering) and **Low Lat** (`buf=0`, saving ~11–12.5 ms latency when occasional Wi-Fi repeats are acceptable).
  - **Auto-probed `1436 B` LAN MTU:** the handshake alternates a `1472 B` UDP probe (1500 B Ethernet MTU) with unpadded fallback to automatically unlock `1436 B` video payloads on standard LANs (+11 KB/frame wire efficiency, fewer UDP packets) without breaking `< 1500` MTU tunnels.
- **Usability & headset profiles:** sticky SteamVR launch error status, amber `[CPU]` fallback encode indicator, "Open Folder" log button, LAN discovery warning, and complete built-in profiles in `headset-profiles.default.json` for all 11 supported headset families.

## 0.94

GPU saturation, encoder efficiency, and telemetry accuracy improvements (no bitstream changes).

- **Stage-interleaved multi-view batch encoding:** interleaved L+R eye encoding by compute
  stage (`DWT → Quant → Analyze → Finalize → Resolve → Packing`) in the native Pyrowave
  codec (`0021-interleaved-batch-encode.patch`), halving GPU pipeline barriers and improving
  compute wave occupancy across batched eyes.
- **Faster anti-aliased staged peripheral downscale:** updated `0019-staged-downscale.patch`
  to use an exact 2×2 hardware bilinear pre-filter for Stage 1 while preserving the 8-tap
  Hann-windowed sinc anti-shimmer filter on Stage 2 luma (and bilinear on peripheral chroma),
  with L+R eyes interleaved behind a single shared barrier — cutting peripheral `scale` GPU
  time by ~45%.
- **Dedicated async view-finish workers & parallel L+R packetization:** offloaded all four
  foveated views (focus first unpaced, then peripheral paced) onto persistent `AboveNormal`
  worker threads with thread-safe concurrent L+R CPU packetization and overlapped UDP send,
  eliminating per-frame ThreadPool wakeup jitter and closure allocations; also switched the
  non-foveated GPU path to zero-allocation `EncodeGpuViewInto`.
- **PC GPU load governor & Windows Async Compute priority:** added hysteresis-backed PC GPU
  load tracking (`UpdatePcGpuLoadState`) that automatically steps down peripheral scale,
  toggles fast-linear peripheral filtering, and drops focus 4:4:4 → 4:2:0 under sustained GPU
  saturation; requested `VK_QUEUE_GLOBAL_PRIORITY_HIGH` on Windows Async Compute devices with
  automatic fallback to `MEDIUM`.
- **Accurate asynchronous encode & `PC total` telemetry:** split out zero-copy acquire-fence
  wait via `vkWaitSemaphores` so overlay/log `enc` times and the PC GPU load governor measure
  true encode work rather than unfinished game GPU render time, removed inter-frame `cap`
  double-counting from `PC total` in `streamer.log`, and added periodic per-stage GPU
  timestamp dumps (`gpu perf`) in `Debug` log mode.

## 0.93

First public release.

- **Pyrowave codec:** GPU wavelet video codec (Vulkan, vendored Granite renderer) with
  deterministic intra-only bitstream, golden conformance vectors, and a C++/C# cross-language
  conformance harness.
- **Streamer (Windows):** DXGI/GDI desktop capture, WASAPI loopback audio, batched UDP
  transport with qWAVE QoS marking, Avalonia dashboard (tray or window mode), and both a
  D3D11 SteamVR driver and an OpenXR layer for VR-mode streaming.
- **Streamer (Linux):** Wayland ScreenCast Portal (DMA-BUF) or X11 capture, PipeWire audio,
  IP_TOS QoS marking, and a Vulkan SteamVR driver; builds via `PyrolinkVR.Linux.slnf`.
- **Android client:** standalone-headset client (OpenXR) built with aapt2/kotlinc/d8 — no
  Gradle — with two-layer foveated OpenXR focus presentation (automatic single-layer
  fallback), live 4:4:4 focus color toggling, LAN discovery, speed test, lobby UI, and
  per-session crypto (X25519 → HKDF → AES-GCM, replay windows, TOFU pairing).
- **VR visual tuning & default profiles:** anti-aliased staged peripheral downscale
  (Hann-windowed sinc), soft-threshold dead-zone anti-shimmer, per-layer sharpening, and
  tuned default headset profiles (`headset-profiles.default.json`: Play For Dream MR at
  400 Mbps / 4:2:0 / 0.3× periphery; Quest 3 at 600 Mbps / 4:2:0 / 0.5× periphery / 0.7×
  focus; all tunable live in the dashboard).
- **Packaging:** Windows installer (Inno Setup) and portable zip, Linux `.deb`, rootless
  `.run`, and portable archives, and a debug-signed (non-debuggable) Android APK; all
  artifacts carry `LICENSE` and `THIRD-PARTY-NOTICES.md`.
- **CI:** GitHub Actions builds and tests Windows, Linux (codec/driver in a pinned
  container), and Android on every push; tag pushes produce draft releases.