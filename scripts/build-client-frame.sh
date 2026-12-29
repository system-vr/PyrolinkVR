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
# Libsodium 1.0.21+ is required so GCC on aarch64-linux-gnu compiles ARMv8 AES-256-GCM hardware support.
SODIUM_VERSION="1.0.22"
SODIUM_ROOT="${SODIUM_ROOT:-${BUILD_DIR}/sodium-install}"
if [[ ! -f "${SODIUM_ROOT}/lib/libsodium.a" ]] || [[ "$(cat "${SODIUM_ROOT}/.version" 2>/dev/null || true)" != "${SODIUM_VERSION}" ]]; then
    SODIUM_TAR="${BUILD_DIR}/libsodium-${SODIUM_VERSION}.tar.gz"
    SODIUM_SRC="${BUILD_DIR}/libsodium-${SODIUM_VERSION}"
    mkdir -p "${BUILD_DIR}"
    if [[ ! -f "${SODIUM_TAR}" ]]; then
        curl -fsSL --retry 3 "https://download.libsodium.org/libsodium/releases/libsodium-${SODIUM_VERSION}.tar.gz" -o "${SODIUM_TAR}"
    fi
    echo "adbdd8f16149e81ac6078a03aca6fc03b592b89ef7b5ed83841c086191be3349  ${SODIUM_TAR}" | sha256sum -c -
    rm -rf "${SODIUM_SRC}" "${SODIUM_ROOT}"
    tar -xzf "${SODIUM_TAR}" -C "${BUILD_DIR}"
    (
        cd "${SODIUM_SRC}"
        ./configure --prefix="${SODIUM_ROOT}" --disable-shared --enable-static --with-pic
        make -j"$(nproc)"
        make install
    )
    echo "${SODIUM_VERSION}" > "${SODIUM_ROOT}/.version"
fi

# Verify ARM64 AES-256-GCM hardware implementation was actually compiled into libsodium.a
echo "[build-client-frame] Verifying ARM64 AES-256-GCM support in libsodium..."
SODIUM_NM="$(nm "${SODIUM_ROOT}/lib/libsodium.a" 2>/dev/null || true)"
if ! grep -qE "aead_aes256gcm_armcrypto|crypto_aead_aes256gcm_encrypt_afternm" <<< "${SODIUM_NM}"; then
    echo "ERROR: libsodium.a is missing ARM64 AES-256-GCM crypto symbols! Refusing to package broken Steam Frame build." >&2
    exit 1
fi
SODIUM_AR="$(ar tv "${SODIUM_ROOT}/lib/libsodium.a" 2>/dev/null || true)"
ARMCRYPTO_SIZE="$(awk '/aead_aes256gcm_armcrypto/{print $3; exit}' <<< "${SODIUM_AR}")"
if [[ -z "${ARMCRYPTO_SIZE}" ]] || [[ "${ARMCRYPTO_SIZE}" -lt 1024 ]]; then
    echo "ERROR: aead_aes256gcm_armcrypto.o in libsodium.a is missing or stubbed (size=${ARMCRYPTO_SIZE:-0})." >&2
    exit 1
fi
echo "[build-client-frame] Verified libsodium ${SODIUM_VERSION} ARM64 AES-256-GCM (armcrypto object ${ARMCRYPTO_SIZE} bytes)."

# Executable ARM64 AES-256-GCM round-trip smoke check
echo "[build-client-frame] Running executable ARM64 AES-256-GCM round-trip smoke check..."
SMOKE_SRC="$(mktemp /tmp/sodium_aesgcm_smoke_XXXXXX.c)"
SMOKE_BIN="${SMOKE_SRC%.c}"
cat > "${SMOKE_SRC}" << 'EOF'
#include <sodium.h>
#include <stdio.h>
#include <string.h>
int main(void) {
    if (sodium_init() < 0) { fprintf(stderr, "sodium_init failed\n"); return 1; }
    if (crypto_aead_aes256gcm_is_available() != 1) {
        fprintf(stderr, "FATAL: crypto_aead_aes256gcm_is_available() == 0!\n");
        return 2;
    }
    unsigned char key[crypto_aead_aes256gcm_KEYBYTES] = {1};
    unsigned char nonce[crypto_aead_aes256gcm_NPUBBYTES] = {2};
    const unsigned char msg[] = "pyrolinkvr-steamframe-ok";
    unsigned char ct[sizeof(msg) + crypto_aead_aes256gcm_ABYTES];
    unsigned char pt[sizeof(msg)];
    unsigned long long ct_len = 0, pt_len = 0;
    if (crypto_aead_aes256gcm_encrypt(ct, &ct_len, msg, sizeof(msg), NULL, 0, NULL, nonce, key) != 0) return 3;
    if (crypto_aead_aes256gcm_decrypt(pt, &pt_len, NULL, ct, ct_len, NULL, 0, nonce, key) != 0) return 4;
    if (pt_len != sizeof(msg) || memcmp(pt, msg, sizeof(msg)) != 0) return 5;
    printf("ARM64 AES-256-GCM runtime round-trip OK\n");
    return 0;
}
EOF
"${CC:-gcc}" -O2 "${SMOKE_SRC}" -I"${SODIUM_ROOT}/include" "${SODIUM_ROOT}/lib/libsodium.a" -o "${SMOKE_BIN}"
"${SMOKE_BIN}"
rm -f "${SMOKE_SRC}" "${SMOKE_BIN}"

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
cp "${ROOT_DIR}/client-linux/install-steamframe.sh" "${STAGE_DIR}/install-steamframe.sh"
cp "${ROOT_DIR}/client-linux/pyrolinkvr-frame.desktop" "${STAGE_DIR}/pyrolinkvr-frame.desktop"
cp "${ROOT_DIR}/logo/pyrolinkvr_logo_256.png" "${STAGE_DIR}/pyrolinkvr.png"
if [[ -f "${ROOT_DIR}/client-linux/vrpreferences.json" ]]; then
    cp "${ROOT_DIR}/client-linux/vrpreferences.json" "${STAGE_DIR}/vrpreferences.json"
    cp "${ROOT_DIR}/client-linux/vrpreferences.json" "${STAGE_DIR}/bin/vrpreferences.json"
fi
chmod +x "${STAGE_DIR}/bin/pyrolinkvr-frame" "${STAGE_DIR}/pyrolinkvr-frame.sh" "${STAGE_DIR}/install-steamframe.sh"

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
