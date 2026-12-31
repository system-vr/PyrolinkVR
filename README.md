<p align="center">
  <img src="logo/pyrolinkvr_logo_tile_256.png" alt="PyrolinkVR logo" width="140" />
</p>

<h1 align="center">PyrolinkVR</h1>

<p align="center">
  Low-latency PC-VR over <strong>Wi-Fi, Ethernet, or Direct USB 3</strong> to standalone headsets, powered by a GPU wavelet codec (<strong>PyroWave</strong>) and <strong>Hybrid Foveated Mode</strong> (HEVC periphery + PyroWave focus) tuned for aggressive eye-tracked foveation.
</p>

<p align="center">
  <a href="https://system-vr.github.io/PyrolinkVR-Web/">Website</a> &middot;
  <a href="#demo">Demo</a> &middot;
  <a href="#supported-headsets">Supported Headsets</a> &middot;
  <a href="#key-features">Key Features</a> &middot;
  <a href="#installation">Installation</a> &middot;
  <a href="#status">Status</a> &middot;
  <a href="#building-from-source">Building</a> &middot;
  <a href="./docs/troubleshooting.md">Troubleshooting</a> &middot;
  <a href="./CHANGELOG.md">Changelog</a>
</p>

<p align="center">
  <a href="https://ko-fi.com/systemvr"><img src="https://storage.ko-fi.com/cdn/brandasset/v2/support_me_on_kofi_blue.png" alt="Support me on Ko-fi" height="36" /></a>
</p>

## Demo

https://github.com/user-attachments/assets/26e6de7f-81f3-4db0-9e44-75cf5ca568ea

> **Note:** The in-headset clips above were recorded directly on the headset while streaming, which adds minor extra GPU/memory load and slightly elevates reported latency compared to normal play.

## Supported Headsets

- **Primary target:** **Play For Dream MR** (active development and tuning target), with native **Windows** and **Linux** PC streamers, SteamVR drivers, and OpenXR eye/face-tracking layers.
- **Confirmed working:** **Meta Quest 3**, **Meta Quest Pro** (with eye and face tracking), and **Steam Frame** (native Linux `arm64` client).
- **Built-in profiles (expected to work):** Meta Quest 3S, Quest 2, Quest 1, Pico 4 / 4 Ultra / Neo 3 / Space Pro, Samsung Galaxy XR, and HTC Vive Focus — plus any standalone OpenXR headset running Android 10+.

## Key Features

- **Flexible transports:** 5/6 GHz Wi-Fi UDP (paced XOR-FEC, DSCP QoS, delay-based ABR, and optional adaptive 1-frame jitter buffer), **Direct USB 3** (`adb reverse` 48 KB Framed TCP), and **Private-LAN Ethernet** (48 KB Framed TCP with automatic Wired UDP fallback and live unplug/replug recovery).
- **Hybrid Foveated Mode (HEVC Periphery + PyroWave Focus) & Hardware Codecs:** Encodes the full-FOV periphery as a single packed side-by-side stereo **HEVC** stream (View 0) in parallel with dual eye-tracked intra-frame **PyroWave** wavelet focus tiles (Views 2 & 3) on separate silicon (NVENC/AMF/MFT + Vulkan AsyncCompute on PC; Qualcomm Venus + Adreno compute on Android) — delivering crisp wavelet focus with zero saccade cost at ~160–350 Mbps. Also supports pure **PyroWave** (`LogQuant + Compact1`, full-range `YCoCg`, optional **4:4:4 Focus Color**, **CDF 5/3** / **CDF 9/7** focus wavelets, and live `41–60 dB` **Focus Quality Ceiling**) as well as standalone hardware **H.264**, **HEVC (H.265)**, and **AV1** with live codec switching.
- **Eye, face & hand tracking:** OpenXR implicit eye/face/hand passthrough layer, automatic loopback-only **VRChat OSC** eye/blink forwarding (`127.0.0.1:9000`), and **Lighthouse + Camera Fingers** mode (`vrserver`-only, anti-cheat safe).
- **Audio, reprojection & dashboard:** 3-way audio routing (`Headset Only` / `Headset + PC` / `PC Only`), headset mic uplink with live gain and soft-knee limiter, headset-side motion reprojection (`Auto` / `OpenXR SpaceWarp` / `Optical Flow` / `Half-Rate Lock`), and a desktop dashboard with live telemetry, per-headset profiles, and session log bundles.

