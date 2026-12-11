#!/bin/sh
# Runs the media self test on a booted iOS simulator: installs the probe, copies the Media tests' clips into the app's data folder, launches the
# probe with --media and prints its "probe: media" lines (info, every picture, test-bar colours, seek, sound; one line per clip).
# Exits 1 when a line says FAILED or the run does not finish.
#   APP  the .app bundle (from build-app.sh)   DEVICE  simulator name or UDID (default: iPhone 17)   OUT  folder for the log
set -eu
here=$(cd "$(dirname "$0")" && pwd)
APP=${APP:?set APP}
DEVICE=${DEVICE:-iPhone 17}
OUT=${OUT:-$PWD/captures}
mkdir -p "$OUT"
xcrun simctl boot "$DEVICE" 2>/dev/null || true
xcrun simctl bootstatus "$DEVICE" -b > /dev/null
xcrun simctl install "$DEVICE" "$APP"
xcrun simctl terminate "$DEVICE" dev.oneplatform.probe 2>/dev/null || true
data=$(xcrun simctl get_app_container "$DEVICE" dev.oneplatform.probe data)
mkdir -p "$data/Documents/media"
cp "$here"/../../OnePlatform.Media.Tests/testdata/* "$data/Documents/media/"
: > "$OUT/stdout.txt"
xcrun simctl launch --stdout="$OUT/stdout.txt" --stderr="$OUT/stderr.txt" "$DEVICE" dev.oneplatform.probe --media "$data/Documents/media" > /dev/null
i=0
until grep -q 'probe: media done' "$OUT/stdout.txt"; do
  i=$((i + 1))
  [ $i -gt 120 ] && { echo "the media checks did not finish"; break; }
  sleep 2
done
xcrun simctl terminate "$DEVICE" dev.oneplatform.probe 2>/dev/null || true
grep 'probe: media' "$OUT/stdout.txt" | tee "$OUT/result.txt"
grep -q 'probe: media done' "$OUT/result.txt" || { echo "MISSING done"; exit 1; }
grep -q FAILED "$OUT/result.txt" && exit 1
echo "all ok"
