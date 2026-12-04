#!/bin/sh
# Checks the probe's accessibility tree on an emulator the way a screen reader reads it: uiautomator's dump, then an accessibility service
# (axclient) that lists the nodes and performs click, focus and set-text on them. Screenshots show the probe's own state after each action.
#   ANDROID_HOME  SDK     APK  the probe APK     AXAPK  the axclient APK     OUT  results and captures     SERIAL  (default emulator-5594)
ANDROID_HOME=${ANDROID_HOME:?set ANDROID_HOME}
APK=${APK:?set APK}
AXAPK=${AXAPK:?set AXAPK}
OUT=${OUT:-$PWD/captures}
serial=${SERIAL:-emulator-5594}
pkg=dev.oneplatform.probe
act=$pkg/dev.oneplatform.OnePlatformActivity
mkdir -p "$OUT"
: > "$OUT/results.txt"
failed=0
# The emulator trusts the adb key made in the home it was started with (run-emulator.sh uses $WORK/home); a server started here must use it too.
[ -n "${WORK:-}" ] && [ -f "$WORK/home/.android/adbkey" ] && export ADB_VENDOR_KEYS=$WORK/home/.android/adbkey
adb() { "$ANDROID_HOME/platform-tools/adb" -s "$serial" "$@"; }
plog() { adb logcat -d -v brief -s oneplatform:I | tr -d '\r' | sed -n 's/^[IWEF]\/oneplatform *([ 0-9]*): //p'; }
alog() { adb logcat -d -v brief -s axclient:I | tr -d '\r' | sed -n 's/^[IWEF]\/axclient *([ 0-9]*): //p'; }
shot() { adb exec-out screencap -p > "$OUT/$1.png"; }
say() { echo "$*" | tee -a "$OUT/results.txt"; }
check() { name=$1; shift; if "$@"; then say "PASS $name"; else say "FAIL $name"; failed=1; fi; }
waitfor() { # command-name pattern seconds
  i=0
  while [ $i -lt "$3" ]; do "$1" | grep -q -- "$2" && return 0; sleep 1; i=$((i + 1)); done
  return 1
}
fieldReads() { alog | grep 'class=android.widget.EditText' | tail -1 | grep -q "text=\[$1\]"; }
focusAccepted() { alog | grep -q 'a11yfocus true'; }
alive() { adb shell pidof $pkg | grep -q .; }
nodeCount() { [ "$(wc -l < "$OUT/service-dump.txt")" -ge "$1" ]; }
cmd() { adb shell am broadcast -a dev.oneplatform.axclient.CMD -p dev.oneplatform.axclient "$@" >/dev/null; sleep 2; }

adb logcat -c
adb install -r -t "$APK" > "$OUT/install.txt" 2>&1
adb install -r -t "$AXAPK" >> "$OUT/install.txt" 2>&1
check "both installed" test "$(grep -c Success "$OUT/install.txt")" -eq 2
adb shell input keyevent KEYCODE_WAKEUP
adb shell wm dismiss-keyguard >/dev/null 2>&1
# A service installed a moment ago is not always known to the system yet, so enabling is repeated until it connects.
enable() {
  adb shell settings put secure accessibility_enabled 0
  adb shell settings put secure enabled_accessibility_services dev.oneplatform.axclient/dev.oneplatform.axclient.AxClientService
  adb shell settings put secure accessibility_enabled 1
}
connected() { enable; waitfor alog 'connected' 12; }
tries=0
until connected || [ $tries -ge 4 ]; do tries=$((tries + 1)); sleep 3; done
check "the accessibility service connects" waitfor alog 'connected' 5
adb shell am start -W -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n "$act" > "$OUT/start.txt" 2>&1
check "probe starts" waitfor plog 'probe: frame 1 ' 40
sleep 4
shot 01-start

# uiautomator: a stock client reading the tree
adb shell uiautomator dump /sdcard/ui.xml > "$OUT/uiautomator.txt" 2>&1
adb pull /sdcard/ui.xml "$OUT/ui.xml" >/dev/null 2>&1
tr '>' '>\n' < "$OUT/ui.xml" | grep 'package="dev.oneplatform.probe"' > "$OUT/ui-nodes.txt" || true
cat "$OUT/ui-nodes.txt" | sed -n 's/.*class="\([^"]*\)".*package.*/&/p' | cut -c1-230 | head -30 | tee -a "$OUT/results.txt"
check "uiautomator lists the EMAIL button" grep -q 'text="EMAIL".*class="android.widget.Button"\|class="android.widget.Button".*text="EMAIL"' "$OUT/ui-nodes.txt"
check "uiautomator lists the field as an EditText" grep -q 'android.widget.EditText' "$OUT/ui-nodes.txt"
check "uiautomator knows the buttons are clickable" grep -q 'text="EMAIL".*clickable="true"\|clickable="true".*text="EMAIL"' "$OUT/ui-nodes.txt"

# the service's own dump: actions and states
cmd --es op dump
alog | grep '^node ' > "$OUT/service-dump.txt" || true
head -12 "$OUT/service-dump.txt" | cut -c1-260 | tee -a "$OUT/results.txt"
check "service sees the root and the controls" nodeCount 12

# actions
cmd --es op click --es text EMAIL
check "click on EMAIL reaches the app" waitfor plog 'probe: accessibility Press on' 10
check "the email keyboard opens" waitfor plog 'probe: keyboard EMAIL OK' 10
sleep 3
shot 02-after-click
cmd --es op settext --es text Field --es value "ada@example.com"
check "set-text reaches the app" waitfor plog 'probe: accessibility SetValue on 5' 10
sleep 2
shot 03-after-settext
cmd --es op dump
check "the field now reads the text" fieldReads ada@example.com
cmd --es op a11yfocus --es text PASTE
check "accessibility focus is accepted" focusAccepted
cmd --es op click --es text TEXT
check "click on TEXT focuses the field" waitfor plog 'probe: keyboard TEXT OK' 10
shot 04-final
check "the app did not crash" alive
alog | grep -v '^node ' | tail -25 | tee -a "$OUT/results.txt"
exit $failed
