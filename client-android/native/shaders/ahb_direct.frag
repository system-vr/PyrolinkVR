#version 450
// 1-pass direct AHardwareBuffer -> Eye swapchain defoveation fragment shader.
// Samples the MediaCodec AHardwareBuffer directly through an immutable VkSamplerYcbcrConversion
// (full-range BT.709), eliminating the intermediate ahb_to_yuv.comp RGB->YUV->RGB double
// conversion and preserving full 10-bit P010 precision straight into the OpenXR swapchain.

precision mediump int;
precision highp float;

layout(location = 0) in vec2 v_eye_uv;
layout(location = 1) in vec2 v_periph_uv;
layout(location = 2) in vec2 v_focus_uv;
layout(location = 3) in vec3 v_mono_ray;
layout(location = 0) out mediump vec4 frag_color;

layout(set = 0, binding = 0) uniform mediump sampler2D u_ahb_rgb;
layout(set = 0, binding = 1) uniform mediump sampler2D u_motion_vectors;

layout(push_constant) uniform Region {
    vec2 periph_offset; // (eye == 0 ? 0.0 : 0.5 * uv_scale.x, 0.0)
    vec2 periph_scale;  // (0.5 * uv_scale.x, uv_scale.y)
    vec2 focus_offset;  // (eye_ax, eye_ay)
    vec2 focus_scale;   // (density_x, density_y)
    vec4 basis_c;       // xy = guard-band UV scale (pad/render) on Layer 0; w > 0.5 => Layer-1 Focus pass
    vec4 basis_rx;      // w = motion reprojection warp_factor
    vec4 basis_ry;      // w = fovea_x
    vec4 mono_eye_dist; // xy = (1.0 / ahb_w, 1.0 / ahb_h), zw = (clamp_max_u, clamp_max_v)
    vec4 mono_inv_half; // x = fovea_x, y = fovea_y, z = white_fade, w = cas_k
    float dim_factor;
} region;

const mediump vec3 kLumaW = vec3(0.2126, 0.7152, 0.0722);

// Snap sub-1-LSB codec black-level noise cleanly to exact OLED 0.0 strictly below code
// 1/255 (0.00392) so faint 1..2/255 downscaled peripheral grid lines are never crushed.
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

