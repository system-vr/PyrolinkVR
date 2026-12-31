#!/usr/bin/env bash
# Registers or removes the PyrolinkVR SteamVR Linux driver and OpenXR implicit API layer.
#
#   ./install-driver.sh
#   ./install-driver.sh --remove
#   ./install-driver.sh --driver-dir /path/to/pyrolinkvr
set -euo pipefail

remove=0
driver_dir=""
quiet=0

while [ $# -gt 0 ]; do
    case "$1" in
        --remove|-r|-Remove)
            remove=1
            shift
            ;;
        --driver-dir|-DriverDir)
            driver_dir="${2:-}"
            shift 2
            ;;
        --quiet|-q)
            quiet=1
            shift
            ;;
        -h|--help)
            echo "Usage: $0 [--remove] [--driver-dir PATH] [--quiet]"
            exit 0
            ;;
        *)
            echo "ERROR: unknown argument: $1" >&2
            exit 1
            ;;
    esac
done

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

if [ -z "$driver_dir" ]; then
    if [ -f "$script_dir/driver/pyrolinkvr/driver.vrdrivermanifest" ]; then
        driver_dir="$script_dir/driver/pyrolinkvr"
    elif [ -f "$script_dir/pyrolinkvr/driver.vrdrivermanifest" ]; then
        driver_dir="$script_dir/pyrolinkvr"
    elif [ -f "$script_dir/../streamer/vrbridge/pkg/pyrolinkvr/driver.vrdrivermanifest" ]; then
        driver_dir="$(cd "$script_dir/../streamer/vrbridge/pkg/pyrolinkvr" && pwd)"
    else
        driver_dir="$script_dir/driver/pyrolinkvr"
    fi
fi

if [ "$remove" -eq 0 ] && [ ! -f "$driver_dir/driver.vrdrivermanifest" ]; then
    echo "ERROR: driver.vrdrivermanifest not found in '$driver_dir'." >&2
    exit 1
fi
if [ -d "$driver_dir" ]; then
    driver_dir="$(cd "$driver_dir" && pwd)"
fi

xdg_config="${XDG_CONFIG_HOME:-$HOME/.config}"
vrpath_file="$xdg_config/openvr/openvrpaths.vrpath"

declare -a config_roots=("$xdg_config")
flatpak_root="$HOME/.var/app/com.valvesoftware.Steam"
if [ -d "$flatpak_root" ]; then
    for fc in "$flatpak_root/config" "$flatpak_root/.config"; do
        if [ "$fc" != "$xdg_config" ]; then
            config_roots+=("$fc")
        fi
    done
fi

declare -a steam_roots=(
    "$HOME/.steam/steam"
    "$HOME/.steam/root"
    "$HOME/.local/share/Steam"
    "$flatpak_root/.local/share/Steam"
    "$flatpak_root/data/Steam"
    "/usr/share/steam"
    "/usr/lib/steam"
)

