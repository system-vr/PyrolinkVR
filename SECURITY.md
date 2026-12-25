# Security Policy

## Reporting a vulnerability

PyrolinkVR is network-facing software — please report suspected vulnerabilities
responsibly:

1. Use GitHub's **private security advisory** form at
   <https://github.com/system-vr/PyrolinkVR/security/advisories/new>.
2. Do **not** open a public issue, and do not publish proof-of-concept details before a fix
   is released.

Please include: the affected version (`VERSION` / release tag), platform, a description of
the issue, and reproduction steps or a minimal proof of concept. We aim to acknowledge
reports within a few days and will coordinate disclosure timing with you.

## Supported versions

Only the latest tagged release is supported with security fixes. Prereleases
(`-`-suffixed tags) are best-effort.

## Scope and exposure

- PyrolinkVR is a **LAN** application. The streamer listens on UDP (discovery on port
  40210, control/stream on port 40221, stream datagrams within 40220–40260) and the
  Windows installer adds private-profile firewall rules for those ports. It is not
  designed for direct internet exposure; do not port-forward it.
- Discovery uses LAN broadcast probes; a client and streamer pair over the local network.
- Session traffic is encrypted with X25519 key agreement → HKDF → AES-GCM, with per-channel
  replay windows. `BringUpHandshake` authenticates clients via the `IDN1` Ed25519 trailer
  pinned in `PairingStore`, and unauthenticated `ClientHello` packets are rejected unless
  `--allow-insecure-auto-approve` is explicitly passed. Bidirectional `KeyEpoch` HKDF
  ratcheting rotates per-direction AES-256-GCM keys and nonce prefixes before `2^30`
  datagrams on any channel so GCM nonces never wrap.
- `SPD1`/`SPD0` UDP speed-test packets require an authenticated session IP and enforce a
  5 s per-IP cooldown and a concurrency cap of 1.
- No telemetry, no crash-reporting SDKs, and no auto-updater. The optional weekly
  GitHub Releases notification check in **Advanced** is **off by default**, sends no
  unique identifiers (only a read-only HTTPS GET to GitHub's public latest-release API),
  and opens the validated GitHub Releases page in your browser rather than downloading or
  executing binaries. Installers are per-user (`PrivilegesRequired=lowest`, HKCU
  registry, `~/.config` on Linux); nothing is installed system-wide and no service runs
  elevated.
- The Android client APK is debug-signed by design (sideload distribution); treat APK
  integrity as best-effort until release signing is introduced, and verify downloads via
  the `SHA256SUMS.txt` published with each release.