#!/usr/bin/env python3
"""
Zero-dependency, 100% original Cyberpunk Void Hands glTF 2.0 (.glb) generator.

Generates rigged 26-joint OpenXR-compatible left.glb (organic human hand with
subdermal cyan cyberware traces + brushed titanium LED cuff) and right.glb
(beveled dark gunmetal prosthetic armor + brushed gold hinges & knuckle bridge +
woven 2x2 twill carbon-fiber palm + copper flex cables + cyan/amber LEDs),
complete with embedded 512x512 procedural PBR PNG maps (baseColor, normal,
metallicRoughness/ORM, emissive).

Uses only the Python standard library (json, math, os, struct, zlib).
License / Attribution: 100% original procedural asset; zero attribution required.
"""

import json
import math
import os
import struct
import zlib

# Canonical OpenXR 26-joint naming (matches match_oxr_joint_index() 1:1)
OXR_JOINT_NAMES = [
    "palm", "wrist",
    "thumb-metacarpal", "thumb-proximal", "thumb-distal", "thumb-tip",
    "index-metacarpal", "index-proximal", "index-intermediate", "index-distal", "index-tip",
    "middle-metacarpal", "middle-proximal", "middle-intermediate", "middle-distal", "middle-tip",
    "ring-metacarpal", "ring-proximal", "ring-intermediate", "ring-distal", "ring-tip",
    "little-metacarpal", "little-proximal", "little-intermediate", "little-distal", "little-tip",
]

# Parent index in OXR_JOINT_NAMES (-1 for root wrist)
OXR_PARENTS = [
    1, -1,                  # 0: palm -> wrist, 1: wrist -> root
    1, 2, 3, 4,             # 2..5: thumb
    1, 6, 7, 8, 9,          # 6..10: index
    1, 11, 12, 13, 14,      # 11..15: middle
    1, 16, 17, 18, 19,      # 16..20: ring
    1, 21, 22, 23, 24,      # 21..25: little
]

# Child index used to orient each joint's -Z distal axis (-1 = inherit parent)
OXR_PRIMARY_CHILD = [
    -1, 0,
    3, 4, 5, -1,
    7, 8, 9, 10, -1,
    12, 13, 14, 15, -1,
    17, 18, 19, 20, -1,
    22, 23, 24, 25, -1,
]


# ---------------------------------------------------------------------------
# Vector / Matrix / Quaternion helpers
# ---------------------------------------------------------------------------

def v_add(a, b):
    return (a[0] + b[0], a[1] + b[1], a[2] + b[2])


def v_sub(a, b):
    return (a[0] - b[0], a[1] - b[1], a[2] - b[2])


def v_mul(a, s):
    return (a[0] * s, a[1] * s, a[2] * s)


def v_lerp(a, b, t):
    return (a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t)


def v_dot(a, b):
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def v_cross(a, b):
    return (
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    )


def v_len(a):
    return math.sqrt(a[0] * a[0] + a[1] * a[1] + a[2] * a[2])


def v_norm(a, fallback=(0.0, 1.0, 0.0)):
    l = v_len(a)
    if l < 1e-8:
        return fallback
    return (a[0] / l, a[1] / l, a[2] / l)


def mat3_to_quat(x, y, z):
    """Convert orthonormal basis columns (x, y, z) to glTF quaternion [qx, qy, qz, qw]."""
    m00, m01, m02 = x[0], y[0], z[0]
    m10, m11, m12 = x[1], y[1], z[1]
    m20, m21, m22 = x[2], y[2], z[2]
    tr = m00 + m11 + m22
    if tr > 0.0:
        s = math.sqrt(tr + 1.0) * 2.0
        qw = 0.25 * s
        qx = (m21 - m12) / s
        qy = (m02 - m20) / s
        qz = (m10 - m01) / s
    elif m00 > m11 and m00 > m22:
        s = math.sqrt(1.0 + m00 - m11 - m22) * 2.0
        qw = (m21 - m12) / s
        qx = 0.25 * s
        qy = (m01 + m10) / s
        qz = (m02 + m20) / s
    elif m11 > m22:
        s = math.sqrt(1.0 + m11 - m00 - m22) * 2.0
        qw = (m02 - m20) / s
        qx = (m01 + m10) / s
        qy = 0.25 * s
        qz = (m12 + m21) / s
    else:
        s = math.sqrt(1.0 + m22 - m00 - m11) * 2.0
        qw = (m10 - m01) / s
        qx = (m02 + m20) / s
        qy = (m12 + m21) / s
        qz = 0.25 * s
    n = math.sqrt(qx * qx + qy * qy + qz * qz + qw * qw)
    return [qx / n, qy / n, qz / n, qw / n]


def basis_to_mat4_col_major(x, y, z, t):
    """Return 16-float column-major 4x4 rigid transform."""
    return [
        x[0], x[1], x[2], 0.0,
        y[0], y[1], y[2], 0.0,
        z[0], z[1], z[2], 0.0,
        t[0], t[1], t[2], 1.0,
    ]


def rigid_inv_col_major(x, y, z, t):
    """Inverse of rigid [X Y Z t; 0 0 0 1] in glTF column-major order."""
    itx = -v_dot(x, t)
    ity = -v_dot(y, t)
    itz = -v_dot(z, t)
    return [
        x[0], y[0], z[0], 0.0,
        x[1], y[1], z[1], 0.0,
        x[2], y[2], z[2], 0.0,
        itx,  ity,  itz,  1.0,
    ]


def mat3_mul_vec(x, y, z, v):
    return (
        x[0] * v[0] + y[0] * v[1] + z[0] * v[2],
        x[1] * v[0] + y[1] * v[1] + z[1] * v[2],
        x[2] * v[0] + y[2] * v[1] + z[2] * v[2],
    )


def mat3_transpose_mul_vec(x, y, z, v):
    return (v_dot(x, v), v_dot(y, v), v_dot(z, v))


# ---------------------------------------------------------------------------
# Pure-Python 8-bit RGBA PNG Encoder
# ---------------------------------------------------------------------------

def encode_png_rgba(w, h, rows):
    """Encode a list of h bytearray rows (each w*4 bytes RGBA) into a valid PNG."""
    raw = bytearray()
    for row in rows:
        raw.append(0)  # filter type 0 (None)
        raw.extend(row)

    def chunk(tag, data):
        crc = zlib.crc32(tag + data) & 0xFFFFFFFF
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)

    ihdr = struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)
    idat = zlib.compress(bytes(raw), level=6)
    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", ihdr)
        + chunk(b"IDAT", idat)
        + chunk(b"IEND", b"")
    )


def clamp_u8(v):
    if v <= 0.0:
        return 0
    if v >= 255.0:
        return 255
    return int(v)


def hash2d(ix, iy):
    """Fast deterministic integer hash returning [0, 1)."""
    n = (ix * 374761393 + iy * 668265263) & 0xFFFFFFFF
    n = ((n ^ (n >> 13)) * 1274126177) & 0xFFFFFFFF
    return ((n ^ (n >> 16)) & 0xFFFF) / 65535.0


# ---------------------------------------------------------------------------
# Procedural 512x512 PBR Texture Generators
# ---------------------------------------------------------------------------

