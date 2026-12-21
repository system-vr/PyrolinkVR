# PyroWave LogQuant + Compact1 — LogQuant + Compact1 Specification

Normative specification for the active PyroWave LogQuant + Compact1 wire format implemented in `codec/patches/bitstream/logquant-compact1.patch`, with precompiled SPIR-V headers under `codec/overlay/shaders/logquant_compact1/`.

LogQuant + Compact1 is a 128-way subgroup-parallel intra-frame extension to PyroWave v1 with **0 ms added latency** and full backward compatibility for Bitstream v1 clients.

---

## 1. Capability Negotiation

- **Client → Host (`DEV1` byte `+6`, bit 5):** `kClientCapLogQuantCompact1 = 0x20` (`BringUpHandshake.ClientCapLogQuantCompact1`).
- **Host → Client (`RoleHostReply` `extra_flags`, bit 1):** `kHostFlagLogQuantCompact1 = 0x02` (`BringUpHandshake.HostFlagLogQuantCompact1`).
- **Runtime override:** Setting `PYROWAVE_LOGQUANT_COMPACT1=0` on the host forces Bitstream v1; clients that do not advertise `kClientCapLogQuantCompact1` remain on Bitstream v1 automatically.
- **Codec C API:** Enabled per encoder/decoder instance via `pyrowave_encoder_set_logquant_compact1()` and `pyrowave_decoder_set_logquant_compact1()`.

---

## 2. Log-Spaced Quant Scale (`dwt_quant_scale.h` + `pyrowave_encoder.cpp`)

Replaces v1's linear `code / 8.0 + 0.25` ramp with a uniform 9.05% log-spaced scale covering `[0.50, 1.834]`:

```glsl
float decode_quant_scale_v2(uint code) { return 0.5 * exp2(float(code) * 0.125); }
uint encode_quant_scale_v2(float scale) {
    float s = clamp(scale, 0.5, 1.834008);
    return clamp(uint(ceil(log2(s * 2.0) * 8.0 - 1e-6)), 0u, 15u);
}
```

- Exact identity (`1.0`) at `ENCODE_QUANT_IDENTITY_V2 = 8`.

---

## 3. 32×32 Packet Layout (`block_packing_v2.comp` / `wavelet_dequant_v2.comp`)

Inside each active 32×32 block, the leading 8-byte header is unchanged from v1, followed by a 2-byte `compact1_ballot` and variable-size 2-byte / 3-byte per-8×8 headers with `O(1)` parallel random access:

1. **`[0..7]` — Standard v1 Block Header (8 B):**
   - `word0`: `ballot | (payload_words << 16) | (seq << 28)`
   - `word1`: `quant_code | (block_index << 8)`
2. **`[8..9]` — `compact1_ballot` (`uint16_le`, 2 B):**
   - Subset of `ballot`: bit `i` is `1` iff active 8×8 block `i` uses the 2-byte `Compact1` header (every active 4×2 sub-block has at most 1 magnitude bitplane).
3. **`[10..]` — Per-Active-8×8 Headers (in `ballot` order):**
   - `O(1)` byte offset for active block `k`: `10 + 3 * a_before - c_before`, where `a_before` is the count of active 8×8 blocks before `k` and `c_before` is the count of `Compact1` blocks before `k`.
   - **`Compact1` (2 B):** `[act_mask, qscale]` (`act_mask` = 8-bit active 4×2 sub-block mask; each active sub-block implicitly carries 1 bitplane).
   - **`RawMulti` (3 B):** `[cw_lo, cw_hi, qbits | (qscale << 4)]` (identical codeword representation to v1).
4. **`[pay..]` — Raw Magnitude Bitplanes:** Identical to v1.
5. **`[sgn..]` — Packed Sign Bits:** Identical to v1.

---

## 4. Regenerating Precompiled SPIR-V Shaders

All 9 compute shader variants (`wavelet_quant_v2_fp16`, `analyze_rate_control_v2`, `block_packing_v2`, and `wavelet_dequant[_packed]_v2_m{0,1,2}`) are compiled via the Android NDK's `glslc.exe` and committed under `codec/overlay/shaders/logquant_compact1/`:

```powershell
.\scripts\compile-logquant-compact1-spv.ps1
.\scripts\check-vendor-integrity.ps1
```
