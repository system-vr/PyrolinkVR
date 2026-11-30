#!/usr/bin/env bash
# Builds non-installable portable Linux x64 archives (.tar.gz and .zip):
#   dist/pyrolinkvr-<version>-linux-x64-portable.tar.gz
#   dist/pyrolinkvr-<version>-linux-x64-portable.zip
#
#   ./scripts/build-linux-portable.sh
#   ./scripts/build-linux-portable.sh --skip-codec --skip-driver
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

folder="pyrolinkvr-${version}-linux-x64"
stage_root="$repo/dist/linux-portable-stage"
appdir="$stage_root/$folder"
rm -rf "$stage_root"
mkdir -p "$appdir"

bash "$repo/scripts/stage-linux-payload.sh" "$appdir" "${stage_args[@]+"${stage_args[@]}"}"

cat > "$appdir/README-portable.txt" <<EOF
PyrolinkVR $version Portable (Linux x64)
=======================================

Desktop streaming (no installation required):
  ./PyrolinkVR

Headless / CLI mode:
  ./pyrolinkvr-stream --host

SteamVR VR mode (optional):
  1. Close SteamVR.
  2. Register the included Vulkan driver and OpenXR layer:
       ./install-driver.sh
  3. To unregister later:
       ./install-driver.sh --remove
EOF

mkdir -p "$repo/dist"
out_tgz="$repo/dist/${folder}-portable.tar.gz"
out_zip="$repo/dist/${folder}-portable.zip"
rm -f "$out_tgz" "$out_zip"

tar -czf "$out_tgz" -C "$stage_root" "$folder"

if command -v python3 >/dev/null 2>&1; then
    python3 - "$stage_root" "$folder" "$out_zip" <<'PY'
import os, stat, sys, zipfile

root, folder, out_zip = sys.argv[1], sys.argv[2], sys.argv[3]
base = os.path.join(root, folder)

with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
    for cur, dirs, files in os.walk(base, followlinks=False):
        dirs.sort()
        files.sort()
        for name in dirs + files:
            full = os.path.join(cur, name)
            rel = os.path.relpath(full, root).replace(os.sep, "/")
            st = os.lstat(full)
            zi = zipfile.ZipInfo(rel + ("/" if os.path.isdir(full) and not os.path.islink(full) else ""))
            zi.create_system = 3  # Unix
            zi.compress_type = zipfile.ZIP_DEFLATED
            if os.path.islink(full):
                zi.external_attr = (stat.S_IFLNK | 0o777) << 16
                zf.writestr(zi, os.readlink(full))
            elif os.path.isdir(full):
                zi.external_attr = (stat.S_IFDIR | (st.st_mode & 0o777)) << 16
                zf.writestr(zi, b"")
            else:
                mode = st.st_mode & 0o777
                zi.external_attr = (stat.S_IFREG | mode) << 16
                with open(full, "rb") as f:
                    zf.writestr(zi, f.read())
PY
elif command -v zip >/dev/null 2>&1; then
    (cd "$stage_root" && zip -q -r -y "$out_zip" "$folder")
else
    echo "error: need python3 or zip to build $out_zip" >&2
    exit 1
fi

rm -rf "$stage_root"
echo "Portable archives ready:"
echo "  $out_tgz"
echo "  $out_zip"