def gen_skin_textures(size=512):
    """Organic skin with subtle pores, knuckle creases, subdermal panel lines & cyan traces."""
    base_rows = []
    norm_rows = []
    orm_rows = []
    em_rows = []

    sin_u = [math.sin(2.0 * math.pi * x / size * 24.0) for x in range(size)]
    sin_u2 = [math.sin(2.0 * math.pi * x / size * 64.0) for x in range(size)]
    cos_u = [math.cos(2.0 * math.pi * x / size * 48.0) for x in range(size)]

    for y in range(size):
        v = y / float(size)
        b_row = bytearray(size * 4)
        n_row = bytearray(size * 4)
        o_row = bytearray(size * 4)
        e_row = bytearray(size * 4)

        sv1 = math.sin(2.0 * math.pi * v * 28.0)
        sv2 = math.sin(2.0 * math.pi * v * 72.0)
        # Subtle knuckle crease bands around v=0.35, 0.62, 0.82
        crease = (
            math.exp(-((v - 0.35) * 32.0) ** 2) * 0.65
            + math.exp(-((v - 0.62) * 36.0) ** 2) * 0.55
            + math.exp(-((v - 0.82) * 40.0) ** 2) * 0.45
        )
        # Subtle warm blush toward fingertips & knuckles
        blush = 0.08 * math.sin(v * math.pi) + 0.06 * crease

        for x in range(size):
            u = x / float(size)
            idx = x * 4

            # Micro-pore & fine skin grain
            pore = (sin_u[x] * sv1 * 0.5 + sin_u2[x] * sv2 * 0.5)
            grain = (hash2d(x >> 1, y >> 1) - 0.5) * 0.14

            # Subdermal cyberware trace lines on dorsal panel region (u in [0.18, 0.82], v in [0.08, 0.46])
            trace_seam = 0.0
            trace_glow = 0.0
            if 0.08 < v < 0.48:
                # Two crisp symmetric circuit lines + branching chevron
                d1 = abs(abs(u - 0.5) - (0.14 + 0.08 * math.sin(v * 6.0)))
                d2 = abs(v - 0.24 - 0.06 * abs(u - 0.5))
                if d1 < 0.0055 or (d2 < 0.005 and 0.22 < u < 0.78):
                    trace_seam = 1.0
                if d1 < 0.0026 or (d2 < 0.0024 and 0.24 < u < 0.76):
                    trace_glow = 1.0

            # Warm realistic skin albedo (sRGB)
            r = 216.0 + blush * 24.0 + pore * 4.0 + grain * 18.0 - crease * 14.0
            g = 166.0 - blush * 10.0 + pore * 3.5 + grain * 14.0 - crease * 15.0
            b = 140.0 - blush * 12.0 + pore * 3.0 + grain * 12.0 - crease * 13.0

            if trace_seam > 0.5:
                r *= 0.32
                g *= 0.36
                b *= 0.42

            b_row[idx] = clamp_u8(r)
            b_row[idx + 1] = clamp_u8(g)
            b_row[idx + 2] = clamp_u8(b)
            b_row[idx + 3] = 255

            # Tangent-space normal map (micro pores + crease + seam bevel)
            nx = cos_u[x] * sv1 * 0.08 + grain * 0.25
            ny = sv2 * 0.07 + (crease * 0.22 if v < 0.5 else -crease * 0.18)
            if trace_seam > 0.5:
                nx += 0.35 if u > 0.5 else -0.35
            nz = math.sqrt(max(0.1, 1.0 - nx * nx - ny * ny))
            n_row[idx] = clamp_u8((nx * 0.5 + 0.5) * 255.0)
            n_row[idx + 1] = clamp_u8((ny * 0.5 + 0.5) * 255.0)
            n_row[idx + 2] = clamp_u8((nz * 0.5 + 0.5) * 255.0)
            n_row[idx + 3] = 255

            # ORM: R=AO, G=Roughness (~0.58), B=Metallic (0.0 on skin, 0.75 on seam)
            ao = 248.0 - crease * 28.0 - trace_seam * 60.0
            rough = 148.0 + pore * 10.0 - trace_seam * 70.0
            metal = 190.0 if trace_seam > 0.5 else 0.0
            o_row[idx] = clamp_u8(ao)
            o_row[idx + 1] = clamp_u8(rough)
            o_row[idx + 2] = clamp_u8(metal)
            o_row[idx + 3] = 255

            # Emissive: glowing cyan subdermal traces
            if trace_glow > 0.5:
                e_row[idx] = 55
                e_row[idx + 1] = 235
                e_row[idx + 2] = 255
            e_row[idx + 3] = 255

        base_rows.append(b_row)
        norm_rows.append(n_row)
        orm_rows.append(o_row)
        em_rows.append(e_row)

    return (
        encode_png_rgba(size, size, base_rows),
        encode_png_rgba(size, size, norm_rows),
        encode_png_rgba(size, size, orm_rows),
        encode_png_rgba(size, size, em_rows),
    )


def gen_brushed_metal_textures(base_rgb, roughness_base, metallic_val, panel_seams=True, size=512):
    """Brushed gunmetal / titanium / champagne-gold PBR texture set with panel seams."""
    base_rows = []
    norm_rows = []
    orm_rows = []

    streak_x = [(hash2d(x, 17) - 0.5) * 1.0 for x in range(size)]
    for y in range(size):
        v = y / float(size)
        b_row = bytearray(size * 4)
        n_row = bytearray(size * 4)
        o_row = bytearray(size * 4)

        row_streak = (hash2d(31, y) - 0.5) * 0.65 + (hash2d(97, y >> 1) - 0.5) * 0.55
        seam_y = panel_seams and (abs(v - 0.25) < 0.006 or abs(v - 0.75) < 0.006)
        bevel_y = 0.0
        if panel_seams:
            for sy in (0.25, 0.75):
                dy = v - sy
                if abs(dy) < 0.014:
                    bevel_y = 0.45 if dy > 0 else -0.45

        for x in range(size):
            u = x / float(size)
            idx = x * 4

            seam_x = panel_seams and (abs(u - 0.5) < 0.005)
            bevel_x = 0.0
            if panel_seams and abs(u - 0.5) < 0.012:
                bevel_x = 0.40 if u > 0.5 else -0.40

            brush = row_streak * 0.75 + streak_x[x] * 0.25
            in_seam = seam_x or seam_y

            shade = 0.35 if in_seam else (1.0 + brush * 0.14)
            b_row[idx] = clamp_u8(base_rgb[0] * 255.0 * shade)
            b_row[idx + 1] = clamp_u8(base_rgb[1] * 255.0 * shade)
            b_row[idx + 2] = clamp_u8(base_rgb[2] * 255.0 * shade)
            b_row[idx + 3] = 255

            nx = bevel_x + brush * 0.08
            ny = bevel_y + row_streak * 0.10
            nz = math.sqrt(max(0.1, 1.0 - min(0.85, nx * nx + ny * ny)))
            n_row[idx] = clamp_u8((nx * 0.5 + 0.5) * 255.0)
            n_row[idx + 1] = clamp_u8((ny * 0.5 + 0.5) * 255.0)
            n_row[idx + 2] = clamp_u8((nz * 0.5 + 0.5) * 255.0)
            n_row[idx + 3] = 255

            ao = 120.0 if in_seam else 250.0
            rough = (roughness_base + brush * 0.08 + (0.25 if in_seam else 0.0)) * 255.0
            metal = (metallic_val * (0.45 if in_seam else 1.0)) * 255.0
            o_row[idx] = clamp_u8(ao)
            o_row[idx + 1] = clamp_u8(rough)
            o_row[idx + 2] = clamp_u8(metal)
            o_row[idx + 3] = 255

        base_rows.append(b_row)
        norm_rows.append(n_row)
        orm_rows.append(o_row)

    return (
        encode_png_rgba(size, size, base_rows),
        encode_png_rgba(size, size, norm_rows),
        encode_png_rgba(size, size, orm_rows),
    )


