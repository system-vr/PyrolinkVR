#!/bin/sh
# Direct libsodium cross-compile, bypassing autotools (GNU make on Windows hardcodes a
# shell path containing a space, which defeats configure/make). We compile the minimal
# source set with the NDK clang and archive a static lib. The defines mirror what
# configure detected for armv8-a+crypto.
set -e

# Paths derive from this script's location (client-android/third_party/), so the repo can
# live anywhere. The libsodium source tree is expected at the sibling
# libsodium-1.0.20/ (extracted from the official release tarball; see THIRD-PARTY-NOTICES.md).
THIRD_PARTY="$(cd "$(dirname "$0")" && pwd)"
SRC="$THIRD_PARTY/libsodium-1.0.20/src/libsodium"
OUT="$THIRD_PARTY/sodium-arm64"

# NDK: use $NDK if set, otherwise the newest install under $ANDROID_HOME/ndk.
NDK="${NDK:-${1:-}}"
if [ -z "$NDK" ]; then
  if [ -n "${ANDROID_HOME:-}" ] && [ -d "$ANDROID_HOME/ndk" ]; then
    NDK="$(find "$ANDROID_HOME/ndk" -mindepth 1 -maxdepth 1 -type d | sort -V | tail -n1)"
  fi
fi
if [ -z "$NDK" ] || [ ! -d "$NDK/toolchains/llvm/prebuilt/windows-x86_64" ]; then
  echo "error: NDK not found (and no windows-x86_64 prebuilt toolchain at: ${NDK:-none})." >&2
  echo "       Set NDK=/path/to/ndk, or ANDROID_HOME=/path/to/android-sdk, or pass the NDK path as \$1." >&2
  exit 1
fi

TC="$NDK/toolchains/llvm/prebuilt/windows-x86_64"
CLANG="$TC/bin/clang.exe"
AR="$TC/bin/llvm-ar.exe"
if [ ! -d "$SRC" ]; then
  echo "error: libsodium source not found at: $SRC" >&2
  echo "       Download https://download.libsodium.org/libsodium/releases/libsodium-1.0.20.tar.gz" >&2
  echo "       (SHA-256 ebb65ef6ca439333c2bb41a0c1990587288da07f6c7fd07cb3a18cc18d30ce19)," >&2
  echo "       verify the hash, and extract it to $(dirname "$SRC")/." >&2
  exit 1
fi
mkdir -p "$OUT/obj" "$OUT/lib" "$OUT/include"

DEFS="-DCONFIGURED=1 -DMINIMAL=1 -DHAVE_ARMCRYPTO=1 -DNATIVE_LITTLE_ENDIAN=1 -DHAVE_INLINE_ASM=1 -DHAVE_TI_MODE=1 -DHAVE_WEAK_SYMBOLS=1 -DHAVE_ATOMIC_OPS=1 -DHAVE_C11_MEMORY_FENCES=1 -DHAVE_GCC_MEMORY_FENCES=1 -DHAVE_ALLOCA_H=1 -DHAVE_ALLOCA=1 -DHAVE_MMAP=1 -DHAVE_MLOCK=1 -DHAVE_MADVISE=1 -DHAVE_MPROTECT=1 -DHAVE_SYS_MMAN_H=1 -DHAVE_SYS_PARAM_H=1 -DHAVE_SYS_RANDOM_H=1 -DHAVE_SYS_AUXV_H=1 -DHAVE_GETAUXVAL=1 -DHAVE_POSIX_MEMALIGN=1 -DHAVE_NANOSLEEP=1 -DHAVE_CLOCK_GETTIME=1 -DHAVE_ARC4RANDOM=1 -DHAVE_ARC4RANDOM_BUF=1 -DHAVE_RAISE=1 -DHAVE_SYSCONF=1 -DHAVE_GETPID=1 -DHAVE_DLFCN_H=1 -DHAVE_PTHREAD=1 -DHAVE_PTHREAD_PRIO_INHERIT=1 -DHAVE_C_VARARRAYS=1 -DTLS=_Thread_local -DASM_HIDE_SYMBOL=.hidden -DNATIVE_LITTLE_ENDIAN=1"
INC="-I$SRC/include -I$SRC/include/sodium -I$SRC -I$SRC/include/sodium/private"
FLAGS="--target=aarch64-linux-android21 -Os -march=armv8-a+crypto -fPIC -fvisibility=hidden -fno-strict-aliasing -fno-strict-overflow -Wno-deprecated-declarations -Wno-unknown-pragmas -ftls-model=local-dynamic"

# Compile every .c under src/libsodium except the x86-only and AEGIS-AESNI paths that
# cannot build for arm64. The dispatch files select the armcrypto/ref implementations.
count=0
fail=0
for f in $(find "$SRC" -name '*.c' | sort); do
  case "$f" in
    */aesni/*|*/avx2/*|*/avx512/*|*/sse2/*|*/ssse3/*|*/xmm6/*|*/xmm6int/*|*/sandy2x/*) continue ;;
  esac
  rel=${f#$SRC/}
  obj="$OUT/obj/$(echo "$rel" | tr '/' '_').o"
  if "$CLANG" $FLAGS $DEFS $INC -c "$f" -o "$obj" 2>>"$OUT/compile-errors.log"; then
    count=$((count+1))
  else
    fail=$((fail+1))
    echo "FAILED: $rel" >> "$OUT/compile-failures.log"
  fi
done
echo "compiled: $count, failed: $fail"
"$AR" rcs "$OUT/lib/libsodium.a" "$OUT/obj/"*.o
cp -r "$SRC/include/sodium" "$OUT/include/"
cp "$SRC/include/sodium.h" "$OUT/include/"
echo "--- lib ---"
ls -la "$OUT/lib/libsodium.a"
echo "--- failures (if any) ---"
cat "$OUT/compile-failures.log" 2>/dev/null | head -30