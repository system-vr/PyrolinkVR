#!/usr/bin/env bash
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
overlay="$repo/overlay"
out="$overlay/build/linux64"
mkdir -p "$out"

g++ -O2 -fPIC -shared -std=c++17 \
    -I"$overlay/thirdparty/openvr" \
    "$overlay/pyrolinkvr_overlay.cpp" \
    -o "$out/libpyrolinkvr_overlay.so" \
    -ldl

echo "Built $out/libpyrolinkvr_overlay.so"
