#!/bin/sh
# Runs the probe app on a booted iOS simulator, headless: installs it, launches it with its output in a file, takes screenshots, and prints the
# "probe:" lines. The simulator has no tap or rotate command, so the probe's --script-ios mode asks the platform to rotate and reports the
# window and its insets at each step.
#   APP  the .app bundle (from build-app.sh)   DEVICE  simulator name or UDID (default: iPhone 17)   OUT  folder for screenshots and the log
set -eu
APP=${APP:?set APP}
DEVICE=${DEVICE:-iPhone 17}
OUT=${OUT:-$PWD/captures}
mkdir -p "$OUT"
xcrun simctl boot "$DEVICE" 2>/dev/null || true
xcrun simctl bootstatus "$DEVICE" -b > /dev/null
xcrun simctl install "$DEVICE" "$APP"
xcrun simctl terminate "$DEVICE" dev.oneplatform.probe 2>/dev/null || true
: > "$OUT/stdout.txt"
xcrun simctl launch --stdout="$OUT/stdout.txt" --stderr="$OUT/stderr.txt" "$DEVICE" dev.oneplatform.probe --script-ios
# The probe runs a timed plan, one step every two seconds from the third second; a picture every two seconds lines up with the steps
# (step N is at second 3 + 2N; the floating text menu is shown at step 20 and one of its actions run at step 22).
t=0
while [ $t -le 64 ]; do
  xcrun simctl io "$DEVICE" screenshot "$OUT/t-$(printf %02d $t).png" > /dev/null 2>&1 || true
  sleep 2
  t=$((t + 2))
done
cat "$OUT/stdout.txt"
echo "--- stderr"
cat "$OUT/stderr.txt" 2>/dev/null | head -20
