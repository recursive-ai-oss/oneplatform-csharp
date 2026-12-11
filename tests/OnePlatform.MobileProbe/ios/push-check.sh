#!/bin/sh
# Push on a booted iOS simulator: the registration path (the system's token or its typed error), and delivery of APNs-shaped payloads
# sent with `xcrun simctl push` while the app is in front, from a tapped banner on a cold start, and as a data-only
# (content-available) message. The notification prompt and the banners are driven by XCUITest (AxProof/PushProofTests), which writes a
# marker file when the app is ready for the push; this script then sends it and reads the probe's own log.
#   BUNDLE  the app's bundle id (default dev.oneplatform.probe)   APP  the .app bundle (from build-app.sh)   DEVICE  simulator name (default: iPhone 17)   OUT  folder for logs and captures
set -u
here=$(cd "$(dirname "$0")" && pwd)
APP=${APP:?set APP}
DEVICE=${DEVICE:-iPhone 17}
OUT=${OUT:-$PWD/captures}
BUNDLE=${BUNDLE:-dev.oneplatform.probe}
export TEST_RUNNER_PROBE_BUNDLE=$BUNDLE
mkdir -p "$OUT"
fails=0
ok() { echo "PASS $1"; }
bad() { echo "FAIL $1"; fails=$((fails + 1)); }
xcrun simctl boot "$DEVICE" 2>/dev/null || true
xcrun simctl bootstatus "$DEVICE" -b > /dev/null
xcrun simctl uninstall "$DEVICE" $BUNDLE 2>/dev/null || true
xcrun simctl install "$DEVICE" "$APP"

payload() { # file title body extra-json
  cat > "$1" <<JSON
{"aps":{"alert":{"title":"$2","body":"$3"},"badge":4,"sound":"default"},"room":"blue","count":7${4:+,$4}}
JSON
}
log() { d=$(xcrun simctl get_app_container "$DEVICE" $BUNDLE data); grep 'probe: push' "$d/Documents/oneplatform-stdout.txt" 2>/dev/null; }
expect() { log | grep -q -- "$2" && ok "$1" || { bad "$1 (wanted: $2)"; log | tail -5; }; }
shots() { for p in /tmp/oneplatform-push-*.png; do [ -f "$p" ] && mv "$p" "$OUT/$1-$(basename "$p" | sed 's/oneplatform-push-//')"; done; }

run() { # test marker-name payload-file   (the push is sent when the test writes its marker)
  xcrun simctl terminate "$DEVICE" $BUNDLE 2>/dev/null || true
  d=$(xcrun simctl get_app_container "$DEVICE" $BUNDLE data); rm -f "$d/Documents/oneplatform-stdout.txt"
  [ -n "${2:-}" ] && rm -f "/tmp/oneplatform-push-$2.ready"
  xcodebuild test -project "$here/AxProof/AxProof.xcodeproj" -scheme AxProofUITests -destination "platform=iOS Simulator,name=$DEVICE" \
    -derivedDataPath "$OUT/derived" -only-testing:"AxProofUITests/PushProofTests/$1" > "$OUT/$1.xcodebuild.txt" 2>&1 &
  xb=$!
  if [ -n "${2:-}" ]; then
    i=0; until [ -f "/tmp/oneplatform-push-$2.ready" ]; do i=$((i + 1)); [ $i -gt 120 ] && break; sleep 2; done
    sleep 2; xcrun simctl push "$DEVICE" $BUNDLE "$3"
  fi
  i=0; until grep -q "Tear Down\|TEST SUCCEEDED\|TEST FAILED" "$OUT/$1.xcodebuild.txt" 2>/dev/null; do i=$((i + 1)); [ $i -gt 120 ] && break; sleep 2; done
  sleep 6; kill $xb 2>/dev/null; sleep 1; kill -9 $xb 2>/dev/null || true
  sleep 2
  log | tee "$OUT/$1.txt"; shots "$1"
}

echo "== registration"; run testPushRegister
log | grep -E 'push (token|error|permission|FAILED)' > "$OUT/register.txt"
log | grep -qE 'push (token Apns [0-9a-f]+|error NotAvailable|error Rejected)' && ok "registration answered with a token or a typed error" || bad "registration did not answer"

payload "$OUT/alert.json" "Standup" "In five minutes"
echo "== in front, banner tapped"; run testPushForeground foreground "$OUT/alert.json"
expect "received in front" "push received.*title=Standup body=In five minutes silent=False badge=4 data=.*room=blue"
expect "opened from the banner" "push opened.*title=Standup"

echo "== cold start from a tapped banner"; run testPushColdStart cold "$OUT/alert.json"
expect "opened on a cold start" "push opened.*title=Standup body=In five minutes"

echo "== data-only"
cat > "$OUT/silent.json" <<'JSON'
{"aps":{"content-available":1},"job":"sync"}
JSON
xcrun simctl terminate "$DEVICE" $BUNDLE 2>/dev/null || true
d=$(xcrun simctl get_app_container "$DEVICE" $BUNDLE data); rm -f "$d/Documents/oneplatform-stdout.txt"
# simctl refuses a payload with no alert ("no user visible content"), so a data-only push is shown here only when the push service
# itself sends it (see the live check in the unit's notes); the line below records what simctl says.
xcrun simctl launch "$DEVICE" $BUNDLE --push listen > /dev/null; sleep 8
xcrun simctl push "$DEVICE" $BUNDLE "$OUT/silent.json"; sleep 4
log | tee "$OUT/silent.txt"
expect "data-only message" "push received.*silent=True.*data=job=sync"
xcrun simctl terminate "$DEVICE" $BUNDLE 2>/dev/null || true

[ $fails -eq 0 ] && echo "all ok" || { echo "$fails failed"; exit 1; }
