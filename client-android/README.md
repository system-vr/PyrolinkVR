# Client (Android / OpenXR)

One sideloaded APK for standalone Android XR headsets (Quest 3 and Play For Dream MR).
Kotlin handles the Android UI shell and service lifecycle, while C++/NDK drives the
latency-critical OpenXR, Vulkan decode, audio, and transport hot path.

Implemented: the Kotlin shell (discovery scanner, VR activity, lobby and
speed-test UI, native bridge) and the native engine (encrypted UDP transport,
tracking uplink, OpenXR session, Vulkan decode and foveated-streaming presenter, audio,
telemetry HUD, VR lobby presenter, and link feedback loop) run the full
streaming path on-device. Native unit tests for the fragment assembler, device
traits, eye reprojection, and wire handling live in `tests/native/` at the repo root.

## Documents

| Document | Purpose |
|---|---|
| [present-path.md](./present-path.md) | Decode-while-streaming, the 3-slot output ring, newest-frame selection, foveated presentation, and latency budgeting. |

## Layout

```
client-android/
  app/          Kotlin shell: discovery scanner, VR activity, lobby + speed-test
                UI, native bridge, resources
  native/       C++/NDK hot path:
                  client_engine.*    main OpenXR frame/session coordinator
                  presenter.*        Vulkan decode + stereo/foveated composition + HUD
                  vortex_renderer.*  transition / lobby backdrop renderer
                  clock.h, log.*     monotonic clock and file/logcat logging
                  openxr/            OpenXR session, input, trackers, device traits
                  transport/         encrypted UDP datagrams, replay window, reassembly
                  tracking/          pose, controller, gaze, and face/eye uplink
                  audio/             playback, mic capture, transition audio synth
                  speedtest/         UDP throughput and jitter test worker
                  hud/               telemetry HUD toggle & remote STAT overlay
                  lobby/             VR setup panel anchoring & controller laser input
                  net/               10 Hz feedback accumulator & VSync phase steering
                  jni/               JNI native bridge
                  shaders/           GLSL sources and compiled SPIR-V include
  third_party/  NDK dependencies (OpenXR loader, libsodium, YVR SDK)
```

Build with the client scripts in `scripts/` (`build-client.ps1`, `build-apk.ps1`);
`quest-test-mode.ps1` keeps a Quest awake for CLI-driven test runs.

## Design principles

1. **Present-path latency.** The pre-decode and decode-while-streaming design avoids
   serialising GPU decode against post-wakeup scan-out. See
   [present-path.md](./present-path.md).
2. **Runtime capability detection.** Features such as eye/face tracking, display
   refresh rate, foveation DRM/FDM, and velocity reference frames differ across
   headsets and OpenXR runtimes. Every device-specific behaviour is gated behind a
   runtime capability/trait check and reported in the `Hello` device profile —
   never a separate build variant, so one APK serves all headsets.

## Rules

- **One APK, all headsets.** Divergence uses runtime capability detection, never a
  separate build.
- **Zero unnecessary full-canvas copies in the present path** so Vulkan decode planes
  render directly into the OpenXR swapchain images.
