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

# Fallback OpenXR runtime manifest on Steam Frame if user config is absent
if [[ -z "${XR_RUNTIME_JSON:-}" && ! -f "${HOME}/.config/openxr/1/active_runtime.json" ]]; then
    if [[ -f "/opt/steamvr/steamxr_linuxarm64.json" ]]; then
        export XR_RUNTIME_JSON="/opt/steamvr/steamxr_linuxarm64.json"
    fi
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

exec "${BIN_PATH}" "$@" >> "${CONSOLE_LOG}" 2>&1
