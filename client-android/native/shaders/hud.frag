#version 450
layout(location = 0) in vec2 v_uv;
layout(location = 0) out vec4 frag_color;

layout(set = 0, binding = 0) uniform sampler2D u_hud_tex;

void main() {
    vec4 c = texture(u_hud_tex, v_uv);
    frag_color = vec4(pow(c.rgb, vec3(2.2)), c.a);
}
