#version 450
precision mediump float;

layout(set = 0, binding = 0) uniform sampler2D u_vortex;

layout(location = 0) in vec2 v_uv;
layout(location = 0) out vec4 frag_color;

void main() {
    frag_color = texture(u_vortex, v_uv);
}
