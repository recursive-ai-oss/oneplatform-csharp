#!/bin/sh
# Drives the probe on an emulator the way a person would: launch from the launcher intent, tap, swipe, type, rotate, send the app away and
# bring it back, pinch with two fingers; reads what the app logged ("probe:" lines in logcat) and takes screenshots.
#   ANDROID_HOME  SDK        APK  the probe APK        OUT  folder for screenshots, logs and results.txt
#   SERIAL        emulator serial (default emulator-5594)
# Prints PASS or FAIL per check; exits 1 if any failed.
ANDROID_HOME=${ANDROID_HOME:?set ANDROID_HOME}
APK=${APK:?set APK}
OUT=${OUT:-$PWD/captures}
serial=${SERIAL:-emulator-5594}
pkg=dev.oneplatform.probe
act=$pkg/dev.oneplatform.OnePlatformActivity
mkdir -p "$OUT"
: > "$OUT/results.txt"
failed=0

# Every adb call has a time limit, so a stalled emulator fails the run with a message instead of hanging it.
adb() { timeout 60 "$ANDROID_HOME/platform-tools/adb" -s "$serial" "$@" || { echo "adb $* failed or timed out" >> "$OUT/stalls.txt"; return 1; }; }
log() { adb logcat -d -v brief -s oneplatform:I | tr -d '\r' | sed -n 's/^[IWEF]\/oneplatform *([ 0-9]*): //p'; }
shot() { adb exec-out screencap -p > "$OUT/$1.png"; }
say() { echo "$*" | tee -a "$OUT/results.txt"; }
check() { # name, command that succeeds when the check holds
  name=$1; shift
  if "$@"; then say "PASS $name"; else say "FAIL $name"; failed=1; fi
}
has() { log | grep -q -- "$1"; }
waitfor() { # pattern seconds
  i=0
  while [ $i -lt "$2" ]; do has "$1" && return 0; sleep 1; i=$((i + 1)); done
  return 1
}
center() { log | grep 'probe: layout' | tail -1 | tr ' ' '\n' | sed -n "s/^$1=//p" | tr ',' ' '; }
tap() { set -- $(center "$1"); adb shell input tap "$1" "$2"; }
count() { log | grep -c -- "$1"; }
ticks() { adb shell cat /proc/"$(adb shell pidof $pkg | tr -d '\r')"/stat | awk '{print $14 + $15}'; }

adb shell logcat -c
adb uninstall $pkg >/dev/null 2>&1 || true
adb install -r -t "$APK" > "$OUT/install.txt" 2>&1
check "installed" grep -q Success "$OUT/install.txt"
# The first time an app goes full screen the system shows a "Viewing full screen" explainer that takes focus; mark it as seen.
adb shell settings put secure immersive_mode_confirmations confirmed >/dev/null 2>&1 || true
adb shell input keyevent KEYCODE_WAKEUP
adb shell wm dismiss-keyguard >/dev/null 2>&1
adb shell am start -W -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n "$act" > "$OUT/start.txt" 2>&1
check "launcher activity starts" waitfor 'probe: started backend=Android' 40
log | grep 'probe: started' | tail -1 | tee -a "$OUT/results.txt"
check "first frame is presented" waitfor 'probe: frame 1 ' 20
sleep 5
shot 01-launched

# ---- touch: a tap on a button is a down and an up of the primary finger, typed as touch ----
adb shell input tap 500 1000
sleep 2
log | grep -E 'TouchDown|TouchUp' | tail -2 | tee -a "$OUT/results.txt"
check "tap down is a primary touch" has 'TouchDown id=0 Touch primary=True'
check "tap up is a touch up" has 'TouchUp id=0 Touch primary=True'

# ---- swipe ----
adb shell input swipe 200 1200 800 1200 300
sleep 1
check "swipe gives moves" sh -c "[ $(count 'TouchMove') -ge 2 ]"

# ---- soft keyboard: tap the EMAIL button, the keyboard shows, its height arrives, content moves ----
tap EMAIL
check "keyboard height is reported" waitfor 'KeyboardChanged height=[1-9]' 10
sleep 1
adb shell dumpsys input_method | grep -E 'mInputShown|mServedView|isInputShown' | head -5 | tee -a "$OUT/results.txt"
check "system says the keyboard is shown" sh -c "$ANDROID_HOME/platform-tools/adb -s $serial shell dumpsys input_method | grep -q 'mInputShown=true'"
shot 02-keyboard-email
adb shell input text hello
sleep 1
check "typed text arrives as text input" has 'TextInput "h"'
adb shell input keyevent KEYCODE_DEL
sleep 1
check "backspace arrives as a key" has 'KeyDown Backspace'
shot 03-typed
adb shell input keyevent KEYCODE_ENTER
sleep 1
check "enter arrives as a key" has 'KeyDown Enter'

