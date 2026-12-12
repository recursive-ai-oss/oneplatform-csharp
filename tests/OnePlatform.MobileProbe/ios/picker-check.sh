#!/bin/sh
# Drives the form pickers on a booted iOS simulator: each case is an XCUITest (AxProof/PickerProofTests) that launches the probe with
# `--shell <mode>`, works the sheet the way a person does (a day in the calendar, the time wheels, a row, Done, Cancel, a swipe down) and then
# this script reads the probe's own log (Documents/oneplatform-stdout.txt) for the answer it returned.
#   APP  the .app bundle (from build-app.sh)   DEVICE  simulator name (default: iPhone 17)   OUT  folder for logs and captures
#   ONLY  space-separated test names to run alone (for example "testDateCancel testColorClose")
set -u
here=$(cd "$(dirname "$0")" && pwd)
APP=${APP:?set APP}
DEVICE=${DEVICE:-iPhone 17}
OUT=${OUT:-$PWD/picker-captures}
mkdir -p "$OUT"
fails=0
ok() { echo "PASS $1"; }
bad() { echo "FAIL $1"; fails=$((fails + 1)); }
xcrun simctl boot "$DEVICE" 2>/dev/null || true
xcrun simctl bootstatus "$DEVICE" -b > /dev/null
xcrun simctl uninstall "$DEVICE" dev.oneplatform.probe 2>/dev/null || true
xcrun simctl install "$DEVICE" "$APP"

skipped() { [ -n "${ONLY:-}" ] && ! echo " $ONLY " | grep -q " $1 "; }
run() { # test name
  skipped "$1" && return 0
  xcrun simctl terminate "$DEVICE" dev.oneplatform.probe 2>/dev/null || true
  data=$(xcrun simctl get_app_container "$DEVICE" dev.oneplatform.probe data)
  rm -f "$data/Documents/oneplatform-stdout.txt"
  # xcodebuild can sit after the test's tear-down for minutes, so it is stopped once the case has ended.
  xcodebuild test -project "$here/AxProof/AxProof.xcodeproj" -scheme AxProofUITests -destination "platform=iOS Simulator,name=$DEVICE" \
    -derivedDataPath "$OUT/derived" -only-testing:"AxProofUITests/PickerProofTests/$1" > "$OUT/$1.xcodebuild.txt" 2>&1 &
  xb=$!
  i=0
  until grep -q "Tear Down\|TEST SUCCEEDED\|TEST FAILED" "$OUT/$1.xcodebuild.txt" 2>/dev/null; do i=$((i + 1)); [ $i -gt 120 ] && break; sleep 2; done
  sleep 6; kill $xb 2>/dev/null; sleep 1; kill -9 $xb 2>/dev/null || true
  grep -q "Tear Down\|Executed 1 test" "$OUT/$1.xcodebuild.txt" || echo "note: $1 did not run"
  grep -q "TEST FAILED\|error:" "$OUT/$1.xcodebuild.txt" && { echo "note: $1 test failed:"; grep "error:" "$OUT/$1.xcodebuild.txt" | head -3; }
  sleep 2
  data=$(xcrun simctl get_app_container "$DEVICE" dev.oneplatform.probe data)
  grep 'probe: shell' "$data/Documents/oneplatform-stdout.txt" 2>/dev/null | tee "$OUT/$1.txt"
  for p in /tmp/oneplatform-picker-*.png; do [ -f "$p" ] && mv "$p" "$OUT/$1-$(basename "$p" | sed 's/oneplatform-picker-//')"; done
}
expect() { skipped "$1" && return 0; grep -q -- "$2" "$OUT/$1.txt" && ok "$1: $2" || bad "$1: wanted $2"; }

echo "== date";            run testDateChoose;      expect testDateChoose "pick Date value=2026-03-20 14:30:00"
run testDate;              expect testDate "pick Date value=2026-03-15 14:30:00"
echo "== date backed out"; run testDateCancel;      expect testDateCancel "pick Date cancelled"
run testDateSwipe;         expect testDateSwipe "pick Date cancelled"
echo "== time";            run testTime;            expect testTime "pick Time value=2026-03-15 15:45:00"
run testTimeUnchanged;     expect testTimeUnchanged "pick Time value=2026-03-15 14:30:00"
echo "== date and time";   run testDateTime;        expect testDateTime "pick DateTime value=2026-03-10 14:30:00"
echo "== month, week";     run testMonth;           expect testMonth "pick Month value=2026-03-01 00:00:00"
run testWeek;              expect testWeek "pick Week value=2026-03-16 00:00:00"
echo "== one choice";      run testOption;          expect testOption "pick options indexes=3"
run testOptionCancel;      expect testOptionCancel "pick options cancelled"
run testOptionSwipe;       expect testOptionSwipe "pick options cancelled"
echo "== several choices"; run testOptionsMany;     expect testOptionsMany "pick options indexes=0,3,5"
run testOptionsManyCancel; expect testOptionsManyCancel "pick options cancelled"
echo "== colour";          run testColorClose;      expect testColorClose "pick color cancelled"
run testColorChoose;       expect testColorChoose "pick color value=#"
[ $fails -eq 0 ] && echo "all ok" || { echo "$fails failed"; exit 1; }
