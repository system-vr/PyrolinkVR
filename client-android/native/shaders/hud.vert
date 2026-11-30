#version 450
layout(location = 0) out vec2 v_uv;

layout(push_constant) uniform HudPush {
    vec4 c00;
    vec4 cu;
    vec4 cv;
} hud;

const vec2 kCorners[6] = vec2[6](
    vec2(0.0, 0.0), vec2(1.0, 0.0), vec2(0.0, 1.0),
    vec2(0.0, 1.0), vec2(1.0, 0.0), vec2(1.0, 1.0)
);

void main() {
    vec2 uv = kCorners[gl_VertexIndex % 6];
    v_uv = uv;
    gl_Position = hud.c00 + uv.x * hud.cu + uv.y * hud.cv;
}
