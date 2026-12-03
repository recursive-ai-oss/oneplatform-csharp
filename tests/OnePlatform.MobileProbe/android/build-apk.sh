#!/bin/sh
# Builds the probe as an installable debug APK: NativeAOT shared library, the platform activity compiled to a dex, a manifest that names it.
#   ANDROID_HOME  SDK with build-tools, platforms/android-35 and platform-tools
#   ANDROID_NDK   NDK folder (clang and sysroot, used by the package's targets)
#   ABI           x86_64 (default) or arm64-v8a
#   OUT           output folder (default ./out)
# Result: $OUT/probe-$ABI.apk, package dev.oneplatform.probe.
set -eu

here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../../.." && pwd)
: "${ANDROID_HOME:?set ANDROID_HOME}"
: "${ANDROID_NDK:?set ANDROID_NDK}"
abi=${ABI:-x86_64}
out=${OUT:-$PWD/out}
platform=$ANDROID_HOME/platforms/android-35/android.jar
tools=$(ls -d "$ANDROID_HOME"/build-tools/* | sort -V | tail -1)
case $abi in
  x86_64) rid=linux-bionic-x64 ;;
  arm64-v8a) rid=linux-bionic-arm64 ;;
  *) echo "ABI must be x86_64 or arm64-v8a" >&2; exit 2 ;;
esac

mkdir -p "$out/lib/$abi" "$out/classes" "$out/dex"

dotnet publish "$here/../OnePlatform.MobileProbe.csproj" -c Release -r "$rid" -o "$out/publish-$abi" -p:AndroidNdkPath="$ANDROID_NDK" -v quiet -clp:NoSummary
lib=$(ls "$out/publish-$abi"/*.so | grep -v 'libc++' | head -1)
cp "$lib" "$out/lib/$abi/libprobe.so"

# The activity class: Java 8 bytecode against the platform's android.jar, converted to dex by the SDK's d8.
javac --release 8 -Xlint:-options -cp "$platform" -d "$out/classes" "$repo/build/android/OnePlatformActivity.java"
"$tools/d8" --min-api 26 --lib "$platform" --output "$out/dex" $(find "$out/classes" -name '*.class')

cat > "$out/AndroidManifest.xml" <<'XML'
<?xml version="1.0" encoding="utf-8"?>
<manifest xmlns:android="http://schemas.android.com/apk/res/android" package="dev.oneplatform.probe">
  <uses-sdk android:minSdkVersion="26" android:targetSdkVersion="35" />
  <application android:label="OnePlatform probe" android:hasCode="true" android:debuggable="true"
               android:enableOnBackInvokedCallback="false">
    <activity android:name="dev.oneplatform.OnePlatformActivity" android:exported="true"
              android:configChanges="orientation|screenSize|smallestScreenSize|screenLayout|density|keyboard|keyboardHidden|navigation|uiMode|fontScale|locale|layoutDirection|colorMode"
              android:windowSoftInputMode="adjustNothing"
              android:launchMode="singleTask">
      <meta-data android:name="android.app.lib_name" android:value="probe" />
      <intent-filter>
        <action android:name="android.intent.action.MAIN" />
        <category android:name="android.intent.category.LAUNCHER" />
      </intent-filter>
    </activity>
  </application>
</manifest>
XML

"$tools/aapt2" link -o "$out/base.apk" --manifest "$out/AndroidManifest.xml" -I "$platform" --min-sdk-version 26 --target-sdk-version 35

# The library is stored (the system maps it from the APK) and the dex is added as classes.dex.
python3 - "$out" "$abi" <<'PY'
import sys, zipfile, shutil
out, abi = sys.argv[1:3]
src = zipfile.ZipFile(out + "/base.apk")
dst = zipfile.ZipFile(out + "/unaligned.apk", "w", zipfile.ZIP_DEFLATED)
for item in src.infolist():
    dst.writestr(item, src.read(item.filename))
dst.write(out + "/dex/classes.dex", "classes.dex")
dst.write(out + "/lib/" + abi + "/libprobe.so", "lib/" + abi + "/libprobe.so", zipfile.ZIP_STORED)
dst.close()
PY

"$tools/zipalign" -f -P 16 4 "$out/unaligned.apk" "$out/aligned.apk"
key=$out/debug.keystore
[ -f "$key" ] || keytool -genkeypair -keystore "$key" -storepass android -keypass android -alias debug -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=probe" >/dev/null 2>&1
"$tools/apksigner" sign --ks "$key" --ks-pass pass:android --key-pass pass:android --out "$out/probe-$abi.apk" "$out/aligned.apk"
echo "built $out/probe-$abi.apk"
