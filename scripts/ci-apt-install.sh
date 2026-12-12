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

apt_update_fast() {
    sudo apt-get update -qq \
        -o Acquire::Languages=none \
        -o Acquire::Retries=3 \
        -o Acquire::http::Timeout=15 \
        -o Acquire::https::Timeout=15
}

has_candidate() {
    local cand
    cand="$(apt-cache policy "$1" 2>/dev/null | awk '/Candidate:/ { print $2; exit }')"
    [[ -n "${cand}" && "${cand}" != "(none)" ]]
}

# 2. Back up /etc/apt/sources.list.d and strip only non-Ubuntu third-party repos
#    using a content-based check (resilient to runner image filename changes).
BACKUP_DIR=""
cleanup_backup() {
    if [[ -n "${BACKUP_DIR}" && -d "${BACKUP_DIR}" ]]; then
        rm -rf "${BACKUP_DIR}"
    fi
}
trap cleanup_backup EXIT

if [[ "${KEEP_THIRD_PARTY}" -eq 0 && -d /etc/apt/sources.list.d ]]; then
    BACKUP_DIR="$(mktemp -d)"
    cp -a /etc/apt/sources.list.d/. "${BACKUP_DIR}/"

    for f in /etc/apt/sources.list.d/*.list /etc/apt/sources.list.d/*.sources; do
        [[ -e "$f" ]] || continue
        if grep -Eiq '(archive|security|ports)\.ubuntu\.com' "$f"; then
            continue
        fi
        sudo rm -f "$f"
    done
fi

# 3. Refresh Ubuntu archive indexes.
apt_update_fast

# 4. Fallback guard: if the first missing package has no install candidate (e.g. a
#    future runner image uses a custom Ubuntu mirror URL), restore the backed-up
#    sources and re-run apt-get update so CI never breaks.
if [[ -n "${BACKUP_DIR}" ]] && ! has_candidate "${MISSING[0]}"; then
    echo "ci-apt-install: no candidate for '${MISSING[0]}' after stripping third-party repos; restoring /etc/apt/sources.list.d" >&2
    sudo cp -a "${BACKUP_DIR}/." /etc/apt/sources.list.d/
    apt_update_fast
fi

# 5. Install only missing packages without bloated recommends.
sudo DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends "${MISSING[@]}"
