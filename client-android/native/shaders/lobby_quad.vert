#version 450

layout(location = 0) out vec2 v_uv;

layout(push_constant) uniform LobbyQuadPush {
    vec4 c00;
    vec4 c10;
    vec4 c01;
    vec4 c11;
    vec4 color;
    vec4 style; // x: 0 = textured UI panel, 1 = glowing laser beam, 2 = glowing reticle dot
} q;

const vec2 kUvs[6] = vec2[6](
    vec2(0.0, 0.0), vec2(1.0, 0.0), vec2(0.0, 1.0),
    vec2(0.0, 1.0), vec2(1.0, 0.0), vec2(1.0, 1.0)
);

void main() {
    vec2 uv = kUvs[gl_VertexIndex % 6];
    v_uv = uv;
    vec4 top = mix(q.c00, q.c10, uv.x);
    vec4 bot = mix(q.c01, q.c11, uv.x);
    gl_Position = mix(top, bot, uv.y);
}
