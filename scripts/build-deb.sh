#!/usr/bin/env bash
# Builds dist/pyrolinkvr_<version>_amd64.deb on Ubuntu/Debian x64.
#
#   ./scripts/build-deb.sh
#   ./scripts/build-deb.sh --skip-codec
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

stage="$repo/dist/deb-root"
appdir="$stage/opt/pyrolinkvr"
rm -rf "$stage"
mkdir -p \
    "$stage/DEBIAN" \
    "$appdir" \
    "$stage/usr/bin" \
    "$stage/usr/share/applications" \
    "$stage/usr/share/icons/hicolor/128x128/apps" \
    "$stage/usr/share/icons/hicolor/256x256/apps" \
    "$stage/usr/share/icons/hicolor/512x512/apps" \
    "$stage/usr/share/icons/hicolor/scalable/apps" \
    "$stage/usr/share/pixmaps" \
    "$stage/etc/pyrolinkvr"

bash "$repo/scripts/stage-linux-payload.sh" "$appdir" "${stage_args[@]+"${stage_args[@]}"}"

ln -s /opt/pyrolinkvr/PyrolinkVR "$stage/usr/bin/pyrolinkvr"
ln -s /opt/pyrolinkvr/pyrolinkvr-stream "$stage/usr/bin/pyrolinkvr-stream"
ln -s /opt/pyrolinkvr/install-driver.sh "$stage/usr/bin/pyrolinkvr-install-driver"

cp "$repo/logo/pyrolinkvr_logo_128.png" "$stage/usr/share/icons/hicolor/128x128/apps/pyrolinkvr.png"
cp "$repo/logo/pyrolinkvr_logo_256.png" "$stage/usr/share/icons/hicolor/256x256/apps/pyrolinkvr.png"
cp "$repo/logo/pyrolinkvr_logo_512.png" "$stage/usr/share/icons/hicolor/512x512/apps/pyrolinkvr.png"
cp "$repo/logo/pyrolinkvr_logo.svg"     "$stage/usr/share/icons/hicolor/scalable/apps/pyrolinkvr.svg"
cp "$repo/logo/pyrolinkvr_logo_256.png" "$stage/usr/share/pixmaps/pyrolinkvr.png"

# Debian policy expects the combined licence notice at /usr/share/doc/<pkg>/copyright.
# stage-linux-payload.sh already put LICENSE + THIRD-PARTY-NOTICES.md in /opt/pyrolinkvr;
# mirror them into the doc dir (gzipping is optional and not done here for readability).
mkdir -p "$stage/usr/share/doc/pyrolinkvr"
cp "$repo/LICENSE" "$repo/THIRD-PARTY-NOTICES.md" "$stage/usr/share/doc/pyrolinkvr/"
chmod 644 "$stage/usr/share/doc/pyrolinkvr/LICENSE" "$stage/usr/share/doc/pyrolinkvr/THIRD-PARTY-NOTICES.md"

cat > "$stage/usr/share/applications/pyrolinkvr.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=PyrolinkVR
Comment=Wireless PCVR desktop streamer
Exec=/usr/bin/pyrolinkvr
Icon=pyrolinkvr
Terminal=false
Categories=Network;AudioVideo;
EOF

cat > "$stage/etc/pyrolinkvr/install.json" <<EOF
{
  "Mode": "tray",
  "InstallDir": "/opt/pyrolinkvr",
  "Version": "$version"
}
EOF

cat > "$stage/DEBIAN/control" <<EOF
Package: pyrolinkvr
Version: $version
Section: net
Priority: optional
Architecture: amd64
Maintainer: PyrolinkVR Contributors <system-vr@users.noreply.github.com>
Depends: libc6 (>= 2.34), libgcc-s1, libstdc++6, libvulkan1, libx11-6, libxext6, libpipewire-0.3-0 | libpipewire-0.3-0t64, pipewire-bin
Description: Wireless PCVR streamer for standalone headsets
 PyrolinkVR streams low-latency Vulkan wavelet video and PipeWire desktop
 audio to standalone VR headsets over LAN Wi-Fi.
EOF

cat > "$stage/DEBIAN/postinst" <<'EOF'
#!/bin/sh
set -e
ldconfig || true
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -q -t /usr/share/icons/hicolor >/dev/null 2>&1 || true
fi
if [ -n "${SUDO_USER:-}" ] && [ "${SUDO_USER}" != "root" ] && [ -x /opt/pyrolinkvr/install-driver.sh ]; then
    su - "$SUDO_USER" -c "/opt/pyrolinkvr/install-driver.sh --driver-dir /opt/pyrolinkvr/driver/pyrolinkvr --quiet" || true
fi
exit 0
EOF
chmod 755 "$stage/DEBIAN/postinst"

cat > "$stage/DEBIAN/prerm" <<'EOF'
#!/bin/sh
set -e
if [ "$1" = "remove" ] || [ "$1" = "upgrade" ]; then
    if command -v pyrolinkvr >/dev/null 2>&1; then
        if [ -n "${SUDO_USER:-}" ] && [ "${SUDO_USER}" != "root" ]; then
            uid="$(id -u "$SUDO_USER" 2>/dev/null || true)"
            if [ -n "$uid" ] && [ -d "/run/user/$uid" ]; then
                su - "$SUDO_USER" -c "XDG_RUNTIME_DIR='/run/user/$uid' pyrolinkvr --quit" >/dev/null 2>&1 || true
            else
                su - "$SUDO_USER" -c "pyrolinkvr --quit" >/dev/null 2>&1 || true
            fi
        else
            pyrolinkvr --quit >/dev/null 2>&1 || true
        fi
    fi
fi
if [ "$1" = "remove" ]; then
    if [ -n "${SUDO_USER:-}" ] && [ "${SUDO_USER}" != "root" ] && [ -x /opt/pyrolinkvr/install-driver.sh ]; then
        su - "$SUDO_USER" -c "/opt/pyrolinkvr/install-driver.sh --remove --driver-dir /opt/pyrolinkvr/driver/pyrolinkvr --quiet" || true
    fi
fi
exit 0
EOF
chmod 755 "$stage/DEBIAN/prerm"

deb_out="$repo/dist/pyrolinkvr_${version}_amd64.deb"
mkdir -p "$repo/dist"
dpkg-deb --build --root-owner-group "$stage" "$deb_out"
echo "Package ready: $deb_out"