# ---- keyboard options: the NUMBER layout, then hide ----
tap NUMBER
sleep 2
shot 04-keyboard-number
adb shell dumpsys input_method | grep -E 'inputType|imeOptions' | head -3 | tee -a "$OUT/results.txt"
tap HIDE
check "keyboard goes away and height returns to zero" waitfor 'KeyboardChanged height=0' 10
shot 05-keyboard-hidden

# ---- system bars: hide them and the safe area follows, show them and it comes back ----
tap BARS
sleep 2
shot 05b-bars-hidden
# Hidden bars take the status and navigation insets with them; a display cut-out (the emulator has one) legitimately stays at the top.
hidden_insets_dropped() { log | grep SafeAreaChanged | tail -1 | grep -q ' b=0$'; }
check "hidden bars: the bottom inset is gone" hidden_insets_dropped
tap BARS
sleep 2
inset_top_positive() { log | grep SafeAreaChanged | tail -1 | grep -q -v " t=0 "; }
check "shown bars: safe area top is above 0" inset_top_positive
shot 05c-bars-shown

# ---- composition: a field that corrects as you type, real key events through the keyboard ----
tap AUTO
waitfor 'KeyboardChanged height=[1-9]' 10
adb shell input keyevent KEYCODE_H KEYCODE_E KEYCODE_L KEYCODE_L KEYCODE_O
sleep 2
log | grep -E 'TextComposition|TextInput' | tail -6 | tee -a "$OUT/results.txt"
shot 05d-composition
say "composition events: $(count 'TextComposition')"
tap HIDE
sleep 1

# ---- Back dismisses the keyboard and a second activation brings it back ----
tap TEXT
check "keyboard shows for the text field" waitfor 'KeyboardChanged height=[1-9]' 10
sleep 2
zeros=$(count 'KeyboardChanged height=0')
adb shell input keyevent KEYCODE_BACK
sleep 2
check "Back dismisses the keyboard" sh -c "[ $(count 'KeyboardChanged height=0') -gt $zeros ]"
shot 05e-back-dismissed
shows=$(count 'KeyboardChanged height=[1-9]')
tap TEXT
sleep 3
check "activating the field again shows the keyboard" sh -c "[ $(count 'KeyboardChanged height=[1-9]') -gt $shows ]"
tap HIDE
sleep 2

# ---- clipboard, address, share ----
tap COPY
sleep 1
tap PASTE
sleep 1
check "clipboard round trip" has 'clipboard=oneplatform probe'
shot 06-clipboard

