#!/bin/sh
# Starts a headless emulator on its own ports with its own AVD folder, waits for the system to finish booting and prints its serial.
#   ANDROID_HOME   SDK with emulator, platform-tools and a system image
#   AVD_NAME       name of an AVD created with avdmanager (see create-avd.sh)
#   WORK           folder for the emulator's home, logs and pid files
set -eu
: "${ANDROID_HOME:?set ANDROID_HOME}"
: "${AVD_NAME:?set AVD_NAME}"
work=${WORK:-$PWD/emu}
port=${EMU_PORT:-5594}
mkdir -p "$work"
export ANDROID_AVD_HOME=$work/avd ANDROID_USER_HOME=$work/user ANDROID_EMULATOR_HOME=$work/user HOME=$work/home
mkdir -p "$HOME" "$ANDROID_USER_HOME"
"$ANDROID_HOME/emulator/emulator" -avd "$AVD_NAME" -no-window -no-audio -no-boot-anim -no-snapshot -gpu swiftshader_indirect -port "$port" \
  -memory 3072 -partition-size 4096 > "$work/emulator.log" 2>&1 &
echo $! > "$work/emulator.pid"
adb="$ANDROID_HOME/platform-tools/adb"
serial=emulator-$port
"$adb" -s "$serial" wait-for-device
i=0
until [ "$("$adb" -s "$serial" shell getprop sys.boot_completed 2>/dev/null | tr -d '\r')" = "1" ]; do
  i=$((i + 1))
  [ $i -gt 240 ] && { echo "emulator did not finish booting" >&2; exit 1; }
  sleep 2
done
echo "$serial"
