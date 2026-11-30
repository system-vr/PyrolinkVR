# Recommendation: retire the integer reference, rebuild it against the real transform

**Decision requested:** what happens to `codec/reference/PyrolinkVR.Codec.Reference`,
the integer CWT 5/3 implementation and its 26 tests.

**Recommendation: delete it and replace it with a float CDF 9/7 reference that
verifies *quantised-identical* output.**

---

## Why not keep it

It is correct code with real test value, and that is exactly the trap. It is now
documented in three places as "not the shipped transform", but a plausible,
passing, well-tested implementation of *the wrong algorithm* is worse than no
implementation:

1. **It invites misuse.** Someone implementing an encoder host will find a tested
   integer wavelet in the repo and assume it is the specification. The corrections
   live in prose; the code does not carry them.
2. **Its tests protect nothing.** 26 green tests that verify a transform the product
   does not use create a false impression of codec coverage. The number "26 codec
   tests" is misleading in a status table.
3. **Its rationale is void.** It was built on the assumption that integer
   arithmetic would give bit-exact cross-platform output at a quantiser boundary
   ([interface-contract §5](../interface-contract.md)). The real codec is float CDF 9/7
   with no integer stage, so that boundary does not exist.
4. **Keeping it costs attention.** Every document that mentions the codec now has to
   carry a disclaimer about the reference. That is a recurring tax.

## Why the replacement is worth building

Not for its own sake — for a specific, load-bearing purpose: **the determinism
question is unanswered and it is a shipping risk.**

The conformance model initially assumed byte-exact output was achievable. It is
not, through a float pipeline. The realistic target is:

> The **quantised coefficients** must agree between x64 and arm64. The floats only
> need to agree closely enough that no coefficient lands on the other side of a
> quantisation boundary.

That is a testable property, and it is the one that matters: if it holds, the two
ends produce identical bitstreams; if it fails, a coefficient flips and quality
drifts between encoder and decoder in ways that are nearly impossible to debug.

A float CDF 9/7 reference lets us:

- **quantify the actual float divergence** between a CPU scalar implementation and
  whatever the GPU produces, per coefficient, on real content;
- **audit vectors for near-boundary coefficients**, which is the specific failure
  mode ([conformance/README.md](../conformance/README.md) §determinism hazards lists
  the general problem; this makes it measurable);
- **state a defensible determinism stance** in the conformance docs instead of
  asserting bit-exactness that cannot hold.

Without it, the conformance harness has nothing to verify against except the GPU
itself, which is circular.

## What the replacement looks like

Small and targeted — this is a *reference*, not a codec port:

| Piece | Purpose |
|---|---|
| `Cdf97` | 1-D and 2-D forward/inverse lifting with the same `ALPHA/BETA/GAMMA/DELTA` and `K` from the vendored `shaders/dwt.comp`, in `double` so it is the "high precision truth" |
| `Float32Cdf97` | The same in `float`, to model what the GPU does and to measure the divergence from the `double` path |
| Quantiser | Match the vendored `dwt_quant_scale.h` exactly: scale = `code/8 + 0.25`, range 0.25–2.2, `ENCODE_QUANT_IDENTITY = 6`, ceiling on encode |
| Divergence harness | For a corpus of images: run both precisions, quantise, and report how many coefficients differ, plus the **minimum distance to a quantisation boundary** |

The last row is the actual deliverable: one number, the boundary margin, that says
whether cross-platform agreement is plausible and by how much.

**This does not need a GPU**, which is why it is worth doing purely on CPU using
the vendored constants that are already in the repo.

## What I would keep

The **dead-zone quantiser tests** are still useful: the quantiser logic (`MaxError`
covering both the dead band and the bin, quantise/dequantise as exact inverses) is
the kind of thing that has to be right in any wavelet codec, and the bugs the tests
caught were real. Fold those tests into the new reference rather than deleting them.

The **wavelet 5/3 tests** have no such value — they test a transform that does not
exist in the product. Delete.

## If you would rather not spend the time

Then delete the reference wholesale and **state the determinism stance in prose**:
"the transform is float; cross-platform agreement is verified by golden bitstream
vectors from the reference GPU, not by a CPU reference implementation." That is
honest and cheaper — it just leaves the near-boundary-coefficient risk
unquantified until it bites.

Either way, **keeping a well-tested implementation of the wrong transform is the one
option I would not take.**