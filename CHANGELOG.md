# Changelog

All notable changes to PyrolinkVR are documented in this file. Tagged releases are also
published as [GitHub Releases](https://github.com/system-vr/PyrolinkVR/releases), which
carry the full auto-generated change lists; the entries below are the curated highlights.

## 0.133

Fixed the focus region rectangle becoming visible when raising the headset's OS Contrast slider.

- **Headset OS Contrast Compatibility:** Switched the high-resolution OpenXR focus layer (and matching single-layer Hybrid overlay blend) to straight (unpremultiplied) alpha so headset compositors apply their OS Contrast adjustment to full-strength colors before alpha blending, eliminating the visible focus rectangle while preserving full 2-layer focus resolution.

## 0.132

Fixed Hybrid mode peripheral video corruption after severe Wi-Fi packet loss.

- **Automatic Hybrid Peripheral Recovery:** Added exact frame sequence tracking for Hybrid peripheral video so that even if an entire frame is lost over Wi-Fi (or arrives out of order), the headset immediately detects the gap, flushes the decoder, and requests a fresh keyframe instead of showing corrupted artifacts until opening the menu.
- **More Reliable Recovery Signaling:** Sent redundant keyframe requests over UDP during packet-loss bursts, ensured timed-out peripheral frames cleanly trigger keyframe recovery, avoided unnecessary extra keyframe resets on refresh-rate-only encoder updates, and safely drained in-flight GPU work when recovering from an async encode error.

## 0.131

Dynamic headset refresh-rate discovery up to 240 Hz, instant clean disconnects, true fixed-bitrate mode, and CI/build warning cleanups.

- **Dynamic Refresh Rates & 240 Hz Support:** The in-headset lobby on Android and Steam Frame now automatically detects and lists each headset's actual supported panel refresh rates (with a compact two-row layout when many rates are available), and the desktop app, SteamVR driver, and encoder budgets now support targets up to **240 Hz**.
- **Instant Clean Disconnects:** Headsets now notify the PC streamer immediately when disconnecting cleanly, so the desktop app returns to waiting for a headset right away instead of waiting for a connection timeout.
- **True Fixed Bitrate Mode:** Turning **Adaptive Bitrate (ABR)** to **Fixed** now also disables motion-based bitrate trims, keeping your stream pinned at the exact configured bitrate ceiling.
- **Build, CI & Compatibility Polish:** Upgraded GitHub Actions workflows to Node 24, added CMake 4.x compatibility for the native codec build, updated the Android build script to automatically pick the newest installed SDK Build-Tools, and cleared compiler and deprecation warnings across C#, Kotlin, and the Windows/Linux SteamVR driver.
- **Steam Frame & Linux Reliability Fixes:** Fixed the right-hand Menu button in SteamVR, made the in-VR pairing dialog responsive with a working **Cancel** button, ensured clicking **Stop** in Steam exits cleanly and notifies the PC, fixed Wi-Fi 6E/7 link-speed reporting and headset battery detection, eliminated unnecessary Speed Test UI redraws and background Wi-Fi scan-guard retries on wired links, made hardware video decoder recovery safer, and respected resolution caps on Linux hosts.
- **Live Codec & Refresh-Rate Stability:** Kept hardware encoder rate control accurate when a headset changes refresh rate mid-session, ensured Steam Frame cleanly falls back to PyroWave when the PC GPU lacks HEVC encoding, and fixed a state bug that could keep old session settings stuck after a live codec switch.

## 0.130

Major dark-scene and focus-blending visual improvements, full Hybrid mode latency/Wi-Fi resilience upgrades, and desktop tray and installer polish.

- **Smoother Focus Blending & Micro-OLED Dark Scenes:** Replaced the sharp rectangular focus border with a smooth elliptical radial feather across both Hybrid and PyroWave modes so the focus boundary blends naturally instead of showing hard edges or corners. Fixed dark-scene black-level mismatches on micro-OLED headsets (including full-range color handling for AMD and Intel GPUs, disabling dither on native 1:1 focus crops, exact sRGB-to-linear conversion, and dark-void line preservation in Hybrid mode).
- **Hybrid Mode Wi-Fi Resilience & Latency:** Added adaptive forward error correction (FEC) for Hybrid peripheral video and single-stream hardware codecs to prevent stutters on lossy Wi-Fi, pipelined Hybrid encoding with duplicate-frame skipping to lower PC latency and jitter, and reordered headset decoding so Focus starts decoding ahead of periphery.
- **Hybrid Mode Visual & Feature Parity:** Brought Hybrid mode up to parity with PyroWave with 1:1 pixel-aligned focus cropping, dynamic foveal quality weighting, saccade and blink bitrate suppression, GPU overload fallbacks, live Conditional Replenishment toggling, YCoCg focus color support, and static outer-lens masking to save peripheral bitrate (aligned to the new elliptical focus feather on fixed-foveated headsets).
- **Faster Hybrid Startup & Cleaner Session Stats:** Hybrid mode now initializes the headset decoder at the exact target peripheral resolution upfront (eliminating startup stutter and dropped frames), skips allocating unused video memory for a second peripheral view, and resets frame counters cleanly after reconnects or live codec switches.
- **Desktop Tray, Pairing & Installer Improvements:** The desktop app now surfaces automatically from the system tray when a headset pairing request or SteamVR restart prompt arrives, the Windows installer leaves external ADB servers untouched, and driver installation preserves existing OpenXR layer entries cleanly.

## 0.129

Added live companion status reporting on both PC and headset, and prevented wireless ADB devices from accidentally triggering Direct USB tunneling.

- **Companion Status Reporting:** Both the PC streamer and the Android headset app now write lightweight, live status files (`status.json`) so external launchers and companion tools can track connection state, transport type, frame/bitrate stats, and confirm when the first video frame is presented without scraping logs.
- **USB-Only ADB Tunneling:** Filtered out wireless ADB connections (IP/port, mDNS wireless debugging) and emulators when setting up Direct USB port forwarding, ensuring USB tunneling only activates for physically attached headsets.

## 0.128

Broad reliability, audio, capture, security, and installer improvements across Windows, Linux / Steam Frame, and Android headsets.

- **Audio Stability & Recovery:** Major improvements to Windows audio loopback capture, Android playback, and Linux / Steam Frame audio capture and playback for cleaner, more reliable sound and microphone routing across device changes and reconnects.
- **Capture & Hardware Encoding:** Hardened desktop and VR frame capture (including DXGI, X11, and Wayland portal capture), SteamVR Direct Mode blitting on D3D11 and Vulkan, and hardware encoding across AMD AMF and general GPU encoders.
- **Headset Decoding & Connectivity:** Improved LAN discovery, encrypted USB/TCP and UDP transport stability, Steam Frame hardware video decoding, decode worker shutdown/safety, and Android client logging and lifecycle handling.
- **Security & Pairing:** Strengthened session encryption, key handling, and device pairing persistence across reconnects.
- **SteamVR Dashboard, Tray & Installer:** Refined the SteamVR dashboard overlay, desktop tray controls, Windows/Linux driver installation scripts, USB headset installer, and Windows setup wizard, plus updated default headset profiles and expanded automated test coverage.

## 0.127

Improved eye and face tracking reliability across headsets, automatic decoder and cold-start recovery, per-headset SteamVR tracking separation, and cleaner GPU resource management.

- **Eye & Face Tracking Permissions:** Automatically requests runtime eye and face tracking permissions on supported headsets (including Meta Quest Pro, Pico, and Android XR) and retries initializing trackers as soon as permissions are granted and the headset regains focus.
- **More Reliable PC Eye & Face Passthrough:** Improved the OpenXR layer to detect when PyrolinkVR is actively streaming, release stale tracking connections cleanly after a session ends, automatically clean up stale Windows layer registrations, and avoid interfering with background apps when idle.
- **Automatic Hardware Decoder & Startup Recovery:** Added rate-limited automatic recovery for transient Android hardware decoder errors (up to 3 recoveries per minute with cooldown) and seamless client reconnect when recycling capture or encoding after a zero-video cold start.
- **Per-Headset Tracking Universe Separation:** Derived a separate SteamVR tracking universe ID per headset model so floor height and chaperone offsets saved for one headset never affect another.
- **SteamVR Shared Texture Cleanup:** Periodically prunes idle cached shared textures (and caps the cache size) during long VR sessions to prevent unbounded GPU memory growth.

## 0.126

Lobby visual polish, smoother refresh-rate handling, and ongoing hardware encoding and stability improvements.

- **Lobby & Vortex Visuals:** Refined the animated vortex background and lobby interface across both Android headsets and Linux / Steam Frame.
- **Refresh Rate & Session Handling:** Improved headset refresh-rate and performance tier management during active VR sessions.
- **Hardware Encoding & Reliability:** Updated PC hardware encoding, GPU device handling, and fault recovery with expanded automated tests.

## 0.125

Live quality readings inside the headset Performance Overlay HUD, updated eye-tracked headset defaults, and refinements to the lobby, decoders, and USB installer.

- **In-Headset Quality Readings:** Added a color-coded **QUALITY** card to the in-headset Performance Overlay HUD showing live Focus and Peripheral quality (dB) matching the desktop dashboard's thresholds.
- **Eye-Tracked Headset Defaults:** Updated all eye-tracked headset profiles (Play For Dream MR, Quest Pro, Pico Space Pro, Samsung Galaxy XR, and Steam Frame) to default to **4:4:4 Focus Color** on and **CDF 9/7** off.
- **Lobby, Decoders & Installer Polish:** Refined the Android and Linux lobby and speed-test interfaces, updated PC hardware encoding alongside Android and Steam Frame video decoding, and improved the USB headset installer with expanded test coverage.

## 0.124

Refinements to the USB headset installer, Android client build scripts, and Windows installer.

- **Installer & Build Polish:** Improved reliability of the bundled USB headset installer and its desktop UI integration, along with updates to the Android client build scripts and Windows installer.

## 0.123

Refinements to live session health monitoring, post-session log analysis, and optics cache synchronization.

- **Health Monitoring & Diagnostics:** Improved live session health checks and post-session bundle analysis so issues are detected and summarized more accurately.
- **Optics Sync & Streamer Integration:** Refined optics synchronization between the headset and SteamVR and its dashboard integration.

## 0.122

Added built-in USB headset installation helpers for Android headsets and Steam Frame, plus refinements to Hybrid rendering and video decoding.

- **Easy Headset Installation:** Added a bundled USB/ADB installer for Android headsets (accessible from the desktop app and tray) and a dedicated install helper script for Steam Frame.
- **Hybrid Rendering & Decoding Refinements:** Improved Android OpenXR session handling, video decoding stability, color/shader presentation, and PC color conversion for Hybrid mode.

## 0.121

**Hybrid Foveated Mode (10-bit HEVC Periphery + PyroWave Focus)** — the new default codec across Android and Steam Frame headsets, combining a crisp wavelet focus area with an efficient 10-bit HEVC full-FOV periphery running in parallel on separate silicon.

- **Hybrid Foveated Mode:**
  - Encodes the full-FOV periphery as a single packed stereo **10-bit HEVC** stream while encoding the eye-tracked focus tiles with **PyroWave** in parallel — running on separate hardware engines on both the PC (NVIDIA NVENC, AMD AMF, or Intel MFT + Vulkan compute) and the headset (dedicated video decoder + GPU compute).
  - Keeps the full-FOV periphery unwarped so fast eye saccades never disturb motion vectors, and supports **4:4:4 Focus Color**, **CDF 9/7**, **Conditional Replenishment**, and the live **Focus Quality Ceiling** slider.
  - Sends the HEVC periphery first so headset hardware decoding overlaps with focus arrival, and presents it in a single direct 10-bit pass for cleaner gradients and lower latency.
  - Automatically scales peripheral resolution ceilings by headset tier and refresh rate (up to 4.8 MP on XR2 Gen 1, 8.5 MP on Quest 3 / XR2 Gen 2, and 9.6 MP on XR2+ Gen 2) and balances bitrate dynamically between periphery and focus.
  - Recovers focus packet loss independently without stalling or resetting the HEVC periphery, and automatically falls back to pure PyroWave on older headset clients or PCs without hardware HEVC.
- **Simplified Codec UI & Recalibrated Profiles:**
  - Streamlined **Advanced → Video Codec** to **PyroWave** and **Hybrid (Default)** with live switching.
  - Recalibrated all 14 built-in headset profiles to take advantage of Hybrid mode's 22–50% bitrate savings, and enabled Direct AMD AMF support in Windows release builds.
- **Steam Frame Linux Support & Wi-Fi Scan Guard:**
  - Added native hardware HEVC decoding with zero-copy DMA-BUF presentation on Steam Frame (`iris_driver`) for Hybrid mode.
  - Improved the SteamOS Wi-Fi scan guard to detect wired Ethernet links (skipping Wi-Fi locking when wired) and lock wireless interfaces only during active streaming.

## 0.120

Live link and codec toggles, opt-in release update notifications, one-click support reports, automatic encryption key rotation, smarter congestion handling, and accurate wide-FOV resolution presets.

- **Live Link & Codec Toggles:** Added live switches (in both the dashboard and console) for **Adaptive Bitrate**, **GPU Overload Protection**, and **Peripheral Conditional Replenishment**, saved per headset profile.
- **Update Notifications:** Added an opt-in weekly check for new GitHub Releases (never auto-downloads), with a dismissible banner and a **Check Now** button in the Advanced tab.
- **One-Click Support Reports:** Added **Report Issue / Share / Copy** buttons that generate a clipboard diagnostic summary (including GPU, resolutions, color space, and codec details) alongside the redacted session log zip.
- **Improved Wi-Fi Speed Test:** Reworked the speed test into a tier-scoring benchmark (12 s default, up to 2000 Mbps) for more consistent link capacity readings.
- **Stronger Session Security & Loss Handling:**
  - Added automatic bidirectional encryption key rotation so long sessions never exhaust the nonce space, while gracefully handling reordered UDP packets.
  - Adaptive bitrate now cuts on sustained packet loss even when queueing delay stays low, and fixes ensure degraded peripheral resolution is always applied to the encoder.
- **Accurate Wide-FOV Resolutions:** Removed the constant-pixel-area shrink for wide-FOV headsets so selecting a height preset now renders at the exact height you chose (scaled proportionally only if exceeding the maximum texture width), and updated lobby preset labels to show real megapixels for your headset's aspect ratio.
- **Simpler Codec Build & Installer:** Cleaned up an unused decoder patch and removed the extra "Install SteamVR driver?" wizard step so the driver is always registered automatically on Windows.

## 0.119

Major codec efficiency and visual quality upgrades, lower end-to-end latency, smoother Quest 3 Wi-Fi buffering, and external Lighthouse controller haptics scaling.

- **Codec Efficiency & Smart Bitrate Allocation:**
  - Zeroed hidden focus-overlap regions and invisible outer lens corners to save bits for visible detail.
  - Enabled gentle outer-periphery Conditional Replenishment by default to hold extra bitrate for the focus region without reducing stationary sharpness.
  - Improved `LogQuant + Compact1` quantization precision and parallel header decoding, softened RDO deadzones to reduce flat-surface stepping, and exempted the coarsest luminance band from quality-ceiling caps.
  - Added physiological saccadic suppression shifting, briefly relaxing focus bitrate during rapid eye movements and blinks while snapping back immediately on landing, and raised the cap on transferring unused focus headroom to the periphery (45% → 65%).
- **Visual Quality Upgrades:**
  - Gated OLED anti-banding dithering at pure black so dark scenes stay true black without faint pixel noise, and aligned chroma midpoints between PC and headset for cleaner neutral greys.
  - Added dithering before 8-bit sRGB conversion and upgraded multi-stage peripheral downscaling to 10-bit intermediate precision (when supported) to eliminate banding in skies and shadows.
- **Lower Latency & Smoother Buffering:**
  - Replaced CPU-blocking frame waits with GPU-side synchronization and deferred non-critical background work until after frame submission.
  - Improved wired USB/Ethernet peripheral ordering so decoding overlaps better with transfer, added a faster direct-copy path for 1:1 textures, and tightened arrival lead targets.
  - Fixed false buffering shifts in Smooth mode on 90 Hz headsets like Quest 3.
- **Lighthouse Controller Haptics & Thumb Fix:**
  - Live **Haptics Strength (0–200%)** now applies to external Lighthouse controllers in **Lighthouse + Camera Fingers** mode.
  - Fixed left-hand thumb twisting in **Lighthouse + Camera Fingers** mode for symmetric left/right hand poses.

## 0.118

Color precision fix for CDF 9/7 focus mode and improved dashboard tooltips.

- **CDF 9/7 Precision Fix:** Switched inverse wavelet lifting to full 32-bit precision to eliminate subtle brightness drift when using **CDF 9/7** focus encoding.
- **Tooltip Polish:** Added and expanded descriptive tooltips across the Streamer UI and ensured the **Smoothness (Jitter Buffer)** tooltip restores properly after disconnecting wired USB/Ethernet.

## 0.117

**LogQuant + Compact1** parallel bitstream, Conditional Replenishment, wired Ethernet Framed TCP, reconnect self-healing, expanded **41–60 dB** Focus Quality Ceiling, and a simplified Streamer UI with an **Advanced** tab and live **QUALITY** card.

- **LogQuant + Compact1 Bitstream:** Enabled the new parallel packing format with automatic handshake negotiation and ~10% faster decoding on Quest 3, verified with PC GPU round-trip tests.
- **Conditional Replenishment:** Added an opt-in encoder-side static-block attenuation pass (compatible with all decoders) to save bitrate on unchanged background areas.
- **Ethernet 48 KB Framed TCP & Self-Healing:** Added wired Ethernet Framed TCP transport with automatic Wired UDP fallback and Windows firewall rules, plus stronger reconnect recovery across tracking, audio, and partial-frame drops.
- **Quest 3 90 Hz Governor Tuning:** Recalibrated GPU overload protection thresholds so locked 90 Hz headsets are not falsely downscaled.
- **Expanded Focus Quality Ceiling:** Widened the slider from `41.0–48.5 dB` to **`41.0–60.0 dB`** (`60.0` = Max / Uncapped) with clearer tier labels (`Periph Boost`, `Balanced`, `High`, `Near-Lossless`, `Max · Uncapped`). Eye-tracked headsets now default to **52.0 dB (High)** while non-eye-tracked headsets stay on **46.5 dB (Balanced)**.
- **Simplified Streamer UI & Live Quality Telemetry:** Reorganized the dashboard into 4 tabs (**Visuals**, **Audio & Input**, **Advanced**, **Logs**) with a **Modified** indicator and profile-aware **Reset Advanced** button, and expanded the top telemetry bar to 5 cards with a color-coded **QUALITY (F / P dB)** card.

## 0.116

**Lighthouse + Camera Fingers** tracking mode, improved fast-head-turn bitrate stability, wide-FOV resolution caps, `150%` linear Auto resolution, and cleaner megapixel lobby labels with a Custom Resolution modal.

- **Lighthouse + Camera Fingers Mode:** Tracks your hands with your headset cameras while keeping your Lighthouse controllers active inside SteamVR (no game-process injection). Automatically hides virtual headset controllers only when Lighthouse controllers are detected, keeps fingers anchored cleanly to the controller grip, dampens optical splay, and prioritizes capacitive touch sensors over camera tracking per finger.
- **Smoother Fast Head Turns:** Prevented motion-based bitrate scaling from double-cutting on top of adaptive bitrate reductions, softened step-downs, sped up recovery, and protected peripheral views from starving during fast head turns.
- **Wide-FOV Resolution Safety:** Added safe per-eye resolution caps for ultra-wide headsets to stay safely within Direct3D 11 texture limits.
- **Megapixel Lobby Controls & Custom Resolution:** Resolved **Auto** resolution to `150%` linear native panel resolution with live preview, updated the lobby preset buttons to show megapixels, and added a **CUSTOM** resolution modal across both Android and Linux / Steam Frame.
- **Floor-Height Diagnostics:** Added floor-height check logging when resuming from standby on YVR / Play For Dream MR headsets.

## 0.115

Direct USB 3 Framed TCP with a dedicated control channel, 3-way audio output routing, headset power and thermal improvements, bidirectional Performance HUD sync, and diagnostic bundle integrity digests.

- **Direct USB 3 Framed TCP & Dual-Port Control:** Upgraded USB streaming to 48 KB framed TCP with batching, dynamic queue limits, and a dedicated low-latency control channel for tracking, feedback, and USB log export — delivering steadier wired throughput and lower latency.
- **3-Way Audio Output Modes:** Added **Headset Only**, **Headset + PC** (default), and **PC Only** audio routing with live switching, per-profile persistence, and automatic mute/restore safety.
- **Headset Power & Thermal Optimizations:** Reduced crypto overhead with precomputed AES-256-GCM schedules, added adaptive OpenXR CPU/GPU performance tiers, paused LAN discovery while streaming on Linux, and released Wi-Fi low-latency locks on wired USB/Ethernet connections.
- **Bidirectional Performance HUD Sync:** Toggling the HUD with your VR thumbsticks now stays synchronized with the desktop dashboard in both directions.
- **Bundle Integrity:** Added optional SHA-256 integrity digests to session log bundle metadata generated by release builds.

## 0.114

Steam Frame ARM64 crypto and 144 Hz timing hardening, plus OpenXR runtime diagnostics.

- **Steam Frame ARM64 & 144 Hz Hardening:** Added an automated ARM64 encryption smoke test to the Steam Frame build and ensured high refresh-rate unlocking runs only after the OpenXR session is registered.
- **OpenXR Runtime Warnings & Logs:** Added startup checks that warn both live and in session reports if SteamVR is not set as the active OpenXR runtime, and bundled redacted OpenXR layer logs into diagnostic exports.

## 0.113

External frame-limiter resilience and detection, longer stall tolerance during map loads, and smoother SteamVR DirectMode priority.

- **External Frame-Limiter Resilience:** Increased frame wait timeouts so 30 FPS external limiters (like Sunshine, Vibepollo, Apollo, or RTSS) no longer drop every frame, raised SteamVR capture GPU priority, and extended client video-stall tolerance from 4 s to 20 s while audio/control packets are still arriving.
- **Live Frame-Limiter Detection:** Added automatic health alerts when VR capture stalls or an external frame limiter is detected, with actionable guidance to disable the cap.
- **Build Reliability:** Switched Linux/Docker build containers to AWS Public ECR to avoid rate-limit failures.

## 0.112

Automated session health diagnostics, sharper high-resolution Focus encoding, and Steam Frame compatibility improvements.

- **Session Health Diagnostics:** Added live 1 Hz health monitoring with a top-bar **Health** status pill and expandable details drawer, plus automatic post-session health analysis saved into diagnostic bundles and shown in the **Logs** tab.
- **Sharper Wide Focus Encoding:** Removed high-resolution sharpness penalties above 2208 px so large Focus views retain full crispness, and allowed Focus views to use up to 92% of the per-eye budget when needed.
- **Steam Frame Compatibility:** Requested high-priority Vulkan queues with automatic fallback, disabled conflicting SteamOS implicit layers in the launcher, added SteamVR runtime discovery fallbacks, and improved shipping Steam Frame hardware detection.

## 0.111

Fixed resting-hand phantom pinches and added customizable SteamVR Void hand colors.

- **Resting-Hand Pinch Fix:** Distinguished lowered/resting hands from unsupported headsets so relaxed fingers no longer accidentally trigger SteamVR's laser-hand switch, and cleared stale trigger values when finger tips are occluded.
- **Void Hand Color Presets:** Added 9 customizable hand color presets (including Stealth Carbon, Classic White, Cyberpunk Cyan, Amber Gold, Crimson, Emerald, and skin tones) with a live visual swatch picker in the dashboard and per-profile persistence.

## 0.110

Dynamic SteamVR controller manifest inheritance for bare hands, improved hand pointing in the lobby and SteamVR dashboard, smoother VR frame-generation support, and smarter jitter-buffer backoff.

- **Better Bare-Hand Tracking & Alignment:** Reads your headset's installed SteamVR controller profile at runtime for accurate hand pose alignment and natural hand-size-independent grip curling. Enabled aim pointing in both the lobby and SteamVR dashboard, and unlocked **Hand Tracking** during active sessions with an inline restart hint.
- **VR Frame-Generation Smoothness & ABR Stability:** Prevented multi-frame-buffered frame-generation mods from triggering false half-rate SpaceWarp or ABR drops, removed a periodic GPU readback stutter, doubled the head-pose history ring for smoother reprojection, and prevented save-load hitches from cutting bitrate.
- **Jitter-Buffer Backoff:** Added exponential backoff to jitter-buffer release probes so unstable Wi-Fi links don't rapidly oscillate between smooth and low-latency modes.

## 0.109

Major headset microphone uplink overhaul, bare-hand and finger tracking, Steam Link coexistence, and display/stability fixes.

- **Headset Microphone Overhaul:** Switched to voice-recognition capture with automatic reconnect on focus changes, redundant packet loss recovery, a 30 ms jitter buffer with packet-loss concealment, a **Mic Gain** slider (`-12` to `+24 dB`), and a live **Mic Level** meter in the dashboard.
- **Steam Link Coexistence:** PyrolinkVR's SteamVR driver now activates only during active streaming sessions and cleanly disconnects on stop, preventing phantom headsets or hijacked controllers when using Steam Link.
- **Hand & Finger Tracking:** Enabled **Off**, **Controller Fingers Only**, and **Hands + Controllers (Auto)** modes using SteamVR's built-in hand models in the void.
- **Display & Stability Fixes:** Honored exact requested target heights (leaving Auto unclamped), tightened partial peripheral decode thresholds to eliminate rare black-block flashes, and added a deadband to stop rapid focus resizing flicker.

## 0.108

Quest Pro SpaceWarp crash fix, elimination of startup blue flashes and resize blinks, and GPU governor grace windows.

- **Quest Pro SpaceWarp Crash Fix:** Fixed a dangling pointer when using Meta SpaceWarp on Quest Pro.
- **Blue-Flash & Resize-Blink Fixes:** Initialized newly allocated decode buffers to neutral black so unwritten planes never flash blue, and synchronized mid-session foveated resizes to prevent brief black blinks in Smooth mode.
- **GPU Governor Grace Windows:** Added short startup (8 s) and post-resize (3 s) grace periods so temporary spikes don't unnecessarily lower Focus resolution, with faster recovery once headroom returns.

## 0.107

Steam Frame Vulkan crash fix with automated validation, stricter decoder thread safety, sharper edge guard bands, and a non-blocking version mismatch warning.

- **Steam Frame Stability & Validation:** Fixed a Vulkan startup crash on Steam Frame, improved crash backtraces and startup diagnostics, and added automated headless Vulkan validation in CI.
- **Thread Safety & Duplicate-Frame Skipping:** Consolidated codec lifecycle calls onto the dedicated decode thread for safer multi-threaded operation, and added duplicate-frame skip detection across multiple layers with a runaway-skip guard.
- **Visual Polish & Edge Guard Bands:** Added 8-pixel guard bands to eliminate faint white edge hairlines and stale resize borders, filtered tiny startup textures, and improved focus/periphery budget balance and gaze blink filtering.
- **Version Mismatch Warning:** Added a non-blocking amber warning banner in both the headset and lobby when client and streamer versions differ.

## 0.106

Direct USB 3 streaming, MSFS 2024 & OpenXR layer hardening, haptics strength control, and Steam Frame UX upgrades.

- **Direct USB 3 Streaming:** Added wired USB streaming (`adb reverse`) and a wired USB speed test, with Android platform tools bundled directly in the Windows installer.
- **Haptics Strength & Live Profile Sync:** Added a **Haptics Strength (0–200%)** slider and fixed profile switching / **Reset Default** to apply changes live while streaming.
- **MSFS 2024 & OpenXR Hardening:** Added fallback recovery for transient GPU/swapchain errors, preserved faulted streamer logs across restarts, and added diagnostics listing enabled OpenXR API layers.
- **Steam Frame & HUD Upgrades:** Added capacitive touch bindings, battery and Wi-Fi telemetry, PulseAudio async playback, and expanded Linux lobby controls. Upgraded the in-VR Performance HUD with a smoothed auto-scaling latency graph, P95/MAX stats, and a 10 Hz redraw throttle.

## 0.105

Steam Frame launcher hardening, Vulkan compatibility fixes, rotated log exports, and cleaner codec patch organization.

- **Steam Frame Launch Compatibility:** Added a launcher wrapper that clears conflicting Steam environment overrides, restores execute permissions after archive extraction, locates the OpenXR runtime automatically, and captures console output for troubleshooting.
- **Log Rotation & Export:** Rotated previous session logs on launch so crash logs are never overwritten, and updated **Export Logs** to bundle previous logs and upload a combined summary directly to the PC.
- **Codec Patch Organization:** Reorganized codec patches into clear categories with automated verification during integrity checks.

## 0.104

1:1 render resolution presets, a SteamVR dashboard overlay, layout fixes, and an upgraded in-VR Performance HUD.

- **1:1 Render Resolution Presets:** Simplified lobby resolution presets to exact per-eye heights (`Auto`, `2160p`, `2880p`, `3600p`, `5120p`) with automatic migration from legacy settings, raised the maximum supported height to `5600`, and added SteamVR supersampling compensation.
- **SteamVR Dashboard Overlay:** Added a PyrolinkVR icon and quick-control panel inside SteamVR's dashboard, kept live in sync with the desktop app (bitrate, HUD toggle, motion reprojection, and disconnect).
- **Dashboard & HUD Polish:** Improved window sizing and dropdown layout so controls don't clip behind scrollbars, and redesigned the in-VR Performance HUD with 3 metric cards, pipeline breakdown bars, reprojection/drop counters, and a 15-second latency sparkline.

## 0.103

Full **Valve Steam Frame** support with a native ARM64 Linux client and Steam Frame controller bindings.

- **Native Steam Frame Client:** Added a standalone ARM64 Linux VR client sharing the same Vulkan/OpenXR/PyroWave engine, complete with PulseAudio sound and mic capture, battery reporting, LAN discovery, settings persistence, a native VR lobby UI, and PC log upload.
- **Steam Frame Controller & Hardware Support:** Added Valve Frame controller bindings with Oculus Touch fallback, dynamic interaction-profile updates, automatic panel resolution detection, and eye-gaze tracking support.

## 0.102

Steam Frame startup crash fix, improved crash diagnostics, and one-click VR-to-PC log uploads.

- **Steam Frame Crash Fix:** Disabled unsupported fragment density map paths on Steam Frame to prevent startup crashes.
- **Crash Diagnostics & Log Upload:** Added crash signal handlers and stage breadcrumbs across startup, redirected codec logs into the client log file, and added direct headset-to-PC log upload from the VR lobby's **EXPORT LOG** button.

## 0.101

Fixed Meta Quest Pro codec initialization on Vulkan 1.1 and improved GPU/codec error logging.

- **Quest Pro Vulkan 1.1 Fix:** Enabled the required Vulkan 1.1 extensions and 16-bit storage/float16/int8 shader features so the GPU codec initializes cleanly on Adreno 650 headsets.
- **Better Diagnostics:** Forwarded codec error and warning logs directly to Android logcat and desktop stderr instead of suppressing them.

## 0.100

Meta Quest Pro compatibility, network latency and bandwidth optimizations, and reconnect security hardening.

- **Quest Pro Compatibility:** Cleanly supported Vulkan 1.1 feature sets and timeline semaphores, added optional eye/face tracking manifest features, improved startup error reporting, and fixed a 4K linear-texture fallback crash.
- **Network Latency & Efficiency:** Applied forward error correction preferentially to focus views to cut wire overhead by ~70%, coalesced paced peripheral sends into Wi-Fi-friendly micro-bursts, and combined head/controller tracking with eye/face data into a single datagram to halve uplink traffic.
- **Security & Stability:** Enforced identity verification and pairing checks on active-stream reconnects, preserved sharpness/smoothing flags across reconnects, and properly tracked runtime refresh-rate changes.

## 0.99

**Motion Reprojection**, Steam Frame initial compatibility, in-VR pairing prompt, and a black-void lobby option.

- **Motion Reprojection & Optical Flow:** Added live **Motion Reprojection** (`Off / Auto / Always On`) and **Reprojection Backend** (`Auto / OpenXR SpaceWarp / Optical Flow / Half-Rate Lock`) controls, plus a GPU optical-flow warp pass and smoother half-rate pacing to eliminate flashing and misalignment.
- **Steam Frame Compatibility:** Clamped invalid runtime refresh rates (such as `24 Hz`) to safe VR ranges, added built-in Steam Frame detection and profiling, fixed reconnect endpoint tracking, and improved firewall/pose diagnostic messages.
- **In-VR UX & HUD:** Added an in-VR **Pairing Required** prompt, displayed live motion reprojection status on the Performance HUD, and added an **ANIMATION: ON / OFF** toggle in the lobby for a clean black-void option.

## 0.98

Skip-frame coding for duplicate compositor frames and diagnostic entropy reporting.

- **Skip-Frame Coding:** When SteamVR re-presents an identical frame with no overlay active, the streamer skips GPU encoding and sends tiny header-only skip packets (~192 B instead of ~700 KB). The headset reuses its last decoded frame instantly with 0 ms decode cost.
- **Efficiency Diagnostics:** Added debug-mode logging to measure duplicate frame savings and bitstream breakdown statistics for ongoing codec tuning.

## 0.97

Smarter adaptive bitrate handling during heavy PC/game stalls and more accurate DX12/OpenXR game-time reporting.

- **No More False Bitrate Cuts on PC Stalls:** Heavy DX12/OpenXR render times and level-load hitches no longer leak into Wi-Fi queue-delay estimates or cause unnecessary bitrate drops on clean wireless links, and recovery after stalls is faster.
- **Accurate Game Timing:** Improved game frame-time fallback calculations when hook mods report partial GPU timings so HUD and telemetry stats reflect real frame cadence.

## 0.96

Low-latency Wi-Fi resilience, partial-frame decoding during wireless stalls, automatic session log bundles, passive Wi-Fi telemetry, and new headset profiles.

- **Softer Frame Instead of Stutter:** Prioritized and interleaved Focus and coarse peripheral wavelet bands so Wi-Fi hiccups can decode a slightly softer partial frame (or fresh Focus over the time-warped previous periphery) instead of freezing or repeating the entire frame.
- **Adaptive Feedback & Better Latency Readings:** Tightened feedback cadence during drift or packet loss, moved ping probes into idle windows for unloaded RTT measurements, and added live **Link / PC / Load** reprojection cause breakdown to the Performance HUD and logs.
- **Faster Windows Packet Pacing & MTU Probing:** Added real-time thread priority and bounded UDP batch coalescing on Windows, plus tiered MTU probing to reliably unlock larger 1436 B payloads on standard LANs.
- **Session Log Bundles & Wi-Fi Telemetry:** Automatically collects per-session folders containing streamer, SteamVR, and headset logs with privacy redaction enabled by default, mid-session **Capture Now** snapshots, and one-click zip export — alongside detailed passive Wi-Fi signal, band, and gap telemetry.
- **New Headset Profiles:** Added built-in profiles and automatic detection for **Pico Space Pro**, **Samsung Galaxy XR**, and **Valve Steam Frame**.

## 0.95

Low-latency adaptive eye tracking, SteamVR device icons, live battery reporting, YVR floor-height stability, and Smoothness toggle.

- **Adaptive Eye Tracking:** Added velocity-adaptive smoothing, instant saccade snapping, blink hold (preventing center snaps during blinks), and bounded saccade prediction for ultra-responsive foveated streaming, while cutting redundant eye/face uplink traffic.
- **Headset Icons & Battery Status:** Reused matching vendor headset and controller icons in SteamVR and reported live headset battery percentage and charging state to both SteamVR and the desktop dashboard.
- **YVR Floor-Height Guard:** Automatically corrected abnormally high initial floor heights on Play For Dream MR until the headset floor settles.
- **Cleaner Periphery & Smoothness Toggle:** Upgraded multi-stage peripheral anti-aliasing to remove shimmering/moiré on thin lines and grids, stripped heavy supersampling from the peripheral layer to protect 90 Hz headroom, and added a live **Smoothness (Jitter Buffer)** toggle (**Smooth** vs **Low Lat**).
- **Resumable Sessions & Auto MTU:** Added automatic reconnect recovery across unexpected drops and SteamVR restarts (while respecting intentional exits), non-blocking restart prompts, and automatic 1436 B LAN MTU detection.

## 0.94

GPU efficiency, faster peripheral downscaling, dedicated parallel packetization, and more accurate PC encode telemetry.

- **Faster Multi-View Encoding:** Interleaved left and right eye encoding by GPU stage to cut pipeline barriers and boost GPU utilization.
- **Faster Anti-Aliased Downscaling:** Reduced peripheral downscale GPU time by ~45% while preserving crisp anti-shimmer filtering on luma.
- **Parallel Packetization & PC GPU Governor:** Moved foveated view finish and packetization onto dedicated worker threads for steadier pacing, and added automatic PC GPU overload protection that steps down peripheral detail or chroma before dropping frames.
- **Accurate Encode Telemetry:** Separated game render fence waits from true encode duration so dashboard/log timings reflect real encoding cost.

## 0.93

First public release.

- **PyroWave Codec:** Deterministic intra-only GPU wavelet video codec powered by Vulkan, with cross-language conformance checks.
- **Windows & Linux Streamers:** Desktop capture (DXGI/GDI on Windows; Wayland/PipeWire or X11 on Linux), system audio capture, paced UDP transport with QoS marking, Avalonia tray/window dashboard, and SteamVR driver + OpenXR layer for VR streaming.
- **Android Client:** Standalone OpenXR headset app with two-layer foveated focus presentation, live 4:4:4 focus color toggle, LAN discovery, speed test, lobby UI, and encrypted sessions (X25519 + AES-GCM with TOFU pairing).
- **Visual Tuning & Default Profiles:** Anti-aliased peripheral downscaling, anti-shimmer dead-zone tuning, per-layer sharpening, and built-in default headset profiles (tunable live in the dashboard).
- **Packaging & CI:** Windows installer and portable zip, Linux `.deb`, rootless `.run`, and portable archives, and an Android APK — all built and tested automatically in GitHub Actions with full license notices.
