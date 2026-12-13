#version 450
layout(location = 0) in vec2 v_uv;
layout(location = 0) out vec4 frag_color;

layout(set = 0, binding = 0) uniform sampler2D u_hud_tex;

void main() {
    vec4 c = texture(u_hud_tex, v_uv);
    if (c.a <= 0.001) discard;
    vec3 lin = c.rgb * (c.rgb * (c.rgb * 0.305306011 + 0.682171111) + 0.012522878);
    frag_color = vec4(lin, c.a);
}
