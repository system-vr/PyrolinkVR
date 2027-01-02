#version 450
// YCbCr (planar YUV420, three R8 planes) -> RGB for presentation.
//
// Colour maths matches the PC's BgraToNv12Converter exactly: **full-range BT.709 with
// centre chroma siting**. The streamer converts to full range, so applying limited-range
// scaling here would shift every value and mis-compare against the desktop viewer.
//
// Output is LINEAR. The eye swapchain is an _SRGB format, and the compositor re-encodes
// whatever the fragment shader writes. Writing the encoded (transfer-function) value
// directly would apply sRGB twice and come out washed out with crushed contrast. So the
// shader converts encoded+linear, and the swapchain's store does the encoding.
//
// The decoder writes full-range *gamma-encoded* Y/Cb/Cr (it treats them as plain samples,
// not as a linear-light signal), so the decoded RGB is sRGB-encoded and must be decoded
// before handing to the sRGB store.

precision mediump int;
precision highp float;

layout(location = 0) in vec2 v_eye_uv;
layout(location = 1) in vec2 v_periph_uv;
layout(location = 2) in vec2 v_focus_uv;
layout(location = 3) in vec3 v_mono_ray;
layout(location = 0) out mediump vec4 frag_color;

layout(constant_id = 0) const bool kDualPeriph = false;
layout(constant_id = 1) const bool kDualFocus = false;
layout(constant_id = 2) const bool kIsMono = false;
layout(constant_id = 3) const bool kIsFoveated = false;
// 0 = full / blend border, 1 = Foveated Streaming peripheral-only, 2 = Foveated Streaming focus-only
layout(constant_id = 4) const int kPassMode = 0;
layout(constant_id = 5) const bool kIsYCoCg = false;
layout(constant_id = 6) const bool kIsSingleWarped = false;

layout(set = 0, binding = 0) uniform mediump sampler2D u_plane_y;
layout(set = 0, binding = 1) uniform mediump sampler2D u_plane_cb;
layout(set = 0, binding = 2) uniform mediump sampler2D u_plane_cr;
layout(set = 0, binding = 3) uniform mediump sampler2D u_focus_y;
layout(set = 0, binding = 4) uniform mediump sampler2D u_focus_cb;
layout(set = 0, binding = 5) uniform mediump sampler2D u_focus_cr;
layout(set = 0, binding = 6) uniform mediump sampler2D u_motion_vectors;

// Full-range BT.709 inverse matrix (Kr = 0.2126, Kb = 0.0722) with chroma zero-point bias folded in.
const mediump mat3 kYuvToRgb = mat3(
    vec3(1.0,        1.0,        1.0),
    vec3(0.0,       -0.13397432 / 0.7152, 1.8556),
    vec3(1.5748,    -0.33480248 / 0.7152, 0.0));
const mediump vec3 kYuvBias = kYuvToRgb * vec3(0.0, -128.0 / 255.0, -128.0 / 255.0);

mediump vec3 decode_color(mediump float y, mediump float u, mediump float v) {
    if (kIsYCoCg) {
        mediump float co = u - (128.0 / 255.0);
        mediump float cg = v - (128.0 / 255.0);
        mediump float tmp = y - cg;
        return clamp(vec3(tmp + co, y + cg, tmp - co), 0.0, 1.0);
    }
    return clamp(kYuvToRgb * vec3(y, u, v) + kYuvBias, 0.0, 1.0);
}

// Snap sub-1-LSB codec black-level noise cleanly to exact OLED 0.0 (matching ahb_direct.frag)
// strictly below code 1/255 (0.00392) so faint 1..2/255 downscaled peripheral lines are never crushed.
mediump vec3 crush_black_floor(mediump vec3 c) {
    mediump float peak = max(c.r, max(c.g, c.b));
    return c * smoothstep(0.001, 0.003, peak);
}

// Exact IEC 61966-2-1 piecewise sRGB->linear EOTF (matching PC D3D11YuvShaderConverter's
// linear-light peripheral downscaler and the hardware _SRGB swapchain OETF) so diluted
// thin lines in 0.30x periphery conserve total linear light across the Focus boundary.
mediump vec3 srgb_to_linear(mediump vec3 c) {
    vec3 x = max(vec3(crush_black_floor(c)), vec3(0.0));
    vec3 lo = x * (1.0 / 12.92);
    vec3 hi = pow((x + 0.055) * (1.0 / 1.055), vec3(2.4));
    return mix(lo, hi, step(vec3(0.04045), x));
}

layout(push_constant) uniform Region {
    vec2 periph_offset;
    vec2 periph_scale;
    vec2 focus_offset;
    vec2 focus_scale;
    vec4 basis_c;
    vec4 basis_rx;
    vec4 basis_ry;
    vec4 mono_eye_dist;
    vec4 mono_inv_half;
    float dim_factor;
} region;