# ---- the floating text menu: an ActionMode over a rectangle, an item picked by a tap ----
tap MENU
check "floating text menu is shown" waitfor 'probe: text menu OK' 10
sleep 2
shot 06b-text-menu
adb shell uiautomator dump /sdcard/menu.xml >/dev/null 2>&1
adb pull /sdcard/menu.xml "$OUT/menu.xml" >/dev/null 2>&1
# The menu's items are views with text; tap the centre of "Copy" (or the overflow when the window is narrow).
center_of() { python3 - "$OUT/menu.xml" "$1" <<'PY'
import re, sys
text = open(sys.argv[1], encoding="utf-8").read()
for m in re.finditer(r'<node[^>]*text="([^"]*)"[^>]*bounds="\[(\d+),(\d+)\]\[(\d+),(\d+)\]"', text):
    if m.group(1) == sys.argv[2]:
        x1, y1, x2, y2 = map(int, m.groups()[1:])
        print((x1 + x2) // 2, (y1 + y2) // 2)
        break
PY
}
copy_at=$(center_of Copy)
say "Copy item at: $copy_at"
check "the menu lists Copy" test -n "$copy_at"
adb shell input tap $copy_at
sleep 1
check "the pick reaches the app" waitfor 'probe: textmenu chosen Copy' 10
tap MENU
sleep 2
adb shell input keyevent KEYCODE_BACK
check "closing the menu reports a dismissal" waitfor 'probe: textmenu dismissed' 10
tap SHARE
sleep 2
check "share sheet opens" sh -c "$ANDROID_HOME/platform-tools/adb -s $serial shell dumpsys activity activities | grep -q -i 'chooser\|ResolverActivity'"
shot 07-share
adb shell input keyevent KEYCODE_BACK
sleep 1
tap URL
sleep 3
check "address opens in another app" sh -c "$ANDROID_HOME/platform-tools/adb -s $serial shell dumpsys activity activities | grep -i 'topResumedActivity' | grep -v -q $pkg"
shot 08-url
adb shell input keyevent KEYCODE_BACK
sleep 2
adb shell am start -n "$act" >/dev/null 2>&1
sleep 2

# ---- back ----
before=$(count 'BackRequested')
adb shell input keyevent KEYCODE_BACK
sleep 1
check "back arrives as a request and the app stays" sh -c "[ $(count 'BackRequested') -gt $before ] && $ANDROID_HOME/platform-tools/adb -s $serial shell pidof $pkg >/dev/null"

# ---- lifecycle: home, then back to the app ----
adb shell input keyevent KEYCODE_HOME
sleep 3
check "pause arrives" has 'AppLifecycle Paused'
check "surface is lost" has 'SurfaceLost'
frames=$(count 'probe: frame')
sleep 5
check "no frames are drawn in the background" sh -c "[ $(count 'probe: frame') -eq $frames ]"
adb shell am start -n "$act" >/dev/null 2>&1
sleep 3
check "resume arrives" has 'AppLifecycle Resumed'
check "surface is created again and the picture is back" waitfor 'SurfaceCreated #2' 10
shot 09-resumed

# ---- rotation ----
adb shell settings put system accelerometer_rotation 0
adb shell settings put system user_rotation 1
check "rotation reports the orientation" waitfor 'OrientationChanged Landscape' 10
sleep 2
check "rotation resizes the window" has 'WindowResized 2400x1080'
shot 10-landscape
adb shell settings put system user_rotation 0
sleep 3
check "rotating back resizes again" has 'WindowResized 1080x2400'
shot 11-portrait
last_keyboard() { log | grep KeyboardChanged | tail -1 | grep -q 'height=0'; }
check "no stale keyboard height after rotating back" last_keyboard

# ---- two fingers ----
dev=$(adb shell getevent -p 2>/dev/null | tr -d '\r' | awk '/^add device/ {d=$4} /ABS_MT_SLOT|0035/ && d {print d; exit}')
rangex=$(adb shell getevent -p "$dev" 2>/dev/null | tr -d '\r' | awk '/ABS_MT_POSITION_X|0035/ {for (i=1;i<=NF;i++) if ($i=="max") print $(i+1)+0}' | head -1)
rangey=$(adb shell getevent -p "$dev" 2>/dev/null | tr -d '\r' | awk '/ABS_MT_POSITION_Y|0036/ {for (i=1;i<=NF;i++) if ($i=="max") print $(i+1)+0}' | head -1)
say "touch device $dev range $rangex x $rangey"
if [ -n "$dev" ] && [ -n "$rangex" ] && [ -n "$rangey" ]; then
  {
    px() { echo $(( $1 * rangex / 1080 )); }
    py() { echo $(( $1 * rangey / 2400 )); }
    echo "sendevent $dev 1 330 1"
    echo "sendevent $dev 3 47 0; sendevent $dev 3 57 101; sendevent $dev 3 53 $(px 440); sendevent $dev 3 54 $(py 1000)"
    echo "sendevent $dev 3 47 1; sendevent $dev 3 57 102; sendevent $dev 3 53 $(px 640); sendevent $dev 3 54 $(py 1000)"
    echo "sendevent $dev 0 0 0"
    for step in 1 2 3 4; do
      echo "sendevent $dev 3 47 0; sendevent $dev 3 53 $(px $((440 - step * 60))); sendevent $dev 3 54 $(py 1000)"
      echo "sendevent $dev 3 47 1; sendevent $dev 3 53 $(px $((640 + step * 60))); sendevent $dev 3 54 $(py 1000)"
      echo "sendevent $dev 0 0 0"
    done
    echo "sendevent $dev 3 47 0; sendevent $dev 3 57 -1"
    echo "sendevent $dev 3 47 1; sendevent $dev 3 57 -1"
    echo "sendevent $dev 1 330 0"
    echo "sendevent $dev 0 0 0"
  } > "$OUT/pinch.sh"
  adb push "$OUT/pinch.sh" /data/local/tmp/pinch.sh >/dev/null
  adb shell sh /data/local/tmp/pinch.sh
  sleep 1
  log | grep -E 'TouchDown id=1' | tail -1 | tee -a "$OUT/results.txt"
  check "second finger is a touch with its own id and is not primary" has 'TouchDown id=1 Touch primary=False'
  check "both fingers move" sh -c "[ $(count 'TouchMove id=1') -ge 2 ]"
  check "second finger lifts" has 'TouchUp id=1'
fi

# ---- idle: nothing is drawn and the process uses no CPU ----
sleep 2
f1=$(count 'probe: frame')
t1=$(ticks)
sleep 30
f2=$(count 'probe: frame')
t2=$(ticks)
say "idle 30 s: frames $f1 -> $f2, cpu ticks $t1 -> $t2"
check "no frames while idle" sh -c "[ $f1 -eq $f2 ]"
check "idle CPU is under 10 ticks in 30 s" sh -c "[ $((t2 - t1)) -lt 10 ]"
shot 12-final

log > "$OUT/probe.log"
adb logcat -d -v threadtime | tail -600 > "$OUT/raw.log"
adb logcat -d -v brief | grep -E 'AndroidRuntime|FATAL EXCEPTION|DEBUG.*>>> dev.oneplatform' | head -20 > "$OUT/crashes.txt"
check "no crash" sh -c "[ ! -s $OUT/crashes.txt ]"
exit $failed
