#version 450
// Fullscreen triangle generated from gl_VertexIndex — no vertex buffer, no attributes.
// A single oversized triangle is cheaper than two quad triangles and has no diagonal
// seam. Vertices map to NDC (-1,-1), (3,-1), (-1,3); the visible region is uv 0..1.
//
// The UV region selects which part of the decoded canvas this eye shows. For a side-by-side
// stereo frame the left eye samples u 0..0.5 and the right eye 0.5..1; for a mono frame both
// eyes sample the whole canvas. Showing the same half to both eyes is what makes an image
// look flat, so this selection is the whole of stereo presentation.
layout(location = 0) out vec2 v_eye_uv;
layout(location = 1) out vec2 v_periph_uv;
layout(location = 2) out vec2 v_focus_uv;
layout(location = 3) out vec3 v_mono_ray;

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
} region;

void main() {
    vec2 corner = vec2(float((gl_VertexIndex << 1) & 2), float(gl_VertexIndex & 2));
    vec2 ndc = corner * 2.0 - 1.0;
    v_eye_uv = corner;
    v_periph_uv = region.periph_offset + corner * region.periph_scale;
    v_focus_uv = (region.focus_scale.x > 0.0 && region.focus_scale.y > 0.0)
        ? (corner - region.focus_offset) / region.focus_scale
        : vec2(-1.0);
    v_mono_ray = region.basis_c.xyz + ndc.x * region.basis_rx.xyz + ndc.y * region.basis_ry.xyz;
    gl_Position = vec4(ndc, 0.0, 1.0);
}