mediump float sample_sharpened_y(mediump sampler2D tex, vec2 uv, mediump float k) {
    mediump float c = texture(tex, uv).r;
    if (k <= 0.001) return c;
    vec2 step_uv = 1.0 / vec2(textureSize(tex, 0));
    mediump float n = texture(tex, uv + vec2(0.0, -step_uv.y)).r;
    mediump float s = texture(tex, uv + vec2(0.0,  step_uv.y)).r;
    mediump float e = texture(tex, uv + vec2( step_uv.x, 0.0)).r;
    mediump float w = texture(tex, uv + vec2(-step_uv.x, 0.0)).r;
    mediump float lo = min(c, min(min(n, s), min(e, w)));
    mediump float hi = max(c, max(max(n, s), max(e, w)));
    // Low-contrast noise deadzone (matching ahb_direct.frag) prevents sharpening 1-2 LSB
    // wavelet grain on dark scenes and flat gradients while keeping full sharpening on real edges.
    mediump float edge_gate = smoothstep(0.010, 0.030, hi - lo);
    // 2-ALU polynomial approximation of sqrt(ring_amp) avoids SFU sqrt across every sharpened pixel.
    mediump float ring_amp = clamp(min(lo, 1.0 - hi) / max(hi, 1e-4), 0.0, 1.0);
    mediump float k_eff = k * edge_gate * (ring_amp * (1.5 - 0.5 * ring_amp));
    mediump float detail = 4.0 * c - (n + s + e + w);
    return clamp(c + k_eff * detail, lo, hi);
}

mediump vec3 sample_yuv_periph(vec2 uv) {
    // Scale-aware peripheral sharpening (0 at <=0.35x, ramping up to base k at >=0.70x),
    // donut-modulated when foveated so the high-detail ring bordering the focus tile keeps
    // full sharpening while the outer FOV edge tapers smoothly to 0.3x.
    mediump float k_periph = region.basis_c.w;
    if (kIsFoveated && !kIsMono && k_periph > 0.001) {
        vec2 focus_center = region.focus_offset + 0.5 * region.focus_scale;
        float outerness = clamp(length((v_eye_uv - focus_center) / max(region.focus_scale, vec2(0.1))) - 0.5, 0.0, 1.0);
        // Skip the 4 extra CAS neighbor fetches in the far outer periphery (>= 0.85 outerness).
        k_periph = (outerness >= 0.85) ? 0.0 : (k_periph * mix(1.0, 0.3, outerness));
    }
    mediump float y = sample_sharpened_y(u_plane_y, uv, k_periph);
    if (kDualPeriph) {
        mediump vec2 cbcr = texture(u_plane_cb, uv).rg;
        return decode_color(y, cbcr.x, cbcr.y);
    }
    return decode_color(y, texture(u_plane_cb, uv).r, texture(u_plane_cr, uv).r);
}

mediump vec3 sample_yuv_focus(vec2 uv) {
    mediump float y = sample_sharpened_y(u_focus_y, uv, region.mono_inv_half.w);
    if (kDualFocus) {
        mediump vec2 cbcr = texture(u_focus_cb, uv).rg;
        return decode_color(y, cbcr.x, cbcr.y);
    }
    return decode_color(y, texture(u_focus_cb, uv).r, texture(u_focus_cr, uv).r);
}

float forward_foveation_warp_axis(float u, float a, float f, float s) {
    float span = f + (1.0 - f) * s;
    float p;
    if (u < a) {
        p = u * s;
    } else if (u <= a + f) {
        p = a * s + (u - a);
    } else {
        p = a * s + f + (u - a - f) * s;
    }
    return clamp(p / max(span, 1e-4), 0.0, 1.0);
}

mediump vec4 apply_white_fade(mediump vec3 linear_rgb) {
    mediump float wf = region.mono_inv_half.z;
    if (wf > 0.001) {
        linear_rgb = mix(linear_rgb, vec3(1.0), clamp(wf, 0.0, 1.0));
    }
    linear_rgb *= region.dim_factor;
    // True triangular-PDF interleaved-gradient dither (~0.5 LSB in darks, zero SFU sqrt) breaks up 8-bit OLED banding.
    // Clamp dither amplitude <= linear_rgb so pure black stays exact 0 and max(..., 0.0) never
    // rectifies symmetric dither into a positive DC lift, while preserving full dark-gradient blending.
    float ign1 = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
    float ign2 = fract(52.9829189 * fract(dot(gl_FragCoord.xy + vec2(17.0, 9.0), vec2(0.06711056, 0.00583715))));
    mediump float dither_tri = ign1 + ign2 - 1.0;
    mediump vec3 dither_amp = min((0.08 + 0.50 * linear_rgb) * (1.0 / 255.0), linear_rgb);
    linear_rgb = max(linear_rgb + dither_tri * dither_amp, vec3(0.0));
    return vec4(linear_rgb, 1.0);
}

