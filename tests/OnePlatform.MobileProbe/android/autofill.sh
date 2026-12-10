#!/bin/sh
# Drives the probe's sign-in form against the stand-in password manager on an emulator the way a person would: tap the user name field,
# see the suggestion, tap it, check both fields were filled, edit both fields, press Enter, and accept the system's offer to save. Needs the probe APK and
# testautofill.apk (build-apk.sh, build-autofill-service.sh).
#   ANDROID_HOME  SDK   APK  probe APK   SERVICE_APK  testautofill.apk   OUT  folder for screenshots and results.txt   SERIAL  default emulator-5594
set -u
ANDROID_HOME=${ANDROID_HOME:?set ANDROID_HOME}
APK=${APK:?set APK}
SERVICE_APK=${SERVICE_APK:?set SERVICE_APK}
OUT=${OUT:-$PWD/captures}
serial=${SERIAL:-emulator-5594}
pkg=dev.oneplatform.probe
svc=dev.oneplatform.testautofill
mkdir -p "$OUT"
: > "$OUT/results.txt"
failed=0
adb() { timeout 60 "$ANDROID_HOME/platform-tools/adb" -s "$serial" "$@"; }
log() { adb logcat -d -v brief -s oneplatform:I | tr -d '\r' | sed -n 's/^[IWEF]\/oneplatform *([ 0-9]*): //p'; }
svclog() { adb logcat -d -v brief -s testautofill:I | tr -d '\r'; }
shot() { adb exec-out screencap -p > "$OUT/$1.png"; }
say() { echo "$*" | tee -a "$OUT/results.txt"; }
check() { name=$1; shift; if "$@"; then say "PASS $name"; else say "FAIL $name"; failed=1; fi; }
has() { log | grep -q -- "$1"; }
waitfor() { i=0; while [ $i -lt "$2" ]; do has "$1" && return 0; sleep 1; i=$((i + 1)); done; return 1; }
waitsvc() { i=0; while [ $i -lt "$2" ]; do svclog | grep -q -- "$1" && return 0; sleep 1; i=$((i + 1)); done; return 1; }
center() { log | grep 'probe: layout' | tail -1 | tr ' ' '\n' | sed -n "s/^$1=//p" | tr ',' ' '; }
tap() { set -- $(center "$1"); adb shell input tap "$1" "$2"; }
# The centre of the first on-screen node whose text contains $1, from a UI dump.
find_text() {
  adb shell uiautomator dump /sdcard/ui.xml >/dev/null 2>&1
  adb exec-out cat /sdcard/ui.xml | tr '>' '>\n' | grep -i -- "$1" | head -1 | sed -n 's/.*bounds="\[\([0-9]*\),\([0-9]*\)\]\[\([0-9]*\),\([0-9]*\)\]".*/\1 \2 \3 \4/p' | awk '{printf "%d %d", ($1+$3)/2, ($2+$4)/2}'
}
tap_text() { c=$(find_text "$1"); [ -n "$c" ] || return 1; adb shell input tap $c; }

adb shell logcat -c
adb uninstall $pkg >/dev/null 2>&1
adb uninstall $svc >/dev/null 2>&1
adb install -r -t "$APK" > "$OUT/install.txt" 2>&1
adb install -r -t "$SERVICE_APK" >> "$OUT/install.txt" 2>&1
check "both APKs installed" [ "$(grep -c Success "$OUT/install.txt")" = 2 ]
# The stand-in password manager is the user's autofill service for this emulator only; it is removed at the end.
adb shell settings put secure autofill_service "$svc/.TestAutofillService" >/dev/null
adb shell settings put secure immersive_mode_confirmations confirmed >/dev/null 2>&1
adb shell input keyevent KEYCODE_WAKEUP
adb shell wm dismiss-keyguard >/dev/null 2>&1
adb shell am start -W -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n "$pkg/dev.oneplatform.OnePlatformActivity" > "$OUT/start.txt" 2>&1
check "probe starts" waitfor 'probe: started backend=Android' 40
check "layout is logged" waitfor 'probe: layout' 20
sleep 3
shot 01-launched

tap USER
check "tapping USER reports autofill support" waitfor 'probe: autofill support=Hints, Fill, Save username=True password=True otp=True fields=2 focused=101' 15
log | grep 'probe: autofill support' | tail -1 | tee -a "$OUT/results.txt"
check "the service was asked for the form" waitsvc 'fill request: usernames=1 passwords=1' 20
sleep 2
shot 02-suggestion
check "the suggestion is on screen" tap_text "Test credential"
sleep 3
shot 03-filled
check "user name field was filled" waitfor 'AutofillFill field=101 chars=19 known=True' 15
check "password field was filled" waitfor 'AutofillFill field=102 chars=21 known=True' 15
log | grep AutofillFill | tee -a "$OUT/results.txt"

# The system offers to save only what the user changed, not a dataset it filled in unchanged: the person edits both fields, then signs in.
adb shell input text x
sleep 1
tap PASS
sleep 2
adb shell input text y
sleep 2
# Sign in: Enter on the form completes it, and the system offers to save the credential.
adb shell input keyevent KEYCODE_ENTER
check "the app completed the form" waitfor 'probe: autofill complete' 15
sleep 4
shot 04-save-offer
adb shell uiautomator dump /sdcard/ui.xml >/dev/null 2>&1; adb exec-out cat /sdcard/ui.xml | tr '>' '>\n' | grep -o 'text="[^"]\+"' | head -20 > "$OUT/screen-texts.txt"
# The offer reads "Save" for a new credential and "Update" when the manager already holds one for the account.
check "the system offered to save" tap_text 'text="\(Save\|Update\)"'
sleep 2
shot 05-after-save
check "the service got the save request" waitsvc 'save request: fields with text=2 password fields with text=1' 20
svclog | grep testautofill | tee -a "$OUT/results.txt"

adb shell settings delete secure autofill_service >/dev/null
adb uninstall $svc >/dev/null 2>&1
log | grep -c . | sed 's/^/probe log lines: /' | tee -a "$OUT/results.txt"
[ $failed = 0 ] && say "ALL PASS" || say "SOME FAILED"
exit $failed
