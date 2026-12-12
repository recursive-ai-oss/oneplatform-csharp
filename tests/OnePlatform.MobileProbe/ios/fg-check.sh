#!/bin/sh
# A push that arrives while the app is in front, with the app's choice (PushService.ShowInForeground) on and off, on a booted iOS
# simulator, with the real push service. The probe is built with an id the sender's push key is registered for. A first run answers the
# notification prompt through XCUITest (PushProofTests/testPushRegister); the app is then launched on its own so it stays in front while
# the script takes a screenshot of the simulator every second or two (s-HHMMSS.jpg) and prints "TOKEN <hex>" and "MARK <name>" lines.
# A sender sends a push with data fg=1 at MARK choice-ready (the probe shows it; the push service may take 10 to 20 seconds) and one with fg=0 at MARK choice-hidden-go (the probe
# asks for no banner); the screenshots show which one produced a banner, and the probe's log lines say what it was asked and told.
#   BUNDLE_ID  the bundle id   DEVICE  simulator name (default: iPhone 17)   OUT  folder for the app, logs and captures
set -u
here=$(cd "$(dirname "$0")" && pwd)
DEVICE=${DEVICE:-iPhone 17}
OUT=${OUT:-$PWD/captures}
BUNDLE=${BUNDLE_ID:?set BUNDLE_ID}
export TEST_RUNNER_PROBE_BUNDLE=$BUNDLE
mkdir -p "$OUT"
BUNDLE_ID=$BUNDLE OUT=$OUT "$here/build-app.sh" > "$OUT/build.txt" 2>&1 || { tail -20 "$OUT/build.txt"; exit 1; }
xcrun simctl boot "$DEVICE" 2>/dev/null || true
xcrun simctl bootstatus "$DEVICE" -b > /dev/null
xcrun simctl uninstall "$DEVICE" "$BUNDLE" 2>/dev/null || true
xcrun simctl install "$DEVICE" "$OUT/probe.app"
xcodebuild test -project "$here/AxProof/AxProof.xcodeproj" -scheme AxProofUITests -destination "platform=iOS Simulator,name=$DEVICE" \
  -derivedDataPath "$OUT/derived" -only-testing:AxProofUITests/PushProofTests/testPushRegister > "$OUT/xcodebuild.txt" 2>&1
grep -E "Test Case|error:" "$OUT/xcodebuild.txt" | tail -3
xcrun simctl terminate "$DEVICE" "$BUNDLE" 2>/dev/null || true
d=$(xcrun simctl get_app_container "$DEVICE" "$BUNDLE" data)
rm -f "$d/Documents/oneplatform-stdout.txt"
xcrun simctl launch "$DEVICE" "$BUNDLE" --push register > /dev/null
i=0; token=""
while [ -z "$token" ] && [ $i -lt 40 ]; do
  i=$((i + 1)); sleep 1
  token=$(sed -n 's/.*probe: push token Apns \([0-9a-f]*\).*/\1/p' "$d/Documents/oneplatform-stdout.txt" 2>/dev/null | head -1)
done
echo "TOKEN $token"
t=0
while [ $t -lt 80 ]; do
  [ $t -eq 3 ] && echo "MARK choice-ready"
  [ $t -eq 35 ] && echo "MARK choice-hidden-go"
  xcrun simctl io "$DEVICE" screenshot --type=jpeg "$OUT/s-$(date +%H%M%S).jpg" > /dev/null 2>&1
  t=$((t + 1)); sleep 1
done
grep 'probe: push' "$d/Documents/oneplatform-stdout.txt" | sed 's/Apns [0-9a-f]\{20,\}/Apns <hex>/' | tee "$OUT/probe-log.txt"
xcrun simctl terminate "$DEVICE" "$BUNDLE" 2>/dev/null || true
