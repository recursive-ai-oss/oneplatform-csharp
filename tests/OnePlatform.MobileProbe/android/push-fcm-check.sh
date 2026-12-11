#!/bin/sh
# Push through Firebase on an emulator with Google Play services, with the probe built by build-apk.sh with FIREBASE=1 and the package
# name of a Firebase app: the registration returns a real FCM token, then messages sent through the FCM HTTP API reach the app in front,
# away (Firebase shows the notification), tapped, from a process that was killed, and data-only.
# Needs the Firebase app's values in GS_SENDER (project number), GS_APP_ID, GS_API_KEY and GS_PROJECT, and SEND, a command that sends
# `SEND <token> <title|-> <body|-> [key=value ...]`.
# Without SERIAL it boots its own headless emulator in WORK (an AVD, adb keys and home all under it) and stops it at the end.
# Prints the "probe: push" lines of each run and screenshots into $OUT; exits 1 when an expectation fails.
#   ANDROID_HOME  SDK with emulator, platform-tools, cmdline-tools and a system image   APK  the probe apk (from build-apk.sh)
#   PACKAGE  the application id of the apk (the Firebase app's package name)
#   SERIAL  an emulator that is already running (otherwise one is booted)   OUT  folder for captures   WORK  scratch folder
set -u
here=$(cd "$(dirname "$0")" && pwd)
: "${ANDROID_HOME:?set ANDROID_HOME}"
: "${APK:?set APK}"
: "${PACKAGE:?set PACKAGE}"
: "${SEND:?set SEND}"
: "${GS_SENDER:?}" "${GS_APP_ID:?}" "${GS_API_KEY:?}" "${GS_PROJECT:?}"
out=${OUT:-$PWD/push-fcm-check}
adb=${ADB:-$ANDROID_HOME/platform-tools/adb}
work=${WORK:-$PWD/push-fcm-work}
mkdir -p "$out" "$work"
unset DBUS_SESSION_BUS_ADDRESS DISPLAY WAYLAND_DISPLAY XDG_RUNTIME_DIR
serial=${SERIAL:-}
if [ -z "$serial" ]; then
  port=${EMU_PORT:-5598}
  serial=emulator-$port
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
  trap '"$adb" -s $serial emu kill > /dev/null 2>&1; sleep 3; kill $emu 2>/dev/null; "$adb" kill-server > /dev/null 2>&1' EXIT
  # An emulator whose console port is above adb's scan range is not found by the server on its own: connect to it.
  sleep 20; "$adb" connect "localhost:$((port + 1))" > /dev/null 2>&1
  timeout 400 "$adb" -s "$serial" wait-for-device || { echo "no device"; exit 1; }
  i=0
  until [ "$("$adb" -s "$serial" shell getprop sys.boot_completed 2> /dev/null | tr -d '\r')" = "1" ]; do
    i=$((i + 1)); [ $i -gt 240 ] && { echo "boot timeout"; exit 1; }; sleep 2
  done
  # A fresh image keeps reconfiguring itself for a while after boot; wait it out so the activity is not recreated mid-run.
  sleep 60
fi
a() { "$adb" -s "$serial" "$@"; }
ui() { ADB=$adb python3 "$here/ui.py" "$serial" "$@"; }
fails=0
ok() { echo "PASS $1"; }
bad() { echo "FAIL $1"; fails=$((fails + 1)); }
log() { a logcat -d -v brief -s oneplatform:I | tr -d '\r' | sed -n 's/^[IWEF]\/oneplatform *([ 0-9]*): //p' | grep 'probe: push'; }
expect() { log | grep -q -- "$2" && ok "$1" || { bad "$1 (wanted: $2)"; log | tail -5 | sed 's/Fcm [^ ]*/Fcm <token>/'; }; }
shot() { a exec-out screencap -p > "$out/$1.png"; }
wait_log() { i=0; until log | grep -q -- "$1"; do i=$((i + 1)); [ $i -gt "${2:-30}" ] && return 1; sleep 1; done; }
activity=$PACKAGE/dev.oneplatform.OnePlatformActivity
start() { # args...
  a logcat -c
  a shell "am start -W -n $activity -e oneplatform.args '$*'" > /dev/null
  wait_log "push opened-service" 40 || bad "'$1 $2' did not start"
}
send() { # title body [k=v ...] : through the FCM HTTP API to the token the app printed
  $SEND "$token" "$@" | sed 's/id=[^ ]*/id=<id>/'
}
a shell input keyevent KEYCODE_WAKEUP; a shell wm dismiss-keyguard
a uninstall "$PACKAGE" > /dev/null 2>&1
a install -r -t "$APK" | tail -1
a shell pm list packages | grep -q com.google.android.gms && ok "Google Play services is installed" || bad "no Google Play services"

