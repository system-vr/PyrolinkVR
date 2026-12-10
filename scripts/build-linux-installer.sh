#!/usr/bin/env bash
# Builds a rootless self-extracting Linux x64 installer (.run) suitable for immutable
# distros like Bazzite and SteamOS as well as standard Fedora/Ubuntu/Arch desktops.
#
#   ./scripts/build-linux-installer.sh
#   ./scripts/build-linux-installer.sh --skip-codec
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
version="$(tr -d '[:space:]' < "$repo/VERSION")"
stage_args=()
    for arg in "$@"; do
    case "$arg" in
        --skip-codec) stage_args+=(--skip-codec) ;;
        --skip-driver) stage_args+=(--skip-driver) ;;
        *) echo "error: unknown argument: $arg" >&2; exit 1 ;;
    esac
done

stage="$repo/dist/linux-installer-stage"
rm -rf "$stage"
mkdir -p "$stage/opt"

bash "$repo/scripts/stage-linux-payload.sh" "$stage/opt" "${stage_args[@]+"${stage_args[@]}"}"
mkdir -p \
    "$stage/icons/128x128/apps" \
    "$stage/icons/256x256/apps" \
    "$stage/icons/512x512/apps" \
    "$stage/icons/scalable/apps"
cp "$repo/logo/pyrolinkvr_logo_128.png" "$stage/icons/128x128/apps/pyrolinkvr.png"
cp "$repo/logo/pyrolinkvr_logo_256.png" "$stage/icons/256x256/apps/pyrolinkvr.png"
cp "$repo/logo/pyrolinkvr_logo_512.png" "$stage/icons/512x512/apps/pyrolinkvr.png"
cp "$repo/logo/pyrolinkvr_logo.svg"     "$stage/icons/scalable/apps/pyrolinkvr.svg"

tarball="$repo/dist/pyrolinkvr-${version}-linux-x64.tar.gz"
tar -czf "$tarball" -C "$stage" opt icons

out_run="$repo/dist/pyrolinkvr-${version}-linux-x64.run"
cat > "$out_run" <<'INSTALLER_HEADER'
#!/usr/bin/env bash
set -euo pipefail

APP_VERSION="__APP_VERSION__"
DEFAULT_PREFIX="${XDG_DATA_HOME:-$HOME/.local/share}/pyrolinkvr"
PREFIX="$DEFAULT_PREFIX"
MODE=""
AUTOSTART=""
ASSUME_YES=0
DO_UNINSTALL=0

usage() {
    cat <<EOF
PyrolinkVR $APP_VERSION Linux installer (rootless, works on Bazzite / SteamOS / desktop Linux)

Usage:
  $0 [options]

Options:
  --mode <tray|window>   Startup mode (default: tray)
  --autostart            Enable start at login via XDG autostart
  --no-autostart         Do not enable start at login (default in non-interactive mode)
  --prefix <dir>         Install root (default: $DEFAULT_PREFIX)
  -y, --yes              Non-interactive install using defaults / flags
  --uninstall            Remove an existing installation under <prefix>
  -h, --help             Show this help
EOF
}

while [ $# -gt 0 ]; do
    case "$1" in
        --mode)
            [ $# -ge 2 ] || { echo "error: --mode requires tray or window" >&2; exit 1; }
            MODE="$2"
            shift 2
            ;;
        --autostart)
            AUTOSTART="yes"
            shift
            ;;
        --no-autostart)
            AUTOSTART="no"
            shift
            ;;
        --prefix)
            [ $# -ge 2 ] || { echo "error: --prefix requires a directory path" >&2; exit 1; }
            PREFIX="$2"
            shift 2
            ;;
        -y|--yes)
            ASSUME_YES=1
            shift
            ;;
        --uninstall)
            DO_UNINSTALL=1
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "error: unknown option: $1" >&2
            usage >&2
            exit 1
            ;;
    esac
done

BIN_DIR="$HOME/.local/bin"
XDG_DATA="${XDG_DATA_HOME:-$HOME/.local/share}"
XDG_CONFIG="${XDG_CONFIG_HOME:-$HOME/.config}"
APP_DIR="$PREFIX/opt"
DESKTOP_FILE="$XDG_DATA/applications/pyrolinkvr.desktop"
AUTOSTART_FILE="$XDG_CONFIG/autostart/pyrolinkvr.desktop"
ICON_THEME_DIR="$XDG_DATA/icons/hicolor"
ICON_128_FILE="$ICON_THEME_DIR/128x128/apps/pyrolinkvr.png"
ICON_256_FILE="$ICON_THEME_DIR/256x256/apps/pyrolinkvr.png"
ICON_512_FILE="$ICON_THEME_DIR/512x512/apps/pyrolinkvr.png"
ICON_SVG_FILE="$ICON_THEME_DIR/scalable/apps/pyrolinkvr.svg"
PIXMAP_FILE="$XDG_DATA/pixmaps/pyrolinkvr.png"
CONFIG_FILE="$XDG_CONFIG/pyrolinkvr/install.json"

