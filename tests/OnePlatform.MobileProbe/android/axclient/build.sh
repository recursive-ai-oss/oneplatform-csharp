#!/bin/sh
# Builds the accessibility test client (a service that reads and drives another app's tree) into $OUT/axclient.apk.
#   ANDROID_HOME  SDK with build-tools and platforms/android-35     OUT  output folder (default ./out)
set -eu
here=$(cd "$(dirname "$0")" && pwd)
: "${ANDROID_HOME:?set ANDROID_HOME}"
out=${OUT:-$PWD/out}/axclient
platform=$ANDROID_HOME/platforms/android-35/android.jar
tools=$(ls -d "$ANDROID_HOME"/build-tools/* | sort -V | tail -1)
mkdir -p "$out/classes" "$out/dex" "$out/res"
javac --release 8 -Xlint:-options -cp "$platform" -d "$out/classes" $(find "$here/src" -name '*.java')
"$tools/d8" --min-api 26 --lib "$platform" --output "$out/dex" $(find "$out/classes" -name '*.class')
"$tools/aapt2" compile --dir "$here/res" -o "$out/res.zip"
"$tools/aapt2" link -o "$out/base.apk" --manifest "$here/AndroidManifest.xml" -I "$platform" --min-sdk-version 26 --target-sdk-version 35 "$out/res.zip"
python3 - "$out" <<'PY'
import sys, zipfile
out = sys.argv[1]
src = zipfile.ZipFile(out + "/base.apk")
dst = zipfile.ZipFile(out + "/unsigned.apk", "w", zipfile.ZIP_DEFLATED)
for item in src.infolist():
    dst.writestr(item, src.read(item.filename))
dst.write(out + "/dex/classes.dex", "classes.dex")
dst.close()
PY
"$tools/zipalign" -f 4 "$out/unsigned.apk" "$out/aligned.apk"
key=$out/debug.keystore
[ -f "$key" ] || keytool -genkeypair -keystore "$key" -storepass android -keypass android -alias debug -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=axclient" >/dev/null 2>&1
"$tools/apksigner" sign --ks "$key" --ks-pass pass:android --key-pass pass:android --out "$out/../axclient.apk" "$out/aligned.apk"
echo "built $out/../axclient.apk"
