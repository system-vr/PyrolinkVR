#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD_DIR="${ROOT_DIR}/build/steamframe-arm64"
STAGE_DIR="${BUILD_DIR}/stage"
OUT_ZIP="${ROOT_DIR}/build/pyrolinkvr-steamframe-arm64.zip"

# 1. Build PyroWave native Linux ARM64 codec (uses existing patch pipeline; SKIP_CODEC=1 reuses cached .so locally)
if [[ "${SKIP_CODEC:-0}" != "1" ]] || [[ -z "$(find "${ROOT_DIR}/codec/build" -name 'libpyrowave-shared-0.so' ! -path '*android*' 2>/dev/null | head -n 1)" ]]; then
    bash "${ROOT_DIR}/scripts/build-codec.sh"
fi

# Locate built libpyrowave-shared-0.so and staged pyrowave.h
PYROWAVE_SO="$(find "${ROOT_DIR}/codec/build" -name 'libpyrowave-shared-0.so' ! -path '*android*' | head -n 1)"
if [[ -z "${PYROWAVE_SO}" ]]; then
    echo "ERROR: libpyrowave-shared-0.so not found after build-codec.sh" >&2
    exit 1
fi
PYROWAVE_LIB_DIR="$(dirname "${PYROWAVE_SO}")"
PYROWAVE_INC_DIR="$(dirname "${PYROWAVE_LIB_DIR}")"
if [[ ! -f "${PYROWAVE_INC_DIR}/pyrowave.h" ]]; then
    PYROWAVE_INC_DIR="${ROOT_DIR}/codec/build/stage/pyrowave"
fi

# 2. Fetch Khronos OpenXR-SDK loader if OPENXR_SDK_DIR not already provided
OPENXR_SDK_DIR="${OPENXR_SDK_DIR:-${BUILD_DIR}/OpenXR-SDK}"
if [[ ! -d "${OPENXR_SDK_DIR}" ]]; then
    git clone --depth 1 --branch release-1.1.45 https://github.com/KhronosGroup/OpenXR-SDK.git "${OPENXR_SDK_DIR}"
fi

# 2b. Build static libsodium.a (Steam Linux Runtime 4.0 does not ship libsodium.so at runtime)
SODIUM_ROOT="${SODIUM_ROOT:-${BUILD_DIR}/sodium-install}"
if [[ ! -f "${SODIUM_ROOT}/lib/libsodium.a" ]]; then
    SODIUM_TAR="${BUILD_DIR}/libsodium-1.0.20.tar.gz"
    SODIUM_SRC="${BUILD_DIR}/libsodium-1.0.20"
    mkdir -p "${BUILD_DIR}"
    if [[ ! -f "${SODIUM_TAR}" ]]; then
        curl -fsSL --retry 3 https://download.libsodium.org/libsodium/releases/libsodium-1.0.20.tar.gz -o "${SODIUM_TAR}"
    fi
    echo "ebb65ef6ca439333c2bb41a0c1990587288da07f6c7fd07cb3a18cc18d30ce19  ${SODIUM_TAR}" | sha256sum -c -
    rm -rf "${SODIUM_SRC}"
    tar -xzf "${SODIUM_TAR}" -C "${BUILD_DIR}"
    (
        cd "${SODIUM_SRC}"
        ./configure --prefix="${SODIUM_ROOT}" --disable-shared --enable-static --with-pic
        make -j"$(nproc)"
        make install
    )
fi

# 3. Configure & build native ARM64 Steam Frame client
cmake -S "${ROOT_DIR}/client-linux" -B "${BUILD_DIR}/cmake" -G Ninja \
    -DCMAKE_BUILD_TYPE=Release \
    -DOPENXR_SDK_DIR="${OPENXR_SDK_DIR}" \
    -DSODIUM_ROOT="${SODIUM_ROOT}" \
    -DPYROWAVE_LIB_DIR="${PYROWAVE_LIB_DIR}" \
    -DPYROWAVE_INCLUDE_DIR="${PYROWAVE_INC_DIR}"
cmake --build "${BUILD_DIR}/cmake" -j"$(nproc)"

# 4. Stage relocatable bundle (install PyroWave under its exact ELF SONAME, e.g. libpyrowave-shared-0.so.0)
PYROWAVE_SONAME="$(readelf -d "${PYROWAVE_SO}" 2>/dev/null | sed -n 's/.*SONAME.*\[\(.*\)\].*/\1/p' | head -n 1)"
PYROWAVE_SONAME="${PYROWAVE_SONAME:-libpyrowave-shared-0.so.0}"

rm -rf "${STAGE_DIR}"
mkdir -p "${STAGE_DIR}/bin"
cp "${BUILD_DIR}/cmake/pyrolinkvr-frame" "${STAGE_DIR}/bin/pyrolinkvr-frame"
cp -L "${PYROWAVE_SO}" "${STAGE_DIR}/bin/${PYROWAVE_SONAME}"
cp "${ROOT_DIR}/client-linux/pyrolinkvr-frame.sh" "${STAGE_DIR}/pyrolinkvr-frame.sh"
cp "${ROOT_DIR}/client-linux/pyrolinkvr-frame.desktop" "${STAGE_DIR}/pyrolinkvr-frame.desktop"
cp "${ROOT_DIR}/logo/pyrolinkvr_logo_256.png" "${STAGE_DIR}/pyrolinkvr.png"
chmod +x "${STAGE_DIR}/bin/pyrolinkvr-frame" "${STAGE_DIR}/pyrolinkvr-frame.sh"

# 5. Verify dynamic dependencies against the staged bundle ($ORIGIN resolves libpyrowave-shared-0.so.0)
echo "=== ldd stage/bin/pyrolinkvr-frame ==="
LDD_OUT="$(ldd "${STAGE_DIR}/bin/pyrolinkvr-frame")"
echo "${LDD_OUT}"
if echo "${LDD_OUT}" | grep -q "not found"; then
    echo "ERROR: Missing shared library dependency in staged pyrolinkvr-frame" >&2
    exit 1
fi
if echo "${LDD_OUT}" | grep -q "libsodium"; then
    echo "ERROR: libsodium must be statically linked for SteamRT4 portability" >&2
    exit 1
fi

# 6. Zip release archive (fall back to python3 if zip is absent in the SDK container)
rm -f "${OUT_ZIP}"
if command -v zip >/dev/null 2>&1; then
    (cd "${STAGE_DIR}" && zip -r "${OUT_ZIP}" .)
else
    python3 -c '
import os, stat, sys, zipfile
stage, out_zip = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(out_zip, "w", zipfile.ZIP_DEFLATED) as zf:
    for root, _, files in os.walk(stage):
        for f in sorted(files):
            full = os.path.join(root, f)
            rel = os.path.relpath(full, stage)
            st = os.stat(full)
            zi = zipfile.ZipInfo(rel)
            zi.external_attr = (stat.S_IFREG | (st.st_mode & 0o777)) << 16
            with open(full, "rb") as fp:
                zf.writestr(zi, fp.read(), zipfile.ZIP_DEFLATED)
' "${STAGE_DIR}" "${OUT_ZIP}"
fi
echo "Built Steam Frame bundle: ${OUT_ZIP}"
