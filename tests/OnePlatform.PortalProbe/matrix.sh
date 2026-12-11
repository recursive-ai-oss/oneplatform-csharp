#!/usr/bin/env bash
# Builds the probe against the published package and against the source, and runs every scenario for both side by side.
#   matrix.sh <published OnePlatform version> [<other version> <folder with its .nupkg>]
set -eu
cd "$(dirname "$0")/../.."
VERSION=$1
OUT=${PROBE_OUT:-$PWD/.cache/probe}
mkdir -p "$OUT"
dotnet build tests/OnePlatform.PortalProbe -v quiet -clp:NoSummary -p:ShippedPlatform="$VERSION" -o "$OUT/shipped" > "$OUT/build-shipped.log" 2>&1 || { tail -20 "$OUT/build-shipped.log"; exit 1; }
VARIANTS="shipped source"
if [ $# -ge 3 ]; then
  dotnet build tests/OnePlatform.PortalProbe -v quiet -clp:NoSummary -p:ShippedPlatform="$2" -p:RestoreAdditionalProjectSources="$3" -o "$OUT/other" > "$OUT/build-other.log" 2>&1 || { tail -20 "$OUT/build-other.log"; exit 1; }
  VARIANTS="shipped other source"
fi
dotnet build tests/OnePlatform.PortalProbe -v quiet -clp:NoSummary -o "$OUT/source" > "$OUT/build-source.log" 2>&1 || { tail -20 "$OUT/build-source.log"; exit 1; }
for v in $VARIANTS; do
  bash tests/OnePlatform.PortalProbe/scenarios.sh "$OUT/$v" > "$OUT/run-$v.log" 2>&1 &
done
wait
for v in $VARIANTS; do echo "===== $v"; cut -c1-230 "$OUT/run-$v.log" | grep -v '^$' | grep -E '^(---|[a-z]+ +[0-9]+ ms)'; done