// Match yuv2rgb.frag's zero-DC-bias triangular-PDF IGN OLED dither (amplitude <= linear_rgb)
// so Layer 0 (HEVC) and Layer 1 (PyroWave) share identical smooth dark-gradient blending.
mediump vec3 apply_oled_dither(mediump vec3 linear_rgb) {
    float ign1 = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
    float ign2 = fract(52.9829189 * fract(dot(gl_FragCoord.xy + vec2(17.0, 9.0), vec2(0.06711056, 0.00583715))));
    mediump float dither_tri = ign1 + ign2 - 1.0;
    mediump vec3 dither_amp = min((0.08 + 0.50 * linear_rgb) * (1.0 / 255.0), linear_rgb);
    return max(linear_rgb + dither_tri * dither_amp, vec3(0.0));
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

mediump vec3 sample_sharpened_rgb(vec2 uv, vec2 lo_uv, vec2 hi_uv, mediump float k) {
    mediump vec3 c = clamp(texture(u_ahb_rgb, uv).rgb, 0.0, 1.0);
    if (k <= 0.001) return c;
    vec2 step_uv = region.mono_eye_dist.xy;
    mediump float cy = dot(c, kLumaW);
    mediump float ny = dot(clamp(texture(u_ahb_rgb, clamp(uv + vec2(0.0, -step_uv.y), lo_uv, hi_uv)).rgb, 0.0, 1.0), kLumaW);
    mediump float sy = dot(clamp(texture(u_ahb_rgb, clamp(uv + vec2(0.0,  step_uv.y), lo_uv, hi_uv)).rgb, 0.0, 1.0), kLumaW);
    mediump float ey = dot(clamp(texture(u_ahb_rgb, clamp(uv + vec2( step_uv.x, 0.0), lo_uv, hi_uv)).rgb, 0.0, 1.0), kLumaW);
    mediump float wy = dot(clamp(texture(u_ahb_rgb, clamp(uv + vec2(-step_uv.x, 0.0), lo_uv, hi_uv)).rgb, 0.0, 1.0), kLumaW);
    mediump float lo = min(cy, min(min(ny, sy), min(ey, wy)));
    mediump float hi = max(cy, max(max(ny, sy), max(ey, wy)));
    // Low-contrast noise deadzone prevents sharpening codec quantization grit on flat walls/menus.
    mediump float edge_gate = smoothstep(0.010, 0.030, hi - lo);
    mediump float ring_amp = clamp(min(lo, 1.0 - hi) / max(hi, 1e-4), 0.0, 1.0);
    mediump float k_eff = k * edge_gate * (ring_amp * (1.5 - 0.5 * ring_amp));
    mediump float detail = 4.0 * cy - (ny + sy + ey + wy);
    mediump float y_out = clamp(cy + k_eff * detail, lo, hi);
    return clamp(c + vec3(y_out - cy), 0.0, 1.0);
}

void main() {
    vec2 half_texel = 0.5 * region.mono_eye_dist.xy;
    vec2 lo_uv = region.periph_offset + half_texel;
    vec2 hi_uv = min(region.periph_offset + region.periph_scale - half_texel, region.mono_eye_dist.zw);

    if (region.basis_c.w > 0.5) {
        // OpenXR Layer-1 Focus pass: sample the exact linear foveal sub-rect from the packed AHB
        // at 1:1 texel density without motion-warping UI/gauges, with smooth edge alpha feather.
        vec2 stereo_uv = clamp(region.periph_offset + v_eye_uv * region.periph_scale, lo_uv, hi_uv);
        mediump vec3 rgb = sample_sharpened_rgb(stereo_uv, lo_uv, hi_uv, region.mono_inv_half.w);
        mediump vec3 linear_rgb = srgb_to_linear(rgb);
        mediump float wf = region.mono_inv_half.z;
        if (wf > 0.001) {
            linear_rgb = mix(linear_rgb, vec3(1.0), clamp(wf, 0.0, 1.0));
        }
        linear_rgb = apply_oled_dither(linear_rgb * region.dim_factor);
        vec2 p = v_eye_uv * 2.0 - 1.0;
        mediump float alpha = 1.0 - smoothstep(0.55, 1.0, length(p));
        frag_color = vec4(linear_rgb * alpha, alpha);
        return;
    }

    vec2 mv_delta = vec2(0.0);
    mediump float warp_factor = region.basis_rx.w;
    if (warp_factor > 0.001) {
        vec4 mv_sample = texture(u_motion_vectors, clamp(v_eye_uv, vec2(0.001), vec2(0.999)));
        mv_delta = mv_sample.xy * mv_sample.a * warp_factor;
    }

    vec2 pad_scale = (region.basis_c.x > 0.5 && region.basis_c.y > 0.5) ? region.basis_c.xy : vec2(1.0);
    vec2 eye_uv = clamp(v_eye_uv * pad_scale - mv_delta, vec2(0.001), vec2(0.999));
    float fx = clamp(region.basis_ry.w, 0.15, 0.90);
    float fy = (region.mono_inv_half.y > 0.05) ? clamp(region.mono_inv_half.y, 0.15, 0.90) : fx;
    vec2 a = region.focus_offset;
    vec2 s = clamp(region.focus_scale, vec2(0.10), vec2(1.0));
    float ex = forward_foveation_warp_axis(eye_uv.x, a.x, fx, s.x);
    float ey = forward_foveation_warp_axis(eye_uv.y, a.y, fy, s.y);

    vec2 stereo_uv = clamp(region.periph_offset + vec2(ex, ey) * region.periph_scale, lo_uv, hi_uv);

    vec2 f_xy = vec2(fx, fy);
    vec2 fovea_center = a + 0.5 * f_xy;
    vec2 dist_out = max(abs(eye_uv - fovea_center) - 0.5 * f_xy, vec2(0.0));
    float sharpen_w = 1.0 - smoothstep(0.0, 0.14, length(dist_out));
    mediump vec3 rgb = sample_sharpened_rgb(stereo_uv, lo_uv, hi_uv, region.mono_inv_half.w * sharpen_w);

    mediump vec3 linear_rgb = srgb_to_linear(rgb);
    mediump float wf = region.mono_inv_half.z;
    if (wf > 0.001) {
        linear_rgb = mix(linear_rgb, vec3(1.0), clamp(wf, 0.0, 1.0));
    }
    linear_rgb = apply_oled_dither(linear_rgb * region.dim_factor);
    frag_color = vec4(linear_rgb, 1.0);
}
