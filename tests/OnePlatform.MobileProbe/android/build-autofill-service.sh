#!/bin/sh
# Builds the stand-in password manager (autofill-service/) as an APK, to check an app's autofill on an emulator.
#   ANDROID_HOME  SDK with build-tools and platforms/android-35      OUT  output folder (default ./out)
# Result: $OUT/testautofill.apk, package dev.oneplatform.testautofill.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
: "${ANDROID_HOME:?set ANDROID_HOME}"
out=${OUT:-$PWD/out}
platform=$ANDROID_HOME/platforms/android-35/android.jar
tools=$(ls -d "$ANDROID_HOME"/build-tools/* | sort -V | tail -1)
mkdir -p "$out/af-classes" "$out/af-dex"
javac --release 8 -Xlint:-options -cp "$platform" -d "$out/af-classes" "$here/autofill-service/TestAutofillService.java"
"$tools/d8" --release --min-api 26 --lib "$platform" --output "$out/af-dex" $(find "$out/af-classes" -name '*.class' | sort)
"$tools/aapt2" link -o "$out/af-base.apk" --manifest "$here/autofill-service/AndroidManifest.xml" -I "$platform" --min-sdk-version 26 --target-sdk-version 35
python3 - "$out" <<'PY'
import sys, zipfile
out = sys.argv[1]
src = zipfile.ZipFile(out + "/af-base.apk")
dst = zipfile.ZipFile(out + "/af-unaligned.apk", "w", zipfile.ZIP_DEFLATED)
for item in src.infolist():
    dst.writestr(item, src.read(item.filename))
dst.write(out + "/af-dex/classes.dex", "classes.dex")
dst.close()
PY
"$tools/zipalign" -f -P 16 4 "$out/af-unaligned.apk" "$out/af-aligned.apk"
key=$out/debug.keystore
[ -f "$key" ] || keytool -genkeypair -keystore "$key" -storepass android -keypass android -alias debug -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=probe" >/dev/null 2>&1
"$tools/apksigner" sign --ks "$key" --ks-pass pass:android --key-pass pass:android --out "$out/testautofill.apk" "$out/af-aligned.apk"
echo "built $out/testautofill.apk"
