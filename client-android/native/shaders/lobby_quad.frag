#version 450
precision mediump float;

layout(location = 0) in vec2 v_uv;
layout(location = 0) out vec4 frag_color;

layout(set = 0, binding = 0) uniform sampler2D u_panel;

layout(push_constant) uniform LobbyQuadPush {
    vec4 c00;
    vec4 c10;
    vec4 c01;
    vec4 c11;
    vec4 color;
    vec4 style; // x: 0 = UI panel, 1 = laser beam, 2 = reticle dot
} q;

void main() {
    if (q.style.x < 0.5) {
        vec4 tex = texture(u_panel, v_uv);
        frag_color = tex * q.color;
    } else if (q.style.x < 1.5) {
        // Soft glowing laser ray across v_uv.x (0..1), fading cleanly from controller (v_uv.y=0) to target (v_uv.y=1)
        float dx = abs(v_uv.x - 0.5) * 2.0;
        float core = max(0.0, 1.0 - dx);
        float beam = core * core * core;
        float lenFade = smoothstep(0.0, 0.08, v_uv.y) * (0.55 + 0.45 * v_uv.y);
        float a = clamp(beam * lenFade * q.color.a, 0.0, 1.0);
        vec3 col = q.color.rgb * (0.6 + 0.9 * beam) * a;
        frag_color = vec4(col, a);
    } else {
        // Crisp glowing reticle dot + outer cyan ring
        vec2 p = (v_uv - 0.5) * 2.0;
        float r = length(p);
        float dotCore = 1.0 - smoothstep(0.22, 0.42, r);
        float ring = smoothstep(0.45, 0.62, r) * (1.0 - smoothstep(0.70, 0.92, r));
        float halo = max(0.0, 1.0 - r);
        float a = clamp((dotCore + ring * 0.85 + halo * halo * 0.25) * q.color.a, 0.0, 1.0);
        vec3 col = mix(q.color.rgb, vec3(1.0), dotCore * 0.7) * a;
        frag_color = vec4(col, a);
    }
}
