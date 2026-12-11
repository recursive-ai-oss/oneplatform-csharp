#!/bin/sh
# Drives the system file pickers and notifications on an emulator that is already running, through the probe's `--shell` runs:
# one file, several files, a type filter, cancel, save and read back, a folder listing, and a notification (permission refused, then
# allowed; tap the notification and its button). The pickers are the system's own DocumentsUI and are driven through uiautomator (ui.py).
# Without SERIAL it boots its own headless emulator in WORK (an AVD, adb keys and home all under it) and stops it at the end.
# Prints the "probe: shell" lines of each run and screenshots into $OUT; exits 1 when an expectation fails.
#   ANDROID_HOME  SDK with emulator, platform-tools, cmdline-tools and a system image   APK  the probe apk (from build-apk.sh)
#   SERIAL  an emulator that is already running (otherwise one is booted)   OUT  folder for captures   WORK  scratch folder
#   ONLY_PERSIST=1  run only the persisted-grant, reopen and forget cases
#   ONLY_NEW=1  skip the picker and notification cases and run the grant, cold-start, camera, position and biometric ones
set -u
here=$(cd "$(dirname "$0")" && pwd)
: "${ANDROID_HOME:?set ANDROID_HOME}"
: "${APK:?set APK}"
out=${OUT:-$PWD/shell-check}
adb=${ADB:-$ANDROID_HOME/platform-tools/adb}
work=${WORK:-$PWD/shell-check-work}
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
back_out() { # presses Back until the run reports (Back first goes up a folder, then closes the picker)
  i=0; until log | grep -q "shell done $1"; do i=$((i + 1)); [ $i -gt 8 ] && return 1; a shell input keyevent KEYCODE_BACK; sleep 1.5; done
}
goto() { # drawer root, then the folder path under Documents
  ui wait "Show roots" 30 && ui tap "Show roots" > /dev/null; sleep 1
  ui tapx sdk_gphone64_x86_64 > /dev/null; sleep 2
  ui tapx Documents > /dev/null; sleep 2
  for d in "$@"; do ui tapx "$d" > /dev/null; sleep 2; done
}

a shell input keyevent KEYCODE_WAKEUP; a shell wm dismiss-keyguard
a uninstall dev.oneplatform.probe > /dev/null 2>&1
a install -r -t "$APK" | tail -1
a shell mkdir -p /sdcard/Documents/oneplatform/pickme
for f in a.txt b.txt pic.png pickme/x.txt pickme/y.txt; do
  printf 'hello %s\n' "${f##*/}" | a shell "cat > /sdcard/Documents/oneplatform/$f"
done
a shell rm -f /sdcard/Documents/oneplatform/oneplatform-saved.txt

if [ -z "${ONLY_NEW:-}" ] && [ -z "${ONLY_PERSIST:-}" ]; then
echo "== one file"
start open; goto oneplatform; shot open-picker; ui tapx a.txt > /dev/null
wait_log "shell done open" || bad "open did not finish"
expect "name, size, type" "name=a.txt length=12 type=text/plain folder=False"
expect "content read, seekable" "head a.txt 12 bytes seekable=True"

echo "== several files"
start openmany; goto oneplatform
P=$(ui dump | grep "text='a.txt'" | sed 's/^(\([0-9]*\), \([0-9]*\),.*/\1 \2/'); set -- $P
a shell input swipe $(($1 + 50)) $(($2 + 20)) $(($1 + 50)) $(($2 + 20)) 900; sleep 1
ui tapx b.txt > /dev/null; sleep 1; shot openmany-selected; ui tapx Select > /dev/null
wait_log "shell done openmany" || bad "openmany did not finish"
expect "two files" "result cancelled=False count=2"
expect "first of two" "head a.txt"
expect "second of two" "head b.txt"

echo "== type filter (*.png, image/*)"
start openimage; goto oneplatform; shot openimage-picker
ui has "a.txt" && ui has "pic.png" && bad "filter left a.txt selectable" || ok "text files are greyed or hidden"
back_out openimage || bad "openimage did not close"

echo "== cancel"
start open; goto oneplatform; back_out open || bad "cancel did not finish"
expect "cancelled" "result cancelled=True count=0"

echo "== save and read back"
start save; goto oneplatform; shot save-picker; ui tapx SAVE > /dev/null
wait_log "shell done save" || bad "save did not finish"
expect "readback" "readback saved by the probe"
[ "$(a shell cat /sdcard/Documents/oneplatform/oneplatform-saved.txt | tr -d '\r')" = "saved by the probe" ] && ok "file on the device has the text" || bad "file on the device"

echo "== folder"
start folder; ui wait "Use this folder" 30 > /dev/null; ui tapx oneplatform > /dev/null; sleep 2; ui tapx pickme > /dev/null; sleep 2; shot folder-picker; ui tap "Use this folder" > /dev/null; sleep 2; shot folder-confirm; ui tapx Allow > /dev/null
wait_log "shell done folder" || bad "folder did not finish"
expect "folder" "folder=True"
expect "entry x" "entry name=x.txt length=12"
expect "entry y" "entry name=y.txt length=12"

