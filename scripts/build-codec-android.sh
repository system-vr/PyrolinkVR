#!/usr/bin/env bash
# Cross-builds the vendored codec (pyrowave) for Android arm64 (API 29) from Linux.
#
# Produces codec/build/android-arm64/libpyrowave-shared-0.so.
# Linux sibling of scripts/build-codec-android.ps1; uses a separate staging directory
# (codec/build/stage-android/pyrowave) so host Linux or Windows builds stay isolated.
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
build="$repo/codec/build"
stage="$build/stage-android/pyrowave"
out="$build/android-arm64"
granite="$build/Granite"

GRANITE_COMMIT='1b2d1801d2910fb09ebcded2f0bb3a3a781103b5'
VOLK_SHA='47cddf7ed97b94118a08aacb548a411188e016cc'
VULKAN_HEADERS_SHA='6802bb4733b63ed5efd3adb308a6c885ef180ea1'

log() { printf '\n== %s\n' "$*"; }
die() { printf 'error: %s\n' "$*" >&2; exit 1; }

ndk_root="${ANDROID_NDK_HOME:-}"
if [ -z "$ndk_root" ]; then
    for sdk_cand in "${ANDROID_HOME:-}" "${ANDROID_SDK_ROOT:-}" "$HOME/Android/Sdk" "/usr/local/lib/android/sdk"; do
        if [ -n "$sdk_cand" ] && [ -d "$sdk_cand/ndk" ]; then
            ndk_root="$(find "$sdk_cand/ndk" -mindepth 1 -maxdepth 1 -type d | sort -V | tail -n1)"
            [ -n "$ndk_root" ] && break
        fi
    done
fi
[ -n "$ndk_root" ] && [ -d "$ndk_root" ] || die "Android NDK not found (set ANDROID_NDK_HOME)"
toolchain="$ndk_root/build/cmake/android.toolchain.cmake"
[ -f "$toolchain" ] || die "NDK toolchain missing: $toolchain"

fetch_tarball() {
    local repo_slug="$1" sha="$2" dest="$3"
    local tmp
    tmp="$(mktemp -d)"
    # shellcheck disable=SC2064
    trap "rm -rf '$tmp'" RETURN
    curl -fsSL --retry 3 --max-time 300 \
        "https://codeload.github.com/$repo_slug/tar.gz/$sha" -o "$tmp/src.tgz" \
        || die "failed to download $repo_slug@$sha"
    tar -xzf "$tmp/src.tgz" -C "$tmp" || die "failed to extract $repo_slug@$sha"
    mkdir -p "$dest"
    cp -a "$tmp"/*/. "$dest/"
}

if [ ! -f "$granite/CMakeLists.txt" ]; then
    log "Fetching Granite @ $GRANITE_COMMIT"
    fetch_tarball 'Themaister/Granite' "$GRANITE_COMMIT" "$granite"
fi
if [ ! -f "$granite/third_party/volk/CMakeLists.txt" ]; then
    log "Fetching third_party/volk @ ${VOLK_SHA:0:8}"
    fetch_tarball 'zeux/volk' "$VOLK_SHA" "$granite/third_party/volk"
fi
if [ ! -f "$granite/third_party/khronos/vulkan-headers/CMakeLists.txt" ]; then
    log "Fetching third_party/khronos/vulkan-headers @ ${VULKAN_HEADERS_SHA:0:8}"
    fetch_tarball 'KhronosGroup/Vulkan-Headers' "$VULKAN_HEADERS_SHA" "$granite/third_party/khronos/vulkan-headers"
fi

granite_patch="$repo/codec/granite-ycocg.patch"
if [ -f "$granite_patch" ] && [ -f "$granite/video/scaler.hpp" ] && ! grep -q 'set_ycocg' "$granite/video/scaler.hpp"; then
    log 'Applying granite-ycocg.patch'
    git -C "$granite" init -q
    git -C "$granite" apply --unsafe-paths --whitespace=nowarn "$granite_patch" \
        || die "failed to apply $granite_patch"
fi

rm -rf "$stage"
mkdir -p "$stage"
cp -a "$repo/codec/vendor/." "$stage/"
rm -f "$stage/VENDORED.md"
ln -sfn "$granite" "$stage/Granite"

patch_dir="$repo/codec/patches"
if [ -d "$patch_dir" ]; then
    git -C "$stage" init -q
    find "$stage" -type f -exec grep -Il '' {} + | while IFS= read -r f; do
        sed -i 's/\r$//' "$f"
    done
    series_file="$patch_dir/series"
    [ -f "$series_file" ] || die "codec patch series manifest not found: $series_file"
    while IFS= read -r raw_line || [ -n "$raw_line" ]; do
        line="$(printf '%s' "$raw_line" | tr -d '\r' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
        [ -z "$line" ] && continue
        case "$line" in \#*) continue ;; esac
        patch_path="$patch_dir/$line"
        [ -f "$patch_path" ] || die "patch listed in series not found: $line"
        log "Applying $line"
        git -C "$stage" apply --unsafe-paths --whitespace=nowarn "$patch_path" \
            || die "failed to apply $line"
    done < "$series_file"
fi

overlay_dir="$repo/codec/overlay"
if [ -d "$overlay_dir" ]; then
    log "Applying codec overlay"
    cp -a "$overlay_dir/." "$stage/"
fi

log "Configuring android-arm64 (API 29)"
cmake -S "$stage" -B "$out" -G Ninja --no-warn-unused-cli \
    -DCMAKE_TOOLCHAIN_FILE="$toolchain" \
    -DANDROID_ABI=arm64-v8a \
    -DANDROID_PLATFORM=android-29 \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_POLICY_VERSION_MINIMUM=3.10 \
    -DPYROWAVE_DEVEL=OFF \
    -DPYROWAVE_UTILS=OFF

log "Building pyrowave-shared"
cmake --build "$out" --target pyrowave-shared

so_path="$(find "$out" -maxdepth 2 -name 'libpyrowave-shared*.so' | head -n1)"
[ -n "$so_path" ] || die "no libpyrowave-shared .so produced in $out"
log "Built $so_path ($(wc -c < "$so_path") bytes)"