stop_running() {
    if [ -x "$APP_DIR/PyrolinkVR" ]; then
        "$APP_DIR/PyrolinkVR" --quit >/dev/null 2>&1 || true
        for _ in 1 2 3 4 5 6 7 8 9 10; do
            pgrep -f "$APP_DIR/PyrolinkVR" >/dev/null 2>&1 || break
            sleep 0.25
        done
    fi
}

do_uninstall() {
    echo "Uninstalling PyrolinkVR from $PREFIX..."
    stop_running
    if [ -x "$APP_DIR/install-driver.sh" ]; then
        "$APP_DIR/install-driver.sh" --remove --driver-dir "$APP_DIR/driver/pyrolinkvr" --quiet || true
    fi
    for link in "$BIN_DIR/pyrolinkvr" "$BIN_DIR/pyrolinkvr-stream"; do
        if [ -L "$link" ] || [ -f "$link" ]; then
            rm -f "$link"
        fi
    done
    rm -f "$DESKTOP_FILE" "$AUTOSTART_FILE" "$ICON_128_FILE" "$ICON_256_FILE" "$ICON_512_FILE" "$ICON_SVG_FILE" "$PIXMAP_FILE" "$CONFIG_FILE"
    rmdir "$XDG_CONFIG/pyrolinkvr" 2>/dev/null || true
    rm -rf "$PREFIX"
    if command -v update-desktop-database >/dev/null 2>&1; then
        update-desktop-database "$XDG_DATA/applications" >/dev/null 2>&1 || true
    fi
    if command -v gtk-update-icon-cache >/dev/null 2>&1; then
        gtk-update-icon-cache -q -t "$ICON_THEME_DIR" >/dev/null 2>&1 || true
    fi
    echo "PyrolinkVR removed."
}

if [ "$DO_UNINSTALL" -eq 1 ]; then
    do_uninstall
    exit 0
fi

if [ -t 0 ] && [ "$ASSUME_YES" -eq 0 ]; then
    if [ -z "$MODE" ]; then
        echo "Choose PyrolinkVR startup mode:"
        echo "  1) System tray (recommended)"
        echo "  2) Normal window"
        read -r -p "Selection [1]: " choice || choice=""
        case "${choice:-1}" in
            2|window|Window) MODE="window" ;;
            *) MODE="tray" ;;
        esac
    fi
    if [ -z "$AUTOSTART" ]; then
        read -r -p "Start PyrolinkVR automatically when you sign in? [Y/n]: " auto_ans || auto_ans=""
        case "${auto_ans:-y}" in
            [Nn]*) AUTOSTART="no" ;;
            *) AUTOSTART="yes" ;;
        esac
    fi
fi

MODE="${MODE:-tray}"
AUTOSTART="${AUTOSTART:-no}"

case "$MODE" in
    tray|window) ;;
    *)
        echo "error: --mode must be tray or window (got '$MODE')" >&2
        exit 1
        ;;
esac

if [ "$MODE" = "window" ]; then
    MODE_ARG="--window"
else
    MODE_ARG="--tray"
fi

echo "== Installing PyrolinkVR $APP_VERSION into $PREFIX (mode: $MODE)"
stop_running

archive_line=$(awk '/^__ARCHIVE_BELOW__$/{print NR + 1; exit 0}' "$0")
if [ -z "$archive_line" ]; then
    echo "error: installer payload marker not found" >&2
    exit 1
fi

tmpdir=$(mktemp -d)
trap 'rm -rf "$tmpdir"' EXIT
tail -n +"$archive_line" "$0" | tar -xzf - -C "$tmpdir"

rm -rf "$APP_DIR"
mkdir -p \
    "$PREFIX" \
    "$BIN_DIR" \
    "$(dirname "$DESKTOP_FILE")" \
    "$(dirname "$ICON_128_FILE")" \
    "$(dirname "$ICON_256_FILE")" \
    "$(dirname "$ICON_512_FILE")" \
    "$(dirname "$ICON_SVG_FILE")" \
    "$(dirname "$PIXMAP_FILE")" \
    "$(dirname "$CONFIG_FILE")"
mv "$tmpdir/opt" "$APP_DIR"
chmod 755 "$APP_DIR/PyrolinkVR" "$APP_DIR/pyrolinkvr-stream"

