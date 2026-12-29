#!/usr/bin/env bash
# Automated Steam Frame / Mesa Vulkan validation suite (runs headless on Lavapipe + Khronos Validation Layers).
set -euo pipefail

if [ -z "${REPO_ROOT:-}" ]; then
  REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
fi

echo "== [1/3] Validate all embedded client SPIR-V shaders from spv_data.inc (spirv-val --target-env vulkan1.2)"
SPV_TMP_DIR="$(mktemp -d)"
trap 'rm -rf "$SPV_TMP_DIR"' EXIT

python3 - "$REPO_ROOT/client-android/native/shaders/spv_data.inc" "$SPV_TMP_DIR" <<'PY'
import os, re, struct, sys

inc_path, out_dir = sys.argv[1], sys.argv[2]
with open(inc_path, "r", encoding="utf-8") as f:
    text = f.read()

pattern = re.compile(r"uint32_t\s+(k\w+Spv)\s*\[\s*\]\s*=\s*\{([^}]+)\}", re.S)
matches = list(pattern.finditer(text))
if not matches:
    sys.stderr.write(f"ERROR: No SPIR-V arrays found in {inc_path}\n")
    sys.exit(1)

for m in matches:
    name = m.group(1)
    words = [int(w, 0) for w in re.findall(r"0x[0-9a-fA-F]+|\d+", m.group(2))]
    out_path = os.path.join(out_dir, f"{name}.spv")
    with open(out_path, "wb") as out:
        out.write(struct.pack(f"<{len(words)}I", *words))
    print(f"  extracted {name}: {len(words) * 4} bytes")
PY

for spv in "$SPV_TMP_DIR"/*.spv; do
  echo "  checking $(basename "$spv")"
  spirv-val --target-env vulkan1.2 "$spv"
done

PYROWAVE_INC="$REPO_ROOT/codec/build/stage/pyrowave"
if [ ! -f "$PYROWAVE_INC/pyrowave.h" ]; then
  PYROWAVE_INC="$REPO_ROOT/codec/vendor"
fi
VK_HDR_FLAG=()
if [ -d "$REPO_ROOT/codec/build/Granite/third_party/khronos/vulkan-headers/include" ]; then
  VK_HDR_FLAG=(-I"$REPO_ROOT/codec/build/Granite/third_party/khronos/vulkan-headers/include")
fi

OUT_BIN="/tmp/vulkan_steam_frame_test"
echo "== [2/3] Compile headless Steam Frame Vulkan validation suite"
g++ -std=c++17 -O1 -g -rdynamic -DPYROLINK_NATIVE_LINUX=1 \
  -I"$REPO_ROOT/client-linux" \
  -I"$REPO_ROOT/client-android/native" \
  -I"$REPO_ROOT/client-android/native/shaders" \
  -I"$PYROWAVE_INC" \
  "${VK_HDR_FLAG[@]}" \
  "$REPO_ROOT/tests/native/vulkan_steam_frame_test.cpp" \
  "$REPO_ROOT/client-android/native/presenter.cpp" \
  "$REPO_ROOT/client-android/native/vortex_renderer.cpp" \
  "$REPO_ROOT/client-android/native/decode/v4l2_video_decoder.cpp" \
  "$REPO_ROOT/client-linux/platform_linux.cpp" \
  "$REPO_ROOT/client-android/native/log.cpp" \
  -lvulkan -lpthread -ldl -o "$OUT_BIN"

echo "== [3/3] Run under Mesa Lavapipe + VK_LAYER_KHRONOS_validation"
LVP_ICD="$(ls /usr/share/vulkan/icd.d/lvp_icd*.json 2>/dev/null | head -n 1 || true)"
if [ -z "$LVP_ICD" ]; then
  echo "ERROR: Mesa Lavapipe ICD not found in /usr/share/vulkan/icd.d/ (install mesa-vulkan-drivers)" >&2
  exit 1
fi
echo "  ICD: $LVP_ICD"
VK_DRIVER_FILES="$LVP_ICD" VK_ICD_FILENAMES="$LVP_ICD" "$OUT_BIN"
