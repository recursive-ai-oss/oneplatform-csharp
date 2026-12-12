#!/bin/sh
# Opens documents in the probe on a running emulator the way other apps do: an ACTION_VIEW intent with a content address (while the app runs, and
# as a cold start), ACTION_SEND with a shared stream, and one with two files. Reads the "DocumentOpened" lines the probe logs: name, address, type,
# size, whether a lasting address was kept, and the first bytes read through the same PickedFile the pickers return.
#   ANDROID_HOME  SDK   APK  the probe APK   SERIAL  an emulator that is running   OUT  folder for results   ADB  adb to use
set -u
ANDROID_HOME=${ANDROID_HOME:?set ANDROID_HOME}
APK=${APK:?set APK}
SERIAL=${SERIAL:?set SERIAL}
OUT=${OUT:-$PWD/documents-check}
adb=${ADB:-$ANDROID_HOME/platform-tools/adb}
pkg=dev.oneplatform.probe
act=$pkg/dev.oneplatform.OnePlatformActivity
mkdir -p "$OUT"
: > "$OUT/results.txt"
failed=0
a() { timeout 60 "$adb" -s "$SERIAL" "$@"; }
log() { a logcat -d -v brief -s oneplatform:I | tr -d '\r' | sed -n 's/^[IWEF]\/oneplatform *([ 0-9]*): //p'; }
say() { echo "$*" | tee -a "$OUT/results.txt"; }
has() { log | grep -q -- "$1"; }
waitfor() { i=0; while [ $i -lt "$2" ]; do has "$1" && return 0; sleep 1; i=$((i + 1)); done; return 1; }
check() { name=$1; shift; if "$@"; then say "PASS $name"; else say "FAIL $name"; failed=1; fi; }
# The files live in the shared Download folder; the system's own documents provider gives them content addresses.
doc() { echo "content://com.android.externalstorage.documents/document/primary%3ADownload%2F$1"; }
printf 'first document\n' > "$OUT/one.opdoc"; printf 'second document\n' > "$OUT/two.opdoc"
a push "$OUT/one.opdoc" /sdcard/Download/one.opdoc > /dev/null
a push "$OUT/two.opdoc" /sdcard/Download/two.opdoc > /dev/null
a install -r -t "$APK" > "$OUT/install.txt" 2>&1
check "installed" grep -q Success "$OUT/install.txt"
a shell input keyevent KEYCODE_WAKEUP
a shell wm dismiss-keyguard > /dev/null 2>&1
a shell pm clear $pkg > /dev/null 2>&1
a logcat -c
a shell am start -W -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n "$act" > /dev/null 2>&1
check "the probe starts" waitfor 'probe: started' 60
sleep 3

say "--- VIEW while running (onNewIntent)"
a shell am start -W -a android.intent.action.VIEW -t application/x-oneplatform-proof -d "$(doc one.opdoc)" --grant-read-uri-permission --grant-persistable-uri-permission -n "$act" > "$OUT/view.txt" 2>&1
check "the running app gets the document and reads it" waitfor 'DocumentOpened name=one.opdoc .*head=first document' 20
check "a lasting address was kept (manifest asks for it)" waitfor 'DocumentOpened name=one.opdoc .*persistent=True' 5
a exec-out screencap -p > "$OUT/01-view-running.png"

say "--- VIEW as a cold start"
a shell am force-stop $pkg
a logcat -c
a shell am start -W -a android.intent.action.VIEW -t application/x-oneplatform-proof -d "$(doc two.opdoc)" --grant-read-uri-permission -n "$act" > "$OUT/cold.txt" 2>&1
check "the cold-started app gets the document first" waitfor 'DocumentOpened name=two.opdoc .*head=second document' 40

say "--- SEND with a shared stream"
a logcat -c
a shell am start -W -a android.intent.action.SEND -t application/x-oneplatform-proof --eu android.intent.extra.STREAM "$(doc one.opdoc)" --grant-read-uri-permission -n "$act" > "$OUT/send.txt" 2>&1
check "a shared stream is a document" waitfor 'DocumentOpened name=one.opdoc .*head=first document' 20

say "--- a link is still a link"
a shell am start -W -a android.intent.action.VIEW -d 'oneplatformprobe:still-a-link' -n "$act" > /dev/null 2>&1
check "UrlOpened for a scheme link" waitfor 'UrlOpened oneplatformprobe:still-a-link' 15
log | grep -E 'DocumentOpened|UrlOpened' > "$OUT/probe-lines.txt"
a shell rm -f /sdcard/Download/one.opdoc /sdcard/Download/two.opdoc
exit $failed
