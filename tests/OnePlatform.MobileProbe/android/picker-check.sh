#!/bin/sh
# Drives the form pickers on an emulator through the probe's `--shell date|time|datetime|month|week|option|optionsmany|color` runs: each
# dialog is opened, a value is chosen through uiautomator (ui.py) and the probe's reported answer is read back; every picker is also
# backed out of (Cancel) and must answer cancelled. The dialogs are the framework's own (DatePickerDialog, TimePickerDialog, AlertDialog)
# and the colour dialog of the package's activity. Without SERIAL it boots its own headless emulator in WORK, as shell-check.sh does.
# Prints the "probe: shell" lines of each run and screenshots into $OUT; exits 1 when an expectation fails.
#   ANDROID_HOME  SDK with emulator, platform-tools, cmdline-tools and a system image   APK  the probe apk (from build-apk.sh)
#   SERIAL  an emulator that is already running   OUT  folder for captures   WORK  scratch folder
set -u
here=$(cd "$(dirname "$0")" && pwd)
: "${ANDROID_HOME:?set ANDROID_HOME}"
: "${APK:?set APK}"
out=${OUT:-$PWD/picker-check}
adb=${ADB:-$ANDROID_HOME/platform-tools/adb}
work=${WORK:-$PWD/picker-check-work}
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
log() { a logcat -d -v brief -s oneplatform:I | tr -d '\r' | sed -n 's/^[IWEF]\/oneplatform *([ 0-9]*): //p' | grep 'probe: shell'; }
expect() { log | grep -q -- "$2" && ok "$1" || { bad "$1 (wanted: $2)"; log | tail -5; }; }
shot() { a exec-out screencap -p > "$out/$1.png"; }
wait_log() { i=0; until log | grep -q -- "$1"; do i=$((i + 1)); [ $i -gt "${2:-30}" ] && return 1; sleep 1; done; }
start() { # mode [id]
  a shell am force-stop dev.oneplatform.probe; a logcat -c
  a shell "am start -W -n dev.oneplatform.probe/dev.oneplatform.OnePlatformActivity -e oneplatform.args '--shell $1 ${2:-probe-1}'" > /dev/null
  wait_log "shell started" 40 || bad "$1 did not start"
}


a shell input keyevent KEYCODE_WAKEUP; a shell wm dismiss-keyguard
a uninstall dev.oneplatform.probe > /dev/null 2>&1
a install -r -t "$APK" | tail -1
a shell settings put global window_animation_scale 0; a shell settings put global transition_animation_scale 0; a shell settings put global animator_duration_scale 0

echo "== date: choose the 20th, OK"
start date; ui wait "OK" 30 > /dev/null; shot date-open
ui tap "20 March 2026" > /dev/null; sleep 1; shot date-chosen; ui tapx OK > /dev/null
wait_log "shell done date" || bad "date did not finish"
expect "the chosen day with the initial time of day" "pick Date value=2026-03-20 14:30:00"

echo "== date: a day past the limit is not offered, Cancel answers cancelled"
start date; ui wait "OK" 30 > /dev/null
ui has "1 April 2026" && bad "a day after Max can be chosen" || ok "days after Max are not offered"
ui tapx Cancel > /dev/null
wait_log "shell done date" || bad "date cancel did not finish"
expect "cancel gives null" "pick Date cancelled"

echo "== date: the back key cancels"
start date; ui wait "OK" 30 > /dev/null; a shell input keyevent KEYCODE_BACK
wait_log "shell done date" || bad "date back did not finish"
expect "back gives null" "pick Date cancelled"

echo "== time"
start time; ui wait "OK" 30 > /dev/null; shot time-open
ui tapx OK > /dev/null
wait_log "shell done time" || bad "time did not finish"
expect "the initial time comes back" "pick Time value=2026-03-15 14:30:00"
start time; ui wait "OK" 30 > /dev/null; ui tapx 3 > /dev/null; sleep 1; shot time-hour; ui tapx 45 > /dev/null; sleep 1; shot time-minute; ui tapx OK > /dev/null
wait_log "shell done time" || bad "time (changed) did not finish"
expect "a chosen time (3 o'clock hour, 45 minutes, still PM)" "pick Time value=2026-03-15 15:45:00"
start time; ui wait "OK" 30 > /dev/null; ui tapx AM > /dev/null; ui tapx OK > /dev/null
wait_log "shell done time" || bad "time (AM) did not finish"
expect "AM moves the hour back twelve" "pick Time value=2026-03-15 02:30:00"
start time; ui wait "OK" 30 > /dev/null; ui tapx Cancel > /dev/null
wait_log "shell done time" || bad "time cancel did not finish"
expect "time cancel" "pick Time cancelled"