def gen_carbon_textures(size=512):
    """True diagonal 2x2 twill carbon-fiber weave PBR texture set."""
    base_rows = []
    norm_rows = []
    orm_rows = []
    cell = 16  # 16px per tow

    for y in range(size):
        b_row = bytearray(size * 4)
        n_row = bytearray(size * 4)
        o_row = bytearray(size * 4)
        cy = y // cell
        fy = (y % cell) / float(cell)
        sin_fy = math.sin(fy * math.pi)
        cos_fy = math.cos(fy * math.pi)

        for x in range(size):
            idx = x * 4
            cx = x // cell
            fx = (x % cell) / float(cell)
            sin_fx = math.sin(fx * math.pi)
            cos_fx = math.cos(fx * math.pi)

            # 2x2 twill pattern: ((cx + cy) % 4) < 2 -> horizontal warp over weft
            warp = ((cx + cy) & 3) < 2
            if warp:
                dome = sin_fx * (0.75 + 0.25 * sin_fy)
                nx = -cos_fx * 0.42
                ny = -cos_fy * 0.14
                lum = 22.0 + dome * 28.0
                rough = 0.38 + (1.0 - dome) * 0.24
            else:
                dome = sin_fy * (0.75 + 0.25 * sin_fx)
                nx = -cos_fx * 0.14
                ny = -cos_fy * 0.42
                lum = 14.0 + dome * 20.0
                rough = 0.44 + (1.0 - dome) * 0.22

            b_row[idx] = clamp_u8(lum * 0.94)
            b_row[idx + 1] = clamp_u8(lum * 1.00)
            b_row[idx + 2] = clamp_u8(lum * 1.12)
            b_row[idx + 3] = 255

            nz = math.sqrt(max(0.1, 1.0 - nx * nx - ny * ny))
            n_row[idx] = clamp_u8((nx * 0.5 + 0.5) * 255.0)
            n_row[idx + 1] = clamp_u8((ny * 0.5 + 0.5) * 255.0)
            n_row[idx + 2] = clamp_u8((nz * 0.5 + 0.5) * 255.0)
            n_row[idx + 3] = 255

            o_row[idx] = clamp_u8(180.0 + dome * 75.0)
            o_row[idx + 1] = clamp_u8(rough * 255.0)
            o_row[idx + 2] = clamp_u8((0.28 + dome * 0.18) * 255.0)
            o_row[idx + 3] = 255

        base_rows.append(b_row)
        norm_rows.append(n_row)
        orm_rows.append(o_row)

    return (
        encode_png_rgba(size, size, base_rows),
        encode_png_rgba(size, size, norm_rows),
        encode_png_rgba(size, size, orm_rows),
    )


# ---------------------------------------------------------------------------
# Canonical OpenXR 26-Joint Skeleton Builder
# ---------------------------------------------------------------------------

def build_oxr_skeleton(is_right):
    """Return (positions, bases, ibms, local_trs) for 26 OpenXR joints."""
    # Left hand: thumb on +X (radial_sign = +1). Right hand: thumb on -X (radial_sign = -1).
    s = -1.0 if is_right else 1.0

    pos = [None] * 26
    pos[1] = (0.0, 0.0, 0.0)                      # wrist
    pos[0] = (0.0, 0.0, -0.048)                   # palm

    # Thumb
    pos[2] = (s * 0.023, -0.007, -0.018)          # thumb-metacarpal
    pos[3] = (s * 0.047, -0.013, -0.052)          # thumb-proximal
    pos[4] = (s * 0.064, -0.016, -0.080)          # thumb-distal
    pos[5] = (s * 0.076, -0.018, -0.104)          # thumb-tip

    # Index
    pos[6]  = (s * 0.022, 0.002, -0.036)
    pos[7]  = (s * 0.031, 0.002, -0.090)
    pos[8]  = (s * 0.033, 0.001, -0.130)
    pos[9]  = (s * 0.034, 0.000, -0.156)
    pos[10] = (s * 0.0345, -0.001, -0.178)

    # Middle
    pos[11] = (s * 0.007, 0.004, -0.036)
    pos[12] = (s * 0.009, 0.004, -0.094)
    pos[13] = (s * 0.009, 0.003, -0.138)
    pos[14] = (s * 0.009, 0.002, -0.166)
    pos[15] = (s * 0.009, 0.001, -0.189)

    # Ring
    pos[16] = (s * -0.010, 0.002, -0.036)
    pos[17] = (s * -0.013, 0.002, -0.090)
    pos[18] = (s * -0.014, 0.001, -0.130)
    pos[19] = (s * -0.0145, 0.000, -0.156)
    pos[20] = (s * -0.015, -0.001, -0.178)

    # Little
    pos[21] = (s * -0.025, -0.002, -0.034)
    pos[22] = (s * -0.033, -0.002, -0.082)
    pos[23] = (s * -0.035, -0.003, -0.114)
    pos[24] = (s * -0.036, -0.004, -0.134)
    pos[25] = (s * -0.0365, -0.005, -0.153)

    # Compute exact OpenXR orthonormal basis (X, Y, Z) per joint:
    # -Z = distal bone direction, +Y = dorsal, +X = cross(+Y, +Z)
    bases = [None] * 26
    bases[1] = ((1.0, 0.0, 0.0), (0.0, 1.0, 0.0), (0.0, 0.0, 1.0))
    bases[0] = ((1.0, 0.0, 0.0), (0.0, 1.0, 0.0), (0.0, 0.0, 1.0))

    thumb_up = v_norm((s * 0.66, 0.75, 0.0))

    for j in range(2, 26):
        child = OXR_PRIMARY_CHILD[j]
        if child >= 0:
            distal = v_norm(v_sub(pos[child], pos[j]), (0.0, 0.0, -1.0))
            z_axis = v_mul(distal, -1.0)
            up_hint = thumb_up if j <= 5 else (0.0, 1.0, 0.0)
            x_axis = v_norm(v_cross(up_hint, z_axis), (1.0, 0.0, 0.0))
            y_axis = v_norm(v_cross(z_axis, x_axis), (0.0, 1.0, 0.0))
            bases[j] = (x_axis, y_axis, z_axis)
        else:
            # Tip inherits parent's basis
            bases[j] = bases[OXR_PARENTS[j]]

    ibms = [rigid_inv_col_major(bases[j][0], bases[j][1], bases[j][2], pos[j]) for j in range(26)]

    local_trs = []
    for j in range(26):
        p = OXR_PARENTS[j]
        if p < 0:
            lt = pos[j]
            lq = mat3_to_quat(*bases[j])
        else:
            px, py, pz = bases[p]
            dp = v_sub(pos[j], pos[p])
            lt = mat3_transpose_mul_vec(px, py, pz, dp)
            lx = mat3_transpose_mul_vec(px, py, pz, bases[j][0])
            ly = mat3_transpose_mul_vec(px, py, pz, bases[j][1])
            lz = mat3_transpose_mul_vec(px, py, pz, bases[j][2])
            lq = mat3_to_quat(lx, ly, lz)
        local_trs.append((list(lt), lq))

    return pos, bases, ibms, local_trs


# ---------------------------------------------------------------------------
# Skinned Mesh Primitive Builder
# ---------------------------------------------------------------------------

