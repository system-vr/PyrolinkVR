#version 450
precision highp float;

layout(location = 0) in vec3 v_ray;
layout(location = 1) in vec2 v_uv;
layout(location = 0) out vec4 frag_color;

layout(push_constant) uniform VortexPush {
    vec4 basis_c;     // xyz = center ray, w = time_sec
    vec4 basis_rx;    // xyz = right span, w = intensity
    vec4 basis_ry;    // xyz = down span,  w = unused
    vec4 eye_offset;  // xyz = eye offset in tunnel space
} pc;

float hash21(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return fract((p3.x + p3.y) * p3.z);
}

// Fast polynomial atan2 approximation: avoids slow IEEE atan() trig and division by zero on mobile GPUs.
float fastAtan2(float y, float x) {
    float ax = abs(x);
    float ay = abs(y);
    float mn = min(ax, ay);
    float mx = max(ax, ay);
    float a = mn / max(mx, 1e-6);
    float s = a * a;
    float r = ((-0.0464964749 * s + 0.15931422) * s - 0.327622764) * s * a + a;
    if (ay > ax) r = 1.57079637 - r;
    if (x < 0.0) r = 3.14159265 - r;
    if (y < 0.0) r = -r;
    return r;
}

vec3 sampleCylinderLayer(vec3 ro, vec3 rd, float a, float invA, float b, float ro2, float dTheta,
                         float radius, float twist, float speed,
                         float sectorCount, float zScale, float layerSeed, float timeSec) {
    float c = ro2 - radius * radius;
    float disc = b * b - a * c;
    if (disc <= 0.0) return vec3(0.0);
    float t = (-b + sqrt(disc)) * invA;
    if (t <= 0.05) return vec3(0.0);

    vec3 hit = ro + rd * t;
    float dist = abs(hit.z);
    // Fade cleanly before grazing sectors become sub-pixel static noise.
    float depthFade = exp(-dist * 0.105) * smoothstep(0.22, 1.45, dist);
    if (depthFade < 0.004) return vec3(0.0);

    // Branch-safe analytical cell footprint (zero screen-space derivative quad-lane artifacts on Adreno).
    float dz = (radius * invA) * dTheta;
    float fwX = ((t * dTheta) / max(radius, 0.1) + abs(twist) * dz) * (0.15915494 * sectorCount);
    float fwZ = dz * zScale;
    float aliasFade = 1.0 - smoothstep(0.28, 0.78, max(fwX, fwZ));
    if (aliasFade <= 0.002) return vec3(0.0);

    float ang = fastAtan2(hit.y, hit.x) + twist * hit.z + timeSec * (0.08 * (layerSeed - 1.5));
    float zCoord = (hit.z + timeSec * speed) * zScale;

    float u = (ang * 0.15915494 + 0.5) * sectorCount;
    vec2 cell = vec2(floor(u), floor(zCoord));
    vec2 f = fract(vec2(u, zCoord));

    float h0 = hash21(cell + layerSeed * 17.3);
    if (h0 < 0.42) return vec3(0.0);

    float padX = 0.14 + 0.12 * hash21(cell + 7.1);
    float padZ = 0.08 + 0.14 * hash21(cell + 19.7);
    float aaX = clamp(fwX * 0.85, 0.11, 0.45);
    float aaZ = clamp(fwZ * 0.85, 0.10, 0.45);
    float bx = smoothstep(padX, padX + aaX, f.x) * (1.0 - smoothstep(1.0 - padX - aaX, 1.0 - padX, f.x));
    float bz = smoothstep(padZ, padZ + aaZ, f.y) * (1.0 - smoothstep(1.0 - padZ - aaZ, 1.0 - padZ, f.y));
    float block = bx * bz;
    if (block <= 0.002) return vec3(0.0);

    float pulse = 0.58 + 0.42 * sin(timeSec * (2.2 + 2.4 * h0) + h0 * 25.0);
    float cPick = hash21(cell * 1.37 + layerSeed * 5.9);

    vec3 colCyan   = vec3(0.04, 0.72, 1.00);
    vec3 colBlue   = vec3(0.15, 0.36, 1.00);
    vec3 colAmber  = vec3(1.00, 0.52, 0.14);
    vec3 colViolet = vec3(0.74, 0.24, 0.98);

    vec3 baseCol;
    if (cPick < 0.50) {
        baseCol = mix(colBlue, colCyan, cPick * 2.0);
    } else if (cPick < 0.77) {
        baseCol = mix(colAmber, vec3(1.00, 0.74, 0.34), (cPick - 0.50) / 0.27);
    } else if (cPick < 0.90) {
        baseCol = colCyan * 1.25;
    } else {
        baseCol = colViolet;
    }

    float bright = (0.45 + 1.15 * (h0 * h0)) * pulse;
    return baseCol * (block * bright * depthFade * aliasFade);
}

