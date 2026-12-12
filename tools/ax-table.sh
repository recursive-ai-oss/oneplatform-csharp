#!/bin/sh
# Starts the table window of OnePlatform.AxProof with a number of rows, runs the AXUIElement table client against it, and stops it. macOS, in the desktop
# session; the program that runs it needs the Accessibility permission. The host opens a window and touches nothing else.
#   tools/ax-table.sh <rows> [build-ms] [walk-rows]
set -eu
ROWS=${1:-1000}
BUILD=${2:-0}
WALK=${3:-0}
root=$(cd "$(dirname "$0")/.." && pwd)
W=${AXTABLE_WORK:-$root/.cache/ax-table}
mkdir -p "$W"
export ONEPLATFORM_ARTIFACTS="$W/art"
if [ ! -f "$W/built" ]; then
    dotnet build "$root/tests/OnePlatform.AxProof" -c Release -v quiet -clp:NoSummary > "$W/build.log" 2>&1 || { tail -20 "$W/build.log"; exit 1; }
    touch "$W/built"
fi
DLL=$(find "$W/art/bin" -name OnePlatform.AxProof.dll -path '*release*' | head -1)
STOP="$W/stop-$ROWS"
rm -f "$STOP"
ONEPLATFORM_LIVE_DESKTOP=1 dotnet "$DLL" host-table "$ROWS" "$BUILD" "$STOP" > "$W/host-$ROWS.log" 2>&1 &
HOST=$!
trap 'kill $HOST 2>/dev/null || true' EXIT
i=0; until grep -q "host pid=" "$W/host-$ROWS.log" 2>/dev/null; do i=$((i + 1)); [ $i -lt 60 ] || { echo "host did not start"; cat "$W/host-$ROWS.log"; exit 1; }; sleep 0.5; done
PID=$(sed -n 's/^host pid=\([0-9]*\).*/\1/p' "$W/host-$ROWS.log" | head -1)
sleep 2
echo "=== rows=$ROWS build-ms=$BUILD host pid=$PID"
rc=0
dotnet "$DLL" client-table "$PID" "$WALK" || rc=$?
touch "$STOP"
wait $HOST || true
cat "$W/host-$ROWS.log"
exit $rc
