#!/bin/sh
# Builds the probe, boots a headless emulator in a work folder, copies the Media tests' clips into the app's private folder, launches the probe
# with --media and prints its "probe: media" lines (info, every picture, test-bar colours, seek, sound, one line per clip). Exits 1 when one says FAILED or the run does not finish. Everything private to the run (AVD, adb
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

[ -n "${SKIP_BUILD:-}" ] && [ -f "$work/build/probe-x86_64.apk" ] || OUT=$work/build sh "$here/build-apk.sh" || { echo "build failed"; exit 1; }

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
# A fresh image keeps reconfiguring itself (network operator, locale, services) for a while after boot; wait it out so the activity is not recreated mid-run.
sleep 75
a shell input keyevent KEYCODE_WAKEUP
a shell wm dismiss-keyguard >/dev/null 2>&1
a install -r -t "$work/build/probe-x86_64.apk" | tail -1
a logcat -c
clips=$here/../../OnePlatform.Media.Tests/testdata
a shell run-as dev.oneplatform.probe mkdir -p files/media
for f in "$clips"/*; do
  a shell "run-as dev.oneplatform.probe sh -c 'cat > files/media/$(basename "$f")'" < "$f"
done
a shell "am start -W -n dev.oneplatform.probe/dev.oneplatform.OnePlatformActivity -e oneplatform.args '--media /data/data/dev.oneplatform.probe/files/media'" >/dev/null
i=0
until a logcat -d -v brief -s oneplatform:I | grep -q 'probe: media done'; do
  i=$((i + 1)); [ $i -gt 120 ] && { echo "the media checks did not finish"; break; }; sleep 2
done
a exec-out screencap -p > "$work/probe.png"
a logcat -d -v brief -s oneplatform:I | tr -d '\r' | sed -n 's/^[IWEF]\/oneplatform *([ 0-9]*): //p' | grep -E 'probe: media' | tee "$work/result.txt"
a logcat -d -v brief > "$work/logcat.txt"
grep -E 'Fatal signal' "$work/logcat.txt" > "$work/crash.txt" || true
grep -A45 'Fatal signal' "$work/logcat.txt" | head -70
a uninstall dev.oneplatform.probe >/dev/null 2>&1
[ -s "$work/crash.txt" ] && { echo "the app crashed:"; cat "$work/crash.txt"; exit 1; }
grep -q 'probe: media done' "$work/result.txt" || { echo "MISSING done"; exit 1; }
grep -q FAILED "$work/result.txt" && exit 1
echo "all ok"