class PrimitiveBuilder:
    def __init__(self, material_index):
        self.material_index = material_index
        self.pos = []
        self.nrm = []
        self.tan = []
        self.uv = []
        self.jnt = []
        self.wgt = []
        self.idx = []

    def add_vert(self, p, n, t, uv, j4, w4):
        vi = len(self.pos)
        self.pos.append(p)
        nn = v_norm(n, (0.0, 1.0, 0.0))
        self.nrm.append(nn)
        tt = v_norm(v_sub(t, v_mul(nn, v_dot(t, nn))), (1.0, 0.0, 0.0))
        self.tan.append((tt[0], tt[1], tt[2], 1.0))
        self.uv.append(uv)
        self.jnt.append(j4)
        wsum = w4[0] + w4[1] + w4[2] + w4[3]
        if wsum > 1e-6:
            self.wgt.append((w4[0] / wsum, w4[1] / wsum, w4[2] / wsum, w4[3] / wsum))
        else:
            self.wgt.append((1.0, 0.0, 0.0, 0.0))
        return vi

    def add_tri(self, a, b, c):
        self.idx.extend((a, b, c))

    def add_quad(self, a, b, c, d):
        self.idx.extend((a, b, c, a, c, d))

    def add_lofted_tube(self, rings, closed_caps=True):
        """
        rings: list of dicts with keys:
          center, x_axis, y_axis, rx, ry, v_coord, j4, w4, [profile_fn]
        Each ring has N segments around circumference.
        """
        if len(rings) < 2:
            return
        segs = rings[0].get("segs", 20)
        ring_indices = []
        for r in rings:
            c = r["center"]
            xa = r["x_axis"]
            ya = r["y_axis"]
            rx = r["rx"]
            ry = r["ry"]
            vc = r["v_coord"]
            j4 = r["j4"]
            w4 = r["w4"]
            prof = r.get("profile")
            r_idx = []
            for k in range(segs + 1):
                u = k / float(segs)
                ang = u * 2.0 * math.pi
                ca = math.cos(ang)
                sa = math.sin(ang)
                if prof is not None:
                    ca, sa = prof(ca, sa, ang)
                offset = v_add(v_mul(xa, ca * rx), v_mul(ya, sa * ry))
                p = v_add(c, offset)
                n = v_norm(v_add(v_mul(xa, ca / max(rx, 1e-4)), v_mul(ya, sa / max(ry, 1e-4))))
                tan = v_norm(v_add(v_mul(xa, -sa), v_mul(ya, ca)))
                r_idx.append(self.add_vert(p, n, tan, (u, vc), j4, w4))
            ring_indices.append(r_idx)

        for ri in range(len(rings) - 1):
            r0 = ring_indices[ri]
            r1 = ring_indices[ri + 1]
            for k in range(segs):
                self.add_quad(r0[k], r0[k + 1], r1[k + 1], r1[k])

        if closed_caps:
            # Start cap
            r0 = rings[0]
            dir0 = v_norm(v_sub(r0["center"], rings[1]["center"]))
            c0 = self.add_vert(r0["center"], dir0, r0["x_axis"], (0.5, r0["v_coord"]), r0["j4"], r0["w4"])
            for k in range(segs):
                self.add_tri(c0, ring_indices[0][k + 1], ring_indices[0][k])
            # End cap
            rn = rings[-1]
            dirn = v_norm(v_sub(rn["center"], rings[-2]["center"]))
            cn = self.add_vert(rn["center"], dirn, rn["x_axis"], (0.5, rn["v_coord"]), rn["j4"], rn["w4"])
            for k in range(segs):
                self.add_tri(cn, ring_indices[-1][k], ring_indices[-1][k + 1])

    def add_oriented_box(self, center, x_axis, y_axis, z_axis, hx, hy, hz, j4, w4, bevel=0.0):
        """Add an oriented box (or chamfered armor plate if bevel > 0) rigidly weighted to j4/w4."""
        if bevel <= 0.0:
            faces = [
                # (normal_local, u_local, v_local, corners_local)
                ((0, 1, 0), (1, 0, 0), [(-hx, hy, hz), (hx, hy, hz), (hx, hy, -hz), (-hx, hy, -hz)]),
                ((0, -1, 0), (1, 0, 0), [(-hx, -hy, -hz), (hx, -hy, -hz), (hx, -hy, hz), (-hx, -hy, hz)]),
                ((1, 0, 0), (0, 0, -1), [(hx, -hy, hz), (hx, -hy, -hz), (hx, hy, -hz), (hx, hy, hz)]),
                ((-1, 0, 0), (0, 0, 1), [(-hx, -hy, -hz), (-hx, -hy, hz), (-hx, hy, hz), (-hx, hy, -hz)]),
                ((0, 0, -1), (1, 0, 0), [(-hx, -hy, -hz), (-hx, hy, -hz), (hx, hy, -hz), (hx, -hy, -hz)]),
                ((0, 0, 1), (-1, 0, 0), [(hx, -hy, hz), (hx, hy, hz), (-hx, hy, hz), (-hx, -hy, hz)]),
            ]
            uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
            for nl, tl, corners in faces:
                nw = mat3_mul_vec(x_axis, y_axis, z_axis, nl)
                tw = mat3_mul_vec(x_axis, y_axis, z_axis, tl)
                vs = []
                for ci, cl in enumerate(corners):
                    pw = v_add(center, mat3_mul_vec(x_axis, y_axis, z_axis, cl))
                    vs.append(self.add_vert(pw, nw, tw, uvs[ci], j4, w4))
                self.add_quad(vs[0], vs[1], vs[2], vs[3])
            return

        # Chamfered octagonal-section armor prism along Z
        b = min(bevel, hx * 0.45, hy * 0.45)
        oct_pts = [
            (hx - b, hy), (hx, hy - b),
            (hx, -hy + b), (hx - b, -hy),
            (-hx + b, -hy), (-hx, -hy + b),
            (-hx, hy - b), (-hx + b, hy),
        ]
        zb = min(bevel * 0.85, hz * 0.30)
        z_rings = [
            (hz, 0.84, 0.0),
            (hz - zb, 1.0, 0.14),
            (-hz + zb, 1.0, 0.86),
            (-hz, 0.84, 1.0),
        ]
        rings_v = []
        n_pts = len(oct_pts)
        for zoff, sc, vc in z_rings:
            rv = []
            for k in range(n_pts + 1):
                ox, oy = oct_pts[k % n_pts]
                ox *= sc
                oy *= sc
                pw = v_add(center, mat3_mul_vec(x_axis, y_axis, z_axis, (ox, oy, zoff)))
                nw = v_norm(mat3_mul_vec(x_axis, y_axis, z_axis, (ox, oy, 0.15 * (1.0 if zoff > 0 else -1.0))))
                tw = z_axis
                rv.append(self.add_vert(pw, nw, tw, (k / float(n_pts), vc), j4, w4))
            rings_v.append(rv)
        for ri in range(len(rings_v) - 1):
            for k in range(n_pts):
                self.add_quad(rings_v[ri][k], rings_v[ri][k + 1], rings_v[ri + 1][k + 1], rings_v[ri + 1][k])
        # Front & back caps
        c_back = self.add_vert(v_add(center, v_mul(z_axis, hz)), z_axis, x_axis, (0.5, 0.0), j4, w4)
        c_fwd = self.add_vert(v_add(center, v_mul(z_axis, -hz)), v_mul(z_axis, -1.0), x_axis, (0.5, 1.0), j4, w4)
        for k in range(n_pts):
            self.add_tri(c_back, rings_v[0][k + 1], rings_v[0][k])
            self.add_tri(c_fwd, rings_v[-1][k], rings_v[-1][k + 1])

    def add_cylinder(self, p0, p1, radius, j4, w4, segs=14):
        """Add a closed cylinder from p0 to p1 rigidly weighted to j4/w4."""
        axis = v_sub(p1, p0)
        if v_len(axis) < 1e-6:
            return
        z_dir = v_norm(axis)
        up = (0.0, 1.0, 0.0) if abs(z_dir[1]) < 0.9 else (1.0, 0.0, 0.0)
        xa = v_norm(v_cross(up, z_dir))
        ya = v_norm(v_cross(z_dir, xa))
        rings = [
            {"center": p0, "x_axis": xa, "y_axis": ya, "rx": radius, "ry": radius,
             "v_coord": 0.0, "j4": j4, "w4": w4, "segs": segs},
            {"center": p1, "x_axis": xa, "y_axis": ya, "rx": radius, "ry": radius,
             "v_coord": 1.0, "j4": j4, "w4": w4, "segs": segs},
        ]
        self.add_lofted_tube(rings, closed_caps=True)


# ---------------------------------------------------------------------------
# Left Hand Builder: Organic Human + Subdermal Cyberware + Titanium LED Cuff
# ---------------------------------------------------------------------------

