# Fork patches against the codec pin

Ordered diffs applied on top of [../vendor](../vendor), one file per concern, named
after the requirement it serves.

The rule that makes this worth the ceremony: **"what is vendored" and "what we
changed" stay separable.** Editing a file in `../vendor` destroys the pin's
meaning — you can no longer tell whether a behavioural difference comes from
upstream or from us — and it makes an upstream re-pin a manual merge.

## Naming

`<index>-<short-name>.patch`, e.g.:

- `01-view-split-wrap-around.patch` — concentrate bits in the focus rectangle
- `02-entropy-coder.patch` — custom entropy coder between quantiser and packer

## Applying

Patches apply in filename order:

```
git -C codec/vendor apply ../patches/*.patch
```

Because `codec/vendor` is a plain directory rather than a git working tree, the
build script should copy the vendored tree to a scratch build directory, apply the
patches there, and build from the result. That keeps the checked-in copy pristine
and makes "did the patches apply cleanly?" a CI check.

## Current patches

| Patch | Concern |
| --- | --- |
| `0001-frame-contexts.patch` | Per-frame encoder/decoder context handles |
| `0002-headset-csf.patch` | Headset-specific CSF tuning |
| `0003-cdf53-v2.patch` | CDF 5.3 v2 entropy tables |
| `0004-adreno-ssbo.patch.disabled` | Adreno SSBO workaround — **disabled**, not applied (kept on purpose, see below) |
| `0005-spatial-roi.patch` | Spatial ROI / foveation |
| `0006-pipeline-perf.patch` | Pipeline performance |
| `0007-decode-quad-packed.patch` | Quad-packed decode |
| `0008-rdo-cost-equal-skip.patch` | RDO cost-equal skip |
| `0010-encode-ring-pipeline.patch` | Encode ring pipeline |
| `0011-encoder-fp16-rdo-and-warmup.patch` | FP16 RDO and warmup |
| `0012-decoder-ll-barriers-and-subgroups.patch` | Decoder low-latency barriers and subgroups |
| `0013-decoder-batch-barriers.patch` | Decoder batch barriers |
| `0014-linux-soname.patch` | Pin `OUTPUT_NAME` to `pyrowave-shared-0` on non-Windows |
| `0015-encoder-batch.patch` | Batched multi-view GPU encoder submit |
| `0016-encoder-efficiency-tuning.patch` | Encoder-only VBR RDO quality ceiling, level-0 HF dead-zone, and peripheral HF/chroma outer attenuation |
| `0017-vr-ham-core-chroma.patch` | Radial HAM lens-corner RDO mask, hard-zero hidden peripheral donut core, and luma-prioritized chroma dead-zone/weighting |
| `0018-device-create-leak-fix.patch` | Fix resource leak on error path in `pyrowave_create_device` |
| `0019-staged-downscale.patch` | Staged ≤2×-per-pass anti-aliased Hann-windowed sinc downscale for >2× peripheral scales + sinc warmup |
| `0020-soft-deadzone-dither.patch` | Continuous soft-threshold dead-zone + frame-invariant per-block spatial dither (anti-shimmer) |
| `0021-interleaved-batch-encode.patch` | Stage-interleaved multi-view batch encoding (shared barriers and concurrent small passes across L+R eyes) |

`0009` is absent; the numbering has a gap from an earlier reverted patch.

`0004-adreno-ssbo.patch.disabled` is kept on purpose, not cruft. It documents a real
Adreno 740 (Quest 3 / PFD MR / Galaxy XR) bug — horizontal grey bands every 1024 full-res
rows, the second 512-row half blank — that appears when the decoder reads payloads through
texel buffers, which the vendor allowlist enables on every Qualcomm device. The patch forces
the SSBO payload path on Qualcomm, with `PYROWAVE_ALLOW_TEXEL_BUFFERS=1` restoring the old
behaviour for A/B testing. It stays `.disabled` because it changes the payload path for all
Qualcomm drivers (not just Adreno 740) and is only needed on affected hardware, so it is
shipped as a documented, ready-to-enable fix rather than applied by default. Renaming it to
`0004-adreno-ssbo.patch` enables it, since the build scripts' `*.patch` glob skips the
`.disabled` suffix.

`0014` exists because `CMakeLists.txt` sets `DLL_NAME_WITH_SOVERSION`, which is a
Windows-only property. Without the patch the Linux artifact is
`libpyrowave-shared.so.0.6.0`, which the managed loader (`libpyrowave-shared-0`)
cannot resolve. The patch makes the Linux artifact name match the Windows one.

Any future bitstream-format patch would require bumping the wire protocol version.

## Verification

CI should:

1. Apply the patch set to a fresh copy of `codec/vendor`.
2. Fail if a patch does not apply (the pin changed underneath us).
3. Record the resulting tree hash in the build artifact, so a shipped binary can be
   traced back to an exact source state.