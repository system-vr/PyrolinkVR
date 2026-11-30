#!/usr/bin/env bash
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$repo"

mkdir -p /tmp/pvr-xdg && chmod 700 /tmp/pvr-xdg
export XDG_RUNTIME_DIR=/tmp/pvr-xdg

dbus-daemon --session --fork --print-address > /tmp/pvr-dbus.addr
export DBUS_SESSION_BUS_ADDRESS
DBUS_SESSION_BUS_ADDRESS="$(cat /tmp/pvr-dbus.addr)"

dbus-monitor --session > /tmp/pvr-dbus.mon 2>&1 &
MON_PID=$!

pipewire > /tmp/pvr-pw.log 2>&1 &
PW_PID=$!

cleanup() {
    set +e
    [ -n "${MON_PID:-}" ] && kill "$MON_PID" 2>/dev/null
    [ -n "${PORTAL_PID:-}" ] && kill "$PORTAL_PID" 2>/dev/null
    [ -n "${PROD_PID:-}" ] && kill "$PROD_PID" 2>/dev/null
    [ -n "${WP_PID:-}" ] && kill "$WP_PID" 2>/dev/null
    [ -n "${PW_PID:-}" ] && kill "$PW_PID" 2>/dev/null
}
trap cleanup EXIT

for _ in $(seq 1 50); do
    [ -S "$XDG_RUNTIME_DIR/pipewire-0" ] && break
    sleep 0.1
done

if command -v wireplumber >/dev/null 2>&1; then
    wireplumber > /tmp/pvr-wp.log 2>&1 &
    WP_PID=$!
    sleep 0.5
fi

gcc -O2 "$repo/tests/linux-portal-harness/pw_producer.c" \
    $(pkg-config --cflags --libs libpipewire-0.3) -o /tmp/pw_producer
rm -f /tmp/pvr-pw-node /tmp/pvr-portal.log
PW_NODE_FILE=/tmp/pvr-pw-node /tmp/pw_producer > /tmp/pvr-prod.log 2>&1 &
PROD_PID=$!

for _ in $(seq 1 50); do
    [ -s /tmp/pvr-pw-node ] && break
    sleep 0.1
done

if [ ! -s /tmp/pvr-pw-node ]; then
    echo "ERROR: pw_producer never published a PipeWire node ID" >&2
    cat /tmp/pvr-pw.log >&2 || true
    cat /tmp/pvr-prod.log >&2 || true
    exit 1
fi

NODE_ID="$(cat /tmp/pvr-pw-node)"
echo "PipeWire producer ready (node_id=$NODE_ID)"

python3 "$repo/tests/linux-portal-harness/mock_portal.py" "$NODE_ID" "$XDG_RUNTIME_DIR/pipewire-0" \
    > /tmp/pvr-portal.log 2>&1 &
PORTAL_PID=$!

for _ in $(seq 1 50); do
    grep -q PORTAL_READY /tmp/pvr-portal.log 2>/dev/null && break
    sleep 0.1
done
cat /tmp/pvr-portal.log

set +e
PYROLINKVR_TEST_PORTAL_E2E=1 WAYLAND_DISPLAY=wayland-0 \
    dotnet test "$repo/streamer/platform/PyrolinkVR.Platform.Tests/PyrolinkVR.Platform.Tests.csproj" \
    --filter PortalScreenCapture_captures_live_pipewire_stream_when_enabled \
    --logger "console;verbosity=detailed"
RC=$?
set -e

if [ "$RC" -ne 0 ]; then
    echo "=== PipeWire Daemon Log ==="
    cat /tmp/pvr-pw.log || true
    echo "=== WirePlumber Log ==="
    cat /tmp/pvr-wp.log || true
    echo "=== PipeWire Producer Log ==="
    cat /tmp/pvr-prod.log || true
    echo "=== Mock Portal Log ==="
    cat /tmp/pvr-portal.log || true
    echo "=== D-Bus Monitor ==="
    cat /tmp/pvr-dbus.mon || true
fi
exit "$RC"
