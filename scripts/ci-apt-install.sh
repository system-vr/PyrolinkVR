#!/usr/bin/env bash
set -euo pipefail

# Fast, reliable apt-get installer for GitHub-hosted Ubuntu runners.
# - Fast-paths if all requested packages are already installed.
# - Removes slow third-party repos from /etc/apt/sources.list.d/ (keeping ubuntu.sources).
# - Skips translation downloads and recommended packages.
#
# Usage:
#   bash scripts/ci-apt-install.sh pkg1 pkg2 ...
#   bash scripts/ci-apt-install.sh --keep-third-party pkg1 pkg2 ...

KEEP_THIRD_PARTY=0
if [[ "${1:-}" == "--keep-third-party" ]]; then
    KEEP_THIRD_PARTY=1
    shift
fi

if [[ $# -eq 0 ]]; then
    echo "Usage: $0 [--keep-third-party] <package>..." >&2
    exit 1
fi

# 1. Fast-path: skip apt-get completely if every requested package is already installed.
MISSING=()
for pkg in "$@"; do
    if ! dpkg-query -W -f='${Status}\n' "$pkg" 2>/dev/null | grep -q '^install ok installed$'; then
        MISSING+=("$pkg")
    fi
done

if [[ ${#MISSING[@]} -eq 0 ]]; then
    echo "ci-apt-install: all packages already installed ($*)"
    exit 0
fi

# 2. Strip slow third-party APT repos (keeps /etc/apt/sources.list on 22.04 and
#    /etc/apt/sources.list.d/ubuntu.sources on 24.04).
if [[ "${KEEP_THIRD_PARTY}" -eq 0 && -d /etc/apt/sources.list.d ]]; then
    sudo find /etc/apt/sources.list.d -maxdepth 1 -type f \
        ! -name 'ubuntu.sources' \
        -delete
fi

# 3. Refresh only Ubuntu archive indexes (no translations, short timeout, 3 retries).
sudo apt-get update -qq \
    -o Acquire::Languages=none \
    -o Acquire::Retries=3 \
    -o Acquire::http::Timeout=15 \
    -o Acquire::https::Timeout=15

# 4. Install only missing packages without bloated recommends.
sudo DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends "${MISSING[@]}"
