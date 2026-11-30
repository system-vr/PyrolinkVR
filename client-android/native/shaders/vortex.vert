#version 450

layout(location = 0) out vec3 v_ray;
layout(location = 1) out vec2 v_uv;

layout(push_constant) uniform VortexPush {
    vec4 basis_c;     // xyz = center ray in tunnel space, w = time_sec
    vec4 basis_rx;    // xyz = right half-span in tunnel space, w = intensity
    vec4 basis_ry;    // xyz = up/down half-span in tunnel space, w = unused
    vec4 eye_offset;  // xyz = eye position offset in tunnel space (stereo parallax)
} pc;

void main() {
    vec2 corner = vec2(float((gl_VertexIndex << 1) & 2), float(gl_VertexIndex & 2));
    vec2 ndc = corner * 2.0 - 1.0;
    v_uv = corner;
    v_ray = pc.basis_c.xyz + ndc.x * pc.basis_rx.xyz + ndc.y * pc.basis_ry.xyz;
    gl_Position = vec4(ndc, 0.0, 1.0);
}
