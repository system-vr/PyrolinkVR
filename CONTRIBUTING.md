# Contributing to PyrolinkVR

Thanks for your interest in improving PyrolinkVR. This document covers the build
prerequisites, the scripts you will use, the tests that gate changes, and the project's
invariants. Every pull request should work through the checklist in
[.github/PULL_REQUEST_TEMPLATE.md](.github/PULL_REQUEST_TEMPLATE.md).

## Reporting issues

- Bugs and feature requests: open a GitHub issue.
- Security vulnerabilities: **do not** open a public issue — see
  [SECURITY.md](SECURITY.md).

## Prerequisites

| Platform | Toolchain |
| --- | --- |
| Windows | .NET 10 SDK, MSVC (Visual Studio Build Tools), Inno Setup 6 (installer only), Vulkan-capable GPU for codec work |
| Linux | .NET 10 SDK, cmake, ninja, g++, `libx11-dev`, `libxext-dev`, `libpipewire-0.3-dev` (packaging scripts additionally use `dpkg-deb`); `scripts/test-linux-docker.ps1` reproduces the CI environment |
| Android | Android SDK + NDK, Kotlin compiler (`kotlinc`), cmake, ninja, `curl`, `python3` |

`VERSION` at the repo root is the single source of truth for the version everywhere
(.NET assemblies, the installer, `.deb`/`.run`/portable filenames, and both Android
manifests). A release tag `v<version>` must match `VERSION`; a `-` suffix on the tag
marks it as a prerelease.

## Building

Scripts live in `scripts/`; each prints what it is doing and fails loudly.

Shell scripts are invoked as `bash scripts/<name>.sh`, never as `./scripts/<name>.sh`.
Git on Windows cannot record the executable bit (NTFS has none, and `core.fileMode` is
false), so a `.sh` committed from Windows lands as mode `100644` and executing it
directly fails with `Permission denied` (exit 126). Passing the script to `bash` works at
any mode, so the workflows and the scripts that call each other all use that form. If you
work on Linux or macOS and prefer `./scripts/<name>.sh`, run
`./scripts/check-exec-bits.ps1 -Fix` once and commit the mode change.

- `build-codec.ps1` / `build-codec.sh` — native Pyrowave codec (fetches Granite, volk, and
  Vulkan-Headers at pinned commits; integrity is checked against `codec/vendor-manifest.txt`).
- `build-codec-android.sh` — codec for android-arm64.
- `build-driver.ps1` / `build-driver.sh` — SteamVR driver and OpenXR layer
  (`scripts/install-driver.ps1` registers/unregisters it).
- `dotnet build` / `dotnet test` on `streamer/` and `protocol/csharp/` — the C# side.
  Linux builds use `PyrolinkVR.Linux.slnf`.
- `build-client.sh` — Android client APK (aapt2/kotlinc/d8, no Gradle). Needs
  `client-android/third_party/sodium-arm64/` (built from libsodium source), the OpenXR
  loader under `client-android/third_party/openxr/lib/arm64-v8a/`, and the debug keystore
  at `codec/android-probe/debug.keystore`; the script fails with a clear message listing
  anything missing.
- `build-installer.ps1`, `build-portable.ps1` — Windows artifacts.
  `build-installer.ps1 -Channel release` for release-channel builds (the default is
  `test`).
- `build-deb.sh`, `build-linux-installer.sh`, `build-linux-portable.sh` — Linux artifacts
  (`.deb`, rootless `.run`, portable archives).

## Testing

- `dotnet test protocol/csharp/PyrolinkVR.Protocol.Tests` — protocol tests, including the
  cross-language ones (build the C++ harness first with `scripts/build-conformance.ps1`).
- Full `dotnet test` across the streamer solutions; Linux codec + driver checks run in CI
  (including an `nm` symbol-export check and `WarningsAsErrors=CA1416`).
- Codec conformance: golden vectors under `codec/conformance` must stay unchanged unless a
  change is deliberate and documented as a format bump.
- `scripts/check-doc-links.ps1` — validates relative links in the markdown docs.

## Pull request invariants

- `protocol/schema/pyrolinkvr.fbs` changes ship with regenerated C++ and C# bindings in the
  same PR, and bump `proto_version` when the wire format is not backward compatible.
- Conformance sample fields must be identical in both languages' samples.
- Encoder changes must keep the bitstream deterministic and must not add temporal
  dependencies that raise decode latency (the target is a p50 motion-to-photon budget of
  45 ms or less).
- No OS API calls outside `streamer/**/platform/` (or the Linux equivalents) — platform
  back ends stay isolated and testable.
- No secrets, machine-specific paths, or personal data in commits or logs.