# PyrolinkVR Wire & Datagram Specification

This document describes the normative wire format for PyrolinkVR session establishment and encrypted media/control datagrams.

## 1. Handshake (`BringUpHandshake`)

- **Port:** UDP `40221` (default)
- **Header (44 bytes):**
  - `0..1`: Magic (`0xB7`), Version (`1`)
  - `2`: Role (`1` = `ClientHello`, `2` = `HostReply`)
  - `3..34`: Ephemeral X25519 public key (32 bytes)
  - `35..38`: Requested width / refresh Hz (little-endian `int32`)
  - `39..42`: Requested height (little-endian `int32`)
  - `43`: Layout (`0` = Mono, `1` = SideBySide, `2` = Foveated)
- **Optional `ClientHello` Trailers:**
  - `OPT1` (76 bytes): Display optics & FOV hints
  - `DEV1` (216 bytes): Device model, controller family, and capability flags (`ClientCapSkipFrames = 0x01`, `ClientCapMotionReprojection = 0x02`)
  - `IDN1` (100 bytes): Persistent Ed25519 identity pinning
    - `0..3`: ASCII `"IDN1"`
    - `4..35`: 32-byte Ed25519 public key
    - `36..99`: 64-byte Ed25519 signature over `"pyrolinkvr-idn1-v1" || ephemeral_x25519_pub`
    - `DeviceId` = `Base64(SHA-256(Ed25519PubKey))`

## 2. Encrypted Datagram Header (20 bytes)

All post-handshake UDP datagrams use a 20-byte header authenticated as AAD with AES-256-GCM:

- Channel IDs: `Video`, `Audio`, `Control`, `Tracking`
- Per-channel replay-window validation and HKDF-derived session keys from the X25519 shared secret.

## 3. Motion Reprojection Control Packet (`REPR`, 6 bytes on `Control`)

- `0..3`: ASCII `"REPR"`
- `4`: `active` (`0` = full-rate, `1` = half-rate locked)
- `5`: `backend` (`0` = Auto, `1` = OpenXR SpaceWarp, `2` = Optical Flow, `3` = Half-Rate Lock)
