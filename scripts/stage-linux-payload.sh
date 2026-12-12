#!/usr/bin/env bash
# Stages the self-contained Linux x64 streamer GUI, CLI, native codec, SteamVR driver,
# and OpenXR API layer into a target directory.
#
#   ./scripts/stage-linux-payload.sh <target-app-dir> [--skip-codec] [--skip-driver]
set -euo pipefail

if [ $# -lt 1 ]; then
    echo "usage: $0 <target-app-dir> [--skip-codec] [--skip-driver]" >&2
    exit 1
fi

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
appdir="$1"
skip_codec=0
skip_driver=0
shift
for arg in "$@"; do
    case "$arg" in
        --skip-codec) skip_codec=1 ;;
        --skip-driver) skip_driver=1 ;;
        *) echo "error: unknown argument: $arg" >&2; exit 1 ;;
    esac
done

if [ "$skip_codec" -eq 0 ]; then
    bash "$repo/scripts/build-codec.sh"
fi

if [ "$skip_driver" -eq 0 ]; then
    bash "$repo/scripts/build-driver.sh"
fi

codec_dir="$repo/codec/build/stage/pyrowave/out-ninja"
codec_real="$codec_dir/libpyrowave-shared-0.so.0.6.0"
if [ ! -f "$codec_real" ]; then
    echo "error: missing Linux native codec at $codec_real" >&2
    exit 1
fi

driver_pkg="$repo/streamer/vrbridge/pkg/pyrolinkvr"
driver_so="$driver_pkg/bin/linux64/driver_pyrolinkvr.so"
if [ ! -f "$driver_so" ]; then
    echo "error: missing Linux SteamVR driver at $driver_so" >&2
    exit 1
fi

mkdir -p "$appdir"

echo "== publishing PyrolinkVR.Streamer.Gui (linux-x64, self-contained)"
dotnet publish "$repo/streamer/PyrolinkVR.Streamer.Gui/PyrolinkVR.Streamer.Gui.csproj" \
    -c Release -r linux-x64 --self-contained true -p:InvariantGlobalization=true -o "$appdir" --nologo -v minimal

echo "== publishing PyrolinkVR.Streamer CLI (linux-x64, self-contained)"
dotnet publish "$repo/streamer/PyrolinkVR.Streamer/PyrolinkVR.Streamer.csproj" \
    -c Release -r linux-x64 --self-contained true -p:InvariantGlobalization=true -o "$appdir" --nologo -v minimal

echo "== staging native codec"
cp -a "$codec_dir"/libpyrowave-shared-0.so* "$appdir/"

echo "== staging Linux SteamVR driver and OpenXR layer"
rm -rf "$appdir/driver"
mkdir -p "$appdir/driver/pyrolinkvr/bin/linux64" "$appdir/driver/pyrolinkvr/resources"
cp "$driver_pkg/driver.vrdrivermanifest" "$appdir/driver/pyrolinkvr/"
cp -a "$driver_pkg/resources/." "$appdir/driver/pyrolinkvr/resources/" 2>/dev/null || true
cp "$driver_pkg/bin/linux64/driver_pyrolinkvr.so" "$appdir/driver/pyrolinkvr/bin/linux64/"
cp "$driver_pkg/bin/linux64/libpyrolinkvr_openxr_layer.so" "$appdir/driver/pyrolinkvr/bin/linux64/"
cp "$driver_pkg/bin/linux64/pyrolinkvr_openxr_layer.json" "$appdir/driver/pyrolinkvr/bin/linux64/"
if [ -f "$driver_pkg/bin/linux64/pyrolinkvr.cfg" ]; then
    cp "$driver_pkg/bin/linux64/pyrolinkvr.cfg" "$appdir/driver/pyrolinkvr/bin/linux64/"
fi
cp "$repo/scripts/install-driver.sh" "$appdir/install-driver.sh"

overlay_so="$repo/overlay/build/linux64/libpyrolinkvr_overlay.so"
if [ ! -f "$overlay_so" ] && [ -f "$repo/scripts/build-overlay.sh" ]; then
    bash "$repo/scripts/build-overlay.sh"
fi
if [ -f "$overlay_so" ]; then
    cp "$overlay_so" "$appdir/libpyrolinkvr_overlay.so"
fi

cp "$repo/LICENSE" "$repo/THIRD-PARTY-NOTICES.md" "$appdir/"
chmod 755 "$appdir/PyrolinkVR" "$appdir/pyrolinkvr-stream" "$appdir/install-driver.sh"

if [ "${PYROLINKVR_SKIP_ADB:-0}" != "1" ]; then
    echo "== staging bundled Android platform-tools (adb) for Direct USB"
    adb_cache_dir="$repo/.cache/platform-tools-linux"
    adb_bin_cached="$adb_cache_dir/platform-tools/adb"
    adb_notice_cached="$adb_cache_dir/platform-tools/NOTICE.txt"

    if [ ! -x "$adb_bin_cached" ]; then
        mkdir -p "$adb_cache_dir"
        adb_zip="$adb_cache_dir/platform-tools-latest-linux.zip"
        echo "   downloading Android platform-tools (Linux)..."
        if curl -fsSL --retry 3 "https://dl.google.com/android/repository/platform-tools-latest-linux.zip" -o "$adb_zip" \
           && unzip -qo "$adb_zip" -d "$adb_cache_dir"; then
            rm -f "$adb_zip"
        else
            rm -f "$adb_zip"
            if [ "${PYROLINKVR_REQUIRE_ADB:-0}" = "1" ]; then
                echo "error: failed to download Android platform-tools (Linux)" >&2
                exit 1
            fi
            echo "warning: could not download Android platform-tools; skipping tools/adb" >&2
        fi
    fi

    if [ -x "$adb_bin_cached" ]; then
        mkdir -p "$appdir/tools"
        install -m 0755 "$adb_bin_cached" "$appdir/tools/adb"
        if [ -f "$adb_notice_cached" ]; then
            install -m 0644 "$adb_notice_cached" "$appdir/tools/NOTICE.txt"
        fi
        echo "   staged tools/adb"
    elif [ "${PYROLINKVR_REQUIRE_ADB:-0}" = "1" ]; then
        echo "error: tools/adb missing after platform-tools extraction" >&2
        exit 1
    fi
fi
