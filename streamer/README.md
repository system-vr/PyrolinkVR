# Streamer (PC)

The PC streamer for Windows and Linux: C# on .NET 10, capture, encode, transport,
VR bridge, audio, dashboard. Platform code is isolated under `platform/` so each
OS's back end stays cleanly separable. Windows uses DXGI/GDI capture, WASAPI
audio, and the D3D11 SteamVR driver; Linux builds via `PyrolinkVR.Linux.slnf` and
uses Wayland ScreenCast Portal (DMA-BUF) or X11 capture, PipeWire audio, and the
Vulkan driver.

All subsystems are implemented and the end-to-end pipeline runs: capture →
convert → budget → encode → paced UDP send, with the audio path, the SteamVR
bridge and the Avalonia dashboard alongside. The remaining streamer work is
measurement and tuning, not construction.

## Documents

| Document | Purpose |
|---|---|
| [rate-control.md](./rate-control.md) | The two-loop ABR + per-frame budget design: how the hard byte budget and the quality ladder work, and how they stay out of each other's way. |
| [vrbridge/README.md](./vrbridge/README.md) | SteamVR native driver bridge, OpenXR API layer, shared memory channels, and verification details. |

## Layout

```
streamer/
  PyrolinkVR.Transport/       datagram header, XOR FEC, replay window, reassembly, ABR, discovery
  PyrolinkVR.Video/           view split, gaze-centred focus rect, budget, stabiliser
  PyrolinkVR.Encode/          frame pipeline, paced sender, session + tracking + tuning services
                                (BringUpStreamer, WireFrameIndex, FoveatedGeometry, StreamerScheduling)
  PyrolinkVR.Streamer/        console host for end-to-end streaming and loopback tests
  PyrolinkVR.Streamer.Gui/    Avalonia dashboard
  PyrolinkVR.Viewer/          desktop viewer for the two-process bring-up test
  PyrolinkVR.NetProbe/        network path probe utility
  vrbridge/                   SteamVR driver host + native OpenXR API layer
  platform/PyrolinkVR.Platform/  every OS/socket/audio call: capture, batch
                                socket, QoS, WASAPI / PipeWire
```

Unit tests live in the `*.Tests` projects next to the code they pin.

## Implemented

| Project | What exists |
|---|---|
| `PyrolinkVR.Transport` | Datagram header (incl. packed `viewIndex`), XOR FEC with burst-adapted group sizes, replay window, MTU fragment reassembly with a decode-while-streaming frontier, delay-based ABR controller, X25519 → HKDF → AES-GCM session crypto with per-channel replay protection, wire codec (fragmentation + authenticated receive dispatch), reliable send/receive windows, latest-wins mailbox, end-to-end message loopback, LAN discovery + pairing state machines |
| `platform/PyrolinkVR.Platform` | Batch UDP socket (`BatchDatagramSocket`): poll-style receive, per-datagram batch send, DontFragment fail-fast, enlarged kernel receive buffer, SendDrops/ReceiveDrops loss counters; discovery socket (`DiscoverySocket`); DXGI / GDI / VR-bridge capture on Windows, Wayland ScreenCast Portal (DMA-BUF) / X11 / VR-bridge capture on Linux; DSCP / QoS marking (qWAVE on Windows, IP_TOS on Linux); WASAPI loopback capture, mic and render devices on Windows, PipeWire capture and render on Linux; SteamVR face/eye and pose publishers — the only files that touch `System.Net.Sockets` or the OS APIs |
| `PyrolinkVR.Video` | View-split geometry, gaze-centred focus rectangles, per-frame budget allocator, focus stabiliser |
| `PyrolinkVR.Encode` | The frame pipeline: budget window → view allocation → codec calls per frame (`WireFrameIndex`, `FoveatedGeometry`, `StreamerScheduling`), with an `IFrameCodec` seam for the Vulkan host and a native adapter; paced UDP sender (high-resolution waitable timer, array-based zero-copy sends); FEC group policy driven by client burst-loss feedback; session handshake and host services (discovery responder, headset profiles, live tuning, network speed test host, tracking feedback receiver) |
| `vrbridge/` | SteamVR OpenXR driver: direct-mode output, HMD + controller devices, pose / frame / haptics / face-eye shared channels, OpenXR API layer |

All pure logic is platform-independent and unit-tested in CI. The Android client
implements the wire logic in C++ (`client-android/native/transport/`), with its
fragment assembler and wire behaviour pinned by the native tests at
`tests/native/`; the C# tests pin the same formats from the streamer side.

The wire logic that can be written and tested without a socket lives in
`PyrolinkVR.Transport`: the 20-byte datagram header, XOR FEC grouping and repair,
the sliding replay window, MTU fragment reassembly, and the LAN discovery/pairing
protocol.

## Architectural rules

1. **Platform isolation:** no OS API calls outside `platform/` folders, keeping
   the Windows (Win32, WASAPI, DXGI) and Linux (portal, X11, PipeWire) back ends
   cleanly separable and testable.
2. **Rate control owns the byte budget; transport owns the bitrate target.**
   See [rate-control.md](./rate-control.md) §1 — conflating them causes visible
   pumping.