ln -sf "$APP_DIR/PyrolinkVR" "$BIN_DIR/pyrolinkvr"
ln -sf "$APP_DIR/pyrolinkvr-stream" "$BIN_DIR/pyrolinkvr-stream"
cp "$tmpdir/icons/128x128/apps/pyrolinkvr.png" "$ICON_128_FILE"
cp "$tmpdir/icons/256x256/apps/pyrolinkvr.png" "$ICON_256_FILE"
cp "$tmpdir/icons/512x512/apps/pyrolinkvr.png" "$ICON_512_FILE"
cp "$tmpdir/icons/scalable/apps/pyrolinkvr.svg" "$ICON_SVG_FILE"
cp "$tmpdir/icons/256x256/apps/pyrolinkvr.png" "$PIXMAP_FILE"
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -q -t "$ICON_THEME_DIR" >/dev/null 2>&1 || true
fi

cat > "$DESKTOP_FILE" <<EOF
[Desktop Entry]
Type=Application
Name=PyrolinkVR
Comment=Wireless PCVR desktop streamer
Exec="$APP_DIR/PyrolinkVR" $MODE_ARG
Icon=pyrolinkvr
Terminal=false
Categories=Network;AudioVideo;
EOF

cat > "$CONFIG_FILE" <<EOF
{
  "Mode": "$MODE",
  "InstallDir": "$APP_DIR",
  "Version": "$APP_VERSION"
}
EOF

if [ "$AUTOSTART" = "yes" ]; then
    mkdir -p "$(dirname "$AUTOSTART_FILE")"
    cat > "$AUTOSTART_FILE" <<EOF
[Desktop Entry]
Type=Application
Name=PyrolinkVR Streamer
Comment=Wireless PCVR streamer
Exec="$APP_DIR/PyrolinkVR" $MODE_ARG
Icon=pyrolinkvr
Terminal=false
X-GNOME-Autostart-enabled=true
EOF
else
    rm -f "$AUTOSTART_FILE"
fi

cat > "$PREFIX/uninstall.sh" <<EOF
#!/usr/bin/env bash
set -euo pipefail
if [ -x "$APP_DIR/PyrolinkVR" ]; then
    "$APP_DIR/PyrolinkVR" --quit >/dev/null 2>&1 || true
fi
if [ -x "$APP_DIR/install-driver.sh" ]; then
    "$APP_DIR/install-driver.sh" --remove --driver-dir "$APP_DIR/driver/pyrolinkvr" --quiet || true
fi
rm -f "$BIN_DIR/pyrolinkvr" "$BIN_DIR/pyrolinkvr-stream" "$DESKTOP_FILE" "$AUTOSTART_FILE" "$ICON_128_FILE" "$ICON_256_FILE" "$ICON_512_FILE" "$ICON_SVG_FILE" "$PIXMAP_FILE" "$CONFIG_FILE"
rmdir "$XDG_CONFIG/pyrolinkvr" 2>/dev/null || true
rm -rf "$PREFIX"
if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database "$XDG_DATA/applications" >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -q -t "$ICON_THEME_DIR" >/dev/null 2>&1 || true
fi
echo "PyrolinkVR uninstalled."
EOF
chmod 755 "$PREFIX/uninstall.sh"

if [ -x "$APP_DIR/install-driver.sh" ]; then
    if ! "$APP_DIR/install-driver.sh" --driver-dir "$APP_DIR/driver/pyrolinkvr" --quiet; then
        echo "WARNING: SteamVR driver registration did not complete; PyrolinkVR will retry automatically when starting VR mode." >&2
    fi
fi

if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database "$(dirname "$DESKTOP_FILE")" >/dev/null 2>&1 || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -f -t "$XDG_DATA/icons/hicolor" >/dev/null 2>&1 || true
fi

echo
echo "PyrolinkVR $APP_VERSION installed cleanly (no root or reboot required)."
echo "  App menu:  PyrolinkVR"
echo "  CLI/GUI:   $BIN_DIR/pyrolinkvr"
echo "  VR driver: $APP_DIR/driver/pyrolinkvr"
echo "  Uninstall: $PREFIX/uninstall.sh"
if [[ ":$PATH:" != *":$BIN_DIR:"* ]]; then
    echo "  Note: $BIN_DIR is not on your current shell PATH; launch from the app menu or add ~/.local/bin to PATH."
fi
exit 0
__ARCHIVE_BELOW__
INSTALLER_HEADER

sed -i "s/__APP_VERSION__/$version/g" "$out_run"
cat "$tarball" >> "$out_run"
chmod 755 "$out_run"
rm -rf "$stage" "$tarball"

echo "Installer ready: $out_run"
