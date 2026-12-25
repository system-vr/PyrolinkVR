# PyrolinkVR Wire & Datagram Specification

This document describes the normative wire format for PyrolinkVR session establishment and encrypted media/control datagrams.

## 1. Handshake (`BringUpHandshake`)

- **Transport & Ports:**
  - **Wi-Fi / Wired UDP:** Handshake on UDP `40221` (default); streaming and tracking migrate to the host's bound video UDP socket once the first authenticated packet arrives.
  - **Direct USB 3 (`adb reverse`) & Private-LAN Ethernet Framed TCP:** Video and handshake on TCP `40221` (`[uint16_le len][datagram]` framing, up to `49,152 B` super-frame payloads), with an optional dedicated control/tracking/audio channel on TCP `40222`. Non-private/non-link-local LAN peers are rejected on accept.
- **Header (44 bytes):**
  - `0..1`: Magic (`0xB7`), Version (`1`)
  - `2`: Role (`1` = `ClientHello`, `2` = `HostReply`, `3` = `PairingPending`)
  - `3..34`: Ephemeral X25519 public key (32 bytes)
  - `35..38`: Requested width / refresh Hz (little-endian `int32`)
  - `39..42`: Requested height (little-endian `int32`)
  - `43`: Layout (`0` = Mono, `1` = SideBySide, `2` = Foveated)
- **Optional `ClientHello` Trailers:**
  - `OPT1` (76 bytes): Display optics, per-eye FOV, relative eye rotations, IPD, and refresh Hz hints
  - `DEV1` (216 bytes): Device model, controller family, stage-space preference, and capability byte (`+6`):
    - `0x01` (`ClientCapSkipFrames`): Client honors foveated skip-view headers
    - `0x02` (`ClientCapMotionReprojection`): Client supports headset-side Motion Reprojection (`REPR`)
    - `0x04` (`ClientCapYCoCg`): Client supports full-range YCoCg color space
    - `0x08` (`ClientCapHostVersion`): Client parses the optional `VER1` host-version trailer on `HostReply`
    - `0x10` (`ClientCapHeaderYCoCg`): Client parses per-frame YCoCg color-space bits in `FoveatedViewHeader.coded_width` (`0x8000` present, `0x4000` YCoCg)
    - `0x20` (`ClientCapLogQuantCompact1`): Client supports PyroWave LogQuant + Compact1 parallel packing (see [bitstream-logquant-compact1-spec.md](./bitstream-logquant-compact1-spec.md))
    - `0x40` (`ClientCapWiredEthernet`): Client is connected over a wired Ethernet adapter
  - `IDN1` (100 bytes): Persistent Ed25519 identity pinning
    - `0..3`: ASCII `"IDN1"`
    - `4..35`: 32-byte Ed25519 public key
    - `36..99`: 64-byte Ed25519 signature over `"pyrolinkvr-idn1-v1" || ephemeral_x25519_pub`
    - `DeviceId` = `Base64(SHA-256(Ed25519PubKey))`
  - `MAX1` (12 bytes): Optional OpenXR `maxImageRect` (`'MAX1'` + `max_w` + `max_h`)
- **Optional `HostReply` Trailers & Extra Flags:**
  - For `LayoutFoveated`, 5 extra bytes carry `focusX%`, `focusY%`, `periph%`, `focusMult%`, and `extra_flags` (`0x01` Chroma 4:4:4, `0x02` LogQuant + Compact1, `0x04` compositor filter, `0x08` client luma sharpen, `0x10` sharpness bits present, `0x20` smooth jitter buffer, `0x40` jitter-buffer bit present, `0x80` YCoCg).
  - `VER1` (`5 + len` bytes): Optional streamer version string (`'VER1'` + 1-byte length + UTF-8, up to 32 bytes).

## 2. Encrypted Datagram Header (20 bytes)

All post-handshake datagrams (UDP or Framed TCP) use a 20-byte header authenticated as AAD with AES-256-GCM:

- Channel IDs: `Control (0)`, `Tracking (1)`, `Video (2)`, `Feedback (3)`, `Audio (4)`, `Ping (5)`
- Per-channel replay-window validation and HKDF-derived session keys from the X25519 shared secret.
- Bidirectional `KeyEpoch` (`flags` bit 3 = `epoch & 1`): before `2^30` datagrams on any channel, each direction ratchets its `(key, nonce_prefix)` via HKDF-SHA256 (`ikm = key || nonce_prefix`, `salt = uint32_le(next_epoch)`, `info = "PyrolinkVR v1 key epoch ratchet"`) and resets per-channel sequence counters to `1`. Receivers keep `(prev, curr, next)` epoch slots so UDP-reordered tail packets from `epoch - 1` still authenticate while forged `KeyEpoch` flips fail GCM authentication with zero state change.

## 3. Motion Reprojection Control Packet (`REPR`, 6 bytes on `Control`)

- `0..3`: ASCII `"REPR"`
- `4`: `active` (`0` = full-rate, `1` = half-rate locked)
- `5`: `backend` (`0` = Auto, `1` = OpenXR SpaceWarp, `2` = Optical Flow, `3` = Half-Rate Lock)
