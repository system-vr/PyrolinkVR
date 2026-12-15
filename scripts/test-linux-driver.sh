#!/usr/bin/env bash
# End-to-end automated Linux SteamVR driver harness:
#   1. Exercises driver_pyrolinkvr.so on Vulkan (hardware or Mesa lavapipe):
#      Init -> Activate -> multi-frame Blit/Present -> DestroyAllSwapTextureSets -> SCM_RIGHTS FD zero-copy.
#   2. Exercises live C# VrFrameCapture.TryOpen + TryEnableLinuxZeroCopy + TryCapture against the driver.
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
driver_so="${1:-$repo/streamer/vrbridge/pkg/pyrolinkvr/bin/linux64/driver_pyrolinkvr.so}"

[ -f "$driver_so" ] || {
    echo "ERROR: driver not found at $driver_so (run ./scripts/build-driver.sh first)." >&2
    exit 1
}

vulkan_inc="$repo/codec/build/Granite/third_party/khronos/vulkan-headers/include"
inc_flags=()
if [ -f "$vulkan_inc/vulkan/vulkan.h" ]; then
    inc_flags+=("-I$vulkan_inc")
elif [ -f "/usr/include/vulkan/vulkan.h" ]; then
    inc_flags+=("-I/usr/include")
else
    echo "ERROR: Vulkan headers not found (install libvulkan-dev or build codec first)." >&2
    exit 1
fi

bin="/tmp/pvr-driver-harness"
g++ -std=c++17 -O2 \
    -I"$repo/streamer/vrbridge/thirdparty/openvr" \
    -I"$repo/streamer/vrbridge" \
    "${inc_flags[@]}" \
    "$repo/tests/linux-driver-harness/driver_vr_harness.cpp" \
    -o "$bin" -ldl -lrt -lpthread

mkdir -p /tmp/pvr-driver-xdg && chmod 700 /tmp/pvr-driver-xdg
export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/tmp/pvr-driver-xdg}"

if [ -z "${VK_ICD_FILENAMES:-}" ] && ! ls /dev/dri/renderD* >/dev/null 2>&1; then
    for cand in /usr/share/vulkan/icd.d/lvp_icd.json /usr/share/vulkan/icd.d/lvp_icd.x86_64.json; do
        if [ -f "$cand" ]; then
            export VK_ICD_FILENAMES="$cand"
            break
        fi
    done
fi

echo "== Phase 1: Native Vulkan OpenVR driver harness ($driver_so)"
PYROLINKVR_FORCE_DRIVER_ACTIVE=1 "$bin" "$driver_so"

echo "== Phase 2: Live .NET VrFrameCapture + SCM_RIGHTS zero-copy + Vulkan OPAQUE_FD import check"
dotnet build "$repo/streamer/platform/PyrolinkVR.Platform.Tests/PyrolinkVR.Platform.Tests.csproj" --no-restore >/dev/null 2>&1 || \
    dotnet build "$repo/streamer/platform/PyrolinkVR.Platform.Tests/PyrolinkVR.Platform.Tests.csproj" >/dev/null
dotnet build "$repo/streamer/PyrolinkVR.Encode.Tests/PyrolinkVR.Encode.Tests.csproj" --no-restore >/dev/null 2>&1 || \
    dotnet build "$repo/streamer/PyrolinkVR.Encode.Tests/PyrolinkVR.Encode.Tests.csproj" >/dev/null
ready="/tmp/pvr-driver-ready"
rm -f "$ready"
PYROLINKVR_FORCE_DRIVER_ACTIVE=1 "$bin" "$driver_so" --serve-frames 300 --ready-file "$ready" > /tmp/pvr-driver-serve.log 2>&1 &
HARNESS_PID=$!
cleanup() {
    set +e
    if kill -0 "$HARNESS_PID" 2>/dev/null; then
        kill "$HARNESS_PID" 2>/dev/null
        wait "$HARNESS_PID" 2>/dev/null || true
    fi
    rm -f "$ready"
}
trap cleanup EXIT

for _ in $(seq 1 100); do
    [ -f "$ready" ] && break
    if ! kill -0 "$HARNESS_PID" 2>/dev/null; then
        echo "ERROR: driver harness exited before signaling readiness" >&2
        cat /tmp/pvr-driver-serve.log >&2 || true
        exit 1
    fi
    sleep 0.1
done

if [ ! -f "$ready" ]; then
    echo "ERROR: timed out waiting for driver harness live frame server" >&2
    cat /tmp/pvr-driver-serve.log >&2 || true
    exit 1
fi

set +e
PYROLINKVR_TEST_DRIVER_E2E=1 dotnet test \
    "$repo/streamer/platform/PyrolinkVR.Platform.Tests/PyrolinkVR.Platform.Tests.csproj" \
    --no-build \
    --filter VrFrameCapture_reads_live_linux_driver_channel_when_enabled \
    --logger "console;verbosity=detailed"
RC=$?
if [ "$RC" -eq 0 ]; then
    val_log="/tmp/pvr-vk-validation.log"
    rm -f "$val_log"
    if [ -z "${VK_INSTANCE_LAYERS:-}" ] && ls /usr/share/vulkan/explicit_layer.d/VkLayer_khronos_validation.json >/dev/null 2>&1; then
        export VK_INSTANCE_LAYERS=VK_LAYER_KHRONOS_validation
    fi
    PYROLINKVR_TEST_DRIVER_E2E=1 dotnet test \
        "$repo/streamer/PyrolinkVR.Encode.Tests/PyrolinkVR.Encode.Tests.csproj" \
        --no-build \
        --filter Driver_opaque_fd_targets_import_into_vulkan_and_preserve_pixels_when_enabled \
        --logger "console;verbosity=detailed" 2>&1 | tee "$val_log"
    RC=${PIPESTATUS[0]}
    if [ "$RC" -eq 0 ] && grep -qE "VUID-VkImageCreateInfo-pNext-pNext|VUID-VkMemoryAllocateInfo-pNext-pNext|VUID-VkImageMemoryBarrier-oldLayout-01212|VUID-VkImageMemoryBarrier-oldLayout-01213|VUID-vkCmdCopyImageToBuffer-srcImage-00186" "$val_log"; then
        echo "ERROR: Vulkan validation layer reported memory/image/barrier errors during zero-copy FD import" >&2
        RC=1
    fi
fi
set -e

if [ "$RC" -ne 0 ]; then
    echo "=== /dev/shm contents ==="
    ls -la /dev/shm || true
    echo "=== Driver Harness Serve Log ==="
    cat /tmp/pvr-driver-serve.log || true
    exit "$RC"
fi

wait "$HARNESS_PID"
echo "Linux VR driver automated tests PASSED."
