#!/usr/bin/env bash
# End-to-end automated Linux Wayland ScreenCast Portal + PipeWire capture test.
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
exec bash "$repo/tests/linux-portal-harness/run_portal_test.sh" "$@"
