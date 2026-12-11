#!/bin/sh
# Drives the system file pickers and notification prompts on a booted iOS simulator: each case is an XCUITest (AxProof/ShellProofTests)
# that launches the probe with `--shell <mode>`, taps through the document picker, the photo picker or SpringBoard's permission prompt
# and banner, and then this script reads the probe's own log (Documents/oneplatform-stdout.txt) and checks what it reported.
#   APP  the .app bundle (from build-app.sh)   DEVICE  simulator name (default: iPhone 17)   OUT  folder for logs and captures
set -u
here=$(cd "$(dirname "$0")" && pwd)
APP=${APP:?set APP}
DEVICE=${DEVICE:-iPhone 17}
OUT=${OUT:-$PWD/captures}
mkdir -p "$OUT"
fails=0
ok() { echo "PASS $1"; }
bad() { echo "FAIL $1"; fails=$((fails + 1)); }
xcrun simctl boot "$DEVICE" 2>/dev/null || true
xcrun simctl bootstatus "$DEVICE" -b > /dev/null
xcrun simctl uninstall "$DEVICE" dev.oneplatform.probe 2>/dev/null || true
xcrun simctl install "$DEVICE" "$APP"
data=$(xcrun simctl get_app_container "$DEVICE" dev.oneplatform.probe data)
mkdir -p "$data/Documents/pickme"
for f in a.txt b.txt pickme/x.txt pickme/y.txt; do printf 'hello %s\n' "${f##*/}" > "$data/Documents/$f"; done
# Pictures for the photo picker.
echo iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg== | base64 -D > "$OUT/pic.png"
xcrun simctl addmedia "$DEVICE" "$OUT/pic.png"

run() { # test name
  xcrun simctl terminate "$DEVICE" dev.oneplatform.probe 2>/dev/null || true
  t0=$(date "+%Y-%m-%d %H:%M:%S")
  xcodebuild test -project "$here/AxProof/AxProof.xcodeproj" -scheme AxProofUITests -destination "platform=iOS Simulator,name=$DEVICE" \
    -derivedDataPath "$OUT/derived" -only-testing:"AxProofUITests/ShellProofTests/$1" > "$OUT/$1.xcodebuild.txt" 2>&1 || echo "note: $1 xcodebuild exit $?"
  sleep 2
  # The runtime's console goes to the system log on iOS.
  xcrun simctl spawn "$DEVICE" log show --start "$t0" --predicate 'eventMessage CONTAINS "probe: shell"' --style compact 2> /dev/null | sed -n 's/.*\(probe: shell.*\)$/\1/p' | tee "$OUT/$1.txt"
  for p in /tmp/oneplatform-shell-*.png; do [ -f "$p" ] && mv "$p" "$OUT/$1-$(basename "$p" | sed 's/oneplatform-shell-//')"; done
}
expect() { grep -q -- "$2" "$OUT/$1.txt" && ok "$1: $2" || bad "$1: wanted $2"; }

echo "== one file";   run testOpenOne;    expect testOpenOne "name=a.txt length=12"; expect testOpenOne "head a.txt 12 bytes seekable=True"
echo "== several";    run testOpenMany;   expect testOpenMany "count=2"
echo "== cancel";     run testOpenCancel; expect testOpenCancel "cancelled=True count=0"
echo "== save";       run testSave;       expect testSave "readback saved by the probe"
echo "== folder";     run testFolder;     expect testFolder "folder=True"; expect testFolder "entry name=x.txt length=12"; expect testFolder "entry name=y.txt length=12"
echo "== photos";     run testPhotos;     expect testPhotos "count=1"
echo "== notification refused";  xcrun simctl privacy "$DEVICE" reset all dev.oneplatform.probe 2>/dev/null; run testNotifyDenied; expect testNotifyDenied "notification denied Denied"
echo "== notification allowed";  xcrun simctl uninstall "$DEVICE" dev.oneplatform.probe; xcrun simctl install "$DEVICE" "$APP"; run testNotifyAllowed; expect testNotifyAllowed "notification shown probe-1"; expect testNotifyAllowed "action probe-1 open"
[ $fails -eq 0 ] && echo "all ok" || { echo "$fails failed"; exit 1; }