def build_left_hand_primitives(pos, bases):
    skin = PrimitiveBuilder(0)      # human_skin (SSS = 0.85)
    nail = PrimitiveBuilder(1)      # human_nail
    titanium = PrimitiveBuilder(2)  # titanium_cuff
    led_cyan = PrimitiveBuilder(3)  # led_cyan

    # 1. Sculpted organic palm + forearm wrist transition (smoothly weighted to wrist=1, palm=0, metas)
    wrist_p = pos[1]
    palm_p = pos[0]
    palm_rings_spec = [
        # (z_offset, x_shift, y_shift, rx, ry, v_coord, j4, w4)
        (0.014,  0.000, -0.002, 0.029, 0.021, 0.00, (1, 0, 0, 0), (1.00, 0.00, 0.0, 0.0)),
        (0.000,  0.000, -0.001, 0.030, 0.020, 0.08, (1, 0, 0, 0), (0.92, 0.08, 0.0, 0.0)),
        (-0.018, 0.003, -0.001, 0.036, 0.018, 0.17, (1, 0, 2, 0), (0.55, 0.35, 0.10, 0.0)),
        (-0.038, 0.005,  0.000, 0.043, 0.016, 0.27, (0, 1, 2, 6), (0.55, 0.20, 0.15, 0.10)),
        (-0.060, 0.002,  0.001, 0.044, 0.015, 0.38, (0, 6, 11, 16), (0.55, 0.18, 0.15, 0.12)),
        (-0.080, 0.000,  0.002, 0.043, 0.0135, 0.46, (0, 7, 12, 17), (0.60, 0.15, 0.15, 0.10)),
        (-0.091, 0.000,  0.001, 0.038, 0.0105, 0.50, (0, 7, 12, 17), (0.55, 0.15, 0.18, 0.12)),
    ]
    palm_rings = []
    for zoff, xs, ys, rx, ry, vc, j4, w4 in palm_rings_spec:
        # Slight anatomical flattening on palmar (-Y) side
        def palm_prof(ca, sa, ang):
            if sa < 0.0:
                sa *= 0.85
            return ca, sa
        palm_rings.append({
            "center": (wrist_p[0] + xs, wrist_p[1] + ys, wrist_p[2] + zoff),
            "x_axis": (1.0, 0.0, 0.0),
            "y_axis": (0.0, 1.0, 0.0),
            "rx": rx, "ry": ry, "v_coord": vc, "j4": j4, "w4": w4,
            "segs": 24, "profile": palm_prof,
        })
    skin.add_lofted_tube(palm_rings, closed_caps=True)

    # 2. Thumb thenar muscle mound bridging palm -> thumb-metacarpal -> thumb-proximal
    t_m, t_p = pos[2], pos[3]
    tx, ty, tz = bases[2]
    thenar_rings = [
        {"center": v_lerp(palm_p, t_m, 0.35), "x_axis": tx, "y_axis": ty, "rx": 0.016, "ry": 0.014,
         "v_coord": 0.18, "j4": (0, 1, 2, 0), "w4": (0.50, 0.25, 0.25, 0.0), "segs": 18},
        {"center": v_lerp(t_m, t_p, 0.25), "x_axis": tx, "y_axis": ty, "rx": 0.017, "ry": 0.015,
         "v_coord": 0.26, "j4": (2, 0, 3, 0), "w4": (0.65, 0.25, 0.10, 0.0), "segs": 18},
        {"center": v_lerp(t_m, t_p, 0.70), "x_axis": tx, "y_axis": ty, "rx": 0.014, "ry": 0.013,
         "v_coord": 0.35, "j4": (2, 3, 0, 0), "w4": (0.55, 0.40, 0.05, 0.0), "segs": 18},
        {"center": t_p, "x_axis": bases[3][0], "y_axis": bases[3][1], "rx": 0.0115, "ry": 0.0108,
         "v_coord": 0.44, "j4": (2, 3, 0, 0), "w4": (0.30, 0.70, 0.0, 0.0), "segs": 18},
    ]
    skin.add_lofted_tube(thenar_rings, closed_caps=True)

    # 3. Five smoothly-blended 20-segment anatomical fingers + curved glossy fingernails
    finger_chains = [
        # (joints, radii_at_joints, nail_width, nail_len)
        ([2, 3, 4, 5],       [0.0128, 0.0112, 0.0098, 0.0080], 0.0068, 0.0115),
        ([7, 8, 9, 10],      [0.0096, 0.0084, 0.0074, 0.0062], 0.0054, 0.0102),
        ([12, 13, 14, 15],   [0.0098, 0.0086, 0.0075, 0.0064], 0.0056, 0.0108),
        ([17, 18, 19, 20],   [0.0092, 0.0080, 0.0070, 0.0059], 0.0050, 0.0098),
        ([22, 23, 24, 25],   [0.0080, 0.0070, 0.0061, 0.0051], 0.0043, 0.0085),
    ]

    for chain, radii, nw, nl in finger_chains:
        rings = []
        n_seg = len(chain) - 1
        for si in range(n_seg):
            ja = chain[si]
            jb = chain[si + 1]
            pa, pb = pos[ja], pos[jb]
            ra, rb = radii[si], radii[si + 1]
            xa, ya, _ = bases[ja]
            xb, yb, _ = bases[jb]
            steps = 4 if si < n_seg - 1 else 5
            for st in range(steps):
                if si > 0 and st == 0:
                    continue
                t = st / float(steps)
                c = v_lerp(pa, pb, t)
                # Subtle knuckle bulge near joint boundaries
                bulge = 1.0 + 0.055 * math.exp(-((t - 0.0) * 5.0) ** 2) + 0.045 * math.exp(-((t - 1.0) * 5.0) ** 2)
                r_mid = (ra + (rb - ra) * t) * bulge
                # Smooth blend across knuckle boundary: 0.5/0.5 at ends, 1.0 in middle of phalanx
                if si == 0 and st == 0:
                    p_parent = OXR_PARENTS[ja]
                    j4 = (ja, p_parent, 0, 0)
                    w4 = (0.55, 0.45, 0.0, 0.0)
                elif t < 0.22 and si > 0:
                    p_prev = chain[si - 1]
                    w_prev = 0.5 * (1.0 - t / 0.22)
                    j4 = (ja, p_prev, 0, 0)
                    w4 = (1.0 - w_prev, w_prev, 0.0, 0.0)
                elif t > 0.78 and si < n_seg - 1:
                    w_next = 0.5 * ((t - 0.78) / 0.22)
                    j4 = (ja, jb, 0, 0)
                    w4 = (1.0 - w_next, w_next, 0.0, 0.0)
                else:
                    j4 = (ja, 0, 0, 0)
                    w4 = (1.0, 0.0, 0.0, 0.0)
                vc = 0.50 + 0.48 * ((si + t) / float(n_seg))
                rings.append({
                    "center": c,
                    "x_axis": v_norm(v_lerp(xa, xb, t)),
                    "y_axis": v_norm(v_lerp(ya, yb, t)),
                    "rx": r_mid, "ry": r_mid * 0.92,
                    "v_coord": vc, "j4": j4, "w4": w4, "segs": 20,
                })

        # Rounded fingertip dome
        j_dist = chain[-2]
        j_tip = chain[-1]
        p_tip = pos[j_tip]
        r_tip = radii[-1]
        xt, yt, zt = bases[j_dist]
        distal_dir = v_mul(zt, -1.0)
        for k, (dz, r_sc) in enumerate([(0.0, 1.0), (0.35, 0.86), (0.72, 0.58), (0.96, 0.24)]):
            rings.append({
                "center": v_add(p_tip, v_mul(distal_dir, dz * r_tip)),
                "x_axis": xt, "y_axis": yt,
                "rx": r_tip * r_sc, "ry": r_tip * 0.90 * r_sc,
                "v_coord": 0.97 + 0.01 * k,
                "j4": (j_dist, 0, 0, 0), "w4": (1.0, 0.0, 0.0, 0.0), "segs": 20,
            })
        skin.add_lofted_tube(rings, closed_caps=True)

        # Glossy curved dorsal fingernail plate on distal phalanx
        p_d = pos[j_dist]
        nail_center = v_add(v_lerp(p_d, p_tip, 0.56), v_mul(yt, radii[-2] * 0.86))
        nail.add_oriented_box(
            nail_center, xt, yt, zt,
            nw, 0.0012, nl * 0.5,
            (j_dist, 0, 0, 0), (1.0, 0.0, 0.0, 0.0),
            bevel=0.0009,
        )

    # 4. Brushed-titanium cyberware wrist cuff (7 cm forearm extension) + recessed cyan LED bar
    cuff_rings = [
        {"center": (0.0, -0.002, 0.072), "x_axis": (1, 0, 0), "y_axis": (0, 1, 0),
         "rx": 0.0365, "ry": 0.0275, "v_coord": 0.0, "j4": (1, 0, 0, 0), "w4": (1, 0, 0, 0), "segs": 24},
        {"center": (0.0, -0.002, 0.066), "x_axis": (1, 0, 0), "y_axis": (0, 1, 0),
         "rx": 0.0385, "ry": 0.0290, "v_coord": 0.12, "j4": (1, 0, 0, 0), "w4": (1, 0, 0, 0), "segs": 24},
        {"center": (0.0, -0.002, 0.018), "x_axis": (1, 0, 0), "y_axis": (0, 1, 0),
         "rx": 0.0345, "ry": 0.0255, "v_coord": 0.86, "j4": (1, 0, 0, 0), "w4": (1, 0, 0, 0), "segs": 24},
        {"center": (0.0, -0.002, 0.011), "x_axis": (1, 0, 0), "y_axis": (0, 1, 0),
         "rx": 0.0320, "ry": 0.0235, "v_coord": 1.0, "j4": (1, 0, 0, 0), "w4": (1, 0, 0, 0), "segs": 24},
    ]
    titanium.add_lofted_tube(cuff_rings, closed_caps=True)

    # Recessed glowing cyan LED strip on dorsal side of titanium cuff
    led_cyan.add_oriented_box(
        (0.0, 0.0265, 0.038), (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.020, 0.0024, 0.0045, (1, 0, 0, 0), (1, 0, 0, 0), bevel=0.0008,
    )
    led_cyan.add_oriented_box(
        (0.0, 0.0278, 0.052), (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.011, 0.0020, 0.0024, (1, 0, 0, 0), (1, 0, 0, 0), bevel=0.0006,
    )

    return [skin, nail, titanium, led_cyan]


# ---------------------------------------------------------------------------
# Right Hand Builder: Cyberpunk Prosthetic (Gunmetal + Gold + Carbon + Copper + LEDs)
# ---------------------------------------------------------------------------

def build_right_hand_primitives(pos, bases):
    gunmetal = PrimitiveBuilder(0)  # gunmetal_armor
    gold = PrimitiveBuilder(1)      # brushed_gold
    carbon = PrimitiveBuilder(2)    # carbon_chassis
    copper = PrimitiveBuilder(3)    # copper_cable
    led_cyan = PrimitiveBuilder(4)  # led_cyan
    led_amber = PrimitiveBuilder(5) # led_amber

    # 1. Woven carbon-fiber palm chassis (rigidly weighted to palm=0 / wrist=1)
    palm_c = (0.0, -0.001, -0.048)
    carbon.add_oriented_box(
        palm_c, (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.039, 0.0115, 0.036, (0, 0, 0, 0), (1.0, 0.0, 0.0, 0.0), bevel=0.0045,
    )
    # Wrist chassis collar
    carbon.add_oriented_box(
        (0.0, -0.001, -0.004), (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.028, 0.0145, 0.014, (1, 0, 0, 0), (1.0, 0.0, 0.0, 0.0), bevel=0.004,
    )

    # 2. Dorsal & palmar beveled dark gunmetal armor plates over carbon chassis
    gunmetal.add_oriented_box(
        (0.0, 0.0115, -0.046), (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.035, 0.0048, 0.031, (0, 0, 0, 0), (1.0, 0.0, 0.0, 0.0), bevel=0.0022,
    )
    gunmetal.add_oriented_box(
        (0.0, -0.0115, -0.044), (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.031, 0.0036, 0.025, (0, 0, 0, 0), (1.0, 0.0, 0.0, 0.0), bevel=0.0018,
    )

    # 3. Sculpted brushed-gold dorsal knuckle bridge across MCP joints (7, 12, 17, 22)
    knuckle_mid = v_lerp(pos[7], pos[22], 0.5)
    knuckle_mid = (knuckle_mid[0], knuckle_mid[1] + 0.0095, knuckle_mid[2] + 0.003)
    gold.add_oriented_box(
        knuckle_mid, (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.037, 0.0046, 0.0075, (0, 0, 0, 0), (1.0, 0.0, 0.0, 0.0), bevel=0.0020,
    )
    # Recessed amber status LED bar on the knuckle bridge
    led_amber.add_oriented_box(
        (knuckle_mid[0], knuckle_mid[1] + 0.0042, knuckle_mid[2]),
        (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.022, 0.0016, 0.0024, (0, 0, 0, 0), (1.0, 0.0, 0.0, 0.0), bevel=0.0005,
    )
    # Recessed cyan status LED bar on dorsal gunmetal palm plate
    led_cyan.add_oriented_box(
        (0.0, 0.0160, -0.044), (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.018, 0.0016, 0.0034, (0, 0, 0, 0), (1.0, 0.0, 0.0, 0.0), bevel=0.0006,
    )

    # 4. Rigid beveled gunmetal phalanx armor shells + carbon inner core + brushed-gold clevis hinges
    finger_chains = [
        ([2, 3, 4, 5],       [0.0112, 0.0098, 0.0086]),
        ([7, 8, 9, 10],      [0.0088, 0.0078, 0.0068]),
        ([12, 13, 14, 15],   [0.0090, 0.0080, 0.0070]),
        ([17, 18, 19, 20],   [0.0085, 0.0075, 0.0066]),
        ([22, 23, 24, 25],   [0.0075, 0.0066, 0.0058]),
    ]
    for chain, radii in finger_chains:
        for si in range(len(chain) - 1):
            ja = chain[si]
            jb = chain[si + 1]
            pa, pb = pos[ja], pos[jb]
            seg_len = v_len(v_sub(pb, pa))
            mid = v_lerp(pa, pb, 0.5)
            xa, ya, za = bases[ja]
            r = radii[si]

            # Inner carbon-fiber structural core (rigidly weighted 1.0 to ja)
            carbon.add_cylinder(pa, pb, r * 0.72, (ja, 0, 0, 0), (1.0, 0.0, 0.0, 0.0), segs=12)

            # Beveled gunmetal armor shell wrapping the phalanx (rigidly weighted 1.0 to ja)
            gunmetal.add_oriented_box(
                v_add(mid, v_mul(ya, r * 0.14)),
                xa, ya, za,
                r * 0.96, r * 0.88, seg_len * 0.41,
                (ja, 0, 0, 0), (1.0, 0.0, 0.0, 0.0),
                bevel=r * 0.28,
            )

            # Machined brushed-gold clevis hinge & cylindrical axle pin at joint ja
            axle_p0 = v_add(pa, v_mul(xa, -r * 1.12))
            axle_p1 = v_add(pa, v_mul(xa, +r * 1.12))
            gold.add_cylinder(axle_p0, axle_p1, r * 0.44, (ja, 0, 0, 0), (1.0, 0.0, 0.0, 0.0), segs=14)
            # Small gold dorsal hinge collar
            gold.add_oriented_box(
                v_add(pa, v_mul(ya, r * 0.58)),
                xa, ya, za,
                r * 0.72, r * 0.34, r * 0.52,
                (ja, 0, 0, 0), (1.0, 0.0, 0.0, 0.0),
                bevel=r * 0.14,
            )

        # Faceted gunmetal fingertip cap on distal phalanx
        j_dist = chain[-2]
        p_tip = pos[chain[-1]]
        xt, yt, zt = bases[j_dist]
        rt = radii[-1]
        gunmetal.add_oriented_box(
            p_tip, xt, yt, zt,
            rt * 0.84, rt * 0.76, rt * 0.80,
            (j_dist, 0, 0, 0), (1.0, 0.0, 0.0, 0.0),
            bevel=rt * 0.32,
        )

    # 5. Forearm cuff (carbon core + gunmetal armor plates + twin hydraulic pistons + braided copper cables)
    cuff_rings = [
        {"center": (0.0, -0.001, 0.074), "x_axis": (1, 0, 0), "y_axis": (0, 1, 0),
         "rx": 0.034, "ry": 0.025, "v_coord": 0.0, "j4": (1, 0, 0, 0), "w4": (1, 0, 0, 0), "segs": 20},
        {"center": (0.0, -0.001, 0.016), "x_axis": (1, 0, 0), "y_axis": (0, 1, 0),
         "rx": 0.031, "ry": 0.022, "v_coord": 1.0, "j4": (1, 0, 0, 0), "w4": (1, 0, 0, 0), "segs": 20},
    ]
    carbon.add_lofted_tube(cuff_rings, closed_caps=True)

    # Dorsal & ventral gunmetal cuff armor plates
    gunmetal.add_oriented_box(
        (0.0, 0.0245, 0.044), (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.026, 0.0052, 0.026, (1, 0, 0, 0), (1, 0, 0, 0), bevel=0.0024,
    )
    gunmetal.add_oriented_box(
        (0.0, -0.0245, 0.044), (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.024, 0.0046, 0.024, (1, 0, 0, 0), (1, 0, 0, 0), bevel=0.0022,
    )

    # Twin brushed-gold hydraulic wrist pistons on radial & ulnar sides
    for sx in (-1.0, 1.0):
        gold.add_cylinder(
            (sx * 0.031, 0.006, 0.006), (sx * 0.035, 0.008, 0.068),
            0.0042, (1, 0, 0, 0), (1, 0, 0, 0), segs=12,
        )
        # Braided copper flex cable running alongside each piston
        copper.add_cylinder(
            (sx * 0.027, -0.010, -0.004), (sx * 0.032, -0.011, 0.070),
            0.0034, (1, 0, 0, 0), (1, 0, 0, 0), segs=10,
        )

    # Cuff cyan & amber status LEDs
    led_cyan.add_oriented_box(
        (0.0, 0.0298, 0.036), (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.016, 0.0018, 0.0036, (1, 0, 0, 0), (1, 0, 0, 0), bevel=0.0006,
    )
    led_amber.add_oriented_box(
        (0.0, 0.0298, 0.052), (1, 0, 0), (0, 1, 0), (0, 0, 1),
        0.010, 0.0018, 0.0024, (1, 0, 0, 0), (1, 0, 0, 0), bevel=0.0005,
    )

    return [gunmetal, gold, carbon, copper, led_cyan, led_amber]


# ---------------------------------------------------------------------------
# glTF 2.0 Binary (.glb) Serializer
# ---------------------------------------------------------------------------

def write_glb(out_path, primitives, materials_spec, images_png, ibms, local_trs):
    bin_buf = bytearray()
    buffer_views = []
    accessors = []

    def append_bytes(data_bytes, target=None):
        while len(bin_buf) % 4 != 0:
            bin_buf.append(0)
        offset = len(bin_buf)
        bin_buf.extend(data_bytes)
        bv = {"buffer": 0, "byteOffset": offset, "byteLength": len(data_bytes)}
        if target is not None:
            bv["target"] = target
        bv_idx = len(buffer_views)
        buffer_views.append(bv)
        return bv_idx

    def add_accessor(data_bytes, comp_type, acc_type, count, target=None, minmax=None):
        bv_idx = append_bytes(data_bytes, target=target)
        acc = {
            "bufferView": bv_idx,
            "componentType": comp_type,
            "count": count,
            "type": acc_type,
        }
        if minmax is not None:
            acc["min"] = minmax[0]
            acc["max"] = minmax[1]
        acc_idx = len(accessors)
        accessors.append(acc)
        return acc_idx

    # 1. Embed PNG images
    gltf_images = []
    gltf_textures = []
    for png_bytes in images_png:
        bv_idx = append_bytes(png_bytes)
        img_idx = len(gltf_images)
        gltf_images.append({"bufferView": bv_idx, "mimeType": "image/png"})
        gltf_textures.append({"sampler": 0, "source": img_idx})

    # 2. Pack inverse bind matrices (26 x mat4 float32)
    ibm_bytes = bytearray()
    for m in ibms:
        ibm_bytes.extend(struct.pack("<16f", *m))
    ibm_acc = add_accessor(bytes(ibm_bytes), 5126, "MAT4", len(ibms))

    # 3. Pack mesh primitives
    gltf_primitives = []
    total_verts = 0
    total_tris = 0
    for pb in primitives:
        if not pb.pos or not pb.idx:
            continue
        vc = len(pb.pos)
        total_verts += vc
        total_tris += len(pb.idx) // 3

        p_min = [min(p[k] for p in pb.pos) for k in range(3)]
        p_max = [max(p[k] for p in pb.pos) for k in range(3)]

        pos_b = b"".join(struct.pack("<3f", *p) for p in pb.pos)
        nrm_b = b"".join(struct.pack("<3f", *n) for n in pb.nrm)
        tan_b = b"".join(struct.pack("<4f", *t) for t in pb.tan)
        uv_b  = b"".join(struct.pack("<2f", *u) for u in pb.uv)
        jnt_b = b"".join(struct.pack("<4H", *j) for j in pb.jnt)
        wgt_b = b"".join(struct.pack("<4f", *w) for w in pb.wgt)
        idx_b = struct.pack("<%dI" % len(pb.idx), *pb.idx)

        acc_pos = add_accessor(pos_b, 5126, "VEC3", vc, target=34962, minmax=(p_min, p_max))
        acc_nrm = add_accessor(nrm_b, 5126, "VEC3", vc, target=34962)
        acc_tan = add_accessor(tan_b, 5126, "VEC4", vc, target=34962)
        acc_uv  = add_accessor(uv_b,  5126, "VEC2", vc, target=34962)
        acc_jnt = add_accessor(jnt_b, 5123, "VEC4", vc, target=34962)
        acc_wgt = add_accessor(wgt_b, 5126, "VEC4", vc, target=34962)
        acc_idx = add_accessor(idx_b, 5125, "SCALAR", len(pb.idx), target=34963)

        gltf_primitives.append({
            "attributes": {
                "POSITION": acc_pos,
                "NORMAL": acc_nrm,
                "TANGENT": acc_tan,
                "TEXCOORD_0": acc_uv,
                "JOINTS_0": acc_jnt,
                "WEIGHTS_0": acc_wgt,
            },
            "indices": acc_idx,
            "material": pb.material_index,
        })

    # 4. Build joint node hierarchy (nodes 0..25 = joints, node 26 = skinned mesh)
    nodes = []
    children_map = [[] for _ in range(26)]
    for j, p in enumerate(OXR_PARENTS):
        if p >= 0:
            children_map[p].append(j)

    for j in range(26):
        lt, lq = local_trs[j]
        nd = {
            "name": OXR_JOINT_NAMES[j],
            "translation": lt,
            "rotation": lq,
        }
        if children_map[j]:
            nd["children"] = children_map[j]
        nodes.append(nd)

    nodes.append({
        "name": "CyberpunkVoidHandMesh",
        "mesh": 0,
        "skin": 0,
    })

    gltf = {
        "asset": {
            "version": "2.0",
            "generator": "PyrolinkVR generate_cyberpunk_void_hands.py",
        },
        "scene": 0,
        "scenes": [{"nodes": [1, 26]}],  # wrist (root joint 1) + skinned mesh (node 26)
        "nodes": nodes,
        "meshes": [{"name": "CyberpunkVoidHand", "primitives": gltf_primitives}],
        "skins": [{
            "name": "OpenXR26HandSkin",
            "inverseBindMatrices": ibm_acc,
            "skeleton": 1,
            "joints": list(range(26)),
        }],
        "materials": materials_spec,
        "textures": gltf_textures,
        "images": gltf_images,
        "samplers": [{"magFilter": 9729, "minFilter": 9987, "wrapS": 10497, "wrapT": 10497}],
        "accessors": accessors,
        "bufferViews": buffer_views,
        "buffers": [{"byteLength": len(bin_buf)}],
    }

    while len(bin_buf) % 4 != 0:
        bin_buf.append(0)
    gltf["buffers"][0]["byteLength"] = len(bin_buf)

    json_bytes = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    while len(json_bytes) % 4 != 0:
        json_bytes += b" "

    total_len = 12 + 8 + len(json_bytes) + 8 + len(bin_buf)
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    with open(out_path, "wb") as f:
        f.write(struct.pack("<III", 0x46546C67, 2, total_len))
        f.write(struct.pack("<II", len(json_bytes), 0x4E4F534A))
        f.write(json_bytes)
        f.write(struct.pack("<II", len(bin_buf), 0x004E4942))
        f.write(bin_buf)

    print(
        f"Generated {out_path} ({total_len / 1024.0:.1f} KB, "
        f"verts={total_verts}, tris={total_tris}, submeshes={len(gltf_primitives)}, "
        f"materials={len(materials_spec)}, images={len(images_png)})"
    )


def main():
    repo_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    out_dir = os.path.join(
        repo_root, "streamer", "vrbridge", "pkg", "pyrolinkvr", "resources", "void_hands"
    )

    print("Generating 512x512 procedural PBR texture sets...")
    skin_base, skin_norm, skin_orm, skin_em = gen_skin_textures(512)
    gun_base, gun_norm, gun_orm = gen_brushed_metal_textures(
        (0.17, 0.19, 0.23), roughness_base=0.26, metallic_val=0.92, panel_seams=True, size=512
    )
    ti_base, ti_norm, ti_orm = gen_brushed_metal_textures(
        (0.42, 0.45, 0.50), roughness_base=0.25, metallic_val=0.90, panel_seams=True, size=512
    )
    gold_base, gold_norm, gold_orm = gen_brushed_metal_textures(
        (0.84, 0.66, 0.34), roughness_base=0.22, metallic_val=0.94, panel_seams=False, size=512
    )
    carb_base, carb_norm, carb_orm = gen_carbon_textures(512)

    # --- Left Hand (Organic Human + Subdermal Cyberware + Titanium LED Cuff) ---
    l_pos, l_bases, l_ibms, l_trs = build_oxr_skeleton(is_right=False)
    l_prims = build_left_hand_primitives(l_pos, l_bases)
    l_images = [skin_base, skin_norm, skin_orm, skin_em, ti_base, ti_norm, ti_orm]
    l_mats = [
        {
            "name": "human_skin_cyberware",
            "pbrMetallicRoughness": {
                "baseColorTexture": {"index": 0},
                "metallicRoughnessTexture": {"index": 2},
                "baseColorFactor": [1.0, 1.0, 1.0, 1.0],
                "metallicFactor": 1.0,
                "roughnessFactor": 1.0,
            },
            "normalTexture": {"index": 1},
            "emissiveTexture": {"index": 3},
            "emissiveFactor": [0.30, 0.95, 1.0],
        },
        {
            "name": "human_nail",
            "pbrMetallicRoughness": {
                "baseColorFactor": [0.88, 0.76, 0.71, 1.0],
                "metallicFactor": 0.0,
                "roughnessFactor": 0.22,
            },
        },
        {
            "name": "titanium_cuff",
            "pbrMetallicRoughness": {
                "baseColorTexture": {"index": 4},
                "metallicRoughnessTexture": {"index": 6},
                "baseColorFactor": [1.0, 1.0, 1.0, 1.0],
                "metallicFactor": 1.0,
                "roughnessFactor": 1.0,
            },
            "normalTexture": {"index": 5},
        },
        {
            "name": "led_cyan",
            "pbrMetallicRoughness": {
                "baseColorFactor": [0.20, 0.94, 1.0, 1.0],
                "metallicFactor": 0.10,
                "roughnessFactor": 0.20,
            },
            "emissiveFactor": [0.25, 0.95, 1.0],
        },
    ]
    write_glb(os.path.join(out_dir, "left.glb"), l_prims, l_mats, l_images, l_ibms, l_trs)

    # --- Right Hand (Beveled Gunmetal + Brushed Gold + Carbon + Copper + Cyan/Amber LEDs) ---
    r_pos, r_bases, r_ibms, r_trs = build_oxr_skeleton(is_right=True)
    r_prims = build_right_hand_primitives(r_pos, r_bases)
    r_images = [
        gun_base, gun_norm, gun_orm,
        gold_base, gold_norm, gold_orm,
        carb_base, carb_norm, carb_orm,
    ]
    r_mats = [
        {
            "name": "gunmetal_armor",
            "pbrMetallicRoughness": {
                "baseColorTexture": {"index": 0},
                "metallicRoughnessTexture": {"index": 2},
                "baseColorFactor": [1.0, 1.0, 1.0, 1.0],
                "metallicFactor": 1.0,
                "roughnessFactor": 1.0,
            },
            "normalTexture": {"index": 1},
        },
        {
            "name": "brushed_gold",
            "pbrMetallicRoughness": {
                "baseColorTexture": {"index": 3},
                "metallicRoughnessTexture": {"index": 5},
                "baseColorFactor": [1.0, 1.0, 1.0, 1.0],
                "metallicFactor": 1.0,
                "roughnessFactor": 1.0,
            },
            "normalTexture": {"index": 4},
        },
        {
            "name": "carbon_chassis",
            "pbrMetallicRoughness": {
                "baseColorTexture": {"index": 6},
                "metallicRoughnessTexture": {"index": 8},
                "baseColorFactor": [1.0, 1.0, 1.0, 1.0],
                "metallicFactor": 1.0,
                "roughnessFactor": 1.0,
            },
            "normalTexture": {"index": 7},
        },
        {
            "name": "copper_cable",
            "pbrMetallicRoughness": {
                "baseColorFactor": [0.76, 0.40, 0.22, 1.0],
                "metallicFactor": 0.92,
                "roughnessFactor": 0.30,
            },
            "normalTexture": {"index": 4},
        },
        {
            "name": "led_cyan",
            "pbrMetallicRoughness": {
                "baseColorFactor": [0.20, 0.94, 1.0, 1.0],
                "metallicFactor": 0.10,
                "roughnessFactor": 0.20,
            },
            "emissiveFactor": [0.25, 0.95, 1.0],
        },
        {
            "name": "led_amber",
            "pbrMetallicRoughness": {
                "baseColorFactor": [1.0, 0.48, 0.10, 1.0],
                "metallicFactor": 0.10,
                "roughnessFactor": 0.20,
            },
            "emissiveFactor": [1.0, 0.45, 0.08],
        },
    ]
    write_glb(os.path.join(out_dir, "right.glb"), r_prims, r_mats, r_images, r_ibms, r_trs)


if __name__ == "__main__":
    main()
