# Vendored codec — provenance and rules

This directory is a copy of the Pyrowave codec at a **single pinned commit**, per
F1.1. Nothing here is edited in place.

| | |
|---|---|
| Upstream | Pyrowave (GPU wavelet codec) |
| Author | Hans-Kristian Arntzen |
| License | **MIT** — see [LICENSE](./LICENSE) |
| Pinned commit | `89f7e47d4abbf650c91fae766728af866c5e32a0` |
| Commit subject | `Fix .def file` |
| Vendored size | 2.0 MB, 91 files |
| Vendored on | 2026-11-07 |

## Verifying the copy

The tree hash of the vendored content should match upstream for the same paths. To
re-verify:

```
git -C <upstream-clone> ls-tree -r 89f7e47d4abbf650c91fae766728af866c5e32a0 -- ':!eval-results'
```

If a file here does not match, the copy has drifted and the pin no longer means
anything. CI should compare tree hashes rather than trusting a human check.

## What was removed, and why

**`eval-results/`** — 5.7 MB of PNG plots and a markdown report from an upstream
bitrate study. Not a build input, not referenced by `CMakeLists.txt`. Removing it
takes the copy from 7.7 MB to 2.0 MB. Everything else is verbatim, including the
Apple-only `metal/` directory (461 KB): it is real source documenting the same
bitstream for a different backend, and its presence is worth more than it costs.

## What this copy does *not* include

Two dependencies are fetched separately by upstream scripts and are **not** part of
the pin:

| Dependency | Fetched by | Pinned at |
|---|---|---|
| Granite (GPU framework) | `checkout_granite.sh` | `1b2d1801d2910fb09ebcded2f0bb3a3a781103b5`, plus submodules `third_party/volk` and `third_party/khronos/vulkan-headers` |
| `slangmosh` (shader compiler) | `slangmosh.sh` | not pinned by upstream |

Two consequences:

1. **`slangmosh` is not needed to build.** Both generated headers
   (`shaders/slangmosh.hpp` and `shaders/slangmosh_scaler.hpp`) are committed at the
   pin. It is only needed if shaders are edited, which requires a deliberate fork.
2. **Granite *is* needed**, and its commit and submodules must be pinned the same
   way as the codec or builds stop being reproducible. See
   [../../docs/dependency-pins.md](../../docs/dependency-pins.md).

## Rules

1. **Read-only.** Changes belong in `codec/patches/` as ordered diffs against the
   pin, one per concern, named after the requirement they serve. Applying a patch
   is a build step, not an edit — that keeps "what is vendored" and "what we
   changed" separable and makes an upstream re-pin mechanical.
2. **Never edit a file in this directory.** If it needs to change, it is a patch.
3. **The `LICENSE` file must not be removed.** MIT requires the notice and
   permission text in distributed copies; the app's about/notices screen must
   include it (an M6 dashboard item).

## Verified properties of this codec

See [../../docs/codec-findings.md](../../docs/codec-findings.md) — including four
places where it contradicts earlier assumptions in the plan. Read that before
treating any other document's statements about the codec as authoritative.