#version 450

layout(push_constant) uniform Region {
    vec2 uv_offset;
    vec2 uv_scale;
    float encode_srgb;
    float reproject;
    float alpha_out_border;
    float pad0;
    vec4 eye_tan;
    vec4 par_tan;
    vec4 rot_r0;
    vec4 rot_r1;
    vec4 rot_r2;
} pc;

layout(set = 0, binding = 0) uniform sampler2D u_source;

layout(location = 0) in vec2 in_uv;
layout(location = 1) in vec2 in_eye_uv;
layout(location = 0) out vec4 out_color;

void main() {
    vec2 sample_uv = in_uv;
    if (pc.reproject > 0.5) {
        float x_eye = mix(pc.eye_tan.x, pc.eye_tan.y, in_eye_uv.x);
        float y_eye = mix(pc.eye_tan.z, pc.eye_tan.w, in_eye_uv.y);
        vec3 dir_eye = vec3(x_eye, y_eye, -1.0);
        vec3 dir_head = vec3(dot(pc.rot_r0.xyz, dir_eye),
                             dot(pc.rot_r1.xyz, dir_eye),
                             dot(pc.rot_r2.xyz, dir_eye));
        float inv_neg_z = 1.0 / max(-dir_head.z, 1e-4);
        float tx = dir_head.x * inv_neg_z;
        float ty = dir_head.y * inv_neg_z;
        float u_par = (tx - pc.par_tan.x) / (pc.par_tan.y - pc.par_tan.x);
        float v_par = (pc.par_tan.z - ty) / (pc.par_tan.z - pc.par_tan.w);
        if (u_par < 0.0 || u_par > 1.0 || v_par < 0.0 || v_par > 1.0) {
            out_color = vec4(0.0, 0.0, 0.0, pc.alpha_out_border);
            return;
        }
        sample_uv = pc.uv_offset + vec2(u_par, v_par) * pc.uv_scale;
    }

    vec4 c = texture(u_source, sample_uv);
    if (pc.encode_srgb > 0.5) {
        vec3 x = clamp(c.rgb, 0.0, 1.0);
        vec3 lo = 12.92 * x;
        vec3 hi = 1.055 * pow(max(x, vec3(1e-6)), vec3(1.0 / 2.4)) - 0.055;
        c.rgb = mix(lo, hi, step(vec3(0.0031308), x));
    }
    out_color = c;
}