declare -a runtime_roots=()
for cfg in "${config_roots[@]}"; do
    cfg_vrpath="$cfg/openvr/openvrpaths.vrpath"
    if [ -f "$cfg_vrpath" ] && command -v python3 >/dev/null 2>&1; then
        while IFS= read -r line; do
            [ -n "$line" ] && runtime_roots+=("$line")
        done < <(python3 -c '
import json, sys
try:
    data = json.load(open(sys.argv[1]))
    for p in data.get("runtime", []) or []:
        if isinstance(p, str) and p:
            print(p)
except Exception:
    pass
' "$cfg_vrpath")
    fi
done

for sroot in "${steam_roots[@]}"; do
    [ -d "$sroot" ] || continue
    runtime_roots+=("$sroot/steamapps/common/SteamVR")
    vdf="$sroot/steamapps/libraryfolders.vdf"
    if [ -f "$vdf" ]; then
        if command -v python3 >/dev/null 2>&1; then
            while IFS= read -r lib; do
                [ -n "$lib" ] && runtime_roots+=("$lib/steamapps/common/SteamVR")
            done < <(python3 -c '
import re, sys
text = open(sys.argv[1], errors="ignore").read()
for m in re.finditer(r"\"path\"\s+\"([^\"]+)\"", text, re.IGNORECASE):
    print(m.group(1).replace("\\\\", "\\"))
' "$vdf")
        else
            while IFS= read -r lib; do
                [ -n "$lib" ] && runtime_roots+=("$lib/steamapps/common/SteamVR")
            done < <(grep -iE '"path"[[:space:]]+"' "$vdf" | sed -E 's/.*"path"[[:space:]]+"([^"]+)".*/\1/' || true)
        fi
    fi
done

vrpathreg=""
for root in "${runtime_roots[@]}"; do
    for cand in \
        "$root/bin/linux64/vrpathreg.sh" \
        "$root/bin/linux64/vrpathreg" \
        "$root/bin/vrpathreg.sh"; do
        if [ -x "$cand" ]; then
            vrpathreg="$cand"
            break 2
        fi
    done
done

if [ "$remove" -eq 1 ]; then
    for cfg in "${config_roots[@]}"; do
        if [ -n "$vrpathreg" ] && [ -d "$cfg/openvr" -o "$cfg" = "$xdg_config" ]; then
            XDG_CONFIG_HOME="$cfg" "$vrpathreg" removedriver "$driver_dir" >/dev/null 2>&1 || true
        fi
        rm -f "$cfg/openxr/1/api_layers/implicit.d/pyrolinkvr_openxr_layer.json"
    done
    if [ "$quiet" -eq 0 ]; then
        echo "PyrolinkVR driver and OpenXR layer unregistered."
    fi
    exit 0
fi

driver_so="$driver_dir/bin/linux64/driver_pyrolinkvr.so"
if [ ! -f "$driver_so" ]; then
    echo "ERROR: Linux driver binary missing: $driver_so" >&2
    echo "Build it first with: scripts/build-driver.sh" >&2
    exit 1
fi

if [ -z "$vrpathreg" ]; then
    echo "WARNING: SteamVR vrpathreg.sh was not found; skipping SteamVR registration." >&2
    echo "Install SteamVR from Steam and re-run: $0 --driver-dir '$driver_dir'" >&2
else
    if pgrep -x vrserver >/dev/null 2>&1 || pgrep -x vrcompositor >/dev/null 2>&1; then
        echo "WARNING: SteamVR appears to be running; restart SteamVR for driver changes to take effect." >&2
    fi
    reg_failed=0
    for cfg in "${config_roots[@]}"; do
        if [ "$cfg" = "$flatpak_root/.config" ] && [ ! -d "$cfg" ]; then
            continue
        fi
        mkdir -p "$cfg/openvr"
        if ! XDG_CONFIG_HOME="$cfg" "$vrpathreg" adddriver "$driver_dir"; then
            reg_failed=1
        fi
    done
    if [ "$reg_failed" -ne 0 ]; then
        echo "ERROR: vrpathreg failed to register PyrolinkVR driver from $driver_dir" >&2
        exit 1
    fi
    if [ "$quiet" -eq 0 ]; then
        "$vrpathreg" show || true
    fi
fi

layer_so="$driver_dir/bin/linux64/libpyrolinkvr_openxr_layer.so"
if [ -f "$layer_so" ]; then
    for cfg in "${config_roots[@]}"; do
        if [ "$cfg" = "$flatpak_root/.config" ] && [ ! -d "$cfg" ]; then
            continue
        fi
        oxr_dir="$cfg/openxr/1/api_layers/implicit.d"
        oxr_dest="$oxr_dir/pyrolinkvr_openxr_layer.json"
        mkdir -p "$oxr_dir"
        cat > "$oxr_dest" <<EOF
{
  "file_format_version": "1.0.0",
  "api_layer": {
    "name": "XR_APILAYER_PYROLINKVR_face_eye",
    "library_path": "$layer_so",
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
        if [ "$quiet" -eq 0 ]; then
            echo "Registered OpenXR implicit layer: $oxr_dest"
        fi
    done
fi

if [ "$quiet" -eq 0 ]; then
    echo "PyrolinkVR Linux driver installed from $driver_dir"
fi
