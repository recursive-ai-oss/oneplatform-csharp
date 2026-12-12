#!/bin/sh
# Compiles build/android/*.java (the activity and its helpers) to a dex the package ships, so an app that uses the activity needs no JDK.
# Run on the machine that packs OnePlatform (it needs a JDK and the Android SDK's d8); apps never run it.
#   ANDROID_HOME  Android SDK with a platform (android.jar) and build-tools (d8)
#   $1            output dex file (default build/android/OnePlatformActivity.dex next to the source)
# javac and d8 write no timestamps or paths, so the same source and tool versions give the same bytes.
set -eu

repo=$(cd "$(dirname "$0")/.." && pwd)
out=${1:-$repo/build/android/OnePlatformActivity.dex}
: "${ANDROID_HOME:?set ANDROID_HOME to an Android SDK folder}"
platform=$(ls -d "$ANDROID_HOME"/platforms/android-* | sort -V | tail -1)/android.jar
d8=$(ls -d "$ANDROID_HOME"/build-tools/* | sort -V | tail -1)/d8
[ -f "$platform" ] || { echo "no platform android.jar under $ANDROID_HOME/platforms" >&2; exit 1; }
[ -x "$d8" ] || { echo "no d8 under $ANDROID_HOME/build-tools" >&2; exit 1; }

work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$work/classes" "$work/dex"
javac --release 8 -Xlint:-options -g:none -cp "$platform" -d "$work/classes" "$repo/build/android/OnePlatformActivity.java" "$repo/build/android/OnePlatformClipProvider.java" "$repo/build/android/OnePlatformShareProvider.java" "$repo/build/android/OnePlatformHttp.java" "$repo/build/android/OnePlatformCrypto.java" "$repo/build/android/OnePlatformPushReceiver.java"
"$d8" --release --min-api 26 --lib "$platform" --output "$work/dex" $(find "$work/classes" -name '*.class' | sort)
mkdir -p "$(dirname "$out")"
cp "$work/dex/classes.dex" "$out"
echo "built $out"
