#!/usr/bin/env bash
# Builds the vendored codec (pyrowave) into codec/build/ with the host toolchain.
#
# Produces codec/build/stage/pyrowave/out-ninja/libpyrowave-shared-0.so, which is the C ABI
# the streamer's P/Invoke layer loads (see codec/interface-contract.md).
#
# The Linux sibling of build-codec.ps1. The two differ only in how the toolchain is found
# and in the artifact name, so the structure is deliberately the same: fetch Granite at the
# pin, stage a writable copy of vendor/, apply patches in name order, configure with Ninja,
# build the one target.
#
# Granite is fetched at build time rather than vendored.
#
# Requirements: cmake >= 3.27, ninja, a C++20 compiler, and the Vulkan loader headers.
#   Debian/Ubuntu: sudo apt install build-essential cmake ninja-build libvulkan-dev
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
build="$repo/codec/build"
stage="$build/stage/pyrowave"
out="$stage/out-ninja"

# Pinned commits for Granite and its two build-time submodules. Must match build-codec.ps1:
# a different Granite on Linux would mean the two platforms build different codecs.
GRANITE_COMMIT='1b2d1801d2910fb09ebcded2f0bb3a3a781103b5'
VOLK_SHA='47cddf7ed97b94118a08aacb548a411188e016cc'
VULKAN_HEADERS_SHA='6802bb4733b63ed5efd3adb308a6c885ef180ea1'

log() { printf '\n== %s\n' "$*"; }
die() { printf 'error: %s\n' "$*" >&2; exit 1; }

require() {
    command -v "$1" >/dev/null 2>&1 || die "$1 not found. $2"
}

require cmake 'Install it: sudo apt install cmake'
require ninja 'Install it: sudo apt install ninja-build'
require git 'Install it: sudo apt install git'
require tar 'Install it: sudo apt install tar'

# DLL_NAME_WITH_SOVERSION needs 3.27; the Linux path does not use it, but keeping the floor
# the same on both platforms avoids a build that works on one and not the other.
cmake_version="$(cmake --version | head -n1 | awk '{print $3}')"
if [ "$(printf '%s\n3.27\n' "$cmake_version" | sort -V | head -n1)" != "3.27" ]; then
    die "cmake $cmake_version is too old; 3.27 or newer is required"
fi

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
    # The tarball has one top-level directory named <repo>-<sha>.
    cp -a "$tmp"/*/. "$dest/"
}

# 1. Granite, at the pin.
granite="$build/Granite"
if [ ! -f "$granite/CMakeLists.txt" ]; then
    log "fetching Granite @ ${GRANITE_COMMIT:0:8}"
    fetch_tarball 'Themaister/Granite' "$GRANITE_COMMIT" "$granite"
fi

# 2. Granite's submodules. Only these two are required: pyrowave configures Granite with
#    GRANITE_PLATFORM=null and the renderer off, so the other 18 never build.
if [ ! -f "$granite/third_party/volk/CMakeLists.txt" ]; then
    log "fetching third_party/volk @ ${VOLK_SHA:0:8}"
    fetch_tarball 'zeux/volk' "$VOLK_SHA" "$granite/third_party/volk"
fi
if [ ! -f "$granite/third_party/khronos/vulkan-headers/CMakeLists.txt" ]; then
    log "fetching third_party/khronos/vulkan-headers @ ${VULKAN_HEADERS_SHA:0:8}"
    fetch_tarball 'KhronosGroup/Vulkan-Headers' "$VULKAN_HEADERS_SHA" \
        "$granite/third_party/khronos/vulkan-headers"
fi

granite_patch="$repo/codec/granite-ycocg.patch"
if [ -f "$granite_patch" ] && [ -f "$granite/video/scaler.hpp" ] && ! grep -q 'set_ycocg' "$granite/video/scaler.hpp"; then
    log 'applying granite-ycocg.patch'
    git -C "$granite" init -q
    git -C "$granite" apply --unsafe-paths --whitespace=nowarn "$granite_patch" \
        || die "failed to apply $granite_patch"
fi

# 3. Staged build tree: the vendored source is read-only, so build from a copy with Granite
#    placed where CMakeLists.txt expects it. Refreshing the copy keeps vendor/ authoritative.
log 'staging the build tree'
rm -rf "$stage"
mkdir -p "$stage"
cp -a "$repo/codec/vendor/." "$stage/"
rm -f "$stage/VENDORED.md"
# A symlink rather than a copy: Granite is large and never modified by the build.
ln -sfn "$granite" "$stage/Granite"

patch_dir="$repo/codec/patches"
if [ -d "$patch_dir" ]; then
    git -C "$stage" init -q
    # The patches are LF, but vendor/ is checked out CRLF on a Windows host (core.autocrlf).
    # git apply matches context bytes, so a CRLF copy rejects every hunk. Normalise the
    # staged text files instead of relying on the host's git config, which a fresh
    # `git init` leaves unset. Text is detected by content (no NUL byte) rather than by
    # extension, so shaders and any future file type are covered while assets/ binaries
    # are left byte-exact.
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
        log "applying $line"
        git -C "$stage" apply --unsafe-paths --whitespace=nowarn "$patch_path" \
            || die "failed to apply $line"
    done < "$series_file"
fi

overlay_dir="$repo/codec/overlay"
if [ -d "$overlay_dir" ]; then
    log "applying codec overlay"
    cp -a "$overlay_dir/." "$stage/"
fi

# 4. Configure + build.
log 'configuring'
cmake -S "$stage" -B "$out" -G Ninja --no-warn-unused-cli \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_POLICY_VERSION_MINIMUM=3.10 \
    -DCMAKE_MAKE_PROGRAM="$(command -v ninja)"

log 'building pyrowave-shared'
cmake --build "$out" --config Release --target pyrowave-shared

# The patch pins OUTPUT_NAME to pyrowave-shared-0 on non-Windows, so the unversioned
# symlink is what the managed loader resolves. Check for it by name rather than globbing:
# a glob would happily match libpyrowave-shared.so.0.6.0 and hide a broken patch.
lib="$out/libpyrowave-shared-0.so"
if [ ! -e "$lib" ]; then
    printf 'error: build succeeded but %s is missing.\n' "$lib" >&2
    printf '       codec/patches/build/linux-soname.patch may not have applied.\n' >&2
    printf '       Found instead:\n' >&2
    find "$out" -maxdepth 1 -name 'libpyrowave-shared*' -printf '         %f\n' >&2
    exit 1
fi

lib_size="$(stat -L -c '%s' "$lib")"
log "built $lib ($lib_size bytes)"
