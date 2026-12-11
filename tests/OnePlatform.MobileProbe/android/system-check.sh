#!/bin/sh
# Builds the probe, boots a headless emulator in a work folder, launches the probe and prints the "probe:" lines for the clipboard image round
# trip, the power report and the secret round trip. Exits 1 when one of them says FAILED or is missing. Everything private to the run (AVD, adb
# server and key, emulator) lives under WORK and is stopped at the end.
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
sleep 12
# The speech check runs for up to a minute after the others.
i=0
until a logcat -d -v brief -s oneplatform:I | grep -q 'probe: speech \(ALL OK\|FAILED\|UNAVAILABLE\)'; do i=$((i + 1)); [ $i -gt 60 ] && break; sleep 2; done
a exec-out screencap -p > "$work/probe.png"
a logcat -d -v threadtime > "$work/logcat.txt"
a logcat -d -v brief -s oneplatform:I | tr -d '\r' | sed -n 's/^[IWEF]\/oneplatform *([ 0-9]*): //p' | grep -E 'probe: (clipboard image|power|secret|speech)' | tee "$work/result.txt"
a uninstall dev.oneplatform.probe >/dev/null 2>&1
for k in 'clipboard image ok' 'power caps=' 'secret round trip ok' 'speech ALL OK'; do
  grep -q "$k" "$work/result.txt" || { echo "MISSING $k"; exit 1; }
done
grep -q FAILED "$work/result.txt" && exit 1
echo "all present"