echo "== notification: permission refused"
a uninstall dev.oneplatform.probe > /dev/null 2>&1; a install -r -t "$APK" | tail -1
start notify; ui wait "notifications" 20 > /dev/null; shot notify-prompt; ui tapx "Don’t allow" > /dev/null || ui tapx "Don't allow" > /dev/null
wait_log "notification denied" 20 || bad "no typed denial"
expect "denied is typed" "notification denied Denied"

echo "== notification: allowed, tapped, button"
a uninstall dev.oneplatform.probe > /dev/null 2>&1; a install -r -t "$APK" | tail -1
start notify; ui wait "notifications" 20 > /dev/null; ui tapx Allow > /dev/null
wait_log "notification shown probe-1" 20 || bad "notification not shown"
a shell cmd statusbar expand-notifications; sleep 2; shot notify-shade
ui tap "Tap me or a button" > /dev/null; sleep 3
expect "tap reaches the app" "action probe-1 open"
a shell cmd statusbar collapse
start notify probe-2
wait_log "notification shown probe-2" 20
a shell cmd statusbar expand-notifications; sleep 2; ui tapx Reply > /dev/null; sleep 3
expect "button reaches the app" "action probe-2 reply"
a shell cmd statusbar collapse

fi

echo "== persisted grant, and ForgetAsync gives it back"
# The grant shows in the activity manager's permission table (a UriPermission line naming the probe as target) while it is held; the probe prints the address it was given.
grants() { a shell dumpsys activity permissions 2>/dev/null | grep -c 'targetPkg=dev.oneplatform.probe'; }
a uninstall dev.oneplatform.probe > /dev/null 2>&1; a install -r -t "$APK" | tail -1
start persist; goto oneplatform; ui tapx a.txt > /dev/null
wait_log "persisted uri=" 20 || bad "persist did not finish"
a shell am force-stop dev.oneplatform.probe; sleep 2
{ a shell dumpsys uri_grants; a shell dumpsys activity permissions; } > "$out/grants-after-restart.txt" 2>&1
[ "$(grants)" -ge 1 ] && ok "the grant outlives the process" || bad "no persisted grant after a restart"
start forget; goto oneplatform; ui tapx a.txt > /dev/null
wait_log "forgot a.txt" 20 || bad "forget did not finish"
a shell am force-stop dev.oneplatform.probe; sleep 2
[ "$(grants)" -eq 0 ] && ok "ForgetAsync gave the grant back" || bad "the grant is still held after ForgetAsync"

echo "== reopen a persisted item by its saved address after a restart"
a uninstall dev.oneplatform.probe > /dev/null 2>&1; a install -r -t "$APK" | tail -1
start persist; goto oneplatform; ui tapx a.txt > /dev/null
wait_log "persisted uri=.*address=saved" 20 || bad "persist gave no address"
a shell am force-stop dev.oneplatform.probe; sleep 2
start reopen; wait_log "shell done reopen" 20 || bad "reopen did not finish"
expect "the saved address reopens and reads the item" "reopened name=a.txt length=12 type=text/plain text=hello a.txt again=yes"
start listpersisted; wait_log "shell done listpersisted" 20 || bad "list did not finish"
expect "the list holds the grant" "persisted count=1"
expect "the list item carries its address" "persisted item name=a.txt address=saved"
start forgetaddr; wait_log "forgot address" 20 || bad "forget by address did not finish"
[ "$(grants)" -eq 0 ] && ok "ForgetAsync(address) gave the grant back" || bad "the grant is still held after ForgetAsync(address)"
start reopen; wait_log "shell done reopen" 20 || bad "reopen did not finish"
expect "a forgotten grant is Revoked" "reopen failed Revoked"
start listpersisted; wait_log "shell done listpersisted" 20
expect "nothing is listed after forgetting" "persisted count=0"
echo "== a persisted item whose file was deleted"
printf 'hello gone.txt\n' | a shell "cat > /sdcard/Documents/oneplatform/gone.txt"
start persist; goto oneplatform; ui tapx gone.txt > /dev/null
wait_log "persisted uri=.*address=saved" 20 || bad "persist gave no address"
a shell am force-stop dev.oneplatform.probe; a shell rm -f /sdcard/Documents/oneplatform/gone.txt; sleep 2
start reopen; wait_log "shell done reopen" 20 || bad "reopen did not finish"
expect "a deleted file is NotFound" "reopen failed NotFound"
start forgetaddr; wait_log "forgot address" 20

