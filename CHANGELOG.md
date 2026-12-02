# Changelog

All notable changes to PyrolinkVR are documented in this file. Tagged releases are also
published as [GitHub Releases](https://github.com/system-vr/PyrolinkVR/releases), which
carry the full auto-generated change lists; the entries below are the curated highlights.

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