## Installation

Pre-built release artifacts are attached to GitHub Releases (`v*` tags):

### Windows — Installer (`PyrolinkVR-<version>-setup.exe`, Recommended)

1. Close SteamVR if it is running.
2. Download and run `PyrolinkVR-<version>-setup.exe`.
   - Installs per-user under `%LocalAppData%\Programs\PyrolinkVR` (no admin required).
   - Prompts whether to start resident in the system tray or as a normal window, and
     optionally enables start-at-login.
   - Automatically registers the PyrolinkVR SteamVR driver (`driver_pyrolinkvr.dll`) and
     OpenXR implicit eye/face layer (`pyrolinkvr_openxr_layer.dll`).
   - To uninstall: use **Add or remove programs**, which also unregisters the SteamVR
     driver and OpenXR layer.
3. Launch **PyrolinkVR**, open **PyrolinkVR** on your headset, and tap **Connect**.

### Windows — Portable / No-Install (`PyrolinkVR-<version>-win-x64-portable.zip`)

1. Extract `PyrolinkVR-<version>-win-x64-portable.zip` anywhere and run `PyrolinkVR.exe` directly.
2. For SteamVR VR mode, close SteamVR and run `vrdriver\pyrolinkvr\install-driver.ps1`
   (if PowerShell blocks the script, run `Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass` first).
3. Open **PyrolinkVR** on your headset and tap **Connect**.

### Linux — Portable / No-Install Archives (`-portable.zip` / `-portable.tar.gz`)

Extract `pyrolinkvr-<version>-linux-x64-portable.zip` or
`pyrolinkvr-<version>-linux-x64-portable.tar.gz` anywhere and run `./PyrolinkVR` (or
`./pyrolinkvr-stream --host` for CLI mode). For optional SteamVR VR mode, close SteamVR and
run `./install-driver.sh`.

### Linux — Bazzite / SteamOS / Immutable Distros (`pyrolinkvr-<version>-linux-x64.run`)

1. Make the self-extracting installer executable and run it as your normal user (no `sudo`
   or immutable overlay needed):

```bash
chmod +x pyrolinkvr-<version>-linux-x64.run
./pyrolinkvr-<version>-linux-x64.run
```

   - Installs under `~/.local/share/pyrolinkvr`, creates desktop/autostart entries and
     `~/.local/bin/pyrolinkvr` + `~/.local/bin/pyrolinkvr-stream`, and registers the
     SteamVR driver (`driver_pyrolinkvr.so`) and OpenXR implicit layer
     (`libpyrolinkvr_openxr_layer.so`) across native, Flatpak, and custom Steam libraries.
   - Supports non-interactive flags: `--mode <tray|window>`, `--autostart`, `--no-autostart`,
     `--prefix <dir>`, `-y/--yes`, and `--uninstall`.
   - When connecting in VR mode, PyrolinkVR also verifies and registers the SteamVR driver
     automatically and launches SteamVR via native Steam, Flatpak Steam, `xdg-open`, or
     `vrstartup.sh` (you can also re-run registration manually if needed):

```bash
~/.local/share/pyrolinkvr/opt/install-driver.sh
```

   - To uninstall: `~/.local/share/pyrolinkvr/uninstall.sh`.

### Linux — Ubuntu / Debian (`pyrolinkvr_<version>_amd64.deb`)

1. Install the package:

```bash
sudo apt install ./pyrolinkvr_<version>_amd64.deb
```

2. If you installed with `sudo`, SteamVR driver registration runs automatically for your
   user; otherwise run once as your desktop user (with SteamVR closed):

```bash
pyrolinkvr-install-driver
```

   - Wayland desktops capture through `org.freedesktop.portal.ScreenCast` + PipeWire;
     accept the screen-sharing prompt on first connect (granting restore permission
     remembers your choice for future sessions).

