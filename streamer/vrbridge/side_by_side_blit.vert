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

layout(location = 0) out vec2 out_uv;
layout(location = 1) out vec2 out_eye_uv;

void main() {
    vec2 corner = vec2(float((gl_VertexIndex << 1) & 2), float(gl_VertexIndex & 2));
    gl_Position = vec4(corner * vec2(2.0, 2.0) + vec2(-1.0, -1.0), 0.0, 1.0);
    out_uv = pc.uv_offset + corner * pc.uv_scale;
    out_eye_uv = corner;
}
