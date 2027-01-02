#!/usr/bin/env bash
# Installs or uninstalls the PyrolinkVR native ARM64 Steam Frame client bundle
# into ~/.local/share/pyrolinkvr-client and registers an absolute-path desktop entry
# so it can be launched from Desktop Mode or added to Steam as a Non-Steam Game.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$(readlink -f "$0")")" && pwd)"
DATA_HOME="${XDG_DATA_HOME:-${HOME}/.local/share}"
INSTALL_DIR="${DATA_HOME}/pyrolinkvr-client"
APPS_DIR="${DATA_HOME}/applications"
ICON_DIR="${DATA_HOME}/icons/hicolor/256x256/apps"
DESKTOP_FILE="${APPS_DIR}/pyrolinkvr-frame.desktop"
ICON_DEST="${ICON_DIR}/pyrolinkvr.png"
ACTION="install"

usage() {
    cat <<EOF
Usage: $(basename "$0") [--prefix DIR] [--uninstall] [-h|--help]

Installs the extracted PyrolinkVR Steam Frame bundle into a stable user directory
(default: ${INSTALL_DIR}) and creates a desktop shortcut with absolute paths.

Options:
  --prefix DIR   Install directory (default: ${INSTALL_DIR})
  --uninstall    Remove the installed bundle, desktop shortcut, and icon
  -h, --help     Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --prefix)
            if [[ $# -lt 2 || -z "$2" ]]; then
                echo "error: --prefix requires a directory argument" >&2
                exit 2
            fi
            INSTALL_DIR="$2"
            shift 2
            ;;
        --prefix=*)
            INSTALL_DIR="${1#*=}"
            shift
            ;;
        --uninstall)
            ACTION="uninstall"
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "error: unknown option '$1'" >&2
            usage >&2
            exit 2
            ;;
    esac
done

if [[ "${ACTION}" == "uninstall" ]]; then
    echo "Removing PyrolinkVR Steam Frame client..."
    rm -f "${DESKTOP_FILE}" "${ICON_DEST}"
    if [[ -d "${INSTALL_DIR}" ]]; then
        rm -rf "${INSTALL_DIR}"
    fi
    if command -v update-desktop-database >/dev/null 2>&1 && [[ -d "${APPS_DIR}" ]]; then
        update-desktop-database "${APPS_DIR}" >/dev/null 2>&1 || true
    fi
    echo "Uninstalled PyrolinkVR from ${INSTALL_DIR} (user config under ~/.config/pyrolinkvr kept)."
    exit 0
fi

if [[ ! -f "${SCRIPT_DIR}/bin/pyrolinkvr-frame" || ! -f "${SCRIPT_DIR}/pyrolinkvr-frame.sh" ]]; then
    echo "error: run this script from the extracted pyrolinkvr-*-steamframe-arm64.zip directory." >&2
    echo "       Expected bin/pyrolinkvr-frame and pyrolinkvr-frame.sh next to $(basename "$0")." >&2
    exit 1
fi

mkdir -p "${INSTALL_DIR}/bin" "${APPS_DIR}" "${ICON_DIR}"

SRC_REAL="$(readlink -f "${SCRIPT_DIR}")"
DST_REAL="$(readlink -f "${INSTALL_DIR}")"
INSTALL_DIR="${DST_REAL}"

if [[ "${SRC_REAL}" != "${DST_REAL}" ]]; then
    cp -a "${SCRIPT_DIR}/bin/." "${INSTALL_DIR}/bin/"
    cp -f "${SCRIPT_DIR}/pyrolinkvr-frame.sh" "${INSTALL_DIR}/pyrolinkvr-frame.sh"
    if [[ -f "${SCRIPT_DIR}/pyrolinkvr.png" ]]; then
        cp -f "${SCRIPT_DIR}/pyrolinkvr.png" "${INSTALL_DIR}/pyrolinkvr.png"
    fi
    if [[ -f "${SCRIPT_DIR}/vrpreferences.json" ]]; then
        cp -f "${SCRIPT_DIR}/vrpreferences.json" "${INSTALL_DIR}/vrpreferences.json"
    fi
fi

chmod +x "${INSTALL_DIR}/bin/pyrolinkvr-frame" "${INSTALL_DIR}/pyrolinkvr-frame.sh"

ICON_VALUE="pyrolinkvr"
if [[ -f "${INSTALL_DIR}/pyrolinkvr.png" ]]; then
    cp -f "${INSTALL_DIR}/pyrolinkvr.png" "${ICON_DEST}"
    ICON_VALUE="${ICON_DEST}"
fi

cat > "${DESKTOP_FILE}" <<EOF
[Desktop Entry]
Type=Application
Name=PyrolinkVR
Comment=Low-latency PC VR streaming client for Steam Frame
Exec="${INSTALL_DIR}/pyrolinkvr-frame.sh"
Path=${INSTALL_DIR}
Icon=${ICON_VALUE}
Terminal=false
Categories=Game;Utility;
EOF
chmod 644 "${DESKTOP_FILE}"

if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database "${APPS_DIR}" >/dev/null 2>&1 || true
fi

cat <<EOF

PyrolinkVR Steam Frame client installed!
  Bundle:   ${INSTALL_DIR}
  Launcher: ${INSTALL_DIR}/pyrolinkvr-frame.sh
  Shortcut: ${DESKTOP_FILE}

Next steps:
  - Desktop Mode: launch "PyrolinkVR" from your Applications menu, or run:
      ${INSTALL_DIR}/pyrolinkvr-frame.sh
  - SteamVR / Game Mode: open Steam in Desktop Mode -> Games ->
      "Add a Non-Steam Game to My Library..." -> select PyrolinkVR
      (or browse to ${INSTALL_DIR}/pyrolinkvr-frame.sh).
  - Uninstall anytime:
      ${SCRIPT_DIR}/install-steamframe.sh --uninstall
EOF
