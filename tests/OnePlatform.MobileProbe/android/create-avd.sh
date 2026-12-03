#!/bin/sh
# Creates an AVD in the work folder from an installed system image (default: android-35 google_apis x86_64, a 1080x2400 phone).
set -eu
: "${ANDROID_HOME:?set ANDROID_HOME}"
work=${WORK:-$PWD/emu}
image=${SYSTEM_IMAGE:-system-images;android-35;google_apis_playstore;x86_64}
name=${AVD_NAME:-probe}
export ANDROID_AVD_HOME=$work/avd ANDROID_USER_HOME=$work/user HOME=$work/home
mkdir -p "$ANDROID_AVD_HOME" "$ANDROID_USER_HOME" "$HOME"
echo no | "$ANDROID_HOME/cmdline-tools/latest/bin/avdmanager" create avd -n "$name" -k "$image" -d pixel_6 --force >/dev/null
echo "created $name"
