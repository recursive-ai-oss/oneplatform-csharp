#!/bin/sh
# Drives the probe on an emulator through the app-lifecycle, deep-link and runtime-permission paths, the way a person (or another app) would:
# send the app home and bring it back; open an oneplatformprobe: link while it runs and as a cold start; ask for camera, microphone and
# notifications, refusing once and allowing once through the system dialog. Reads what the probe logged ("probe:" lines in logcat) and takes
# screenshots. Prints PASS or FAIL per check; exits 1 if any failed.
#   ANDROID_HOME  SDK (emulator, platform-tools, system image)    APK  the probe APK    OUT  folder for screenshots and results.txt
#   SERIAL        emulator serial (default emulator-5594)
ANDROID_HOME=${ANDROID_HOME:?set ANDROID_HOME}
APK=${APK:?set APK}
OUT=${OUT:-$PWD/captures}
serial=${SERIAL:-emulator-5594}
pkg=dev.oneplatform.probe
act=$pkg/dev.oneplatform.OnePlatformActivity
mkdir -p "$OUT"
: > "$OUT/results.txt"
failed=0
adb() { timeout 60 "$ANDROID_HOME/platform-tools/adb" -s "$serial" "$@"; }
log() { adb logcat -d -v brief -s oneplatform:I | tr -d '\r' | sed -n 's/^[IWEF]\/oneplatform *([ 0-9]*): //p'; }
shot() { adb exec-out screencap -p > "$OUT/$1.png"; }
say() { echo "$*" | tee -a "$OUT/results.txt"; }
check() { name=$1; shift; if "$@"; then say "PASS $name"; else say "FAIL $name"; failed=1; fi; }
has() { log | grep -q -- "$1"; }
waitfor() { i=0; while [ $i -lt "$2" ]; do has "$1" && return 0; sleep 1; i=$((i + 1)); done; return 1; }
# Taps the system dialog button with this resource id (the permission controller's own ids).
tap_id() {
  adb shell uiautomator dump /sdcard/ui.xml >/dev/null 2>&1
  adb pull /sdcard/ui.xml "$OUT/ui.xml" >/dev/null 2>&1
  xy=$(python3 - "$OUT/ui.xml" "$1" <<'PY'
import re, sys
xml = open(sys.argv[1], encoding="utf-8").read()
for m in re.finditer(r'<node [^>]*resource-id="([^"]*)"[^>]*bounds="\[(\d+),(\d+)\]\[(\d+),(\d+)\]"', xml):
    if m.group(1).endswith(sys.argv[2]):
        x1, y1, x2, y2 = map(int, m.groups()[1:])
        print((x1 + x2) // 2, (y1 + y2) // 2)
        break
PY
)
  [ -n "$xy" ] || return 1
  adb shell input tap $xy
}
wait_tap() { i=0; while [ $i -lt "$2" ]; do tap_id "$1" && return 0; sleep 1; i=$((i + 1)); done; return 1; }
link() { adb shell am start -W -a android.intent.action.VIEW -d "$1" -n "$act" >/dev/null 2>&1; }

adb logcat -c
adb install -r -t "$APK" > "$OUT/install.txt" 2>&1
check "installed" grep -q Success "$OUT/install.txt"
adb shell input keyevent KEYCODE_WAKEUP
adb shell wm dismiss-keyguard >/dev/null 2>&1
adb shell pm revoke $pkg android.permission.CAMERA >/dev/null 2>&1
adb shell pm revoke $pkg android.permission.RECORD_AUDIO >/dev/null 2>&1
adb shell pm revoke $pkg android.permission.POST_NOTIFICATIONS >/dev/null 2>&1
adb shell pm clear $pkg >/dev/null 2>&1

adb shell am start -W -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n "$act" > "$OUT/start.txt" 2>&1
check "the probe starts" waitfor 'probe: started' 60
sleep 3
shot 01-start

say "--- lifecycle: home, then back"
adb shell input keyevent KEYCODE_HOME
check "pause is reported when the app leaves" waitfor 'AppLifecycle Paused' 15
adb shell am start -W -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n "$act" >/dev/null 2>&1
check "resume is reported when it returns" waitfor 'AppLifecycle Resumed' 15
sleep 2

say "--- deep link while running (onNewIntent)"
link 'oneplatformprobe:running?id=1'
check "the running app gets the link" waitfor 'UrlOpened oneplatformprobe:running?id=1' 15
sleep 1
shot 02-link-running

say "--- deep link as a cold start"
adb shell am force-stop $pkg
adb logcat -c
link 'oneplatformprobe:cold?id=2'
check "the cold-started app gets the link" waitfor 'UrlOpened oneplatformprobe:cold?id=2' 40
sleep 3

say "--- permissions: camera refused, then allowed"
link 'oneplatformprobe:status/camera'
check "camera starts as NotDetermined" waitfor 'permission status Camera NotDetermined' 15
link 'oneplatformprobe:permission/camera'
check "the system dialog appears" wait_tap permission_deny_button 20
check "a refusal is reported as Denied" waitfor 'permission request Camera Denied' 15
link 'oneplatformprobe:status/camera'
check "the status stays Denied" waitfor 'permission status Camera Denied' 15
link 'oneplatformprobe:permission/camera'
sleep 2
shot 03-camera-dialog
check "the dialog appears again and is allowed" wait_tap permission_allow_foreground_only_button 20
check "an allowance is reported as Granted" waitfor 'permission request Camera Granted' 15
link 'oneplatformprobe:status/camera'
check "the status is Granted" waitfor 'permission status Camera Granted' 15

say "--- microphone allowed"
link 'oneplatformprobe:permission/microphone'
check "the microphone dialog appears" wait_tap permission_allow_foreground_only_button 20
check "the microphone is Granted" waitfor 'permission request Microphone Granted' 15

say "--- notifications refused"
link 'oneplatformprobe:permission/notifications'
sleep 2
shot 04-notifications-dialog
check "the notifications dialog appears" wait_tap permission_deny_button 20
check "notifications are Denied" waitfor 'permission request Notifications Denied' 15
adb logcat -d -v brief -s oneplatform:I | tr -d '\r' | sed -n 's/^[IWEF]\/oneplatform *([ 0-9]*): //p' | grep -E 'AppLifecycle|UrlOpened|permission' > "$OUT/probe-lines.txt"
exit $failed