void main() {
    if (kIsMono) {
        if (v_mono_ray.z >= -1e-4) {
            frag_color = apply_white_fade(vec3(0.008, 0.010, 0.014));
            return;
        }
        float t = (-region.mono_eye_dist.w - region.mono_eye_dist.z) / v_mono_ray.z;
        if (t <= 0.0) {
            frag_color = apply_white_fade(vec3(0.008, 0.010, 0.014));
            return;
        }
        vec2 hit = region.mono_eye_dist.xy + t * v_mono_ray.xy;
        vec2 screen_uv = vec2(hit.x * region.mono_inv_half.x + 0.5,
                              0.5 - hit.y * region.mono_inv_half.y);
        if (screen_uv.x < 0.0 || screen_uv.x > 1.0 || screen_uv.y < 0.0 || screen_uv.y > 1.0) {
            frag_color = apply_white_fade(vec3(0.008, 0.010, 0.014));
            return;
        }
        vec2 muv = region.periph_offset + screen_uv * region.periph_scale;
        mediump vec3 mrgb = sample_yuv_periph(muv);
        frag_color = apply_white_fade(srgb_to_linear(mrgb));
        return;
    }

    vec2 mv_delta = vec2(0.0);
    mediump float warp_factor = region.basis_rx.w;
    if (warp_factor > 0.001) {
        // For dedicated 2-layer focus pass (kPassMode == 3), v_eye_uv is in focus-tile [0,1]
        // space; map it into full-eye UV to sample the eye motion-vector field consistently.
        vec2 mv_uv = (kIsFoveated && kPassMode == 3)
            ? (region.focus_offset + v_eye_uv * region.focus_scale)
            : v_eye_uv;
        vec4 mv_sample = texture(u_motion_vectors, clamp(mv_uv, vec2(0.001), vec2(0.999)));
        // Confidence-gated warp (alpha channel carries [0..1] match confidence).
        mv_delta = mv_sample.xy * mv_sample.a * warp_factor;
    }

    if (kIsSingleWarped) {
        if (kPassMode == 3) {
            // OpenXR Layer-1 Focus pass over Vulkan YUV planes (single-stream warped stereo):
            // sample the exact linear foveal sub-rect at 1:1 texel density with smooth edge alpha.
            vec2 half_texel = 0.5 / max(vec2(textureSize(u_plane_y, 0)), vec2(1.0));
            vec2 lo_uv = region.periph_offset + half_texel;
            vec2 hi_uv = region.periph_offset + region.periph_scale - half_texel;
            vec2 stereo_uv = clamp(region.periph_offset + v_eye_uv * region.periph_scale, lo_uv, hi_uv);
            mediump float y = sample_sharpened_y(u_plane_y, stereo_uv, region.mono_inv_half.w);
            mediump vec3 rgb;
            if (kDualPeriph) {
                mediump vec2 cbcr = texture(u_plane_cb, stereo_uv).rg;
                rgb = decode_color(y, cbcr.x, cbcr.y);
            } else {
                rgb = decode_color(y, texture(u_plane_cb, stereo_uv).r, texture(u_plane_cr, stereo_uv).r);
            }
            mediump vec4 out_col = apply_white_fade(srgb_to_linear(rgb));
            // Wide elliptical radial falloff (alpha=1 inside r<=0.55, smooth fade to 0 at r=1.0)
            // eliminates straight rectangular box edges and 90-degree corners.
            vec2 p = v_eye_uv * 2.0 - 1.0;
            mediump float alpha = 1.0 - smoothstep(0.55, 1.0, length(p));
            frag_color = vec4(out_col.rgb * alpha, alpha);
            return;
        }
        vec2 pad_scale = (region.basis_c.x > 0.5 && region.basis_c.y > 0.5) ? region.basis_c.xy : vec2(1.0);
        vec2 eye_uv = clamp(v_eye_uv * pad_scale - mv_delta, vec2(0.001), vec2(0.999));
        float fx = clamp(region.basis_ry.w, 0.15, 0.90);
        float fy = (region.mono_inv_half.y > 0.05) ? clamp(region.mono_inv_half.y, 0.15, 0.90) : fx;
        vec2 a = region.focus_offset;
        vec2 s = clamp(region.focus_scale, vec2(0.10), vec2(1.0));
        float ex = forward_foveation_warp_axis(eye_uv.x, a.x, fx, s.x);
        float ey = forward_foveation_warp_axis(eye_uv.y, a.y, fy, s.y);
        vec2 stereo_uv = vec2(
            region.periph_offset.x + clamp(ex, 0.001, 0.999) * region.periph_scale.x,
            clamp(ey, 0.001, 0.999));
        // Apply full CAS sharpening inside the high-density fovea; taper off in compressed periphery.
        vec2 f_xy = vec2(fx, fy);
        vec2 fovea_center = a + 0.5 * f_xy;
        vec2 dist_out = max(abs(eye_uv - fovea_center) - 0.5 * f_xy, vec2(0.0));
        float sharpen_w = 1.0 - smoothstep(0.0, 0.14, length(dist_out));
        mediump float y = sample_sharpened_y(u_plane_y, stereo_uv, region.mono_inv_half.w * sharpen_w);
        mediump vec3 rgb;
        if (kDualPeriph) {
            mediump vec2 cbcr = texture(u_plane_cb, stereo_uv).rg;
            rgb = decode_color(y, cbcr.x, cbcr.y);
        } else {
            rgb = decode_color(y, texture(u_plane_cb, stereo_uv).r, texture(u_plane_cr, stereo_uv).r);
        }
        frag_color = apply_white_fade(srgb_to_linear(rgb));
        return;
    }

    if (kIsFoveated) {
        // Prevent packed side-by-side stereo periphery (Hybrid View 0) guard bands or
        // optical-flow warps from bleeding across the u = 0.5 mid-line into the other eye.
        vec2 periph_lo = vec2(region.periph_offset.x + 0.001, 0.001);
        vec2 periph_hi = vec2((region.periph_offset.x < 0.25 && region.periph_scale.x < 0.75) ? 0.499 : 0.999, 0.999);
        vec2 w_periph_uv = clamp(v_periph_uv - mv_delta, periph_lo, periph_hi);
        vec2 focus_scale_safe = max(region.focus_scale, vec2(0.05));
        vec2 focus_mv_delta = mv_delta / focus_scale_safe;
        vec2 w_focus_uv = v_focus_uv - focus_mv_delta;
        if (kPassMode == 1) {
            mediump vec3 rgb = sample_yuv_periph(w_periph_uv);
            frag_color = apply_white_fade(srgb_to_linear(rgb));
            return;
        }
        if (kPassMode == 2) {
            mediump vec3 rgb = sample_yuv_focus(clamp(w_focus_uv, vec2(0.001), vec2(0.999)));
            frag_color = apply_white_fade(srgb_to_linear(rgb));
            return;
        }
        if (kPassMode == 3) {
            // Never pixel-warp the high-res focus layer (prevents melting cockpit gauges & UI text).
            // Wide elliptical radial falloff (alpha=1 inside r<=0.55, smooth fade to 0 at r=1.0)
            // eliminates straight rectangular box edges and 90-degree corners on dark grids.
            mediump vec3 focus_rgb = sample_yuv_focus(v_eye_uv);
            vec2 p = v_eye_uv * 2.0 - 1.0;
            mediump float alpha = 1.0 - smoothstep(0.55, 1.0, length(p));
            mediump vec4 out_col = apply_white_fade(srgb_to_linear(focus_rgb));
            frag_color = vec4(out_col.rgb * alpha, alpha);
            return;
        }
        vec2 edge_dist = min(v_focus_uv, 1.0 - v_focus_uv);
        if (edge_dist.x >= 0.0 && edge_dist.y >= 0.0) {
            vec2 p = v_focus_uv * 2.0 - 1.0;
            float r = length(p);
            if (r < 1.0) {
                mediump vec3 focus_rgb = sample_yuv_focus(clamp(w_focus_uv, vec2(0.001), vec2(0.999)));
                if (r <= 0.55) {
                    frag_color = apply_white_fade(srgb_to_linear(focus_rgb));
                    return;
                }
                mediump vec3 periph_rgb = sample_yuv_periph(w_periph_uv);
                mediump float alpha = 1.0 - smoothstep(0.55, 1.0, r);
                frag_color = apply_white_fade(mix(srgb_to_linear(periph_rgb), srgb_to_linear(focus_rgb), alpha));
                return;
            }
        }
        mediump vec3 rgb = sample_yuv_periph(w_periph_uv);
        frag_color = apply_white_fade(srgb_to_linear(rgb));
        return;
    }

    vec2 puv = clamp(v_periph_uv - mv_delta, region.periph_offset, region.periph_offset + region.periph_scale);
    mediump vec3 rgb = sample_yuv_periph(puv);
    frag_color = apply_white_fade(srgb_to_linear(rgb));
}