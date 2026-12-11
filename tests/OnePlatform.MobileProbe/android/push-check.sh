#!/bin/sh
# Push on an emulator with Google Play services, through the probe's `--push` runs: the registration request (a token, or the typed error
# Play services answers), no sender id configured, and messages broadcast the way Play services delivers them (the receiver's broadcast
# with the message as extras): in front, away (a notification in the shade), tapped, tapped from a cold start, and a data-only message
# for an app that was not running.
# Without SERIAL it boots its own headless emulator in WORK (an AVD, adb keys and home all under it) and stops it at the end.
# Prints the "probe: push" lines of each run and screenshots into $OUT; exits 1 when an expectation fails.
#   ANDROID_HOME  SDK with emulator, platform-tools, cmdline-tools and a system image   APK  the probe apk (from build-apk.sh)
#   SERIAL  an emulator that is already running (otherwise one is booted)   OUT  folder for captures   WORK  scratch folder
set -u
here=$(cd "$(dirname "$0")" && pwd)
: "${ANDROID_HOME:?set ANDROID_HOME}"
: "${APK:?set APK}"
out=${OUT:-$PWD/push-check}
adb=${ADB:-$ANDROID_HOME/platform-tools/adb}
work=${WORK:-$PWD/push-check-work}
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
  timeout 300 "$adb" -s "$serial" wait-for-device || { echo "no device"; exit 1; }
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
expect() { log | grep -q -- "$2" && ok "$1" || { bad "$1 (wanted: $2)"; log | tail -5; }; }
shot() { a exec-out screencap -p > "$out/$1.png"; }
wait_log() { i=0; until log | grep -q -- "$1"; do i=$((i + 1)); [ $i -gt "${2:-30}" ] && return 1; sleep 1; done; }
start() { # args...
  a shell am force-stop dev.oneplatform.probe; a logcat -c
  a shell "am start -W -n dev.oneplatform.probe/dev.oneplatform.OnePlatformActivity -e oneplatform.args '$*'" > /dev/null
  wait_log "push opened-service" 40 || bad "'$*' did not start"
}
send() { # extras... : a message as Play services broadcasts it
  a shell "am broadcast -a com.google.android.c2dm.intent.RECEIVE -n dev.oneplatform.probe/dev.oneplatform.OnePlatformPushReceiver --es from 123456789012 $*" | tr -d '\r' | tail -1
}
a shell input keyevent KEYCODE_WAKEUP; a shell wm dismiss-keyguard
a uninstall dev.oneplatform.probe > /dev/null 2>&1
a install -r -t "$APK" | tail -1
a shell pm list packages | grep -q com.google.android.gms && ok "Google Play services is installed" || bad "no Google Play services"

echo "== registration with no sender id"
start --push register none
wait_log "push error NotConfigured" 20 || bad "no typed NotConfigured"
expect "typed NotConfigured" "push error NotConfigured"

echo "== registration with a sender id"
start --push register 123456789012
ui wait "notifications" 20 > /dev/null && { shot register-prompt; ui tapx Allow > /dev/null; }
i=0; until log | grep -qE "push (token|error|permission)"; do i=$((i + 1)); [ $i -gt 90 ] && break; sleep 1; done
log | grep -E "push (token|error|permission|FAILED)" | tee "$out/register.txt"
log | grep -qE "push (token Fcm|error)" && ok "registration answered with a token or a typed error" || bad "registration did not answer"
a logcat -d -v brief | grep -iE 'c2dm|gcm|GmsCore|FirebaseInstanceId' | tail -20 > "$out/register-gms-log.txt"

echo "== a message while the app is in front"
start --push listen
send --es gcm.notification.title Hello --es gcm.notification.body World --es room blue --es google.message_id m1 > /dev/null
wait_log "push received" 10 || bad "foreground message not delivered"
expect "foreground message" "received id=m1 title=Hello body=World silent=False badge=- data=room=blue"
send --es job sync > /dev/null; sleep 2
expect "data-only message" "received id=- title=- body=- silent=True badge=- data=job=sync"

echo "== a notification message while the app is away, then tapped"
a shell input keyevent KEYCODE_HOME; sleep 2; a logcat -c
send --es gcm.notification.title Away --es gcm.notification.body Tap --es room red --es google.message_id m2 > /dev/null; sleep 2
a shell cmd statusbar expand-notifications; sleep 4; shot away-shade
log | grep -q "push received.*Away" && bad "an away notification was handed to the app instead of the shade" || ok "away notification is not delivered to the app"
ui wait "Tap" 15 > /dev/null; ui tapx "Tap" > /dev/null; sleep 3
expect "tap reaches the app" "opened id=m2 title=Away body=Tap silent=False badge=- data=room=red"
a shell cmd statusbar collapse

echo "== cold start from a tapped notification"
a shell am force-stop dev.oneplatform.probe; a logcat -c
send --es gcm.notification.title Cold --es gcm.notification.body Start --es google.message_id m3 > /dev/null; sleep 3
a shell cmd statusbar expand-notifications; sleep 2; shot cold-shade
ui wait "Start" 15 > /dev/null; ui tapx "Start" > /dev/null; sleep 6
a shell cmd statusbar collapse
expect "cold-start tap" "opened id=m3 title=Cold body=Start"

echo "== a data-only message for an app that is not running"
a shell am force-stop dev.oneplatform.probe; a logcat -c
send --es job queued > /dev/null; sleep 2
a shell "am start -W -n dev.oneplatform.probe/dev.oneplatform.OnePlatformActivity" > /dev/null
wait_log "push received" 30 || bad "queued message not delivered at the next start"
expect "queued data message" "received id=- title=- body=- silent=True badge=- data=job=queued"

a logcat -d -v brief > "$out/logcat.txt"
grep -E 'Fatal signal|FATAL EXCEPTION' "$out/logcat.txt" && bad "the app crashed"
[ $fails -eq 0 ] && echo "all ok" || { echo "$fails failed"; exit 1; }