echo "== date and time"
start datetime; ui wait "OK" 30 > /dev/null; ui tap "10 March 2026" > /dev/null; ui tapx OK > /dev/null; sleep 2; shot datetime-time
ui tapx OK > /dev/null
wait_log "shell done datetime" || bad "datetime did not finish"
expect "day then time" "pick DateTime value=2026-03-10 14:30:00"
start datetime; ui wait "OK" 30 > /dev/null; ui tapx OK > /dev/null; sleep 2; ui tapx Cancel > /dev/null
wait_log "shell done datetime" || bad "datetime cancel did not finish"
expect "backing out of the time ends the pick" "pick DateTime cancelled"

echo "== month and week"
start month; ui wait "OK" 30 > /dev/null; ui tap "20 March 2026" > /dev/null; ui tapx OK > /dev/null
wait_log "shell done month" || bad "month did not finish"
expect "first of the month" "pick Month value=2026-03-01 00:00:00"
start week; ui wait "OK" 30 > /dev/null; ui tap "20 March 2026" > /dev/null; ui tapx OK > /dev/null
wait_log "shell done week" || bad "week did not finish"
expect "the Monday of that week" "pick Week value=2026-03-16 00:00:00"

echo "== one choice from a list"
start option; ui wait "Apple" 30 > /dev/null; shot option-open
ui tapx Pear > /dev/null; sleep 1; ui has "Apple" && ok "a disabled item does not answer" || bad "a disabled item closed the dialog"
ui tapx Kale > /dev/null
wait_log "shell done option" || bad "option did not finish"
expect "the tapped item's index" "pick options indexes=3"
start option; ui wait "Apple" 30 > /dev/null; ui tapx Cancel > /dev/null
wait_log "shell done option" || bad "option cancel did not finish"
expect "option cancel" "pick options cancelled"
start option; ui wait "Apple" 30 > /dev/null; a shell input keyevent KEYCODE_BACK
wait_log "shell done option" || bad "option back did not finish"
expect "option back" "pick options cancelled"

echo "== several choices from a list"
start optionsmany; ui wait "Apple" 30 > /dev/null
ui tapx Kale > /dev/null; ui tapx Plum > /dev/null; ui tapx Cherry > /dev/null; shot optionsmany-chosen; ui tapx OK > /dev/null
wait_log "shell done optionsmany" || bad "optionsmany did not finish"
expect "start item kept, two added, the disabled one refused" "pick options indexes=0,3,5"
start optionsmany; ui wait "Apple" 30 > /dev/null; ui tapx Apple > /dev/null; ui tapx OK > /dev/null
wait_log "shell done optionsmany" || bad "optionsmany none did not finish"
expect "an empty choice is not a cancel" "pick options indexes=$"
start optionsmany; ui wait "Apple" 30 > /dev/null; ui tapx Cancel > /dev/null
wait_log "shell done optionsmany" || bad "optionsmany cancel did not finish"
expect "optionsmany cancel" "pick options cancelled"

echo "== colour"
start color; ui wait "Green" 30 > /dev/null; shot color-open
ui tapx OK > /dev/null
wait_log "shell done color" || bad "color did not finish"
expect "the initial colour comes back" "pick color value=#FF0000"
start color; ui wait "Green" 30 > /dev/null; ui tapx Green > /dev/null; sleep 1; shot color-green; ui tapx OK > /dev/null
wait_log "shell done color" || bad "color (changed) did not finish"
expect "a slider moved to the middle" "pick color value=#FF[78][0-9A-F]00"
start color; ui wait "Green" 30 > /dev/null; ui tapx Cancel > /dev/null
wait_log "shell done color" || bad "color cancel did not finish"
expect "color cancel" "pick color cancelled"

a logcat -d -v brief > "$out/logcat.txt"
grep -E 'Fatal signal' "$out/logcat.txt" && bad "the app crashed"
[ $fails -eq 0 ] && echo "all ok" || { echo "$fails failed"; exit 1; }
