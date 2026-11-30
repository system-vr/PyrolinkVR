# Changelog

All notable changes to PyrolinkVR are documented in this file. Tagged releases are also
published as [GitHub Releases](https://github.com/system-vr/PyrolinkVR/releases), which
carry the full auto-generated change lists; the entries below are the curated highlights.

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