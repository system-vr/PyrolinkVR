#!/usr/bin/env bash
set -euo pipefail

# Resolve directory containing this wrapper (works whether invoked from Desktop Mode,
# Steam non-Steam shortcut, or a symlink).
SCRIPT_DIR="$(cd "$(dirname "$(readlink -f "$0")")" && pwd)"
BIN_PATH="${SCRIPT_DIR}/bin/pyrolinkvr-frame"

if [[ ! -f "${BIN_PATH}" ]]; then
    # Fallback if placed directly inside bin/
    BIN_PATH="${SCRIPT_DIR}/pyrolinkvr-frame"
fi

# Repair executable bit if user extracted the .zip with Ark or another GUI tool
if [[ -f "${BIN_PATH}" && ! -x "${BIN_PATH}" ]]; then
    chmod +x "${BIN_PATH}" || true
fi

# Strip Steam non-Steam-app environment overrides that break native ARM64 Mesa/Turnip
unset LD_LIBRARY_PATH
unset MESA_GL_VERSION_OVERRIDE
unset MESA_GLSL_VERSION_OVERRIDE

# Prevent SteamOS from injecting a Vulkan FDM layer over PyrolinkVR's composited eye image
export DISABLE_VULKAN_FDM_INJECTION_LAYER="${DISABLE_VULKAN_FDM_INJECTION_LAYER:-1}"

# Disable implicit SteamOS layers that cap reported VRAM to 4 GiB or add shader-recording overhead
PYRO_DISABLED_LAYERS="VK_LAYER_MESA_vram_report_limit,VK_LAYER_VALVE_steam_fossilize_32,VK_LAYER_VALVE_steam_fossilize_64"
if [[ -n "${VK_LOADER_LAYERS_DISABLE:-}" ]]; then
    export VK_LOADER_LAYERS_DISABLE="${VK_LOADER_LAYERS_DISABLE},${PYRO_DISABLED_LAYERS}"
else
    export VK_LOADER_LAYERS_DISABLE="${PYRO_DISABLED_LAYERS}"
fi

# Fallback OpenXR runtime manifest on Steam Frame if user config is absent
if [[ -z "${XR_RUNTIME_JSON:-}" && ! -f "${HOME}/.config/openxr/1/active_runtime.json" ]]; then
    for candidate in \
        "/opt/steamvr/steamxr_linuxarm64.json" \
        "${HOME}/.local/share/Steam/steamapps/common/SteamVR/steamxr_linuxarm64.json"; do
        if [[ -f "${candidate}" ]]; then
            export XR_RUNTIME_JSON="${candidate}"
            break
        fi
    done
fi

# Rotate and capture stdout/stderr (Vulkan loader, Granite, SteamVR client, abort messages)
LOG_DIR="${XDG_DATA_HOME:-${HOME}/.local/share}/pyrolinkvr"
mkdir -p "${LOG_DIR}"
CONSOLE_LOG="${LOG_DIR}/console.log"
CONSOLE_PREV="${LOG_DIR}/console.previous.log"
if [[ -f "${CONSOLE_LOG}" ]]; then
    mv -f "${CONSOLE_LOG}" "${CONSOLE_PREV}" || true
fi

{
    echo "=== PyrolinkVR Steam Frame launch: $(date -Is) ==="
    echo "BIN_PATH=${BIN_PATH}"
    echo "XR_RUNTIME_JSON=${XR_RUNTIME_JSON:-<default>}"
} > "${CONSOLE_LOG}"

# When launched as a Steam / non-Steam app on Steam Frame, run outside Steam's
# process tree via systemd-run so Steam does not pop the 2D "Now Playing" overlay
# over the OpenXR view, while preserving SteamAppId/SteamGameId for SteamVR.
if [[ -n "${SteamAppId:-}" ]] && [[ -z "${PYROLINKVR_IN_SYSTEMD_RUN:-}" ]] && command -v systemd-run >/dev/null 2>&1; then
    UNIT_NAME="pyrolinkvr-frame-$$"
    # Only forward variables that are actually set: passing "VAR=" would overwrite a valid value
    # held by the systemd user manager (PipeWire/Wayland/OpenXR lookup) with an empty string.
    SETENV_ARGS=(
        "--setenv=PYROLINKVR_IN_SYSTEMD_RUN=1"
        "--setenv=SteamAppId=${SteamAppId}"
        "--setenv=SteamGameId=${SteamGameId:-${SteamAppId}}"
        "--setenv=SteamOverlayGameId=${SteamOverlayGameId:-${SteamAppId}}"
        "--setenv=DISABLE_VULKAN_FDM_INJECTION_LAYER=${DISABLE_VULKAN_FDM_INJECTION_LAYER}"
        "--setenv=VK_LOADER_LAYERS_DISABLE=${VK_LOADER_LAYERS_DISABLE}"
    )
    for var in XDG_RUNTIME_DIR DISPLAY WAYLAND_DISPLAY XR_RUNTIME_JSON; do
        if [[ -n "${!var:-}" ]]; then
            SETENV_ARGS+=("--setenv=${var}=${!var}")
        fi
    done

    # Run in the background and forward Steam's "Stop" (SIGTERM) to the transient unit so the
    # client shuts down cleanly (sends BYE) instead of being orphaned when systemd-run exits.
    systemd-run --user \
        --unit="${UNIT_NAME}" \
        --collect \
        --wait \
        "${SETENV_ARGS[@]}" \
        "${BIN_PATH}" "$@" >> "${CONSOLE_LOG}" 2>&1 &
    RUN_PID=$!
    stop_unit() {
        systemctl --user stop "${UNIT_NAME}.service" >/dev/null 2>&1 || true
        wait "${RUN_PID}" 2>/dev/null || true
        exit 0
    }
    trap stop_unit TERM INT HUP
    wait "${RUN_PID}"
    exit $?
fi

exec "${BIN_PATH}" "$@" >> "${CONSOLE_LOG}" 2>&1