### Automated Linux verification (without a second Linux machine)

From Windows (with Docker Desktop), you can compile the ABI-compatible Linux SteamVR driver,
build the native Linux codec, run the Linux `.NET` test suite, and exercise both the Vulkan
(`lavapipe`) DirectMode driver + `SCM_RIGHTS` zero-copy `OPAQUE_FD` Vulkan import (under
`VK_LAYER_KHRONOS_validation`) and a real `dbus-daemon` + `pipewire` + `wireplumber` ScreenCast
portal capture in containers:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\test-linux-docker.ps1
```

On a Linux host (or in CI), run the two automated integration harnesses directly after
`bash scripts/build-driver.sh`:

```bash
bash scripts/test-linux-driver.sh
bash scripts/test-linux-portal.sh
```

### Android Headset Client (`pyrolinkvr-<version>-android.apk`)

For Play For Dream MR, Meta Quest, Pico, Samsung Galaxy XR, and other OpenXR Android 10+ headsets — download `pyrolinkvr-<version>-android.apk` from Releases (or build locally with
`.\scripts\build-client.ps1` / `bash scripts/build-client.sh`), enable Developer Mode / USB
debugging on your headset, and install via ADB:

```bash
adb install -r pyrolinkvr-<version>-android.apk
```

Launch **PyrolinkVR** on the headset while the PC streamer is running on the same LAN.

- **Direct USB 3:** Plug in a USB 3 cable with USB debugging enabled — the streamer sets up `adb reverse` (`tcp:40221` + control `tcp:40222`) automatically and connects over 48 KB Framed TCP.
- **USB-C Ethernet:** Plug in a USB-C Ethernet adapter on the same private LAN — the headset automatically upgrades to 48 KB Framed TCP (falling back to Wired UDP if TCP ports `40221–40222` are blocked).

### Steam Frame Client (`pyrolinkvr-<version>-steamframe-arm64.zip`)

For **Steam Frame** (`arm64` Linux), download and extract `pyrolinkvr-<version>-steamframe-arm64.zip` on the headset and run the bundled installer (installs to `~/.local/share/pyrolinkvr-client` and registers a Desktop shortcut you can add as a Non-Steam Game), or launch `./pyrolinkvr-frame.sh` directly (or deploy the `.zip` from PC via **SteamOS Devkit Client** / **Frameloader**):

```bash
chmod +x install-steamframe.sh pyrolinkvr-frame.sh
./install-steamframe.sh
```

### Eye & Face Tracking (Local OSC)

During VR sessions, the streamer forwards headset eye-gaze and blink tracking over **loopback-only** UDP (`127.0.0.1:9000`, never broadcast to the LAN or internet) so VRChat native OSC eye tracking works out of the box without extra bridge software. This is enabled by default in VR sessions and can be toggled off live via the streamer console command `osc off` (or `osc on`).

## Status

The end-to-end path runs across **Windows** and **Linux**: desktop capture (DXGI/GDI on
Windows; Wayland ScreenCast Portal/PipeWire DMA-BUF and X11 on Linux) and SteamVR direct-mode
VR capture (D3D11 on Windows; Vulkan on Linux), GPU wavelet encoding (PyroWave with LogQuant + Compact1 and YCoCg), paced XOR-FEC UDP and 48 KB Framed TCP
transports, X25519/AES-GCM pairing, bidirectional audio, and eye/face/hand-tracked
OpenXR passthrough.

**Working and tested:**

| Area | What exists |
|---|---|
| Protocol | Schema with C#↔C++ round-trip conformance, verified in both directions ([datagram-header.md](./docs/datagram-header.md)) |
| Transport | Paced XOR-FEC UDP with DSCP QoS and burst-adapted groups; 48 KB Framed TCP (Direct USB 3 & Ethernet) with dual-port control (`40222`); replay window and fragment reassembly with decode-while-streaming frontier |
| Session security | X25519 → HKDF → AES-GCM with per-channel replay protection; LAN discovery + Ed25519 identity pairing |
| Codec reference | CDF 9/7 wavelet + dead-zone quantiser reference model, golden-checksummed ([reference/](./codec/reference)) |
| Codec native | **PyroWave** (`CDF 5/3` / LeGall 5/3 default + optional `CDF 9/7` focus wavelet, `LogQuant + Compact1` parallel packing, full-range `YCoCg`) + **Hybrid Foveated Mode** (packed stereo HEVC periphery + PyroWave focus in parallel) + hardware **H.264 / HEVC / AV1** (`pyrolinkvr_hwcodec.dll`: Direct NVENC, Direct AMD AMF, Intel HW MFT) with CPU-staging, Windows D3D11 zero-copy, and Linux DMA-BUF / `OPAQUE_FD` zero-copy |
| Streamer | Frame pipeline (capture → convert → budget → encode), paced UDP & Framed TCP senders, DSCP/QoS marking, delay-based ABR with motion scaling, WASAPI & PipeWire 3-way audio, D3D11 & Vulkan SteamVR driver bridges, OpenXR implicit eye/face/hand layer, Avalonia tray/window dashboard |
| Clients | Android/OpenXR client (`client-android/`) and native Steam Frame `arm64` Linux client (`client-linux/`): foveated-streaming Vulkan decode, newest-frame present path, motion reprojection, telemetry HUD, lobby, network speed test |
| Installers | Inno Setup (`PyrolinkVR-<version>-setup.exe`), Debian package (`pyrolinkvr_<version>_amd64.deb`), rootless `.run` (`pyrolinkvr-<version>-linux-x64.run`), Windows & Linux portable archives (`.zip` / `.tar.gz`), Android APK (`pyrolinkvr-<version>-android.apk`), Steam Frame archive (`pyrolinkvr-<version>-steamframe-arm64.zip`), and tag-triggered GitHub Releases (`.github/workflows/release.yml`) |
| Model | Bandwidth/latency arithmetic verified as executable assertions in `PyrolinkVR.Protocol.Tests` |

Managed tests, the native interop tests, and the protocol conformance harnesses run in CI
([.github/workflows/ci.yml](./.github/workflows/ci.yml)).

**Remaining:** live hardware SteamVR & Wayland GPU benchmarks and ongoing latency tuning on Linux.

## Layout

| Path | Contents |
|------|----------|
| [protocol/schema/](./protocol/schema) | `pyrolinkvr.fbs` — single source of truth for the wire format |
| [protocol/csharp/](./protocol/csharp) | Generated C# bindings + conformance tests |
| [protocol/cpp/](./protocol/cpp) | Generated C++ bindings, vendored FlatBuffers runtime + `flatc`, conformance harness |
| [codec/](./codec) | GPU wavelet codec (Pyrowave): [interface contract](./codec/interface-contract.md), C# binding, [conformance notes](./codec/conformance/README.md) |
| [streamer/](./streamer) | PC streamer: [rate-control design](./streamer/rate-control.md), frame pipeline (`WireFrameIndex`, `FoveatedGeometry`, `StreamerScheduling`), paced transport, [SteamVR bridge](./streamer/vrbridge/README.md), audio, dashboard |
| [client-android/](./client-android) | Sideloaded Android/OpenXR client: [present-path design](./client-android/present-path.md), OpenXR session, Vulkan presenter, HUD, lobby, speed test, feedback loop |
| [client-linux/](./client-linux) | Native Linux / Steam Frame (`arm64`) OpenXR client, launcher wrapper, and lobby UI |
| [docs/](./docs) | Specifications & guides: [wire & datagram spec](./docs/datagram-header.md), [LogQuant + Compact1 spec](./docs/bitstream-logquant-compact1-spec.md), [dependency pins](./docs/dependency-pins.md), [troubleshooting](./docs/troubleshooting.md) |
| [tests/](./tests) | Native client unit tests (fragment assembler, wire handling, device traits, eye reprojection) |
| [scripts/](./scripts) | Build, native-test, and integrity verification helpers |
| [tools/](./tools) | Developer utilities |

## Building from source

Clone the repo, then build per platform. Scripts live in [scripts/](./scripts) and fail
loudly with a clear message when a prerequisite is missing. If a build or run misbehaves,
check [docs/troubleshooting.md](./docs/troubleshooting.md) first.

**Prerequisites**

| Platform | Toolchain |
|---|---|
| Windows | .NET 10 SDK (pinned in `global.json`), Visual Studio 2022 with the C++/MSVC toolchain, Vulkan-capable GPU; Inno Setup 6 only for building the installer |
| Linux | .NET 10 SDK, cmake, ninja, g++, `libx11-dev`, `libxext-dev`, `libpipewire-0.3-dev`, Vulkan loader + headers (`libvulkan-dev`); `dpkg-deb` for the `.deb` |
| Android | Android SDK + NDK (newest under `$ANDROID_HOME/ndk` is auto-selected), `kotlinc` 2.x (CI uses 2.1.10), cmake, ninja, `curl`, `python3`; debug keystore at `codec/android-probe/debug.keystore` (CI generates it) |

**Per-platform quick map**

| Target | Script |
|---|---|
| Native codec (Windows/Linux) | `scripts\build-codec.ps1` / `scripts/build-codec.sh` |
| Codec for android-arm64 | `scripts/build-codec-android.sh` (or `scripts\build-codec-android.ps1`) |
| SteamVR driver + OpenXR layer | `scripts\build-driver.ps1` / `scripts/build-driver.sh` |
| C# solutions | `dotnet build` on `PyrolinkVR.sln`; Linux-only work via `PyrolinkVR.Linux.slnf` |
| Android client APK | `scripts/build-client.sh` (or `scripts\build-client.ps1`) |
| Steam Frame client (`arm64` Linux) | `scripts/build-client-frame.sh` (or `scripts\build-frame-docker.ps1` on Windows) |
| Windows installer / portable zip | `scripts\build-installer.ps1` / `scripts\build-portable.ps1` |
| Linux `.deb` / `.run` / portable | `scripts\build-deb.sh`, `scripts\build-linux-installer.sh`, `scripts\build-linux-portable.sh` |

Detailed walk-throughs for the codec, the conformance harness, and the benchmark harness
follow below. Third-party dependencies are pinned and integrity-checked — see
[docs/dependency-pins.md](./docs/dependency-pins.md).

## Building the protocol conformance tests

Prerequisites: .NET 10 SDK, Visual Studio with the C++ toolchain (MSVC).

```powershell
# 1. Build the C++ side of the conformance harness (writes to
#    protocol\cpp\conformance\out\conformance.exe).
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-conformance.ps1