echo "== registration through Firebase"
a shell pm grant "$PACKAGE" android.permission.POST_NOTIFICATIONS > /dev/null 2>&1
start --push register "$GS_SENDER" "$GS_APP_ID" "$GS_API_KEY" "$GS_PROJECT"
sleep 20; shot register-screen
pid=$(a shell pidof "$PACKAGE" | tr -d '\r')
{ echo "app pid: $pid"; a logcat -d -v brief --pid="$pid" 2>&1 | cut -c1-240 | tail -80; echo "== crash buffer"; a logcat -b crash -d -v brief | cut -c1-240 | tail -30; echo "== top"; a shell dumpsys activity activities | grep -i -E 'mResumedActivity|topResumed' | head -3; } > "$out/register-log.txt"
i=0; until log | grep -qE "push (token|error|permission|FAILED)"; do i=$((i + 1)); [ $i -gt 90 ] && break; sleep 1; done
# The token is a credential for sending to this device only; the report keeps its length and first characters.
token=$(log | sed -n 's/.*push token Fcm //p' | head -1)
if [ -n "$token" ]; then ok "registration returned an FCM token (${#token} characters, starts ${token%"${token#????????}"})"; else bad "no token"; fi
echo "$token" > "$work/token"
[ -n "${STOP_AFTER_REGISTER:-}" ] && { cat "$out/register-log.txt"; exit 0; }
echo "== a notification message while the app is in front"
sleep 3
send Hello World room=blue
wait_log "push received" 30 || bad "foreground message not delivered"
expect "foreground message" "received id=0:.* title=Hello body=World silent=False badge=- data=room=blue"
echo "== a data-only message while the app is running"
send - - job=sync
sleep 5
expect "data-only message" "received id=.* title=- body=- silent=True badge=- data=job=sync"
shot foreground

echo "== a notification message while the app is away, then tapped"
a shell input keyevent KEYCODE_HOME; sleep 3; a logcat -c
send Away Tap room=red
sleep 6
a shell cmd statusbar expand-notifications; sleep 4; shot away-shade
log | grep -q "push received.*Away" && bad "an away notification was handed to the app instead of the shade" || ok "away notification is not delivered to the app"
ui wait "Tap" 15 > /dev/null && ok "notification is in the shade" || bad "notification not in the shade"
ui tapx "Tap" > /dev/null; sleep 4
expect "tap reaches the app" "opened .*data=.*room=red"
a shell cmd statusbar collapse

echo "== the process killed, then a notification and its tap"
a shell input keyevent KEYCODE_HOME; sleep 2
a shell am kill "$PACKAGE"; sleep 2
a shell pidof "$PACKAGE" > /dev/null 2>&1 && bad "the app is still running" || ok "the app process is gone"
a logcat -c
send Cold Start room=green
sleep 8
a shell cmd statusbar expand-notifications; sleep 3; shot cold-shade
ui wait "Start" 15 > /dev/null && ok "notification is in the shade" || bad "notification not in the shade"
ui tapx "Start" > /dev/null; sleep 6
a shell cmd statusbar collapse
expect "cold-start tap" "opened .*data=.*room=green"

echo "== a data-only message for a process that was killed"
a shell input keyevent KEYCODE_HOME; sleep 2
a shell am kill "$PACKAGE"; sleep 2
a logcat -c
send - - job=queued
sleep 8
a shell "am start -W -n $activity" > /dev/null
wait_log "push received" 30 || bad "queued message not delivered at the next start"
expect "queued data message" "received id=.* title=- body=- silent=True badge=- data=job=queued"

a logcat -d -v brief > "$out/logcat.txt"
grep -E 'Fatal signal|FATAL EXCEPTION' "$out/logcat.txt" > /dev/null && { bad "the app crashed"; grep -A3 'FATAL EXCEPTION' "$out/logcat.txt" | cut -c1-200 | head -8; }
[ $fails -eq 0 ] && echo "all ok" || { echo "$fails failed"; exit 1; }
