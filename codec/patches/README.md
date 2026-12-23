# Fork patches against the codec pin

Ordered diffs applied on top of [../vendor](../vendor), organized by concern and
driven by the explicit [`series`](series) manifest (the standard `quilt` pattern).

The rule that makes this worth the ceremony: **"what is vendored" and "what we
changed" stay separable.** Editing a file in `../vendor` destroys the pin's
meaning — you can no longer tell whether a behavioural difference comes from
upstream or from us — and it makes an upstream re-pin a manual merge.

## Layout

- **`codec/patches/series`** — Authoritative apply order read by all 4 codec build
  scripts (`build-codec.ps1`, `build-codec.sh`, `build-codec-android.ps1`,
  `build-codec-android.sh`). Blank lines and `#` comments are ignored.
- **`codec/overlay/shaders/slangmosh.hpp`** — Single precompiled SPIR-V header
  staged after `series` is applied, keeping the `.patch` files 100% human-readable
  C++ and GLSL (~192 KB total instead of 6.5 MB of hex diffs).
- **Category subfolders:**
  - `build/` — CMake / packaging / SONAME fixes
  - `bitstream/` — Wire-format & entropy-coding changes (isolated for bitstream auditing)
  - `c-api/` — C ABI lifecycle, context management & error diagnostics
  - `decoder/` — Decoder throughput, barriers & hardware workarounds
  - `encoder/` — Encoder RDO, foveation, rate control, batching & ring pipeline
  - `disabled/` — Documented experimental/hardware-specific patches not listed in `series`

## Current patches (`series`)

| Patch | Concern |
| --- | --- |
| `build/linux-soname.patch` | Pin `OUTPUT_NAME` to `pyrowave-shared-0` on non-Windows so Linux/Android SONAME matches Windows |
| `bitstream/wavelet-profile.patch` | Wavelet-profile entropy coding (source-only; compiled SPIR-V lives in `codec/overlay/`) |
| `c-api/contexts-and-diagnostics.patch` | Per-frame context handles, device-create error-path leak fix, and failure logging |
| `decoder/perf-and-packed-decode.patch` | Decoder pipeline perf, quad-packed decode, low-latency barriers, subgroups, and batch barriers |
| `decoder/linear-payload-fallback.patch` | Fix linear payload fallback on devices without texel-buffer support |
| `encoder/rdo-and-foveation.patch` | Headset CSF, spatial ROI/foveation, RDO cost-equal skip, FP16 RDO + warmup, VBR efficiency tuning, radial HAM lens-corner mask, soft dead-zone + spatial dither |
| `encoder/batch-and-ring-pipeline.patch` | 3-slot encode ring pipeline, batched multi-view GPU submit, staged ≤2× Hann-sinc downscale, and stage-interleaved L+R eye batch encoding |
| `encoder/conditional-replenishment.patch` | Zero-latency 32×32 block SAD mask and RDO attenuation for static peripheral regions (intra-frame wire compatible; opt-in via `PYROWAVE_CONDITIONAL_REPLENISHMENT=1`) |
| `bitstream/logquant-compact1.patch` | LogQuant + Compact1 fast 128-way parallel format: log-spaced quant scale (`0.5 * 2^(code/8)`), tight headroom quant-scale fit, CR skip-init, and alignment-safe vectorized `Compact1`/`Multi` header fetches on `STORAGE_MODE != 2` with pure `fetch_u8` on Adreno linear 2D textures (precompiled SPIR-V in `codec/overlay/shaders/logquant_compact1/`) |
| `decoder/uma-linear-and-ham-idwt.patch` | Peripheral HAM lens-corner `idwt_quad_synth` workgroup early-out (`PYROWAVE_SKIP_HAM_CORNERS=0`; precompiled SPIR-V in `codec/overlay/shaders/ham_idwt/`; linear payload stays on `BufferDomain::Device` staging for Adreno cache coherency) |
| `disabled/adreno-ssbo.patch` | **Disabled** (commented in `series`): Adreno 740 SSBO payload workaround; kept ready-to-enable for A/B testing |

Any future bitstream-format patch requires bumping the wire protocol version.

## Editing & Verification Workflow

Never hand-edit unified `.patch` files. Use the git-backed helper:

```powershell
# 1. Open codec/vendor + series as a temporary git commit stack in build/codec-patch-work
./scripts/codec-patches.ps1 -Open

# 2. Edit, commit, or interactive-rebase inside build/codec-patch-work

# 3. Export commits back to codec/patches/ (automatically strips shaders/slangmosh.hpp and writes LF)
./scripts/codec-patches.ps1 -Export

# 4. Verify every active patch is listed in series and applies cleanly to codec/vendor
./scripts/codec-patches.ps1 -Verify
```

`scripts/check-vendor-integrity.ps1` automatically runs `scripts/codec-patches.ps1 -Verify` in CI so orphan or broken patches fail the build immediately.
