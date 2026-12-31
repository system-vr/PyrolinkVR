# Changelog

All notable changes to PyrolinkVR are documented in this file. Tagged releases are also
published as [GitHub Releases](https://github.com/system-vr/PyrolinkVR/releases), which
carry the full auto-generated change lists; the entries below are the curated highlights.

## 0.126

Vortex renderer & shader updates, OpenXR refresh/perf policy refinements, PC codec & streamer updates, Android/Linux lobby UI updates, and expanded tests.

- **Vortex Renderer & Lobby UI (`vortex_renderer.h/.cpp`, `vortex.frag`, `spv_data.inc`, `NativeBridge.kt`, `VrActivity.kt`, `VrLobbyUi.kt`, `client_jni.cpp`, `linux_lobby_ui.h/.cpp`, `client-linux/main.cpp`):**
  - Updated `vortex_renderer` and `vortex.frag` (with regenerated `spv_data.inc`).
  - Updated Android (`NativeBridge.kt`, `VrActivity.kt`, `VrLobbyUi.kt`, `client_jni.cpp`) and Linux (`linux_lobby_ui.h/.cpp`, `main.cpp`) lobby integration.
- **OpenXR Session & Client Engine (`xr_perf_policy.h`, `xr_refresh_policy.h`, `xr_session.h/.cpp`, `client_engine.h/.cpp`):**
  - Updated OpenXR refresh/performance policies (`xr_refresh_policy.h`, `xr_perf_policy.h`), `xr_session`, and `client_engine`.
- **Codec, Streamer & Tests (`CodecDevice.cs`, `pyrolinkvr_hwcodec.h/.cpp`, `HardwareVideoEncoderBackend.cs`, `BringUpStreamer.cs`, `HostSessionService.cs`, `EncodeFaultRecoveryTests.cs`, `native_tests.cpp`, `vulkan_steam_frame_test.cpp`):**
  - Updated `CodecDevice`, `pyrolinkvr_hwcodec`, `HardwareVideoEncoderBackend`, `BringUpStreamer`, and `HostSessionService`.
  - Expanded unit and native test coverage (`EncodeFaultRecoveryTests.cs`, `native_tests.cpp`, `vulkan_steam_frame_test.cpp`).

## 0.125

In-headset Performance Overlay HUD Quality dB card, eye-tracked headset profile defaults (`Chroma444 = true`, `FocusCdf97 = false`), lobby & vortex rendering refinements, MediaCodec/V4L2 & `pyrolinkvr_hwcodec` updates, USB headset installer improvements, and expanded native/Steam Frame tests.

- **Performance Overlay HUD Quality dB & Eye-Tracked Profile Defaults (`BringUpStreamer.cs`, `hud_controller.h/.cpp`, `presenter.h/.cpp`, `headset-profiles.default.json`):**
  - Extended the `STAT` telemetry packet backward-compatibly (`72 → 76` bytes) with live Focus and Peripheral PSNR dB readings (`uint16` ×10) and added a color-coded **QUALITY** (`F` / `P` dB) card to the in-headset Performance Overlay HUD matching the Streamer UI thresholds.
  - Updated all eye-tracked headset profiles (`PlayForDreamMR`, `QuestPro`, `PicoSpacePro`, `SamsungGalaxyXR`, `SteamFrame`) to default to `Chroma444: true` and `FocusCdf97: false`.
- **Lobby, Vortex & Client UI (`VrLobbyUi.kt`, `VrSpeedTestUi.kt`, `linux_lobby_ui.h/.cpp`, `lobby_presenter.h/.cpp`, `vortex_renderer.h/.cpp`, `lobby_quad.frag`, `vortex_copy.frag`, `spv_data.inc`, `xr_session.h/.cpp`, `client_engine.h/.cpp`):**
  - Updated Android (`VrLobbyUi.kt`, `VrSpeedTestUi.kt`) and Linux (`linux_lobby_ui.h/.cpp`) lobby and speed-test UIs.
  - Updated `lobby_presenter`, `vortex_renderer`, `lobby_quad.frag` / `vortex_copy.frag` (with regenerated `spv_data.inc`), `xr_session`, and `client_engine`.
- **Hardware Codec, MediaCodec & V4L2 (`codec/hwcodec/hwcodec_policy.h`, `codec/hwcodec/pyrolinkvr_hwcodec.cpp`, `mediacodec_tuning.h`, `mediacodec_video_decoder.cpp`, `v4l2_video_decoder.cpp`):**
  - Updated PC hardware encoder policy/implementation (`hwcodec_policy.h`, `pyrolinkvr_hwcodec.cpp`), Android MediaCodec tuning/decoder (`mediacodec_tuning.h`, `mediacodec_video_decoder.cpp`), and Linux V4L2 decoder (`v4l2_video_decoder.cpp`).
- **USB Headset Installer & Tests (`AdbHeadsetInstaller.cs`, `UsbHeadsetCliRunner.cs`, `scripts/install-headset-apk.ps1`, `MainWindow.axaml.cs`, `native_tests.cpp`, `vulkan_steam_frame_test.cpp`):**
  - Updated USB headset APK installer (`AdbHeadsetInstaller.cs`, `UsbHeadsetCliRunner.cs`, `scripts/install-headset-apk.ps1`) and Streamer GUI integration (`MainWindow.axaml.cs`), along with unit tests (`AdbHeadsetInstallerTests.cs`, `UsbHeadsetCliRunnerTests.cs`).
  - Updated native and Steam Frame Vulkan test suites (`tests/native/native_tests.cpp`, `tests/native/vulkan_steam_frame_test.cpp`).

## 0.124

USB headset installer, Android client build script, and Windows installer refinements.

- **Headset Installer & Build Scripts (`AdbHeadsetInstaller.cs`, `UsbHeadsetCliRunner.cs`, `MainWindow.axaml.cs`, `installer/PyrolinkVR.iss`, `scripts/build-client.ps1`, `scripts/build-client.sh`):**
  - Updated `AdbHeadsetInstaller` and `UsbHeadsetCliRunner` along with their unit test suites (`AdbHeadsetInstallerTests.cs`, `UsbHeadsetCliRunnerTests.cs`) and Streamer GUI integration (`MainWindow.axaml.cs`).
  - Updated Android client build scripts (`scripts/build-client.ps1`, `scripts/build-client.sh`) and Windows installer script (`installer/PyrolinkVR.iss`).

## 0.123

Session health monitoring, optics cache sync, and session bundle health analyzer updates across streamer and GUI.

- **Session Health, Optics Cache & Bundle Analyzer (`HostSessionService.cs`, `LiveSessionHealthMonitor.cs`, `OpticsCacheSync.cs`, `SessionBundleHealthAnalyzer.cs`, `MainWindow.axaml.cs`):**
  - Updated live session health monitoring (`LiveSessionHealthMonitor.cs`) and session bundle health analysis (`SessionBundleHealthAnalyzer.cs`) with matching unit test updates (`LiveSessionHealthMonitorTests.cs`, `SessionBundleHealthAnalyzerTests.cs`).
  - Updated optics cache synchronization (`OpticsCacheSync.cs`) and tests (`OpticsCacheSyncTests.cs`).
  - Updated `HostSessionService.cs` and `MainWindow.axaml.cs` integration.

## 0.122

USB headset APK installer & Steam Frame install helper, plus Hybrid/Direct-AHB rendering, MediaCodec, OpenXR session, and D3D11 YUV converter refinements.

- **Headset Installer & USB Tooling (`AdbHeadsetInstaller.cs`, `UsbHeadsetCliRunner.cs`, `AdbReverseManager.cs`, `AppPaths.cs`, `scripts/install-headset-apk.ps1`, `client-linux/install-steamframe.sh`, `installer/PyrolinkVR.iss`, `MainWindow.axaml/.cs`, `TrayController.cs`, `Program.cs`):**
  - Added bundled ADB headset APK installer (`AdbHeadsetInstaller`, `scripts/install-headset-apk.ps1`) and Steam Frame installer script (`client-linux/install-steamframe.sh`), wired into the Streamer GUI / tray and installer payload.
  - Added `UsbHeadsetCliRunner` with unit test coverage (`UsbHeadsetCliRunnerTests.cs`, `AdbHeadsetInstallerTests.cs`) and improved `AdbReverseManager` / `AppPaths` resolution.
- **Hybrid / Direct-AHB Client, OpenXR & D3D11 YUV Converter Refinements (`client_engine.cpp`, `mediacodec_video_decoder.h/.cpp`, `device_traits.cpp`, `xr_session.h/.cpp`, `presenter.h/.cpp`, `ahb_direct.frag`, `yuv2rgb.frag`, `spv_data.inc`, `d3d11_yuv_converter.h`):**
  - Updated Android OpenXR session handling (`xr_session.h/.cpp`), device traits (`device_traits.cpp`), and presenter pipeline (`presenter.h/.cpp`).
  - Refined MediaCodec decoder handling (`mediacodec_video_decoder.h/.cpp`) and client engine integration (`client_engine.cpp`).
  - Updated `ahb_direct.frag` / `yuv2rgb.frag` (with regenerated `spv_data.inc`) and the PC D3D11 YUV shader converter (`d3d11_yuv_converter.h`).

## 0.121

**Hybrid Foveated Mode (10-bit HEVC Periphery + PyroWave Focus)** — the new default codec across Android and Steam Frame headsets, combining a single packed side-by-side stereo 10-bit HEVC periphery stream with dual intra-frame PyroWave wavelet focus streams running in parallel on separate silicon — plus zero-copy Direct 1-pass AHB/DMA-BUF → Eye presentation, View-0-first early hardware decode overlap, dynamic headset/FPS peripheral ceilings & pixel-rate bitrate splitting, a streamlined 2-codec Streamer UI with recalibrated headset profiles, Steam Frame Linux V4L2 M2M (`iris_driver`) + DMA-BUF Hybrid decoding, and a route-aware SteamOS Wi-Fi scan guard.

- **Hybrid Foveated Codec (`HybridHevcPyroWave = 4`) (`HybridFoveatedEncoderBackend.cs`, `BringUpStreamer.cs`, `FoveatedGeometry.cs`, `pyrolinkvr_hwcodec.cpp`, `d3d11_yuv_converter.h`, `hwcodec_policy.h`, `hybrid_video_decoder.h/.cpp`, `mediacodec_video_decoder.cpp`, `presenter.h/.cpp`, `client_engine.h/.cpp`, `hud_controller.h/.cpp`):**
  - Encodes the full-FOV periphery as **1 packed side-by-side stereo 10-bit P010 HEVC stream** (View 0, 64-px CTU aligned, `NVENC P1 ULL` split-frame / Direct AMD AMF / Intel HW MFT, 3×3 box pre-filtered downscale to eliminate sub-pixel shimmer, zero-copy `D3DKMT` + `OpenSharedFence` synchronization) in parallel with **2 eye-tracked intra-frame PyroWave wavelet focus tiles** (Views 2 & 3; View 1 unused, supporting `LogQuant+Compact1`, `4:4:4 Focus Color`, `CDF 9/7`, Conditional Replenishment, and Focus Quality Ceiling) under the exact same `wireFrameIndex`.
  - **View-0-first early hardware decode & Direct 1-pass AHB/DMA-BUF → Eye (`ahb_direct.frag`):** Sends View 0 HEVC first and unpaced so Qualcomm Venus / Iris starts decoding immediately while Focus packets stream over Wi-Fi, bypassing `ahb_to_yuv.comp` for true 10-bit precision straight into Layer 0, paired with Layer 0 `1.00×` peripheral viewport sizing and accurate post-arrival HUD decode/latency reporting.
  - **Dynamic Peripheral Ceilings & Pixel-Rate HEVC Split (`FoveatedGeometry.cs`, `BringUpStreamer.cs`):** Scales View 0 ceilings dynamically by headset decoder tier and refresh rate (up to `4.8 MP` on XR2 Gen 1, `8.5 MP` / `2176 px` tall on Quest 3 / XR2 Gen 2, `9.6 MP` on XR2+ Gen 2) and allocates View 0 HEVC bitrate dynamically (`12–90 Mbps`, capped at `25–28%` of link) from active coded pixel rate and Focus headroom.
  - **Decoupled 3-View Loss Recovery & Backward Compatibility:** 3-view `{0, 2, 3}` (`0xDu`) assembly recovers PyroWave focus loss intra-frame without stalling HEVC, while `ClientCapHybridHevc` (`0x80`) automatically falls back to PyroWave for older un-updated headsets.
- **Streamlined 2-Codec Streamer UI & Recalibrated Profiles (`MainWindow.axaml/.cs`, `headset-profiles.default.json`, `GlobalStreamerSettingsStore.cs`, `HostSessionService.cs`, `SessionBundleHealthAnalyzer.cs`):**
  - Simplified **Advanced → Video Codec** to **PyroWave** and **Hybrid (Default)** with live switching and automatic PyroWave fallback when hardware HEVC is unavailable.
  - Recalibrated all 14 distributed headset profiles to capture Hybrid's `22–50%` bitrate savings.
  - Updated `SessionBundleHealthAnalyzer` to parse Hybrid peripheral and focus resolution/resize log lines for `session.json` and one-click Support Reports, and enabled `-FetchAmf` in the Windows release workflow so Radeon GPUs ship with Direct AMD AMF.
- **Steam Frame Linux V4L2 M2M (`iris_driver`) Hybrid Decoder & Route-Aware Scan Guard (`v4l2_video_decoder.h/.cpp`, `xr_session.h/.cpp`, `presenter.h/.cpp`, `client-linux/CMakeLists.txt`, `platform_linux.h/.cpp`, `main.cpp`, `vulkan_steam_frame_test.cpp`):**
  - Added Linux V4L2 M2M stateful HEVC decoder (`V4l2HevcDecoderBackend`) targeting Qualcomm `iris_driver` with zero-copy `VIDIOC_EXPBUF` DMA-BUF import (`VK_EXT_image_drm_format_modifier`, linear 10-bit `P010` / 8-bit `NV12`), immutable `VkSamplerYcbcrConversion`, and paired `VK_QUEUE_FAMILY_FOREIGN_EXT` barriers.
  - Upgraded `SteamOsScanGuard` to probe the peer egress route, skip wired Ethernet links, lock sibling `phy80211` wireless interfaces only during active streaming, and log acquire/release status.
  - Expanded the Docker Mesa Lavapipe + `VK_LAYER_KHRONOS_validation` suite (`test-steam-frame-docker.ps1`) to 6 cases covering 10-bit `P010` Hybrid Direct YCbCr stereo readback, V4L2 fallback, and live `AF_UNIX` `SteamOsScanGuard` verification.

## 0.120

Live toggles for adaptive bitrate, GPU overload protection, and peripheral conditional replenishment, opt-in GitHub Releases update notifications, one-click support report / issue sharing with a compact session visuals line, a per-encoder conditional replenishment setter, a tier-scoring Wi-Fi speed test, `KeyEpoch` key rotation on both ends, a loss-aware ABR cut, a fix so degraded peripheral scale actually reaches the encoder, and a wide-FOV resolution rework that drops the constant-pixel-area shrink so the configured height is always honored.

- **Live Link / Codec Toggles:**
  - Added live `abr on|off`, `gpugov on|off`, and `cr on|off` streamer commands plus matching Streamer UI toggles (Adaptive Bitrate, GPU Overload Protection, Peripheral Conditional Replenishment) with per-profile persistence; ABR off pins the rate at the configured ceiling and GPU-governor off resets the governor and locks focus wavelet / 4:4:4 / scale.
  - Added `CodecEncoder.SetConditionalReplenishment(bool)` (`pyrowave_encoder_set_conditional_replenishment`, safe no-op when the native library predates the per-instance setter) and wired peripheral conditional replenishment through the foveated encode path.
- **Release Update Notifications:**
  - Added an opt-in weekly check against GitHub Releases (never auto-downloads) with a dismissible banner, a Check Now button, and an update-available hint on the Advanced tab.
- **One-Click Support Report & Session Visuals Line:**
  - Added Report Issue / Share / Copy buttons that build a clipboard diagnostics summary and highlight the redacted session `.zip`, plus a compact visuals line (host GPU, eye / focus / peripheral resolution, color space, bitstream) parsed from the streamer log so blurry reports can be diagnosed from the manifest or clipboard summary.
- **Tier-Scoring Wi-Fi Speed Test:**
  - Reworked speed-test scoring into a `SpeedTestTierScorer` that consumes per-packet sequence / offered rate and the `SPDE` end marker, with a shared 12 s / 2000 Mbps default duration and max-rate constants.
- **KeyEpoch Key Rotation & Loss-Aware ABR:**
  - Implemented the `KeyEpoch` flag (bit 3 = `epoch & 1`) as a bidirectional HKDF-SHA256 ratchet: before `2^30` datagrams on any channel, each direction rotates its `(key, nonce_prefix)` (`ikm = key || nonce_prefix`, `salt = uint32_le(next_epoch)`, `info = "PyrolinkVR v1 key epoch ratchet"`) and resets per-channel sequence counters to `1`, so the GCM nonce space can never wrap. Receivers keep `(prev, curr, next)` epoch slots on both ends, so UDP-reordered tail packets from `epoch - 1` still authenticate, forged `KeyEpoch` flips fail GCM with zero state change, and the control replay window now validates after authentication (keyed by epoch). All client sends (control, feedback, tracking, pings, mic audio, device profile, battery) and receives go through `ProtectDatagramWithEpoch` / `OpenDatagramRawAadWithEpoch`, with a pre-derived next epoch to avoid ratcheting on the hot path.
  - Made the ABR cut loss-aware: congestion severity is now `max(delaySeverity, lossSeverity)`, so sustained packet loss cuts the bitrate even when queueing delay stays below the threshold, instead of only reacting to delay.
  - Fixed the peripheral `PixelSize` calculation to use the planned (`plan.Settings`) scale rather than the desired scale, so a degraded peripheral scale actually reaches the encoder instead of being silently discarded.
- **Wide-FOV Resolution Rework (`VrLobbyUi.kt`, `linux_lobby_ui.cpp`, `linux_lobby_ui.h`, `hmd_device.h`, `direct_mode.cpp`):**
  - Removed the `aspect > 1.05` constant-pixel-area (`1/sqrt(aspect)`) shrink from every per-eye sizing path — Android and Linux lobby UIs, `ComputeSafeEyeTarget`, and `direct_mode` publish clamping — so a configured height now always means `w = H × aspect, h = H`, with only the `kMaxBaseEyeWidth` (5440) D3D11 guardrail scaling both dimensions down proportionally. Wide-FOV overrides no longer silently render shorter than the selected preset.
  - Replaced the hardcoded resolution-preset MP labels ("5 MP", "8 MP", "13 MP", "25 MP") with labels computed from the actual eye dimensions (`FormatPresetMpLabel`), so presets report their real megapixels for the active headset aspect on both clients.
- **Codec Patch Stack Cleanup (`codec/patches/series`, `codec/patches/README.md`, `codec/patches/decoder/uma-linear-and-ham-idwt.patch`, `codec/overlay/shaders/ham_idwt/`, `scripts/compile-codec-optimizations-spv.ps1`):**
  - Dropped the `decoder/uma-linear-and-ham-idwt.patch` HAM lens-corner `idwt_quad_synth` early-out from the patch series along with its 8 precompiled `ham_idwt/` SPIR-V headers and the matching `compile-codec-optimizations-spv.ps1` job block, simplifying the codec build to the encoder + bitstream patches.
- **Installer (`installer/PyrolinkVR.iss`):**
  - Removed the separate "Install the SteamVR driver?" wizard page; the SteamVR driver is now always registered, with the existing failure message shown when registration fails.

## 0.119

Codec efficiency Wave 1 & Wave 2 (HAM lens-corner zeroing & `idwt_quad_synth` corner early-out, outer-periphery soft Conditional Replenishment, soft-knee RDOQ, `LogQuant+Compact1` headroom/CR/header optimizations, saccadic suppression bitrate shifting, `LL4` DC exemption, and higher Focus→Periphery surplus transfer), visual quality upgrades (OLED pure-black dither gate, `128/255` chroma midpoint alignment, D3D11 blitter dither, and 10-bit `A2B10G10R10` Stage-1 downscale), latency reductions (GPU-side timeline semaphore waits, post-`xrEndFrame` bookkeeping, tighter Wi-Fi/wired lead targets, Quest 3 Smooth-mode jitter buffer fix, and `CopySubresourceRegion` fast path), and external Lighthouse controller haptics scaling + left thumb symmetry fix.

- **Codec Efficiency & Decoder Optimizations (`codec/patches/encoder/rdo-and-foveation.patch`, `codec/patches/encoder/conditional-replenishment.patch`, `codec/patches/encoder/batch-and-ring-pipeline.patch`, `codec/patches/bitstream/logquant-compact1.patch`, `codec/patches/decoder/uma-linear-and-ham-idwt.patch`, `codec/overlay/shaders/ham_idwt/`, `codec/overlay/shaders/logquant_compact1/`, `codec/overlay/shaders/resolve_rate_control_ll4_spv.hpp`, `codec/overlay/shaders/wavelet_quant_cr_spv.hpp`, `CodecDecoder.cs`, `GpuEncodeTests.cs`, `LogQuantCompact1Tests.cs`, `FocusStabilizer.cs`, `FoveatedGeometry.cs`, `BringUpStreamer.cs`):**
  - Tightened the hidden focus-overlap `zero_core` inset (`0.04 → 0.012` full-eye UV, clearing `yuv2rgb.frag`'s `0.008` feather by `>1.5×`) and added hard-zeroing for invisible outer pancake lens corners (`r > 1.04`) on non-LL subbands.
  - Added peripheral HAM lens-corner `idwt_quad_synth` workgroup early-out (`r > 1.06`, apron-padded on L1; opt-out via `PYROWAVE_SKIP_HAM_CORNERS=0`) and exposed `CodecDecoder.SetOpaqueCoreUv(...)`.
  - Enabled outer-periphery soft Conditional Replenishment by default on peripheral donut views (`modulus = 12`, opt-out via `PYROWAVE_CONDITIONAL_REPLENISHMENT=0`), gated strictly past the focus border (`smoothstep(0.10, 0.22, cr_sd)` ramping `1.0× → 0.45×`) with a `VK_IMAGE_USAGE_TRANSFER_SRC_BIT` guard, and wired CR directly into `LogQuant+Compact1` (`wavelet_quant_v2_fp16`) as well as refreshed Bitstream v1 SPIR-V (`wavelet_quant_cr_spv.hpp` / `slangmosh.hpp`).
  - Improved `LogQuant+Compact1` quantization and decode: tightened `compute_quant_scale` headroom (`0.25 → 0.0625`, eliminating the `1.0..1.25` low-amplitude deadband), added alignment-safe vectorized `Compact1`/`Multi` header fetches on `STORAGE_MODE != 2` (retaining pure `fetch_u8` on Adreno `STORAGE_MODE == 2` linear 2D textures), and expanded reference + GPU conformance coverage (`LogQuantCompact1Tests`, `GpuEncodeTests`).
  - Replaced flat deadzone subtraction with a monotonic soft-knee RDOQ taper (`100%` near zero → `15%` on strong edges) scaled by block peak magnitude, plus a gentle `0.45×` `L1` luma HF deadzone on peripheral donut views.
  - Exempted `LL4` DC blocks from `min_rdo_bucket` forcing via `resolve_rate_control_ll4_spv.hpp` to eliminate flat-surface DC stepping when Focus Quality Ceiling is active, and raised Focus→Periphery surplus transfer cap from `0.45f → 0.65f`.
  - Added physiological saccadic suppression bitrate shifting (`FocusStabilizer.IsInSaccadeFlight`, `FoveatedGeometry.ComputeSaccadeSuppressionBucketOffset(...)`), raising Focus `minRdoBucket` transiently during high-velocity saccade flight and closed-eyelid blinks while snapping back immediately on landing.
- **Visual Quality Upgrades (`yuv2rgb.frag`, `CodecEncoder.cs`, `blitter_d3d11.h`, `batch-and-ring-pipeline.patch`):**
  - Gated `yuv2rgb.frag`'s triangular-PDF OLED anti-banding dither at pure black (`step(vec3(1e-5), linear_rgb)`) so true-black pixels stay at exact `0` while retaining the fast 3-term cubic `srgb_to_linear()` curve to avoid lifting near-black 8-bit steps on micro-OLED panels.
  - Aligned `YcbcrChromaMidpoint` in `CodecEncoder.cs` from `0.5f` → `128.0f / 255.0f` to match `yuv2rgb.frag` for neutral greys.
  - Added triangular IGN dither before 8-bit sRGB output in `blitter_d3d11.h` and upgraded Stage-1 `>2×` peripheral downscale intermediates to `VK_FORMAT_A2B10G10R10_UNORM_PACK32` (32 bpp, with `STORAGE_IMAGE` capability check and `RGBA8` fallback).
- **Latency & Jitter-Buffer Tuning (`presenter.h`, `presenter.cpp`, `client_engine.cpp`, `phase_math.h`, `feedback_sender.cpp`, `decode_worker.cpp`, `BringUpStreamer.cs`, `direct_mode.cpp`):**
  - Replaced CPU-blocking `vkWaitSemaphores` in `BeginDecodeRecording()` with GPU-side `VkTimelineSemaphoreSubmitInfo` waits in `SubmitDecodeRecording()` (`COMPUTE_SHADER_BIT` start timestamps so draw wait never inflates `gpu_decode_busy_ms()`).
  - Deferred non-critical `StreamOnce()` bookkeeping (`SendDeviceProfileControl`, `MaybeSendBatteryStatusControl`, `FlushMicAudio`, `ServicePendingLogRequest`, `SendSessionPingsAndFeedback`) until after `xrEndFrame`.
  - Skipped 30% L/R peripheral interleaving on lossless Framed TCP so Stage 1b can pre-decode Periph L while Periph R is still in transit, and added a hardware `CopySubresourceRegion` fast path in `DirectMode::Present()` for 1:1 non-reprojected `B8G8R8A8_UNORM` textures.
  - Tightened pre-wakeup arrival lead targets for overlapped pre-decode (`0.55×` Wi-Fi, `0.45×` wired clamped to `1.8–3.0 ms`), scaled `rf_burst_cushion_ms_` proportionally, and fixed `AdaptiveJitterController` Smooth-mode false `buf=1` thrashing on 90 Hz headsets.
- **External Lighthouse Controller Haptics & Left Thumb Symmetry Fix (`lighthouse_finger_overlay.h`, `lighthouse_finger_overlay.cpp`, `driver_pyrolinkvr.cpp`, `controller_device.h`, `hand_tracker_device.h`, `pose_channel.h`, `vr_log.h`, `VrPosePublisher.cs`, `BringUpStreamer.cs`):**
  - Hooked `IVRServerDriverHost_006::PollNextEvent` (strictly `006`) to apply live Haptics Strength (`0–200%`) to external Lighthouse controllers while exempting PyrolinkVR's own headset controller haptic handles, with `ResetSlotsLocked()` cleanup and a `vr_log.h` null-context guard.
  - Fixed left-hand thumb twisting in `Lighthouse + Camera Fingers` mode by skipping wrist-parented `bones[2]` (`finger_thumb_0`) in `RefineOpticalFingerPose()` while preserving symmetric flexion gain on distal thumb joints (`bones[3..4]`), covered by a new left/right symmetry regression test.

## 0.118

CDF 9/7 FP32 iDWT lifting precision fix to eliminate FP16 DC drift, plus expanded Streamer UI tooltips and live `Smoothness (Jitter Buffer)` tooltip restoration.

- **CDF 9/7 FP32 iDWT Lifting Fix (`codec/patches/decoder/perf-and-packed-decode.patch`):**
  - Enforced minimum precision level `1` (`std::max(1, Configuration::get().get_precision())`) when dispatching `shaders.idwt` so FP32 lifting is used instead of FP16, eliminating DC drift on CDF 9/7 decoding.
- **Streamer UI Tooltip Polish (`MainWindow.axaml`, `MainWindow.axaml.cs`):**
  - Added and expanded descriptive tooltips across Streamer UI settings in `MainWindow.axaml`.
  - Restored `SmoothJitterBufferDefaultTooltip` on `SmoothJitterBufferRow` after exiting wired USB/Ethernet mode instead of clearing the tooltip to `null`.

## 0.117

LogQuant + Compact1 128-way parallel bitstream (`bitstream/logquant-compact1.patch`), Conditional Replenishment GPU RDO attenuation pipeline, Ethernet 48 KB Framed TCP + Wired UDP fallback, reconnect self-healing, Quest 3 90 Hz `ClientGpuGovernor` & split-decode timing fixes, expanded `41–60 dB` Focus Quality ceiling (`52.0 dB` eye-tracked default), and a simplified Streamer UI with an `Advanced` tab and live 5-card quality telemetry strip.

- **LogQuant + Compact1 Parallel Bitstream (`codec/patches/series`, `codec/patches/bitstream/logquant-compact1.patch`, `codec/overlay/shaders/logquant_compact1/`, `scripts/compile-logquant-compact1-spv.ps1`):**
  - Enabled `bitstream/logquant-compact1.patch` (log-spaced quant scale `0.5 * 2^(code/8)` + `Compact1` 2-byte headers via `compact1_ballot`) with live handshake negotiation (`kClientCapLogQuantCompact1` / `kHostFlagLogQuantCompact1`) and `PYROWAVE_LOGQUANT_COMPACT1=0|1` override.
  - Optimized `wavelet_dequant_v2.comp` for Adreno 740 (`mediump` payload samplers, packed shared block headers, eager payload prefetch, and empty 4×2 sub-block early-out before `fetch_u8` — measured ~10% faster dequant than standard on Quest 3).
  - Verified PC GPU encode/decode round-trip conformance (`PyrolinkVR.Codec.Tests`): **50/50 passed**.
- **Conditional Replenishment Pipeline (`codec/patches/series`, `codec/patches/encoder/conditional-replenishment.patch`, `codec/overlay/shaders/block_sad_mask_spv.hpp`, `codec/overlay/shaders/wavelet_quant_cr_spv.hpp`):**
  - Integrated Conditional Replenishment end-to-end as a 100% wire-compatible encoder-side GPU RDO attenuation pass (`0.18×` on static non-LL 32×32 blocks, full `1.0×` on changed or rolling-refresh blocks) with zero decoder changes.
  - Off by default to preserve stationary peripheral sharpness; opt-in via `PYROWAVE_CONDITIONAL_REPLENISHMENT=1`, with `PYROWAVE_CR_SAD_THRESHOLD` (default `0.008`) and `PYROWAVE_CR_REFRESH_MODULUS` (default `24`).
- **Ethernet 48 KB Framed TCP, Reconnect Self-Healing & Partial-Periphery Fixes (`BringUpHandshake.cs`, `BringUpStreamer.cs`, `HostSessionService.cs`, `FramedTcpDatagramChannel.cs`, `MicJitterBuffer.cs`, `client_engine.cpp`, `installer/`):**
  - Added wired Ethernet `48 KB` Framed TCP transport with automatic Wired UDP fallback and Windows installer firewall rule for TCP `40221–40222`.
  - Hardened reconnect self-healing across `TrackingLoop`, UDP standby peer-learning, per-frame YCoCg header flags (`ClientCapHeaderYCoCg`), `MicJitterBuffer` resync, `ProbeAndHandshake` Ethernet upgrades, and Framed TCP / Wi-Fi UDP partial-periphery drop handling.
- **Quest 3 90 Hz GPU Governor Calibration & Split-Decode Timing Fixes (`StreamerScheduling.cs`, `decode_timing.h`, `presenter.cpp`, `client_engine.cpp`):**
  - Recalibrated `ClientGpuGovernor` thresholds for full-frame `gpu_decode_busy_ms()` (`totalFrac > 0.92`, `dec > 0.62×`, `isCleanNow <= 0.68`) so locked 90 Hz headsets are not falsely clamped.
  - Separated `dvfs_gpu_ms` (`gpu_decode_busy_ms()`) from `post_gpu_ms` (`gpu_decode_latency_ms()`) in `client_engine.cpp` so post-wake grace waits aren't starved, and gated `PickPendingPeriph0` to keep light peripheral views (`<= 1.6 MP/eye`) batched into 1 submit.
- **Expanded Focus Quality Ceiling (`FoveatedGeometry.cs`, `headset-profiles.default.json`, `MainWindow.axaml`, `MainWindow.axaml.cs`):**
  - Expanded the Focus Quality Ceiling slider from `41.0–48.5 dB` to **`41.0–60.0 dB`** (`0.5 dB` steps, `60.0` = `Max · Uncapped`) with a smooth RDO bucket curve (`58 → 34`, `20` uncapped) and calibrated tier labels (`Periph Boost`, `Balanced`, `High`, `Near-Lossless`, `Max · Uncapped`).
  - Set default Focus Quality Ceiling to **`52.0 dB` (`High`)** for eye-tracked headsets (`PlayForDreamMR`, `QuestPro`, `PicoSpacePro`, `SamsungGalaxyXR`, `SteamFrame`) while keeping **`46.5 dB` (`Balanced`)** for non-eye-tracked headsets.
- **Simplified Streamer UI & Live Quality Telemetry Strip (`MainWindow.axaml`, `MainWindow.axaml.cs`, `HeadsetProfileStore.cs`):**
  - Consolidated navigation to 4 tabs (`Visuals` | `Audio & Input` | `Advanced` | `Logs`) by moving low-level codec/latency, link adaptation, system, and session-log bundle settings to a new **Advanced** tab with a `Defaults` / `Modified` indicator (amber dot on the tab button) and profile-aware **Reset Advanced** button, and folding the Steam game launcher into `Audio & Input`.
  - Expanded the top telemetry strip to 5 cards by adding a **`QUALITY`** card showing live `F / P dB` (Focus & Peripheral PSNR) with independent green/teal/amber/red color coding and tooltips, plus live status color feedback on `BITRATE` (ABR throttling), `ENCODE` (GPU latency / CPU fallback), and `DRIVER / CAP` (frame budget usage).

## 0.116

`Lighthouse + Camera Fingers` mode inside `vrserver.exe` (with synchronous `Activate()` registration, finger-only controller-locked rigging, splay damping, dynamic controller suppression, and per-finger capacitive sensor priority), ABR × motion bitrate double-cut fix with peripheral starvation protection, wide-FOV constant-pixel-area resolution caps (`5440` base / `6656` published), `150%` linear `Auto` resolution with live preview, and pure megapixel lobby resolution controls with a Custom Resolution modal on both Android and Linux / Steam Frame.

- **Lighthouse + Camera Fingers Mode (`lighthouse_finger_overlay.h`, `lighthouse_finger_overlay.cpp`, `driver_pyrolinkvr.cpp`, `controller_device.h`, `hand_tracker_device.h`, `hand_tracking_channel.h`, `vr_config.h`, `client_engine.cpp`, `xr_trackers.cpp`, `HeadsetProfileStore.cs`, `VrHandTrackingPublisher.cs`, `BringUpStreamer.cs`, `MainWindow.axaml`, `MainWindow.axaml.cs`):**
  - Added `HandTrackingMode.LighthouseCameraFingers = 3` (strictly inside `driver_pyrolinkvr` / `vrserver.exe`, zero game-process injection) with cross-platform `VirtualProtect` / `mprotect` vtable hooks across `IVRDriverInput_004..001`.
  - Dynamically suppressed `PLVR-CTRL-L/R` (priority `-2`, disconnected) per hand only when external Lighthouse controllers are detected, keeping headset controllers usable when Lighthouse is powered off.
  - Hooked `IVRServerDriverHost::TrackedDeviceAdded` and external `ITrackedDeviceServerDriver::Activate()` so synthetic skeletons register synchronously before SteamVR loads input bindings, with `ResetSlots()` and safe vtable restoration on cleanup.
  - Snapped synthetic skeletons to `/pose/raw` controller space (`180°` Y wrist alignment), locked root/wrist, rigid palm metacarpals (`6, 11, 16, 21`), and all bone positions (`0..25`) with FK-recomputed aux tips (`26..30`), and added `RefineOpticalFingerPose(...)` to dampen optical splay and boost occluded curl.
  - Added per-finger capacitive/analog sensor priority (`ApplyCapacitiveFingerPriority(...)`) with deferred container binding and smooth fallback to optical camera tracking when sensors are released.
- **ABR × Motion Bitrate Double-Cut & Peripheral Starvation Fix (`BringUpStreamer.cs`, `StreamerScheduling.cs`, `MotionBitrateTests.cs`):**
  - Added `BringUpStreamer.ComputeEffectiveBitrateMbps(...)` (`Math.Min(abrBaseMbps, configuredCapMbps * motionScale)`) so motion scaling never compounds on top of an active ABR cut.
  - Softened `MotionMinScale` (`0.58 → 0.78`), `MotionSectorMinScale` (`0.68 → 0.80`), severe step-down (`0.15 → 0.08`), mild step-down (`0.08 → 0.05`), clean recovery streak (`150 → 45`), and recovery step (`+0.02 → +0.04`).
  - Added `BringUpStreamer.ComputeFocusCeilingPct(...)` keeping focus share ceiling at `58%` when ABR cuts bitrate below `Math.Min(380.0, configuredCapMbps * 0.78)` so peripheral views are not starved during 6 GHz head-turn dips.
- **Wide-FOV Constant-Area Resolution Cap (`hmd_device.h`, `driver_pyrolinkvr.cpp`, `direct_mode.cpp`, `OpticsCacheSync.cs`, `HostSessionService.cs`):**
  - Added `pyrolinkvr::ComputeSafeEyeTarget(...)` preserving constant pixel area for `aspect > 1.05` (exact legacy behavior for `aspect <= 1.05`) with `kMaxBaseEyeWidth = 5440` and `kMaxPublishedEyeWidth = 6656` (keeping `1.5×` swapchains safely below D3D11's `8192 px/eye` ceiling), plus constant-area `effective_cap_h` clamping in `DirectMode::ensure_targets()`.
- **Pure Megapixel Lobby Labels, 150% Linear Auto & Custom Resolution Modal (`client_engine.h`, `client_engine.cpp`, `client_jni.cpp`, `NativeBridge.kt`, `VrActivity.kt`, `VrLobbyUi.kt`, `linux_lobby_ui.h`, `linux_lobby_ui.cpp`, `linux_settings.h`, `linux_settings.cpp`, `main.cpp`):**
  - Resolved `Auto` (`req_height == 0`) to `150%` linear (`1.5×` per axis) of the headset's native panel resolution (32 px aligned, capped at `5024` / `25.2 MP`) and exposed live `WxH/eye (XX.X MP)` previews on both Android and Linux / Steam Frame.
  - Relabeled the symmetrical 5-button Resolution row to `Auto`, `5 MP`, `8 MP`, `13 MP`, `25 MP` (`5024`, migrating prior `5120`/`5280` presets cleanly) and added a `CUSTOM` modal (`-320`, `-64`, `+64`, `+320`, `RESET`, `CANCEL`, `APPLY`, bound dimming, and a generic high-VRAM warning above `25.5 MP`) across both Android and the Linux / Steam Frame native lobby.
- **YVR Resume Floor Diagnostic (`xr_session.h`, `xr_session.cpp`):**
  - Logged `YVR resume floor check` (`local_floor_y`, `stage_y`, `floor_offset`) on `STOPPING → READY` resume for `is_yvr_runtime_` headsets.

## 0.115

Direct USB 48 KB framed TCP & dual-port control channel recovery, 3-way audio output modes (`Headset Only` | `Headset + PC` | `PC Only`), headset power & thermal optimizations, bidirectional HUD overlay sync, and CI-injected bundle `contentDigest` integrity.

- **Direct USB 48 KB Framed TCP & Dual-Port Control (`DatagramHeader.cs`, `DatagramCodec.cs`, `FramedTcpDatagramChannel.cs`, `AdbReverseManager.cs`, `BringUpHandshake.cs`, `BringUpStreamer.cs`, `HostSessionService.cs`, `StreamerScheduling.cs`, `transport.h`, `transport.cpp`, `client_engine.cpp`, `feedback_sender.h`, `feedback_sender.cpp`, `log_uploader.cpp`, `VrActivity.kt`):**
  - 48 KB (`49,152 B`) TCP super-frames, `256 KB` write batching, whole-frame drop by `FrameIndex`, dynamic user-space queue caps (`2–12 MB`), and a `1 MB` ADB loopback `SO_SNDBUF` cap.
  - Standby dual-port ADB control channel (`40222`, `64 KB` `SO_SNDBUF`) in `BringUpHandshakeHost` with `HasCompleteFrame()` non-blocking `512 KB` RX buffering, `TCP_QUICKACK`, `kTcpRxBatch = 8`, and wired-only `0.85×` / `0.90×` ABR airtime thresholds (Wi-Fi UDP untouched at `0.65×` / `0.72×`).
  - Fixed the 48 KB `stack_plaintext` overflow in `ReceiveLoop()` using a reusable heap buffer, routed feedback/tracking over port `40222`, clamped USB `FeedbackSender` target lead to `2.0–3.2 ms` with `rf_burst_cushion_ms_ = 0.0`, added framed TCP `PLOG`/`PLOK` USB log export, and restored `LINK: USB` / `Streaming · USB` / USB health monitor labels.
- **3-Way Audio Output Modes (`IAudioCapture.cs`, `WasapiLoopbackCapture.cs`, `AudioBackendFactory.cs`, `HeadsetProfileStore.cs`, `BringUpStreamer.cs`, `HostSessionService.cs`, `MainWindow.axaml`, `MainWindow.axaml.cs`):**
  - Added `Headset Only`, `Headset + PC` (default), and `PC Only` modes with live switching, per-profile persistence, `EndpointMuteGuard` mute/restore safety, and headset microphone independence.
- **Headset Power & Thermal Optimizations (`transport.h`, `transport.cpp`, `xr_perf_policy.h`, `xr_session.h`, `xr_session.cpp`, `client_engine.cpp`, `main.cpp`, `VrActivity.kt`):**
  - Precomputed 16-byte aligned AES-256-GCM key schedules (`beforenm`/`afternm`) cleared on disconnect.
  - Added adaptive OpenXR GPU/CPU performance tiers (`LobbyLow`, `StreamNormal`, `StreamBoost` gated on `RepeatCause::Load`).
  - Paused Linux `LanDiscovery` while streaming, backed off idle polling to `250 ms`, and released Android `WIFI_MODE_FULL_LOW_LATENCY` lock on Direct USB / Ethernet using `activeConnectHost`.
- **Bidirectional Performance HUD Sync (`hud_controller.h`, `hud_controller.cpp`, `TrackingReceiver.cs`, `BringUpStreamer.cs`, `HostSessionService.cs`, `MainWindow.axaml.cs`):**
  - Added mutex-guarded 6-byte `HUDS` uplink packets with 3× UDP resend and sequence deduplication so local VR thumbstick toggles stay in sync with both PC UIs without echoing `HUDO`.
- **Bundle `contentDigest` Integrity (`PyrolinkVR.Platform.csproj`, `SessionLogCollector.cs`, `.github/workflows/release.yml`):**
  - Added optional CI-injected HMAC-SHA256 `contentDigest` in `session.json` over bound session metadata and redacted bundle log bytes (omitted when `BUNDLE_DIGEST_KEY` is unset).

## 0.114

Steam Frame ARM64 crypto & 144 Hz timing hardening, read-only OpenXR `ActiveRuntime` diagnostics with live UI warning, and redacted `openxr_layer.log` session bundling.

- **Steam Frame ARM64 & 144 Hz Hardening (`build-client-frame.sh`, `client_engine.h`, `client_engine.cpp`, `main.cpp`, `PacedUdpSender.cs`):**
  - Verified libsodium 1.0.22 ARM64 AES-256-GCM support with an executable runtime round-trip smoke check in `build-client-frame.sh`.
  - Gated `UnlockSteamFrameRefreshRate()` on `ClientEngine::IsXrSessionReady()` (set after `xr_.InitSession()` succeeds and cleared on shutdown) so `vrcmd` runs only after OpenXR registers the session.
  - Cleaned up `PacedUdpSender` Steam Frame pacing state.
- **OpenXR `ActiveRuntime` Diagnostics & `openxr_layer.log` Bundling (`SteamVrEnvironment.cs`, `HostSessionService.cs`, `LiveSessionHealthMonitor.cs`, `SessionBundleHealthAnalyzer.cs`, `SessionLogCollector.cs`):**
  - Added read-only Windows `HKLM\SOFTWARE\Khronos\OpenXR\1\ActiveRuntime` inspection at session startup, surfacing `ENV_OPENXR_RUNTIME_MISMATCH` both live in `LiveSessionHealthMonitor` and post-session in `SessionBundleHealthAnalyzer` when SteamVR is not the active OpenXR runtime.
  - Collected and redacted `openxr_layer.log` (up to 512 KB tail) into session diagnostic bundles.

## 0.113

External frame-limiter resilience & live detection, link-liveness video timeout tolerance, DirectMode GPU priority, and CI Public ECR image migration.

- **External Frame-Limiter Resilience (`direct_mode.cpp`, `driver_pyrolinkvr.cpp`, `client_engine.cpp`):**
  - Raised `IDXGIKeyedMutex::AcquireSync` timeout in `DirectMode::Present()` from `10 ms` to `100 ms` with rate-limited `vrserver.txt` timeout logging so 30 Hz external limiters (e.g. Vibepollo/Apollo/RTSS) no longer drop 100% of frames.
  - Elevated the SteamVR DirectMode D3D11 device priority with `IDXGIDevice::SetGPUThreadPriority(7)`.
  - Extended client video-only stall tolerance from `4 s` to `20 s` while audio/control packets are still arriving (`any_ago_ms < 2000 ms`), preventing reconnect loops during heavy map loads or limiter stalls.
- **Live & Bundle Frame-Limiter Detection (`LiveSessionHealthMonitor.cs`, `HostSessionService.cs`, `BringUpStreamer.cs`, `SessionBundleHealthAnalyzer.cs`):**
  - Added `GPU_VR_CAPTURE_STALLED` (true 0 fps stall with active poses, or `AcquireSync` timeouts in `vrserver.txt`) and `GPU_EXTERNAL_FRAME_LIMITER` (evaluating capped FPS even when `IsIdle` is true or Auto Half-Rate is active).
  - Added on-demand process identification for `sunshine`/`vibepollo`/`apollo`/`rtss` with actionable advice to set the Frame Limiter to `"None"`.
- **CI & Docker Build Reliability (`.github/workflows/release.yml`, `test-linux-docker.ps1`, `test-steam-frame-docker.ps1`):**
  - Replaced bare Docker Hub `ubuntu:20.04` / `ubuntu:24.04` pulls with AWS Public ECR (`public.ecr.aws/ubuntu/ubuntu:*`) to eliminate unauthenticated Docker Hub pull failures.

## 0.112

Automated session health diagnostics & bundle health UI, wide-Focus sharpness and encoder CSF fixes, and Steam Frame Vulkan priority / SteamOS layer compatibility improvements.

- **Automated Session Health Diagnostics & Bundle Health UI (`LiveSessionHealthMonitor.cs`, `SessionBundleHealthAnalyzer.cs`, `SessionHealthModels.cs`, `SessionLogCollector.cs`, `MainWindow.axaml`, `MainWindow.axaml.cs`):**
  - Added live 1 Hz session health monitoring (`LiveSessionHealthMonitor`) with a top-bar **Health** status pill and expandable findings drawer, plus `SessionBundleHealthAnalyzer` to evaluate `streamer.log`, `pyrolinkvr-client.log.txt`, and `vrserver.txt` on session end and snapshot capture.
  - Persisted `"health"` reports (overall severity, findings, and `SessionSummaryMetrics`) into `session.json` and `manifest.txt`, and added a side-by-side **Selected Bundle Health** summary card and compact digest column in the **Streamer Logs** tab (with on-demand analysis for legacy bundles).
  - Fixed `ClientGpuGovernor` `waitPeriodRatio` scaling and `:F1`/`:F2` decimal formatting, and switched ABR cut counting to actual `abr <N> Mbps (` events.
- **Wide Focus Sharpness, Encoder CSF & Foveated Budget Fixes (`rdo-and-foveation.patch`, `FoveatedGeometry.cs`, `StreamerScheduling.cs`, `BringUpStreamer.cs`, `client_engine.cpp`):**
  - Fixed `cpd_nyquist` in `rdo-and-foveation.patch` by removing the quadratic `panel_scale` penalty above `2208 px` and capping default `cpd_nyquist` at `min(8.0, 0.5 * height / 99.0)` so high-resolution Focus views retain full high-frequency sharpness.
  - Extracted `ComputeMaxFocusBytes` in `FoveatedGeometry` so both steady-state and ABR-trimmed `ComputeFoveatedCapsFocusFirst` grant large Focus views up to `92%` of the per-eye budget when `legacyFocusBpp < 2.50`, and returned uniform `(1.0, 1.0)` ROI in `ComputeDynamicFocusRoi` when `liveGaze` is false.
- **Steam Frame Compatibility & Stability (`xr_session.cpp`, `device_traits.cpp`, `pyrolinkvr-frame.sh`):**
  - Requested `VK_KHR_global_priority` (`VK_QUEUE_GLOBAL_PRIORITY_HIGH_KHR`) during Linux OpenXR Vulkan device creation with automatic fallback to default priority if refused.
  - Updated `pyrolinkvr-frame.sh` to disable SteamOS's implicit `DISABLE_VULKAN_FDM_INJECTION_LAYER`, `VK_LAYER_MESA_vram_report_limit`, and `VK_LAYER_VALVE_steam_fossilize*` layers (and forward them through `systemd-run --user`), plus added `~/.local/share/Steam/steamapps/common/SteamVR/steamxr_linuxarm64.json` fallback discovery.
  - Added `IsSteamFrameModelString()` and `/proc/device-tree/model` fallback in `device_traits.cpp` to detect shipping `"SM8650 ... 4slam 2et"` firmware as `SteamFrame`.

## 0.111

Resting-hand phantom pinch fix for `XR_FB_hand_tracking_aim` headsets and live-tunable SteamVR Void Hand Color presets with visual swatch selector.

- **Resting-Hand Phantom Pinch Fix (`hand_tracking_channel.h`, `xr_trackers.cpp`, `hand_tracker_device.h`):**
  - Added `kHandAimFlagSupported` (`1u << 2`) to `PackedHandState::aim_flags` so the SteamVR driver distinguishes between a lowered/resting hand on `XR_FB_hand_tracking_aim` headsets (`supported=1, valid=0`) and headsets without `XR_FB_hand_tracking_aim` (`supported=0`), preventing relaxed fingers from firing SteamVR's `Switch Laser Hand` binding.
  - Added `ComputeHandTriggerInput()` and explicitly cleared stale trigger values when tip joints are invalid.
- **SteamVR Void Hand Color Presets & Swatch Selector (`void_hand_renderer_d3d11.h`, `VrHandTrackingPublisher.cs`, `HeadsetProfileStore.cs`, `LiveTuningTracker.cs`, `MainWindow.axaml`):**
  - Added 9 curated PBR presets (`ClassicWhite`, `StealthCarbon` default, `CyberpunkCyan`, `AmberGold`, `Crimson`, `Emerald`, `LightSkin`, `MediumSkin`, `DeepSkin`) driven live at offset `1248` in `Local\PyrolinkVR.HandTracking` with balanced 3-point studio lighting and Fresnel rim.
  - Added a **Void Hand Color** swatch `ComboBox` in the Streamer UI with per-profile persistence and deduplicated `voidhandcolor` live commands.

## 0.110

Dynamic SteamVR controller manifest inheritance for bare-hand tracking, `XR_FB_hand_tracking_aim` lobby & SteamVR dashboard pointing, VR frame-generation smoothness fixes, and jitter-buffer probe-release backoff.

- **Dynamic Controller Manifest Inheritance & OpenXR/OpenVR Hand Alignment (`vr_math.h`, `hand_tracker_device.h`, `pyrolinkvr_openxr_layer.cpp`, `VrHandTrackingPublisher.cs`):**
  - Parsed the active headset's installed SteamVR controller manifest (`oculus_quest_plus_controller_*`, `pfd_mr_controller_*`, etc.) at runtime, registered all inherited pose components (`/pose/grip`, `/pose/handgrip`, `/pose/openxr_grip`, `/pose/openxr_aim`, `/pose/openxr_handmodel`, `/pose/openxr_pinch`, `/pose/openxr_poke`, `/pose/tip`), and derived bare-hand `GetPose()` by inverting the manifest's anatomical anchor (`openxr_handmodel` → `openxr_aim` → `openxr_grip`) without hardcoded rake angles.
  - Applied `Rz(±90°)` conversion from `XR_HAND_JOINT_PALM_EXT` to `XR_EXT_palm_pose` on `/pose/openxr_handmodel`, preserved Valve rest skeleton positions on `bones[2..25]` with live orientations, and replaced fixed-distance grip with hand-size-independent angular curl (`ComputeAngularHandGrip`).
  - Enabled `XR_FB_hand_tracking_aim` in the Android client (`xr_session.cpp`, `xr_trackers.cpp`, `lobby_presenter.cpp`) and forwarded it through `PLHT` (`1,224 B`, backwards-compatible with `1,176 B` legacy packets) to drive `/pose/tip` in the SteamVR void & dashboard.
  - Transformed `STAGE` hand joints into `locateInfo->baseSpace` in `Hook_xrLocateHandJointsEXT()` for `LOCAL`/`VIEW` OpenXR apps, and unlocked **Hand Tracking** in the Streamer UI during active sessions with an inline SteamVR restart banner.
- **VR Frame-Generation Smoothness & ABR Stability (`driver_pyrolinkvr.cpp`, `direct_mode.cpp`, `StreamerScheduling.cs`, `BringUpStreamer.cs`, `client_engine.h`, `phase_math.h`):**
  - Forwarded SteamVR full-rate present health (`kFrameFlagFullRatePresents`) to `ResolveEffectiveGameMs()` so frame-generation mods with multi-frame buffering no longer trip false half-rate SpaceWarp or permanent `_lastPcStallTick` cooldowns.
  - Removed the periodic 2.0 s synchronous `sample_center_pixel()` D3D11 GPU readback from `DirectMode::Present()`, expanded the client pose ring (`kPoseRingSize`) from `256` to `512` (matching the PC driver's 512-pose ring with segment-interpolated `best_match()`), capped client head-pose extrapolation (`pred_ms`) to `12–25 ms`, and raised `poseAgeCapMs` / `maxPcWorkMs` from `500 ms` to `1500 ms` to prevent save-load ABR drops.
  - Added exponential backoff (`15 s → 45 s → 120 s`) to `AdaptiveJitterController` probe releases in both `OnNewFrame()` and `OnBurstRepeat()`.

## 0.109

Headset microphone uplink overhaul (loss recovery, jitter buffer, PLC, gain + level meter), Hand & Finger Tracking, SteamVR driver session-lock gating & Steam Link coexistence, `vrcompositor` target-height clamping, and peripheral decode / focus-resize stability fixes.

- **Headset Microphone Uplink Overhaul (`audio_capturer.cpp`, `client_engine.cpp`, `MicJitterBuffer.cs`, `WasapiAudioRenderer.cs`, `MainWindow.axaml`):**
  - Switched Android AAudio input to `AAUDIO_INPUT_PRESET_VOICE_RECOGNITION` with `AAudioStreamBuilder_setErrorCallback`, automatic stream restart on disconnect or OpenXR focus regain (`0 -> 1`), a 2-second cadence watchdog, exact 480-frame (10 ms) chunking, and redundant previous-block transmission (`kAudioFlagRedundant`).
  - Added `MicJitterBuffer` (30 ms prefill, sequence deduplication, `-3 dB/step` decaying PLC, `-12..+24 dB` gain with soft-knee `tanh` limiter, and peak dBFS telemetry), `MmcssScope.Enter("Pro Audio")`, zero-drop WASAPI writes, exact virtual-mic endpoint opening (`OpenRenderDeviceExact`), and a **Mic Gain** slider + live **Mic Level** meter in the Streamer UI.
  - Fixed `TrackingReceiver.ReceiveClassified()` so valid `Channel.Audio` packets no longer increment `TrackingDatagramsRejected`.
- **SteamVR Driver Coexistence & Live Disconnect (`DriverSessionLock.cs`, `HostSessionService.cs`, `driver_pyrolinkvr.cpp`, `VrPosePublisher.cs`):**
  - Added OS-managed `DriverSessionLock` (`Local\PyrolinkVR.DriverActive` on Windows; `flock` on Linux) held only during active VR sessions, and aborted `Provider::Init()` if `PLVR-0001` is rejected by SteamVR—preventing phantom devices and controller hijacking when using Steam Link.
  - Added `kPoseFlagDisconnected` + 1.5 s pose-staleness watchdog so HMD/controllers report `deviceIsConnected = false` and release standby immediately when streaming stops.
- **Hand & Finger Tracking (`hand_tracker_device.h`, `void_hand_renderer_d3d11.h`, `gltf_hand_mesh.h`):**
  - Enabled **Hand Tracking** (`Off`, `Controller Fingers Only`, and `Hands + Controllers (Auto)`) in the Streamer UI and SteamVR driver, using SteamVR's built-in `vr_glove` GPU-skinned PBR models (with procedural fallback) in the SteamVR void.
- **Display, Clamping & Stability Fixes (`OpticsCacheSync.cs`, `direct_mode.cpp`, `client_engine.cpp`, `BringUpStreamer.cs`):**
  - Passed actual `reqHeight` in `client_request.txt` so `DirectMode` clamps `vrcompositor` 1.5× oversizing to `reqHeight` (leaving Auto mode unclamped), and added optional `fovPaddingPct` over-render padding in `Hmd::GetProjectionRaw()`.
  - Tightened partial peripheral decode thresholds (`>= 75%` contiguous prefix, `num_pristine_bands = 2`) and widened `opaque_core_uv` by a 32×32 iDWT workgroup guard band to eliminate rare bottom-of-view black-block flashes.
  - Added a 4-pixel deadband to focus auto-resize in `BringUpStreamer` and removed invalid `VendorSpecificEvent(103)` log spam in `hmd_device.h`.

## 0.108

Quest Pro `XR_FB_space_warp` crash fix, `YCoCg` neutral-black decode-plane initialization, `ClientGpuGovernor` startup/post-resize grace windows, and Smooth-mode mid-session resize black-blink elimination.

- **Quest Pro `XR_FB_space_warp` Crash Fix (`xr_session.cpp`):**
  - Reset `proj_views_[i].next = nullptr` before populating projection views and immediately after `xrEndFrame()` returns so stack-local `XrCompositionLayerSpaceWarpInfoFB` never leaves a dangling pointer or creates a `pNext` self-cycle on subsequent SpaceWarp frames.
- **Full-Frame Blue Flash & Mid-Session Resize Black-Blink Fixes (`presenter.cpp`, `decode_worker.cpp`):**
  - Added `VK_IMAGE_USAGE_TRANSFER_DST_BIT` and `ClearDecodePlanesNeutral()` to clear newly allocated decode planes to neutral black (`Y = 0.0`, `Co/Cg = 0.5`) in `VK_IMAGE_LAYOUT_READ_ONLY_OPTIMAL`, preventing unwritten `YCoCg` planes from decoding as solid blue.
  - Added an RAII `ResizeBarrierGuard` in `DecodeWorker` to hold `resize_requested_` through the first post-resize decode and mailbox publish, while flushing stale pre-resize `queue_` entries and resetting `prime_hold_pending_` and `starved_single_streak_` so Smooth (`buf=1`) mode never renders or repeats a wiped slot.
- **`ClientGpuGovernor` Startup & Post-Resize Grace Windows (`StreamerScheduling.cs`, `BringUpStreamer.cs`):**
  - Added an `8.0 s` startup grace window and a `3.0 s` post-resize grace window (`NotifyResize`) so transient `waitPeriodRatio` spikes during session startup or foveated resizes do not collapse Focus resolution, plus faster `5.0 s` healthy-headroom Focus recovery.

## 0.107

Steam Frame Vulkan crash fix & automated CI validation, DecodeWorker thread confinement, eye-tracking/foveated quality & latency optimizations, swapchain guard-band fix, and non-blocking version mismatch warning.

- **Steam Frame Crash Fix, Diagnostics & Automated CI:**
  - Fixed a deterministic `SIGSEGV` in `Presenter::Init()` caused by `MakeShaderModule()` passing `4×` the SPIR-V byte size to `vkCreateShaderModule()` (`spv_data.inc` sizes are already in bytes), and added a one-shot `UNDEFINED → GENERAL` layout transition for unused motion-vector textures.
  - Added Linux glibc `backtrace()`/`backtrace_symbols_fd()` (`-rdynamic`) to `CrashSignalHandler`, sub-stage `LogSetStage` breadcrumbs in `Presenter::Init()`, `ControllerFamily::SteamFrame`, and lazy optical-flow gating when SpaceWarp is disabled.
  - Added an automated headless Steam Frame Vulkan validation suite (`vulkan_steam_frame_test.cpp`, `spirv-val` + Mesa Lavapipe + `VK_LAYER_KHRONOS_validation`) wired into GitHub CI and `scripts/test-linux-docker.ps1`.
  - Fixed Linux OpenSSL 3 parallel `AesGcm` contention in `SecureSession` (`ThreadLocal<AesGcm>`) and GCC 13 `<cmath>` include in `pyrowave_decoder.cpp` patch.
- **DecodeWorker Granite Thread Confinement & Multi-Layer Skip:**
  - Moved `InitCodec()`, `WarmupDecoders()`, and `ShutdownCodec()` onto the `DecodeWorker` thread via synchronous `on_start`/`on_stop` hooks (with `Presenter::DrainDecodeFencesForShutdown()` and `codec_thread_id_` guard) so 100% of `pyrowave_*` calls execute on one thread.
  - Added multi-layer Tier-1 `is_dup` skip detection in Windows/Linux drivers and `kMaxConsecutiveClientSkips = 45` skip-storm guard.
- **Eye-Tracking, Foveated Quality & Swapchain Guard-Band:**
  - Added 8-pixel `VkViewport`-expanded edge guard band + 4-frame `vkCmdClearAttachments` outer black wipe on Layer 0 and 8-pixel transparent guard band on Layer 1 to eliminate bottom-right white hairlines and stale resize edges.
  - Added sub-`256×256` dummy `L0` startup texture filtering in drivers and `GameEyeResolutionFilter`, `1.00×` source ceiling + `'MAX1'` `maxImageRect` plumbing, and threshold-triggered `Requested → Effective` UI cap badge.
  - Hardened peripheral stability, squint/blink gaze filtering, proportional single-jump `ClientGpuGovernor`, and distortion-preserving Focus byte split (`0.29 bpp` peripheral floor / `78%` max Focus).
- **Client–Streamer Version Mismatch Warning:**
  - Added non-blocking `PYROLINKVR_VERSION` comparison via capability-gated `'VER1'` handshake trailer and `Settings.streamer_version`, surfacing a 10-second amber VR HUD toast and lobby warning banner without blocking connections.

## 0.106

Direct USB 3 (`adb reverse`) transport, MSFS 2024 / OpenXR API layer hardening, haptics strength control, and Steam Frame UX/performance improvements.

- **Direct USB 3 (`adb reverse`) Transport & Bundled ADB:**
  - Added length-prefixed framed TCP transport over `127.0.0.1:40221` (`FramedTcpDatagramChannel`, `AdbReverseManager`) and Direct USB Speed Test (`SPD1`/`SPD2`/`SPDE` over framed TCP).
  - Bundled Android `platform-tools` (`adb.exe` + DLLs) in the Windows installer with `StopBundledAdb` to prevent `DeleteFile` error 5 during upgrades/uninstalls.
- **Haptics Strength Slider & Profile Reset/Switch Live-Tuning Fix:**
  - Added host-side `Haptics Strength` (`0%–200%`) slider under **Audio & System** (`BringUpStreamer.TryScaleHapticAmplitude`, `haptics <0..200>`).
  - Fixed profile switching and **Reset Default** to push live deltas to the headset while streaming.
- **MSFS 2024 & OpenXR API Layer Defensive Hardening:**
  - Guarded Windows D3D11 zero-copy import with CPU-upload fallback, bounded transient GPU encode fault recovery (5 consecutive frames), and mid-session swapchain churn eviction.
  - Preserved faulted `streamer.log` as `streamer.previous.log` in snapshots, enriched the 10-second silence watchdog, and added read-only Windows OpenXR implicit API layer diagnostics (`EnumerateEnabledOpenXrApiLayers`).
- **Steam Frame, Performance HUD & Codec Refactoring:**
  - Added Steam Frame `SteamVR/OpenXR : cv` detection, capacitive touch bindings, Linux controller battery & Wi-Fi telemetry, async `libpulse` audio, and expanded `LinuxLobbyUi` (Manual IP, Hz, Floor, Speed Test, Pairing modal).
  - Upgraded the in-VR Performance HUD (`presenter.cpp`) with smoothed auto-scaling latency sparkline, `P95`/`MAX`, `WAIT` stage, multi-Hz FPS thresholds, and 10 Hz redraw throttle.
  - Refactored `codec/PyrolinkVR.Codec` into modular files (`VulkanInterop.cs`, `GpuContext.cs`, `GpuPlane.cs`, `GpuCanvas.cs`, `CodecEncoder.cs`, `CodecDecoder.cs`, `CodecDevice.cs`).

## 0.105

Steam Frame launcher hardening, Vulkan 1.2 instance clamping, rotated log exports, and categorized codec patch management.

- **Steam Frame (`SteamRT4` ARM64) Launch & Compatibility:**
  - Added the `pyrolinkvr-frame.sh` launcher wrapper (`client-linux/pyrolinkvr-frame.sh`, staged at the zip root and referenced by `pyrolinkvr-frame.desktop`) to strip Steam non-Steam-app overrides (`LD_LIBRARY_PATH`, `MESA_GL_VERSION_OVERRIDE`, `MESA_GLSL_VERSION_OVERRIDE`), restore `+x` permissions after GUI `.zip` extraction, fall back to `/opt/steamvr/steamxr_linuxarm64.json` when no OpenXR runtime manifest is configured, and capture stdout/stderr to `~/.local/share/pyrolinkvr/console.log` (rotated to `console.previous.log`).
  - Clamped OpenXR Vulkan instance creation in `client-android/native/openxr/xr_session.cpp` to `VK_API_VERSION_1_2` within the runtime's supported `[min, max]` range and gated `is_vk12`/`is_vk13` feature checks against `std::min(phys_props.apiVersion, vk_app_info_.apiVersion)` for SteamVR/OpenXR compatibility on Turnip Mesa.
- **Steam Frame Log Rotation & Export:**
  - Added startup `client.log` → `client.previous.log` rotation in `client-linux/main.cpp` and per-line `fflush()` on Linux in `client-android/native/log.cpp` so crash and post-handshake disconnect logs are never lost or overwritten on relaunch.
  - Updated **Export Logs** (`client-linux/main.cpp`) to copy `client.previous.log`, `console.log`, and `console.previous.log` into `~/Downloads/` alongside `pyrolinkvr-client.log`, and to send a combined tail bundle (46 KB total, fitting inside `UploadLogFileToHost`'s 48 KB UDP `PLOG` cap) to the PC streamer in one click.
- **Codec Patch Restructure & CI Hygiene:**
  - Reorganized `codec/patches/` from flat numbered diffs into a categorized hierarchy (`build/`, `bitstream/`, `c-api/`, `decoder/`, `encoder/`, `disabled/`) governed by `codec/patches/series`, separated generated `shaders/slangmosh.hpp` into `codec/overlay/shaders/`, and added `scripts/codec-patches.ps1` (`-Verify`, `-Open`, `-Export`) wired into `scripts/check-vendor-integrity.ps1`.
  - Anchored `/build/` to the repository root in `.gitignore` so `codec/patches/build/linux-soname.patch` is always tracked across CI and release builds.

## 0.104

1:1 render resolution presets, SteamVR slider compensation, and Steam Frame fixes.

- **1:1 Render Resolution & Migration:**
  - Simplified VR lobby resolution presets to 1:1 target per-eye vertical heights (`Auto`, `2160p`, `2880p`, `3600p`, `5120p`) in `VrLobbyUi.kt` with a one-time legacy preference migration (`1920 → 2880`, `2400 → 3600`, `2880 → 4320`, `3414 → 5120`) in `VrActivity.kt`.
  - Raised the SteamVR driver `client_request.txt` height clamp from `4320` to `5600` (`vr_config.h`, `hmd_device.h`).
  - Added `steamvr.vrsettings` `supersampleScale` compensation and `Auto` (`0 0`) override reset in `OpticsCacheSync.cs`, plus SteamVR restart prompting on resolution changes in `HostSessionService.cs`.
- **SteamVR Dashboard Overlay & Single-Source-of-Truth Live Controls:**
  - Added a SteamVR bottom-tray dashboard icon and `1280×800` quick-control panel (`overlay/pyrolinkvr_overlay.cpp`, `SteamVrDashboardOverlayService.cs`, `SteamVrDashboardRenderer.cs`) styled to match PyrolinkVR's dark cyberpunk theme, using a persistent headless D3D11 texture on Windows (`SetOverlayTexture`) for zero-flash updates.
  - Added typed live-state APIs and `LiveStateChanged` synchronization in `HostSessionService.cs` (`SetBitrateMbps`, `SetHudOverlay`, `SetMotionReprojectionMode`, `DisconnectClient`) so the desktop UI and SteamVR dashboard overlay stay bidirectionally in sync.
  - Defaulted `ShowInSteamVrDashboard` to `true` in `GlobalStreamerSettingsStore.cs`.
- **Streamer UI Layout & Dropdown Fixes:**
  - Updated `MainWindow.axaml` and `App.axaml` (`1040×760` default, `StretchCombo`, 2-column Motion Reprojection + Reprojection Backend layout) so right-side dropdowns never clip or get overlapped by vertical scrollbars.
- **In-VR Performance HUD Upgrade:**
  - Upgraded the in-VR Performance HUD (`presenter.h`, `presenter.cpp`) to a `768×320` (2.4:1) chamfered cyberpunk layout with drop-shadowed typography, 3 metric cards (`FRAME RATE`, `BITRATE`, `LATENCY`), pipeline breakdown bars, `MOTION REPROJ` + `DROPS`, and a zero-allocation 60-sample (`15s`) latency sparkline.

## 0.103

Full **Valve Steam Frame** compatibility: native SteamOS ARM64 (`SteamRT4`) client, `XR_VALVE_frame_controller_interaction` bindings, and shared OpenXR/audio hardening.

- **Native Steam Frame (`SteamRT4` ARM64) client (`client-linux/`):**
  - Added a standalone native Linux VR client (`pyrolinkvr-frame`) sharing PyrolinkVR's Vulkan + OpenXR + PyroWave decode engine (`client-linux/CMakeLists.txt`, `scripts/build-client-frame.sh`, and `steamframe-arm64` CI job in `.github/workflows/ci.yml`).
  - Added Linux platform shims: `libpulse-simple` stereo playback and mic capture (`audio_player_linux.cpp`, `audio_capturer_linux.cpp`), `/run/deckardcharger` battery & XDG path helpers (`platform_linux.cpp`), POSIX UDP `40210` LAN discovery (`lan_discovery.cpp`), `$XDG_CONFIG_HOME/pyrolinkvr/settings.ini` persistence (`linux_settings.cpp`), and a native `1280×800` RGBA8 VR lobby UI (`linux_lobby_ui.cpp`) with direct `~/Downloads` + `PLOG`/`PLOK` PC log upload.
- **Shared OpenXR & Steam Frame hardware fixes:**
  - Added `/interaction_profiles/valve/frame_controller_valve` OpenXR bindings in `xr_input.cpp` (with Oculus Touch fallback preserved) and `XR_TYPE_EVENT_DATA_INTERACTION_PROFILE_CHANGED` re-querying in `xr_session.cpp`.
  - Added Linux devicetree/DRM `2*<W>x<H>` panel resolution probing in `device_traits.cpp`, disabled `XR_META_foveation_eye_tracked` on Steam Frame in favor of `XR_EXT_eye_gaze_interaction`, and made `AudioCapturer::Start()` non-fatal in `client_engine.cpp`.

## 0.102

Steam Frame (`Valve Lepton`) FDM crash fix, native crash breadcrumbs, and direct VR-to-PC log upload.

- **Steam Frame (`Valve Lepton`) crash fix:**
  - Gated `has_nonsub_fdm_` on `traits_.allow_fdm_foveation` in `xr_session.cpp` so `SteamFrame` (`allow_fdm_foveation=false`) never enables `VK_EXT_fragment_density_map` or creates a non-subsampled FDM render pass in `Presenter::Init()`.
- **Crash diagnostics & VR-to-PC log upload:**
  - Added async-signal-safe `SIGSEGV`/`SIGABRT`/`SIGBUS`/`SIGFPE`/`SIGILL` crash handlers, `LogSetStage()` breadcrumbs, and `LogFlush()` calls across `InitStreamingPipeline()`, `InitCodec()`, and `AudioCapturer::Start()` (`log.h`, `log.cpp`, `client_engine.cpp`).
  - Updated `0023-log-device-create-errors.patch` (`pyrowave_c.cpp`) to mirror `[Granite]` logs into `PYROWAVE_LOG_FILE` (`client.log`).
  - Added chunked `PLOG`/`PLOK` UDP `40221` headset log upload when clicking **EXPORT LOG** in the VR lobby (`client_jni.cpp`, `NativeBridge.kt`, `VrActivity.kt`, `BringUpHandshake.cs`), saving uploaded headset logs to `%LOCALAPPDATA%\PyrolinkVR\logs\client-upload-yyyyMMdd-HHmmss.log` on the PC.

## 0.101

Quest Pro (`Adreno 650` / Vulkan 1.1) `InitCodec (-5)` fix and Granite/Vulkan diagnostic logging.

- **Quest Pro Vulkan 1.1 `InitCodec` fix:**
  - Enabled `VK_KHR_create_renderpass2`, `VK_KHR_multiview`, `VK_KHR_maintenance2`, `VK_KHR_image_format_list`, and `VK_KHR_16bit_storage` in `vk_device_info_.ppEnabledExtensionNames` when running on Vulkan `< 1.2` in `xr_session.cpp`, satisfying Granite's hard Vulkan 1.1 device-wrapping requirements.
  - Preserved all supported `VkPhysicalDevice16BitStorageFeatures` fields and `shaderInt8` alongside `shaderFloat16` in `vk_fp16_int8_features_`.
- **Codec & Vulkan diagnostics:**
  - Added `0023-log-device-create-errors.patch` (`pyrowave_c.cpp`) to forward Granite `[ERROR]`/`[WARN]` logs (and decoder init `[INFO]`) to Android `logcat` (`PyrolinkClient`) and desktop `stderr` instead of swallowing them in `&null_logger`.
  - Added Vulkan 1.1 extension availability, `vk_device_info` extension list, and `InitCodec` failure logging in `xr_session.cpp` and `client_engine.cpp`.

## 0.100

Quest Pro (`Adreno 650` / Vulkan 1.1) compatibility, network latency & bandwidth optimizations, and reconnect security hardening.

- **Quest Pro (`Adreno 650` / Vulkan `1.1.295`) compatibility:**
  - Branched OpenXR Vulkan feature queries and `pNext` device-creation chains cleanly for Vulkan 1.1 vs. 1.2/1.3 in `xr_session.cpp`, enabling KHR/EXT device extensions (`VK_KHR_driver_properties`, `VK_KHR_shader_float16_int8`, `VK_KHR_timeline_semaphore`, `VK_KHR_synchronization2`, `VK_EXT_subgroup_size_control`) and never forcing unsupported `storageBuffer8BitAccess=1`.
  - Added `vkWaitSemaphoresKHR` fallback in `presenter.cpp` for Vulkan 1.1 timeline semaphores, added optional `oculus.software.eye_tracking` and `oculus.software.face_tracking` manifest features, and fixed `ClientEngine::EngineMainLoop` + `VrActivity` startup failure handling so fatal init errors toast and exit immediately instead of hanging in a black void.
  - Added `0022-fix-linear-payload-fallback.patch` in `pyrowave_decoder.cpp` to validate 4K linear-texture `rowPitch`, reset `payload_data` on fallback to avoid null buffer-view `SIGSEGV`, and support `PYROWAVE_DISABLE_LINEAR_PAYLOAD=1`.
- **Network latency & bandwidth optimizations:**
  - **Focus-Only ULP FEC:** Keeps `5:1` burst FEC on focus views (`2, 3`) while running peripheral views (`0, 1`) parity-free during isolated-loss intervals (`10:1` base), cutting FEC wire overhead by ~70% and raising payload headroom.
  - **Burst-Coalesced Micro-Pacing:** Coalesces paced peripheral sends in `PacedUdpSender` into 4–8 packet A-MPDU/USO-friendly micro-bursts.
  - **Coalesced Tracking + Face/Eye Uplink (`PLTK`):** Packs `PoseFrame` + `360 B` `PLFE` into a single `Channel.Tracking` datagram within `kSafePayloadSize`, halving uplink Wi-Fi TXOPs while remaining backward-compatible.
- **Security & stability:**
  - Enforced `IDN1` identity verification + `PairingStore` approval on active-stream reconnects (`ResumeClient`) in `HostSessionService.cs` and preserved `CompositorFilter`, `ClientLumaSharpen`, and `SmoothJitterBuffer` flags across reconnects.
  - Added safe `NativeBridge.setTurnOffAnimation` wrapper, updated `current_refresh_hz_` on `XR_TYPE_EVENT_DATA_DISPLAY_REFRESH_RATE_CHANGED_FB`, and skipped unused offscreen Vortex target allocation in black-void mode.

## 0.99

Motion Reprojection (`REPR`), Steam Frame (`Valve Lepton`) compatibility, in-VR pairing prompt, and black-void lobby mode.

- **Motion Reprojection (`REPR`), Optical Flow & Shimmering Reduction:**
  - Added live **Motion Reprojection** (defaulting to `Auto`, with `Off / Auto / Always On`) and **Reprojection Backend** (`Auto / OpenXR SpaceWarp / Optical Flow / Half-Rate Lock`) controls in the streamer GUI, using the encrypted `REPR` control packet and `HalfRateCadenceController` with a `1.4×` per-frame byte cap and `±3%` per-frame bit-budget hysteresis.
  - Added a 2-level coarse-to-fine Vulkan compute optical-flow pass (`optical_flow.comp`, ±36 px peripheral search, confidence-in-alpha) with double-buffered motion-vector textures, accumulated warp across consecutive repeats, and proper focus-layer UV mapping in `yuv2rgb.frag`.
  - Decoupled peripheral downscale quality from `gameMs`, scaled eye-tracked saccade lead with actual game/half-rate frame cadence, locked a clean 1-vsync hold on intentional half-rate repeat vsyncs (eliminating partial-periphery flashing and focus/periphery split-pose misalignment), and suppressed false link-repeat penalties on expected half-rate intermediate frames.
- **Steam Frame (`Valve Lepton`) compatibility & connection diagnostics:**
  - Clamped out-of-range runtime refresh rates (such as `24 Hz`) to valid VR bounds (`59–145 Hz`) on both the Android client and PC streamer so SteamVR's optics cache and stream cadence are never poisoned.
  - Added first-class `SteamFrame` / `Valve Lepton` device traits (`device_traits.cpp`) and automatic profile matching (`HeadsetProfileStore`), fixed reconnect endpoint tracking in `BringUpStreamer.ResumeClient`, and surfaced actionable `No video packets received (check PC firewall)` / `pose none` diagnostics.
- **In-VR UX & Performance HUD:**
  - Added an in-VR **"PAIRING REQUIRED — Accept Pairing on Your PC"** prompt (`RolePairingPending`) so headset users see when the PC streamer is waiting for pairing approval.
  - Added **`M-REPR`** mode and active status (`OFF`, `AUTO:OFF`, `AUTO:ON`, `ON`) to the in-VR performance HUD.
  - Added a persistent **`ANIMATION: ON / OFF`** toggle in the VR lobby footer to replace the Vortex tunnel, ambient audio, and transition flash with a clean black void while keeping live stream audio intact.

## 0.98

Skip-frame coding for duplicate compositor slots, plus skip-frame and entropy-coder measurement.

- **Skip-frame coding for duplicate slots:**
  - The SteamVR driver (`DirectMode::Present`) now sets `kFrameFlagDuplicate` when `vrcompositor` re-presents identical single-layer eye textures, bounds, and pose with no overlay active.
  - When negotiated via `DEV1` capability bit 0 (`ClientCapSkipFrames`) and view extents/chroma/eye-tracked focus crop rects are unchanged, the streamer skips GPU encode and packetize entirely and sends 4 header-only skip datagrams (~192 B total vs ~700 KB, capped at 30 consecutive skips before a refresh).
  - The Android client honors all-4-skip frames by reusing its last decoded slot with 0 ms GPU decode and excluding skip frames from `phase_err`/`lead`/ABR timing so arrival consistency stays flat.
- **Diagnostics (no behavior change) — skip-frame & entropy-coder measurement:**
  - Added `debug skip:` streamer log line counting duplicate compositor re-publish slots per second/session, their wire-byte share, and max duplicate run length.
  - Added read-only `BitstreamAccount` parser reporting byte breakdown (headers, code words, QScale, raw bitplanes, signs, padding), per-bitplane byte entropy, ballot and code-word+QScale entropy, and estimated savings of per-sub-block adaptive coding (significance bitmap + Elias-gamma / Rice-1 with raw fallback). Emitted as `debug codec:` lines every ~8 s at debug log level (sampled off the frame path) and via `PyrolinkVR.Codec.Bench --bitstream`.

## 0.97

ABR PC-stall gating and DX12/OpenXR game-timing accuracy.

- **ABR PC-stall gating & fast recovery:**
  - Uncapped `_smoothedPcWorkMs` (up to `500 ms` with faster downward decay) and extended PC-stall cooldown detection to `poseAgeCapMs > 2× period`, preventing heavy DX12/OpenXR frame render times and level-load hitches from leaking into Wi-Fi `qDelay` and triggering false bitrate cuts on clean 6 GHz links.
  - Gated uncorroborated zero-loss `queueDelay` cuts during PC stalls, stopped `repeatedCutsInWindow` from trapping `_learnedCeilingBps` on zero-loss low-airtime links, and sped up high-headroom `RateController` recovery.
- **Accurate DX12/OpenXR game timing:**
  - Added `ResolveEffectiveGameMs` so DX12/OpenXR hook mods that report only a tiny D3D11 submit-shim GPU time fall back to `poseToSubMs` when multi-frame stalled, surfacing the true game frame cadence in telemetry and the HUD.

## 0.96

Low-latency Wi-Fi resilience, deadline partial decode, session log bundles, passive Wi-Fi radio-link instrumentation, and new headset profiles.

- **Band-progressive delivery, Focus L/R interleaving & deadline partial decode ("softer frame instead of reproject"):**
  - The streamer now interleaves Focus L+R round-robin in one unpaced batch and interleaves both peripheral eyes' coarse LL bands (`band 0`, capped at 12 datagrams total) unpaced immediately behind Focus, followed by interleaved `L/R` coarse-to-mid bands up to 30% of each eye before finishing Periph L (preserving Android Stage 1b overlapped GPU pre-decode) and Periph R.
  - When a Wi-Fi stall delays arrival past the display deadline (especially in **Low Lat** `buf=0` mode), the Android client flushes gap-free coarse peripheral prefixes (`>= 10%`, `min_ratio=0.02`) — or gap-free Focus prefixes (`>= 35%`, `min_ratio=0.05`, Low-Lat only) — trimmed cleanly to complete 8-byte PyroWave block boundaries, or presents **fresh Focus over the previous frame's Periphery** with per-layer OpenXR time-warp poses (`SetPeriphLayerPose`, capped at 2 consecutive frames, cleared on recenter) so the stale periphery stays geometrically exact under head rotation.
  - Widened post-wake grace on high-slack runtimes (`up to 0.68× period / 9.0 ms`, plus wake-1 eligibility when `buf >= 1`), immediately escalates the RF-burst arrival lead cushion (`0.25× period`, ceiling `0.65× period`) on the first link-caused repeat, tightened Low-Lat `buf=1` release (`~4 s` clean + `~3 s` gap-free, or `~12 s` probe) while suppressing `buf=1` engagement during `> 2.5× period` PC stalls/wind-downs, clamped streamer `pcWork` to `<= 2.5× period`, suppressed teardown-silence repeat counting (`vid_age > 150 ms`), and added live **Link / PC / Load** reprojection cause breakdown to both client logs and the VR performance HUD.
- **Adaptive feedback cadence, tiered MTU probing & honest network latency telemetry:**
  - Client feedback intervals tighten dynamically from `100 ms` steady-state to `50 ms` on moderate phase drift and `33 ms` on repeats, burst loss, or large phase excursions; the 2 Hz ping probe fires preferentially inside the post-frame idle window (`<= 2.5 ms` after frame completion) and defers ping-floor seeding past the first `2 s` of streaming so the HUD `NETWORK` reading reflects unloaded path RTT instead of startup burst queueing; and the streamer's mild AP queue-delay pacing threshold lowered from `8 ms` to `4 ms` to keep busy Wi-Fi AP queues shallower.
  - Upgraded LAN MTU probing to a tiered sequence (`2× 1472 B → 2× 1436 B → alternate` unpadded fallback), eliminating single-packet-loss flakiness while automatically unlocking `1436 B` video payloads on both 1500 B Ethernet and sub-1500 PPPoE/WDS links.
- **Windows MMCSS & bounded UDP Segmentation Offload (USO):** added scoped Windows MMCSS (`AvSetMmThreadCharacteristicsW("Pro Audio")`) on the UDP pacer and WASAPI loopback capture threads, plus bounded `WSASendMsg` + `UDP_SEND_MSG_SIZE` batch coalescing (up to 8 segments per call to avoid Wi-Fi AP micro-bursts) on contiguous equal-length datagram runs with automatic fallback when unsupported by the OS/NIC driver.
- **Session log bundles & passive Wi-Fi radio-link instrumentation:**
  - Automatically collects one folder per streaming session containing `streamer.log`, `pyrolinkvr-client.log.txt` (pulled over the control channel with credit-paced chunking and clean session-sequence resets so manual SteamVR exits never trigger premature auto-reconnect), `vrserver.txt`, and `manifest.txt`/`session.json`, with optional PII redaction, retention limits, on-demand "Capture Now" snapshots, one-click zip export, and a neatened **Streamer Logs** UI.
  - Added passive 2 Hz Android Wi-Fi telemetry (`debug wifi:` per 180-frame window + immediate `wifi event:` fade/roam/rate-drop lines) reporting RSSI min/max/last, frequency & band (`6G`/`5G`/`2.4G`), PHY link/rx/tx rates, and period-scaled 4-bucket packet-gap counts (`>= 4 ms`, `>= 0.58p`, `>= 0.72p`, `>= p`), plus reported headset `fovL` degrees in `streamer.log`.
- **New built-in headset profiles:** added distributed default profiles and automatic device detection in `headset-profiles.default.json` for **Pico Space Pro** (`PicoSpacePro`), **Samsung Galaxy XR** (`SamsungGalaxyXR`), and **Valve Steam Frame** (`SteamFrame`).
- **Session log bundles:** the streamer now writes one folder per streaming session under `%LOCALAPPDATA%\PyrolinkVR\logs\sessions\`, holding the streamer log, the SteamVR log and the headset's own log for that session, so a bug report is a single attachment instead of a scavenger hunt across three machines.
  - The headset's log is pulled over the wire on a new `LOGR`/`CLOG`/`CLAK` control exchange, chunked at 1200 B and paced at one chunk per millisecond so the upload does not disturb the tracking uplink. It is requested before `BYE`, because the client handles `BYE` first and returns.
  - `streamer.log` is sliced by a session marker rather than a byte offset, so it survives the 10 MB rollover; `vrserver.txt` is sliced by the session's timestamp range, because SteamVR's log is shared and unbounded.
  - **Capture Now** on the Logs tab (and **Collect logs...** in the tray menu) writes a snapshot mid-session without stopping the stream. Snapshots and final bundles share one retention pool (20 folders / 200 MB), pruned by timestamp.
  - Redaction is on by default: user names, Steam IDs, MAC addresses and IP addresses are replaced before anything is written. Bundles can be zipped on demand, and **Copy Summary** puts the manifest on the clipboard.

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