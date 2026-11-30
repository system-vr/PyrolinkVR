# Dependency pins

Every external source dependency, at an exact commit, in one place. A dependency
that is fetched by a moving branch is a reproducibility bug: the same commit of
PyrolinkVR must build the same binaries next year.

## Rules

1. **Every source dependency is pinned to a commit hash**, never a branch or tag.
2. **Submodules count.** A pinned commit whose submodules float is not pinned.
3. **The pin lives here, not in a script.** Scripts read this file; if a fetch
   script hardcodes a hash, it will silently drift from this document. (Upstream
   does exactly that — `checkout_granite.sh` hardcodes Granite's hash — which is why
   the value is copied here.)
4. **Changing a pin is a deliberate act** with its own commit, so `git log` on this
   file answers "when did the codec change?".

## Toolchain

These are not source dependencies, but they change what the code compiles to, so
they are pinned with the same discipline. `.NET` is pinned in `global.json`; the
MSVC minor version is recorded here because the codec's floating-point output is
only quantised-identical across compilers, which makes the compiler part of the
reproducibility story.

| Tool | Pin | Why |
|---|---|---|
| .NET SDK | `10.0.401` (`global.json`, `rollForward: latestFeature`) | .NET 8 reached end of support on 10 Nov 2026; .NET 10 is the current LTS. .NET 9 was end-of-life in May 2026. |
| Target framework | `net10.0`, `LangVersion 14` | Matches the pinned SDK; the C# 14 `field` contextual keyword is unused, so the bump is source-compatible. |
| Visual Studio | 2026 (18.x) | Builds the C++ conformance harness. Its bundled CMake has **no VS18 generator** (max is VS 17 2022), so CMake configure must use the bundled **Ninja** instead. |

## Pinned dependencies

| Dependency | Pin | Used by | Notes |
|---|---|---|---|
| Pyrowave | `89f7e47d4abbf650c91fae766728af866c5e32a0` | codec (F1.1) | Vendored at [codec/vendor](../codec/vendor). MIT. |
| Granite | `1b2d1801d2910fb09ebcded2f0bb3a3a781103b5` | codec build | **Not vendored** — the GPU framework the codec builds against. Fetched and staged by [scripts/build-codec.ps1](../scripts/build-codec.ps1). |
| Granite → `third_party/volk` | `47cddf7ed97b94118a08aacb548a411188e016cc` | codec build | Vulkan loader shim; submodule SHA at the Granite pin, fetched by the build script. |
| Granite → `third_party/khronos/vulkan-headers` | `6802bb4733b63ed5efd3adb308a6c885ef180ea1` | codec build, Android client build | Vulkan headers; submodule SHA at the Granite pin, fetched by the build script. The Android client compiles against these too, not the NDK's bundled copy, so `pyrowave.h` and its callers cannot skew on Vulkan types. |
| Google.FlatBuffers (NuGet) | 25.2.10 | protocol/streamer | Must equal the vendored `flatc` version |
| flatc binary | 25.2.10 | protocol codegen | Vendored at `protocol/cpp/thirdparty/flatc` |
| FlatBuffers C++ headers | 25.2.10 | protocol conformance | Vendored at `protocol/cpp/thirdparty/flatbuffers` |

## Open question: how to handle Granite

Granite is a real dependency that is **not** vendored, and it pulls two submodules.
Three options, and this needs deciding before M2 builds the encoder host:

| Option | Pro | Con |
|---|---|---|
| Vendor Granite too | Fully offline, reproducible | Much larger repo; Granite is a general framework, far more than the codec needs |
| Fetch at build time, pinned by hash | Small repo; the pin is still exact | Build needs network (conflicts with the offline-build goal) |
| Vendor a *trimmed* Granite | Offline and small | We become maintainers of a fork of someone else's framework |

**Recommendation: fetch at build time, pinned by hash, cached.** The codec is the
thing we must be able to reproduce and patch, so it is vendored. Granite is
infrastructure we do not intend to fork; vendoring it would put a large foreign
codebase under our maintenance for no benefit, and the fetch is a one-time cost per
machine, not per build.

That contradicts the general preference for offline builds, so it is worth stating
the reasoning explicitly: **offline reproducibility matters most for code we might
patch**, and Granite is not that.

## NuGet

Package versions are pinned in the `.csproj` files and deliberately kept identical
across projects so a single restore satisfies all of them offline. When adding a
project, copy the versions rather than resolving latest — resolving latest silently
makes the build network-dependent.

| Package | Pin | Used by | Notes |
|---------|-----|---------|-------|
| BouncyCastle.Cryptography | 2.6.2 | Transport | X25519 for the session handshake. Chosen over `System.Security.Cryptography.X25519` (Windows 10 2004+ only) to keep Linux support. |