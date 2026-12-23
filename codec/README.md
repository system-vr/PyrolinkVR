# Codec (Pyrowave)

The intra-only GPU wavelet codec. Pinned to a single upstream commit on both
ends (`89f7e47d4abbf650c91fae766728af866c5e32a0`), with tracked fork patch
support for changes outside upstream.

## Documents

| Document | Purpose |
|---|---|
| [interface-contract.md](./interface-contract.md) | What the streamer and client need from the codec, as interfaces and binding constraints. |
| [PyrolinkVR.Codec](./PyrolinkVR.Codec) | The C# P/Invoke binding to `libpyrowave-shared-0.dll` consumed by the streamer. |
| [PyrolinkVR.Codec.Tests](./PyrolinkVR.Codec.Tests) | Interop tests against the real native codec; skip with a note when it has not been built. |
| [vendor/VENDORED.md](./vendor/VENDORED.md) | Provenance of the vendored copy, what was pruned, what is fetched separately, and the read-only rule. |
| [patches/README.md](./patches/README.md) | How fork patches are named, applied and verified (10 active patches, 1 disabled). |
| [conformance/README.md](./conformance/README.md) | Golden-vector harness and determinism rules. |

## Reference implementation

`reference/PyrolinkVR.Codec.Reference` implements **the transform the product
actually uses**: float CDF 9/7, matching `shaders/dwt.comp` and
`shaders/dwt_common.h` at the pin.

- `Cdf97Constants` — the five lifting constants, asserted **against the vendored
  header** by a test, so a transcription error cannot quietly make everything else
  verify the wrong transform.
- `Cdf97` — 1-D and 5-level 2-D lifting, generic over the float type so the same
  code runs in `double` (truth) and `float` (a full-precision GPU model).
- `DeadzoneQuantizer` — quantiser matching `dwt_quant_scale.h`.
- `DivergenceReport` — runs both precisions, quantises both, and reports how many
  coefficients disagree plus the **minimum distance to a quantisation boundary**.
  That margin indicates whether cross-platform agreement is plausible, since
  byte-exact float output is not attainable.

The previous integer CWT 5/3 implementation was **deleted**, not kept — see
[reference/RECOMMENDATION.md](./reference/RECOMMENDATION.md) for the reasoning.
The dead-zone quantiser and its tests were kept because quantisation behaviour
must hold across any wavelet transform.

## Why this codec

It is intra-only with independently decodable frames, and decode cost tracks
**coefficient count** rather than raw pixel count. Both properties are
load-bearing:

- Intra-only + stripe organisation ⇒ decode-while-streaming and no temporal
  error propagation across lost packets.
- Coefficient-count-driven decode ⇒ foveated streaming cuts *decode time*
  as well as bitrate so high-resolution frames fit an 11.11 ms display budget.

## Fork discipline

Every change on top of the upstream pin must remain cleanly separated from
`vendor/`:

- Any fork patches live in `patches/` as ordered diffs against the pin, one per
  concern, checked against `vendor-manifest.txt` (`scripts/check-vendor-integrity.ps1`).
- **Never** add inter-frame state (`previousFrame`) that would turn the codec
  into a temporal predictor with cross-frame error propagation.

## Status

**Vendored** at [vendor/](./vendor) — pin `89f7e47d…`, MIT, 2.0 MB, 91 files
(`eval-results/` pruned as a non-build input; see [vendor/VENDORED.md](./vendor/VENDORED.md)).

Build dependencies are **not** vendored: Granite (pinned `1b2d1801…` plus two
submodules) is fetched at build time in `scripts/build-codec.ps1` and
`scripts/build-codec-android.ps1`; generated shader headers are committed at the pin.

Fork patches in [patches/](./patches) apply on top of the vendored copy; see [patches/README.md](./patches/README.md) for the active patch series.

## Decisions made at vendoring

1. **Vendored, not consumed as a floating dependency.** Both ends must match the
   same bitstream pin, verified by the vendor manifest integrity check.
2. **Native binaries are built by script.** [scripts/build-codec.ps1](../scripts/build-codec.ps1)
   fetches Granite at pinned submodule SHAs and builds `libpyrowave-shared-0.dll`;
   a source-only checkout builds and tests cleanly with interop tests skipping until
   the DLL exists.