void main() {
    vec3 rd = normalize(v_ray);
    vec3 ro = pc.eye_offset.xyz;
    float timeSec = pc.basis_c.w;
    float intensity = clamp(pc.basis_rx.w, 0.0, 1.5);
    float whiteFade = clamp(pc.eye_offset.w, 0.0, 1.0);

    // Accelerate tunnel warp slightly as the white braindance flash builds
    float speedBoost = 1.0 + whiteFade * 1.4;

    // Deep indigo-black void backdrop + soft violet-blue volumetric tunnel halo (pow-free / NaN-safe)
    float centerAlign = max(0.0, -rd.z);
    float edge = max(0.0, 1.0 - centerAlign);
    float rimGlow = edge * edge * smoothstep(0.02, 0.55, edge);
    vec3 backdrop = mix(vec3(0.004, 0.006, 0.018), vec3(0.055, 0.028, 0.145), rimGlow);

    // Sweeping pulse wave down the tunnel
    float radialDot = clamp(length(rd.xy), 0.0, 1.0);
    float wv = max(0.0, sin(radialDot * 14.0 - timeSec * 4.2));
    wv *= wv;
    wv *= wv;
    float ringWave = 0.08 * wv * rimGlow;
    backdrop += vec3(0.03, 0.22, 0.45) * ringWave;

    // Hoist shared ray-cylinder quadratic terms once per pixel across nested layers.
    // In calm lobby mode (intensity <= 0.35, 720px offscreen), skip the tightest 128-sector layer.
    vec3 col = backdrop;
    float rayA = dot(rd.xy, rd.xy);
    if (rayA >= 1e-6) {
        bool calmLobby = (intensity <= 0.35);
        float dTheta = calmLobby ? 0.0025 : 0.0013;
        float invRayA = 1.0 / rayA;
        float rayB = dot(ro.xy, rd.xy);
        float ro2 = dot(ro.xy, ro.xy);
        vec3 c0 = sampleCylinderLayer(ro, rd, rayA, invRayA, rayB, ro2, dTheta, 2.15,  0.045, 5.4 * speedBoost, 72.0,  1.25, 1.0, timeSec);
        vec3 c1 = sampleCylinderLayer(ro, rd, rayA, invRayA, rayB, ro2, dTheta, 3.05, -0.032, 4.1 * speedBoost, 96.0,  0.92, 2.0, timeSec);
        col += c0 * 0.95 + c1 * 0.80;
        if (!calmLobby) {
            vec3 c2 = sampleCylinderLayer(ro, rd, rayA, invRayA, rayB, ro2, dTheta, 4.25,  0.018, 2.8 * speedBoost, 128.0, 0.65, 3.0, timeSec);
            col += c2 * 0.62;
        }
    }

    // Subtle soft bloom boost around bright cores + gentle filmic roll-off
    col = max(vec3(0.0), col * intensity);
    col = col / (col + vec3(0.82));

    // NaN-safe sRGB-to-linear curve for VK_FORMAT_*_SRGB swapchain, fading cleanly to white peak
    vec3 s = clamp(col, 0.0, 1.0);
    vec3 linearCol = s * (s * (s * 0.305306011 + 0.682171111) + 0.012522878);
    linearCol = clamp(mix(linearCol, vec3(1.0), whiteFade), 0.0, 1.0);
    frag_color = vec4(linearCol, 1.0);
}