if [ -n "${ONLY_PERSIST:-}" ]; then
  a logcat -d -v brief > "$out/logcat.txt"
  grep -E 'Fatal signal' "$out/logcat.txt" && bad "the app crashed"
  [ $fails -eq 0 ] && echo "all ok" || { echo "$fails failed"; exit 1; }
  exit 0
fi

echo "== notification tapped after the process died (cold start)"
a uninstall dev.oneplatform.probe > /dev/null 2>&1; a install -r -t "$APK" | tail -1
start notify probe-3; ui wait "notifications" 20 > /dev/null; ui tapx Allow > /dev/null
wait_log "notification shown probe-3" 20 || bad "notification not shown"
a shell input keyevent KEYCODE_HOME; sleep 2
a shell am kill dev.oneplatform.probe; sleep 2
a logcat -c
a shell cmd statusbar expand-notifications; sleep 2; ui tap "Tap me or a button" > /dev/null; sleep 6
expect "a tap that starts the app is delivered" "action probe-3 open"
a shell cmd statusbar collapse

echo "== camera: permission refused"
a uninstall dev.oneplatform.probe > /dev/null 2>&1; a install -r -t "$APK" | tail -1
start capture; ui wait "take pictures" 20 > /dev/null; shot capture-prompt; ui tapid permission_deny_button > /dev/null
wait_log "shell done capture" 20 || bad "capture did not finish"
expect "a refused camera is typed" "capture denied Camera Denied"

echo "== camera: photo (the emulator's virtual scene)"
a uninstall dev.oneplatform.probe > /dev/null 2>&1; a install -r -t "$APK" | tail -1
start capture; ui wait "take pictures" 20 > /dev/null; ui tapid permission_allow_foreground_only_button > /dev/null
ui wait Shutter 40 > /dev/null; sleep 6; shot capture-camera; ui tapid shutter_button > /dev/null; sleep 4; shot capture-review; ui tapid done_button > /dev/null
wait_log "shell done capture" 30 || bad "capture did not finish"
expect "a photo with name, size and type" "capture name=capture-.*length=[1-9][0-9]* type=image/jpeg head=FFD8FF"
[ -z "$(a shell ls /sdcard/Pictures/OnePlatform 2> /dev/null | tr -d '\r')" ] && ok "the picture is deleted when the item is disposed" || bad "the picture is still in the library"

echo "== position: refused, then simulated fixes"
emu() { HOME=${EMU_HOME:-$HOME} "$adb" -s "$serial" emu "$@"; }
a uninstall dev.oneplatform.probe > /dev/null 2>&1; a install -r -t "$APK" | tail -1
start locate; ui wait "location" 20 > /dev/null; shot location-prompt; ui tapid permission_deny_button > /dev/null
wait_log "shell done locate" 20 || bad "locate did not finish"
expect "a refused location is typed" "location denied Denied"
a uninstall dev.oneplatform.probe > /dev/null 2>&1; a install -r -t "$APK" | tail -1
emu geo fix 13.4050 52.5200 34 > /dev/null
start locate; ui wait "location" 20 > /dev/null; ui tapid permission_allow_foreground_only_button > /dev/null; sleep 2
emu geo fix 13.4060 52.5210 40 > /dev/null
wait_log "shell done locate" 30 || bad "locate did not finish"
expect "the simulated position" "position lat=52.521 lon=13.406 acc=5 alt=40"
start watch; sleep 3; emu geo fix 2.3600 48.8600 36 > /dev/null; sleep 5
expect "a watch follows the next fix" "watch lat=48.86 lon=2.36"

echo "== confirm it's you"
start biostatus; sleep 4
expect "no fingerprint enrolled" "bio can=NotEnrolled"
a shell locksettings set-pin 1234 > /dev/null
a shell am start -a android.settings.FINGERPRINT_ENROLL > /dev/null; sleep 4
a shell input text 1234; a shell input keyevent 66; sleep 3
ui tap More > /dev/null; sleep 2; ui tap "I AGREE" > /dev/null; sleep 3
for i in 1 2 3 4 5 6 7 8 9 10 11 12 13 14; do emu finger touch 1 > /dev/null; sleep 1; done
sleep 2; ui tap DONE > /dev/null
start bio; sleep 4; ui has "Touch the fingerprint sensor" && ok "the prompt shows the reason" || bad "no biometric prompt"
emu finger touch 1 > /dev/null; sleep 3
expect "the enrolled finger confirms" "bio result=Success"
start bio; sleep 4
for i in 1 2 3 4 5 6 7 8 9 10; do emu finger touch 9 > /dev/null; sleep 2; done
expect "wrong fingers lock the sensor" "bio result=LockedOut"
a shell locksettings clear --old 1234 > /dev/null 2>&1

a logcat -d -v brief > "$out/logcat.txt"
grep -E 'Fatal signal' "$out/logcat.txt" && bad "the app crashed"
[ $fails -eq 0 ] && echo "all ok" || { echo "$fails failed"; exit 1; }
