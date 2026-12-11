#!/bin/sh
# Drives the system file pickers and notification prompts on a booted iOS simulator: each case is an XCUITest (AxProof/ShellProofTests)
# that launches the probe with `--shell <mode>`, taps through the document picker, the photo picker or SpringBoard's permission prompt
# and banner, and then this script reads the probe's own log (Documents/oneplatform-stdout.txt) and checks what it reported.
#   ONLY_PERSIST=1  run only the saved-address cases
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
  data=$(xcrun simctl get_app_container "$DEVICE" dev.oneplatform.probe data)
  rm -f "$data/Documents/oneplatform-stdout.txt" "$data/Documents/oneplatform-saved.txt"
  # xcodebuild can sit after the test's tear-down for minutes, so it is stopped once the case has ended.
  xcodebuild test -project "$here/AxProof/AxProof.xcodeproj" -scheme AxProofUITests -destination "platform=iOS Simulator,name=$DEVICE" \
    -derivedDataPath "$OUT/derived" -only-testing:"AxProofUITests/ShellProofTests/$1" > "$OUT/$1.xcodebuild.txt" 2>&1 &
  xb=$!
  i=0
  until grep -q "Tear Down\|TEST SUCCEEDED\|TEST FAILED" "$OUT/$1.xcodebuild.txt" 2>/dev/null; do i=$((i + 1)); [ $i -gt 120 ] && break; sleep 2; done
  sleep 6; kill $xb 2>/dev/null; sleep 1; kill -9 $xb 2>/dev/null || true
  grep -q "Tear Down\|Executed 1 test" "$OUT/$1.xcodebuild.txt" || echo "note: $1 did not run"
  sleep 2
  data=$(xcrun simctl get_app_container "$DEVICE" dev.oneplatform.probe data)
  # The host copies the app's console to Documents/oneplatform-stdout.txt.
  grep 'probe: shell' "$data/Documents/oneplatform-stdout.txt" 2>/dev/null | tee "$OUT/$1.txt"
  for p in /tmp/oneplatform-shell-*.png; do [ -f "$p" ] && mv "$p" "$OUT/$1-$(basename "$p" | sed 's/oneplatform-shell-//')"; done
}
expect() { grep -q -- "$2" "$OUT/$1.txt" && ok "$1: $2" || bad "$1: wanted $2"; }

if [ -z "${ONLY_PERSIST:-}" ]; then
echo "== one file";   run testOpenOne;    expect testOpenOne "name=a.txt length=12"; expect testOpenOne "head a.txt 12 bytes seekable=True"
echo "== several";    run testOpenMany;   expect testOpenMany "count=2"
echo "== cancel";     run testOpenCancel; expect testOpenCancel "cancelled=True count=0"
echo "== save";       run testSave;       expect testSave "readback saved by the probe"
echo "== folder";     run testFolder;     expect testFolder "folder=True"; expect testFolder "entry name=x.txt length=12"; expect testFolder "entry name=y.txt length=12"
echo "== photos";     run testPhotos;     expect testPhotos "count=1"
fi
echo "== saved address: persist, restart, reopen, delete, reopen"
printf 'hello c.txt\n' > "$data/Documents/c.txt"
run testPersist; expect testPersist "persisted uri=.*address=saved problem=-"
# Later runs need no picker: the probe is started with the mode and its console read back, as a restarted app would.
again() { # mode
  xcrun simctl terminate "$DEVICE" dev.oneplatform.probe 2>/dev/null || true
  data=$(xcrun simctl get_app_container "$DEVICE" dev.oneplatform.probe data)
  rm -f "$data/Documents/oneplatform-stdout.txt"
  xcrun simctl launch "$DEVICE" dev.oneplatform.probe --shell "$1" > /dev/null
  i=0; until grep -q "shell done $1" "$data/Documents/oneplatform-stdout.txt" 2>/dev/null; do i=$((i + 1)); [ $i -gt 30 ] && break; sleep 1; done
  grep 'probe: shell' "$data/Documents/oneplatform-stdout.txt" 2>/dev/null | tee "$OUT/$1.txt"
}
again reopen; expect reopen "reopened name=c.txt length=12 type=text/plain text=hello c.txt again=yes"
rm -f "$data/Documents/c.txt"
again reopen; expect reopen "reopen failed NotFound"
again listpersisted; expect listpersisted "persisted count=0"
if [ -n "${ONLY_PERSIST:-}" ]; then
  [ $fails -eq 0 ] && echo "all ok" || { echo "$fails failed"; exit 1; }
  exit 0
fi
echo "== notification refused";  xcrun simctl uninstall "$DEVICE" dev.oneplatform.probe; xcrun simctl install "$DEVICE" "$APP"; run testNotifyDenied; expect testNotifyDenied "notification denied Denied"
echo "== notification allowed";  xcrun simctl uninstall "$DEVICE" dev.oneplatform.probe; xcrun simctl install "$DEVICE" "$APP"; run testNotifyAllowed; expect testNotifyAllowed "notification shown probe-1"; expect testNotifyAllowed "action probe-1 open"
[ $fails -eq 0 ] && echo "all ok" || { echo "$fails failed"; exit 1; }
