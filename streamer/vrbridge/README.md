# PyrolinkVR SteamVR driver

This is the piece that makes games render in **VR** rather than the stream mirroring a desktop.

## Why a native driver

SteamVR only loads native drivers, so this is C++ even though the rest of the PC side is C#.
It is deliberately thin: it composites the two eyes and hands them over. The codec, wire
format, encryption and session keys all stay in the C# streamer, which already has them
tested. Encoding inside the driver would duplicate that stack and stall the compositor for a
whole frame interval — which from the headset looks like the stream dying.

## The path

```
game → SteamVR compositor → [this driver] → shared frame slot → streamer → UDP → headset
headset → UDP → streamer → shared pose slot → [this driver] → SteamVR
```

The driver advertises an HMD with **no real display** (`IsDisplayRealDisplay() == false`), so
SteamVR uses direct mode: the compositor renders into textures the driver allocates
(`IVRDriverDirectModeComponent::CreateSwapTextureSet`) and hands the handles back on
`SubmitLayer`. On `Present` the driver blits both eyes side-by-side into one BGRA surface and
publishes it. The pixels never leave the GPU until they are copied once into the slot.

## Two shared slots, both seqlocks

| Slot | Direction | Header |
|---|---|---|
| `Local\PyrolinkVR.Frame` | driver → streamer | [frame_channel.h](./frame_channel.h) |
| `Local\PyrolinkVR.Pose` | streamer → driver | [pose_channel.h](./pose_channel.h) |

Both use a **seqlock**, not a mutex: the writer makes the sequence odd before touching data and
even after; a reader that sees odd, or an even value that changed across its copy, retries. A
cross-process mutex would let a crashed or suspended process block the other indefinitely —
and SteamVR crashing must not take the streamer with it.

Latest-wins in both directions. A frame or a pose is worthless once a newer one exists, so
neither is queued.

## Details that are easy to get wrong

- **Pose id round-trip.** SteamVR samples a pose when it *starts* a frame, not when it presents
  it. `SubmitLayer` gives back the pose matrix it rendered from; the driver matches that
  against the poses it sent (`PoseState::best_match`) and stamps the frame with that id. The
  client then presents the frame at the pose it was made for and lets the runtime reproject
  only the remaining delta. Pinning a stale image to the current head pose is what makes a
  streamed world swim.
- **Velocity is not optional.** SteamVR extrapolates to the photon time itself, but only from
  the velocities in `DriverPose_t`. Without them the view lags by the whole pipeline latency.
- **Proximity sensor.** Without `Prop_ContainsProximitySensor_Bool` and a `/proximity` input
  set true, SteamVR decides nobody is wearing the headset and stops rendering after a while.
  That is indistinguishable from a dead stream.
- **`ShouldBlockStandbyMode() == true`.** Standby stops the compositor; same symptom.
- **Vsync on absolute deadlines.** `sleep_for(interval)` accumulates per-tick overhead and
  paces a few percent slow, which shows up as duplicated frames in the headset.
- **Even halves.** Each eye gets `width/2`, and 4:2:0 needs even extents, so the canvas width
  is forced to a multiple of 4.
- **`/MD`, not a static CRT.** A static CRT gives the DLL its own heap and allocator state,
  a known source of cross-module crashes inside SteamVR.

## Build and install

### Windows

```powershell
scripts\build-driver.ps1          # builds pkg\pyrolinkvr\bin\win64\driver_pyrolinkvr.dll + pyrolinkvr_openxr_layer.dll
scripts\install-driver.ps1        # registers SteamVR driver + OpenXR implicit layer (close SteamVR first)
scripts\install-driver.ps1 -Remove
```

### Linux

```bash
bash scripts/build-driver.sh         # builds pkg/pyrolinkvr/bin/linux64/driver_pyrolinkvr.so + libpyrolinkvr_openxr_layer.so
bash scripts/install-driver.sh       # registers with vrpathreg.sh + ~/.config/openxr/1/api_layers/implicit.d/
bash scripts/install-driver.sh --remove
```

On Linux, the driver renders side-by-side stereo frames with a headless dynamic `libvulkan.so.1`
blitter (`blitter_vk.h` / `direct_mode_vk.cpp`), uses POSIX `/dev/shm/PyrolinkVR.*` and named
semaphores alongside Windows named mappings, and hands target + timeline-semaphore FDs over
`$XDG_RUNTIME_DIR/pyrolinkvr-vr-targets.sock` (`SCM_RIGHTS`) with automatic CPU readback fallback.

Then start SteamVR — the headset appears as **PyrolinkVR HMD** — and run:

```powershell
pyrolinkvr-stream.exe --host --vr
```

`--vr` is explicit rather than auto-detected: silently switching a desktop stream to an absent
driver would look like a broken streamer. Without the driver it exits in ~0.3 s with an
actionable message instead of waiting for a headset first.

Configuration is `pyrolinkvr.cfg` beside the DLL (`width`, `height`, `fps`, `ipd`, `fov_tan`).
`width` is the **full side-by-side canvas**.

## What is verified

**The live session now runs end to end in stereo.** Measured on a Quest 3 attached to a PC
running SteamVR with this driver registered, `pyrolinkvr-stream --host --vr`, 250 Mbps:

| | |
|---|---|
| Driver | loaded, HMD + both controllers activated, `Active HMD set to pyrolinkvr.PLVR-0001` |
| Canvas | 3136x1348 side-by-side, **1568x1348 per eye**, announced as `side-by-side stereo` |
| Client | `handshake ok, canvas 3136x1348, layout side-by-side stereo` |
| Rate | 78–82 fps streamed into 90 Hz, `reproj` 13%, `dropped 0` |
| Tracking loop | **closed** — driver logs `pose 91139 height 0.929771 m (as reported by the headset)`, continuously advancing |
| Pose round-trip | **working** — client frame indices (88380) track driver pose ids (87500, 88500), so each frame carries the pose it was rendered for |

The pose id round-trip is the thing to check here, and it is easy to misjudge: `SubmitLayer`
logs its match diagnostic **once**, on the first layer of the first frame, which necessarily
precedes any pose arriving from the headset. That line reads `matched pose 0, history 0` in
every healthy session and is not a fault. The real evidence is that the wire frame index the
client reports (`present 88380`) advances together with the driver's pose ids.

- The DLL loads and `HmdDriverFactory("IServerTrackedDeviceProvider_004")` returns a provider
  with a valid vtable — the exact call SteamVR makes. A driver that builds but cannot be loaded
  is worthless, so this is checked rather than assumed.
- The frame slot: 7 tests including a concurrent writer, which rejected 48 torn reads while
  making progress. A reader-only test would pass with the tearing check removed.
- The pose slot: 6 tests pinning every field offset against the C++ header, flag semantics,
  seqlock parity, and a concurrent writer whose samples must arrive internally consistent.

## Not done yet

- **Direct GPU-resident texture hand-off.** The driver copies each composited frame
  via D3D11 and the streamer reads/uploads into the Vulkan codec; sharing the D3D11
  texture directly with Vulkan removes the staging readback.
- **Per-eye asymmetric FoV forwarding refinement.** The client already sends both
  eyes' projection tangents; full per-eye passthrough through all driver configs
  is ongoing.

The end-to-end game render with controllers, haptics ([controller_device.h](./controller_device.h)),
and face/eye channels ([face_eye_channel.h](./face_eye_channel.h), [pyrolinkvr_openxr_layer.cpp](./pyrolinkvr_openxr_layer.cpp))
is running end to end.