# Codec conformance and numeric determinism

Conformance design for the wavelet transform and coefficient determinism between
the Windows x64 streamer and Android arm64 client.

## Determinism rules

1. The quantised wavelet coefficients are integers; no floating-point state may
   cross a bitstream boundary.
2. rANS normalisation and table construction use integer arithmetic only.
3. Any platform-specific SIMD path must be proven bit-exact against the scalar
   reference; otherwise it stays behind a runtime flag and the golden vector
   run uses the scalar path.
4. Vectors are regenerated only on an intentional format change, together with
   a bump of `proto_version`.

## Determinism hazards to expect

Wavelet codecs are floating-point pipelines; forcing bit-exactness takes
discipline. The specific hazards, in the order they usually bite:

| Hazard | Why it breaks byte-exactness | Mitigation |
|---|---|---|
| FMA contraction | Compiler fuses `a*b+c` on some targets, not others | Compile the reference with FMA contraction disabled, or write it with explicit `fma` calls everywhere |
| Fast-math / reassociation | `-ffast-math` / MSVC `/fp:fast` reorder sums | Reference path must be `/fp:precise` (or `-ffp-contract=off`); never use fast-math in the codec |
| Transcendental functions | `exp`, `pow`, `log` differ by 1 ULP across libm | Use only integer or polynomial approximations with documented coefficients |
| Denormals and FTZ | GPU compute flushes denormals to zero; CPU may not | Flush to zero explicitly on both paths, or prove no denormals reach a boundary |
| `float` vs `double` intermediates | Different rounding at every step | Fix the precision of every intermediate in the spec, not just the I/O |
| Reduction order | Parallel sums accumulate differently | Fix the summation tree (or use a deterministic pairwise reduction) |
| Division | GPU and CPU divide can differ in last bit | Replace with reciprocal multiply by a fixed constant, or quantise before the boundary |

**The key architectural rule:** quantisation must happen **before** any
non-deterministic operation, so the integer coefficient stream—not the floats—is
what crosses a platform boundary. If a float ever reaches the bitstream, the
format is not portable and no amount of testing will fix it.

## What the harness must prove (and where it goes)

1. **Encoder determinism:** same input + same parameters ⇒ byte-identical
   bitstream, on every platform and every code path (scalar/SIMD).
2. **Decoder determinism:** same bitstream ⇒ byte-identical output planes.
3. **Cross-platform agreement:** Windows x64 encode and Android arm64 decode must
   align closely — tested through end-to-end device runs and native codec probes.
4. **Decode latency regression:** each vector records an expected decode time
   band, so a change that silently doubles decode cost fails the suite.

## What CI can and cannot do

- **CI (no GPU):** the scalar reference encoder/decoder and the golden vectors.
  This is the bulk of the protection and runs on every push at near-zero cost.
- **CI with GPU:** optional; if the runner has a Vulkan device, run the compute
  path against the same vectors. Do not require it — runner GPU availability is
  not guaranteed.
- **Device bench only:** arm64 cross-platform agreement and real Adreno decode
  timings. Reference vectors and expected byte counts are checked in; the device
  run compares against them rather than generating new goldens.

## Status

Determinism constraints are pinned through the C# CDF 9/7 reference model
(`codec/reference/PyrolinkVR.Codec.Reference`) against the vendored codec header
at commit `89f7e47d4abbf650c91fae766728af866c5e32a0` (`codec/vendor/`, verified by
`scripts/check-vendor-integrity.ps1`).