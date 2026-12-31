#!/usr/bin/env bash
# Builds the PyrolinkVR Linux SteamVR driver (driver_pyrolinkvr.so) and OpenXR implicit
# eye/face API layer (libpyrolinkvr_openxr_layer.so) into streamer/vrbridge/pkg/pyrolinkvr/bin/linux64/.
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
bridge="$repo/streamer/vrbridge"
openvr="$bridge/thirdparty/openvr"
openxr_inc="$repo/client-android/third_party/openxr/include"
pkg="$bridge/pkg/pyrolinkvr/bin/linux64"

CXX="${CXX:-g++}"
command -v "$CXX" >/dev/null 2>&1 || {
    echo "ERROR: C++ compiler '$CXX' not found (install g++ or clang++)." >&2
    exit 1
}

[ -f "$openvr/openvr_driver.h" ] || {
    echo "ERROR: openvr_driver.h not found at $openvr" >&2
    exit 1
}

[ -f "$openxr_inc/openxr/openxr.h" ] || {
    echo "ERROR: OpenXR headers not found at $openxr_inc" >&2
    exit 1
}

vulkan_inc=""
granite_vk="$repo/codec/build/Granite/third_party/khronos/vulkan-headers/include"
if [ -f "$granite_vk/vulkan/vulkan.h" ]; then
    vulkan_inc="$granite_vk"
elif [ -f "/usr/include/vulkan/vulkan.h" ]; then
    vulkan_inc="/usr/include"
else
    VULKAN_HEADERS_SHA='6802bb4733b63ed5efd3adb308a6c885ef180ea1'
    dest="$repo/codec/build/Granite/third_party/khronos/vulkan-headers"
    tmp="$(mktemp -d)"
    trap "rm -rf '$tmp'" EXIT
    echo "== fetching Vulkan-Headers @ ${VULKAN_HEADERS_SHA:0:8}"
    curl -fsSL --retry 3 --max-time 300 \
        "https://codeload.github.com/KhronosGroup/Vulkan-Headers/tar.gz/$VULKAN_HEADERS_SHA" \
        -o "$tmp/vk.tgz"
    tar -xzf "$tmp/vk.tgz" -C "$tmp"
    mkdir -p "$dest"
    cp -a "$tmp"/*/. "$dest/"
    vulkan_inc="$dest/include"
fi

mkdir -p "$pkg"

driver_so="$pkg/driver_pyrolinkvr.so"
echo "== building $driver_so"
"$CXX" -std=c++17 -O2 -shared -fPIC -fvisibility=hidden -pthread -Wall -Wextra -Wno-unused-parameter \
    -I"$openvr" -I"$bridge" -I"$vulkan_inc" \
    "$bridge/driver_pyrolinkvr.cpp" "$bridge/direct_mode_vk.cpp" "$bridge/lighthouse_finger_overlay.cpp" \
    -static-libstdc++ -static-libgcc -Wl,--exclude-libs,ALL \
    -o "$driver_so" -ldl -lrt -lpthread

layer_so="$pkg/libpyrolinkvr_openxr_layer.so"
echo "== building $layer_so"
"$CXX" -std=c++17 -O2 -shared -fPIC -fvisibility=hidden -pthread -Wall -Wextra -Wno-unused-parameter \
    -I"$openxr_inc" -I"$bridge" \
    "$bridge/pyrolinkvr_openxr_layer.cpp" \
    -static-libstdc++ -static-libgcc -Wl,--exclude-libs,ALL \
    -o "$layer_so" -ldl -lrt -lpthread

if [ -f "$bridge/pyrolinkvr.cfg" ]; then
    cp -f "$bridge/pyrolinkvr.cfg" "$pkg/pyrolinkvr.cfg"
fi

cat > "$pkg/pyrolinkvr_openxr_layer.json" <<'EOF'
{
  "file_format_version": "1.0.0",
  "api_layer": {
    "name": "XR_APILAYER_PYROLINKVR_face_eye",
    "library_path": "./libpyrolinkvr_openxr_layer.so",
    "api_version": "1.0",
    "implementation_version": "1",
    "description": "PyrolinkVR OpenXR Eye & Face Tracking Passthrough Layer",
    "instance_extensions": [
      { "name": "XR_EXT_eye_gaze_interaction", "extension_version": 2 },
      { "name": "XR_FB_eye_tracking_social", "extension_version": 1 },
      { "name": "XR_FB_face_tracking2", "extension_version": 1 },
      { "name": "XR_FB_face_tracking", "extension_version": 1 },
      { "name": "XR_HTC_facial_tracking", "extension_version": 3 },
      { "name": "XR_EXT_hand_tracking", "extension_version": 4 }
    ],
    "disable_environment": "DISABLE_PYROLINKVR_OPENXR_LAYER"
  }
}
EOF

echo "Built $driver_so ($(wc -c < "$driver_so") bytes)"
echo "Built $layer_so ($(wc -c < "$layer_so") bytes)"