# 2. Run the C# tests; the cross-language tests invoke the harness built above.
dotnet test .\PyrolinkVR.sln
```

The solution (`PyrolinkVR.sln`) is the entry point for `dotnet build` / `dotnet
test`. It is the classic `.sln` format deliberately: MSBuild has supported it
continuously since well before .NET 10, whereas `.slnx` support varies by SDK and
tool (including the VS 2026 C++ integration). The SDK version is pinned in
`global.json`.

If the harness is missing, the C# self round-trip tests still run and the
cross-language tests log `SKIP` instead of failing.

## Building the codec

The native codec is built from the vendored source plus a pinned, fetched copy
of Granite (see below for the GPU encode path).

Run the end-to-end bring-up build — capture → encode → UDP → decode — with:

```powershell
# two processes: the streamer serves, the viewer shows frames in a window
cd streamer\PyrolinkVR.Streamer
dotnet run -- --host          # then run the viewer it tells you to

cd streamer\PyrolinkVR.Viewer
dotnet run

# or a single-process self-test that prints PASS/FAIL
cd streamer\PyrolinkVR.Streamer
dotnet run
```

```powershell
# Fetches Granite (pinned) + its two submodules, stages the build tree,
# configures Ninja and builds libpyrowave-shared-0.dll.
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\build-codec.ps1
```

Output: `codec\build\stage\pyrowave\out-ninja\libpyrowave-shared-0.dll`.
`codec\build\` is gitignored; the pinned SHAs live directly in the build scripts
(`scripts\build-codec.ps1` and `scripts\build-codec-android.ps1`). Once built,
`PyrolinkVR.Codec.Tests` exercises the real codec through the C# binding
([codec/PyrolinkVR.Codec](./codec/PyrolinkVR.Codec)); without the DLL those
tests log `SKIP` instead of failing.

## Benchmarking the codec

`PyrolinkVR.Codec.Bench` measures the real native codec per frame at the
target canvases (Quest 3 per eye, PFD MR per eye, PFD MR stereo-packed, or
any `--canvas WxH`):

```powershell
codec\PyrolinkVR.Codec.Bench\bin\Debug\net10.0\PyrolinkVR.Codec.Bench.exe --list
codec\PyrolinkVR.Codec.Bench\bin\Debug\net10.0\PyrolinkVR.Codec.Bench.exe --canvas 5530x5120
```

It reports encode/decode/roundtrip p50/p95/p99/max, encoded size and bpp at a
rate cap (default 500 Mbps, `--cap-mbps`). **These are CPU-staging numbers** when
passed `--cpu-path`: `pyrowave_encoder_encode_cpu_synchronous` allocates and uploads
the planes every frame, so ~97% of what it reports is PCIe transfer, not encode.
The default path is GPU-resident (`CreateForGpuEncoding`).

The standalone GPU-resident encode cost can also be measured by `codec/gpu-encode-bench`
(`scripts\build-gpu-bench.ps1`), which uploads planes once and times only
`pyrowave_encoder_encode_gpu_synchronous`. On a high-end desktop GPU, a 4K frame encodes in
**0.500 ms p50** and the PFD MR four-view split (focus + peripheral × 2 eyes,
12.0 Mpx) in **1.23 ms p50 / 2.29 ms p99** — 11% of an 11.11 ms frame.

### GPU-resident encoding (the production path)

`PyrolinkVR.Codec` wraps the zero-copy path directly, so no harness is needed
to use it:

```csharp
using var device  = CodecDevice.CreateForGpuEncoding();   // retains Vulkan handles
using var canvas  = GpuCanvas.Upload(device, w, h, luma, cbcr);  // once per frame
using var encoder = CodecEncoder.Create(device, viewW, viewH);
var frame = encoder.EncodeGpu(canvas, maximumBytes, packetBoundary);
```

The Vulkan loader is resolved at runtime (`vulkan-1.dll` / `libvulkan.so.1`),
so no Vulkan SDK is required to build. `CodecDevice.CreateForGpuEncoding()`
throws `PyrowaveException(ErrorNoVulkan)` when the loader or the codec cannot
supply what it needs; `CodecDevice.CreateDefault()` remains CPU-staging only and
refuses GPU work with an explanatory `InvalidOperationException`.

#### From a captured RGB surface (the DXGI path)

If capture hands over RGBA/BGRA rather than NV12 planes, upload the surface and
crop views out of it — the codec does the BT.709 conversion itself, so no CPU
colour pass is needed:

```csharp
using var canvas  = GpuCanvas.UploadRgb(device, w, h, bgraPixels, bgra: true);
using var encoder = CodecEncoder.Create(device, viewW, viewH);   // the view's extent
var frame = encoder.EncodeGpuView(canvas, offsetX, offsetY, maximumBytes, packetBoundary);
```

Four views are four offsets on one surface. Verified to within half a luma level
of expected BT.709 values, each quadrant nearest its own colour.

Pass `--cpu-path` to the bench to measure the staging path instead, and
`--noise` to match the harness's content pattern — the codec's RDO search stops
early on smooth gradients, which understates encode cost by ~25% at 4K.

## Regenerating bindings

See [protocol/schema/README.md](./protocol/schema/README.md). `flatc` is
vendored, so regeneration needs no network access.

## License

PyrolinkVR is [MIT-licensed](./LICENSE) (© The PyrolinkVR contributors). Third-party
code bundled or fetched by the build keeps its own licence; see
[THIRD-PARTY-NOTICES.md](./THIRD-PARTY-NOTICES.md) and
[codec/vendor/VENDORED.md](./codec/vendor/VENDORED.md).
