#!/bin/sh
# Builds the probe, boots a headless emulator in a work folder and restarts the probe's activity CYCLES times (default 20) by rotating the
# screen, sending the app home and launching it again. Exits 1 when the app process dies, or when the log shows a fatal signal, a Java crash or
# a JNI check abort. Everything private to the run (AVD, adb server and key, emulator) lives under WORK and is stopped at the end.
#   ANDROID_HOME  SDK with emulator, platform-tools, build-tools, ndk and a system image
#   ANDROID_NDK   NDK folder        WORK  scratch folder (default ./emu-check)
set -u
here=$(cd "$(dirname "$0")" && pwd)
: "${ANDROID_HOME:?set ANDROID_HOME}"
: "${ANDROID_NDK:?set ANDROID_NDK}"
work=${WORK:-$PWD/emu-check}
mkdir -p "$work"
unset DBUS_SESSION_BUS_ADDRESS DISPLAY WAYLAND_DISPLAY XDG_RUNTIME_DIR
port=${EMU_PORT:-5596}
serial=emulator-$port
adb=$ANDROID_HOME/platform-tools/adb
export ANDROID_AVD_HOME=$work/avd ANDROID_USER_HOME=$work/user ANDROID_EMULATOR_HOME=$work/user ANDROID_ADB_SERVER_PORT=${ADB_PORT:-5139}
real_home=$HOME
mkdir -p "$work/home" "$ANDROID_USER_HOME" "$ANDROID_AVD_HOME"

OUT=$work/build sh "$here/build-apk.sh" || { echo "build failed"; exit 1; }

export HOME=$work/home
mkdir -p "$HOME/.android"
[ -f "$ANDROID_USER_HOME/adbkey" ] || "$adb" keygen "$ANDROID_USER_HOME/adbkey" >/dev/null 2>&1
cp "$ANDROID_USER_HOME/adbkey" "$ANDROID_USER_HOME/adbkey.pub" "$HOME/.android/"
export ADB_VENDOR_KEYS=$ANDROID_USER_HOME/adbkey
echo no | "$ANDROID_HOME/cmdline-tools/latest/bin/avdmanager" create avd -n check -k "system-images;android-35;google_apis_playstore;x86_64" -d pixel_6 --force >/dev/null 2>&1 \
  || { echo "avd creation failed"; exit 1; }
"$ANDROID_HOME/emulator/emulator" -avd check -no-window -no-audio -no-boot-anim -no-snapshot -no-metrics -gpu swiftshader_indirect -port "$port" -memory 3072 > "$work/emulator.log" 2>&1 &
emu=$!
trap '"$adb" -s $serial emu kill >/dev/null 2>&1; sleep 3; kill $emu 2>/dev/null; "$adb" kill-server >/dev/null 2>&1' EXIT
timeout 300 "$adb" -s "$serial" wait-for-device || { echo "no device"; exit 1; }
i=0
until [ "$("$adb" -s "$serial" shell getprop sys.boot_completed 2>/dev/null | tr -d '\r')" = "1" ]; do
  i=$((i + 1)); [ $i -gt 240 ] && { echo "boot timeout"; exit 1; }; sleep 2
done
a() { "$adb" -s "$serial" "$@"; }
a shell input keyevent KEYCODE_WAKEUP
a shell wm dismiss-keyguard >/dev/null 2>&1
a install -r -t "$work/build/probe-x86_64.apk" | tail -1
a logcat -c
a shell am start -W -n dev.oneplatform.probe/dev.oneplatform.OnePlatformActivity >/dev/null
sleep 10
cycles=${CYCLES:-20}
pid0=$(a shell pidof dev.oneplatform.probe | tr -d '\r')
a shell settings put system accelerometer_rotation 0
# The probe's manifest handles rotation itself; "don't keep activities" makes going home destroy the activity, so the next launch is a
# restart inside the same process, the case that crashed.
a shell settings put global always_finish_activities 1
n=0
bad=0
while [ $n -lt $cycles ]; do
  n=$((n + 1))
  a shell settings put system user_rotation 1; sleep 3          # landscape: the activity is recreated
  a shell settings put system user_rotation 0; sleep 3          # and back
  a shell input keyevent KEYCODE_HOME; sleep 2                  # background, then foreground
  a shell am start -W -n dev.oneplatform.probe/dev.oneplatform.OnePlatformActivity >/dev/null; sleep 3
  # Every fifth cycle also stops the process and starts it cold; the others stay in one process, so each restart reuses the old state.
  if [ $((n % 5)) = 0 ]; then a shell am start -W -S -n dev.oneplatform.probe/dev.oneplatform.OnePlatformActivity >/dev/null; sleep 4; fi
  pid=$(a shell pidof dev.oneplatform.probe | tr -d '\r')
  if [ -z "$pid" ]; then echo "cycle $n: process gone"; bad=1; break; fi
  echo "cycle $n ok (pid $pid)"
done
a exec-out screencap -p > "$work/probe.png"
a logcat -d -v threadtime > "$work/logcat.txt"
a shell settings put global always_finish_activities 0
a uninstall dev.oneplatform.probe >/dev/null 2>&1
if grep -E 'Fatal signal|FATAL EXCEPTION|JNI DETECTED|SIGSEGV|SIGABRT|unhandled exception' "$work/logcat.txt" | grep -v 'system_server' | head -20 | grep .; then bad=1; fi
[ $bad = 0 ] && echo "restart check: $n cycles, no crash" || { echo "restart check FAILED"; exit 1; }
