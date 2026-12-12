#!/bin/sh
# Opens documents in the probe on a running emulator the way other apps do: an ACTION_VIEW intent with a content address (while the app runs, and
# as a cold start), ACTION_SEND with a shared stream, and one with two files. Reads the "DocumentOpened" lines the probe logs: name, address, type,
# size, whether a lasting address was kept, and the first bytes read through the same PickedFile the pickers return.
#   ANDROID_HOME  SDK   APK  the probe APK   SERIAL  an emulator that is running (otherwise one is booted in WORK)   OUT  folder for results   ADB  adb to use
set -u
ANDROID_HOME=${ANDROID_HOME:?set ANDROID_HOME}
APK=${APK:?set APK}
OUT=${OUT:-$PWD/documents-check}
adb=${ADB:-$ANDROID_HOME/platform-tools/adb}
work=${WORK:-$PWD/documents-check-work}
mkdir -p "$OUT" "$work"
unset DBUS_SESSION_BUS_ADDRESS DISPLAY WAYLAND_DISPLAY XDG_RUNTIME_DIR
SERIAL=${SERIAL:-}
if [ -z "$SERIAL" ]; then
  # No emulator given: boot a headless one on private ports with its own AVD, adb keys and home, and stop it at the end.
  port=${EMU_PORT:-5598}
  SERIAL=emulator-$port
  export ANDROID_AVD_HOME=$work/avd ANDROID_USER_HOME=$work/user ANDROID_EMULATOR_HOME=$work/user ANDROID_ADB_SERVER_PORT=${ADB_PORT:-5141}
  mkdir -p "$work/home" "$ANDROID_USER_HOME" "$ANDROID_AVD_HOME"
  export HOME=$work/home
  mkdir -p "$HOME/.android"
  [ -f "$ANDROID_USER_HOME/adbkey" ] || "$adb" keygen "$ANDROID_USER_HOME/adbkey" > /dev/null 2>&1
  cp "$ANDROID_USER_HOME/adbkey" "$ANDROID_USER_HOME/adbkey.pub" "$HOME/.android/"
  export ADB_VENDOR_KEYS=$ANDROID_USER_HOME/adbkey
  echo no | "$ANDROID_HOME/cmdline-tools/latest/bin/avdmanager" create avd -n check -k "system-images;android-35;google_apis_playstore;x86_64" -d pixel_6 --force > /dev/null 2>&1 \
    || { echo "avd creation failed"; exit 1; }
  "$ANDROID_HOME/emulator/emulator" -avd check -no-window -no-audio -no-boot-anim -no-snapshot -no-metrics -gpu swiftshader_indirect -port "$port" -memory 3072 > "$work/emulator.log" 2>&1 &
  emu=$!
  trap '"$adb" -s $SERIAL emu kill > /dev/null 2>&1; sleep 3; kill $emu 2>/dev/null; "$adb" kill-server > /dev/null 2>&1' EXIT
  timeout 300 "$adb" -s "$SERIAL" wait-for-device || { echo "no device"; exit 1; }
  i=0
  until [ "$("$adb" -s "$SERIAL" shell getprop sys.boot_completed 2> /dev/null | tr -d '\r')" = "1" ]; do
    i=$((i + 1)); [ $i -gt 240 ] && { echo "boot timeout"; exit 1; }; sleep 2
  done
  sleep 45
fi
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
# The files live in the shared Download folder and are given to the probe by their media-store address, which the shell may hand on with a grant
# (the documents provider's own addresses are refused to the shell). The media scanner gives each file its row.
media_uri() {
  a shell am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d "file:///sdcard/Download/$1" > /dev/null 2>&1
  i=0; id=
  while [ $i -lt 20 ] && [ -z "$id" ]; do
    id=$(a shell "content query --uri content://media/external/file --projection _id --where \"_display_name='$1'\"" | tr -d '\r' | sed -n 's/.*_id=\([0-9][0-9]*\).*/\1/p' | head -1)
    [ -n "$id" ] || { sleep 1; i=$((i + 1)); }
  done
  echo "content://media/external/file/$id"
}
doc() { case $1 in one.opdoc) echo "$ONE" ;; *) echo "$TWO" ;; esac; }
printf 'first document\n' > "$OUT/one.opdoc"; printf 'second document\n' > "$OUT/two.opdoc"
a push "$OUT/one.opdoc" /sdcard/Download/one.opdoc > /dev/null
a push "$OUT/two.opdoc" /sdcard/Download/two.opdoc > /dev/null
ONE=$(media_uri one.opdoc); TWO=$(media_uri two.opdoc)
say "addresses: $ONE $TWO"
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
if [ $failed -ne 0 ]; then
  # What the system said, for a failed case: the intent results and any permission or runtime error.
  head -c 1500 "$OUT/view.txt"
  a logcat -d -v brief | tr -d '\r' | grep -iE 'oneplatform|SecurityException|Permission Denial|opdoc|AndroidRuntime' | tail -25 | cut -c1-260
fi
a shell rm -f /sdcard/Download/one.opdoc /sdcard/Download/two.opdoc
exit $failed
