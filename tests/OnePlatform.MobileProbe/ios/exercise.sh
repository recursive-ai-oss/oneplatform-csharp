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
sleep 6
xcrun simctl io "$DEVICE" screenshot "$OUT/00a-style-dark.png" > /dev/null 2>&1
sleep 4
xcrun simctl io "$DEVICE" screenshot "$OUT/00b-style-light.png" > /dev/null 2>&1
sleep 1
xcrun simctl io "$DEVICE" screenshot "$OUT/01-portrait.png" > /dev/null 2>&1
sleep 3
xcrun simctl io "$DEVICE" screenshot "$OUT/02-landscape.png" > /dev/null 2>&1
sleep 7
xcrun simctl io "$DEVICE" screenshot "$OUT/03-email-keyboard.png" > /dev/null 2>&1
sleep 3
xcrun simctl io "$DEVICE" screenshot "$OUT/04-number-keyboard.png" > /dev/null 2>&1
sleep 4
xcrun simctl io "$DEVICE" screenshot "$OUT/05-keyboard-hidden.png" > /dev/null 2>&1
sleep 5
xcrun simctl io "$DEVICE" screenshot "$OUT/06-bars-hidden.png" > /dev/null 2>&1
sleep 8
xcrun simctl io "$DEVICE" screenshot "$OUT/07-after-url-share.png" > /dev/null 2>&1
sleep 4
cat "$OUT/stdout.txt"
echo "--- stderr"
cat "$OUT/stderr.txt" 2>/dev/null | head -20
