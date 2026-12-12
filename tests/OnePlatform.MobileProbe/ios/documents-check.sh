#!/bin/sh
# Hands a file to the probe on a booted iOS simulator the way the system does for "Open in…": the probe declares a document type, the file is
# opened through the system (`simctl openurl` with a file URL), and the probe reports it from its scene delegate with the security scope.
# Reads the probe's own log (Documents/oneplatform-stdout.txt). Prints PASS or FAIL per check.
#   APP  the .app bundle (from build-app.sh)   DEVICE  simulator name (default: iPhone 17)   OUT  folder for logs
set -u
APP=${APP:?set APP}
DEVICE=${DEVICE:-iPhone 17}
OUT=${OUT:-$PWD/documents-check}
mkdir -p "$OUT"
fails=0
ok() { echo "PASS $1"; }
bad() { echo "FAIL $1"; fails=$((fails + 1)); }
xcrun simctl boot "$DEVICE" 2>/dev/null || true
xcrun simctl bootstatus "$DEVICE" -b > /dev/null
xcrun simctl uninstall "$DEVICE" dev.oneplatform.probe 2>/dev/null || true
xcrun simctl install "$DEVICE" "$APP"
data=$(xcrun simctl get_app_container "$DEVICE" dev.oneplatform.probe data)
log="$data/Documents/oneplatform-stdout.txt"
printf 'first document\n' > "$OUT/one.opdoc"
printf 'second document\n' > "$OUT/two.opdoc"
waitfor() { i=0; while [ $i -lt "$2" ]; do grep -q -- "$1" "$log" 2>/dev/null && return 0; sleep 1; i=$((i + 1)); done; return 1; }
xcrun simctl launch "$DEVICE" dev.oneplatform.probe > "$OUT/launch.txt" 2>&1
waitfor 'probe: started' 60 && ok "the probe starts" || bad "the probe starts"
sleep 3
xcrun simctl openurl "$DEVICE" "file://$OUT/one.opdoc" > "$OUT/open1.txt" 2>&1
cat "$OUT/open1.txt"
waitfor 'DocumentOpened name=one.opdoc' 20 && ok "a file opened while running reaches the app" || bad "a file opened while running reaches the app"
waitfor 'head=first document' 5 && ok "the document is readable under its scope" || bad "the document is readable under its scope"
xcrun simctl terminate "$DEVICE" dev.oneplatform.probe; rm -f "$log"
xcrun simctl openurl "$DEVICE" "file://$OUT/two.opdoc" > "$OUT/open2.txt" 2>&1
cat "$OUT/open2.txt"
waitfor 'DocumentOpened name=two.opdoc' 40 && ok "a file opened while the app is not running starts it with the document" || bad "cold start"
grep 'DocumentOpened\|probe: started' "$log" > "$OUT/probe-lines.txt" 2>/dev/null
cat "$OUT/probe-lines.txt"
xcrun simctl io "$DEVICE" screenshot "$OUT/ios-document.png" 2>/dev/null
xcrun simctl terminate "$DEVICE" dev.oneplatform.probe
exit $fails
