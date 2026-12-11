#!/bin/sh
# Camera, position and "confirm it's you" on a booted iOS simulator, through the probe's `--shell` runs. The simulator has no camera, so the
# check is the typed "not available" (and a refused camera permission when one is set). Position is simulated with `simctl location` and the
# permission with `simctl privacy`; Face ID is enrolled and answered through the simulator's own notifications (what its Features menu
# posts), so no window is driven.
#   APP  the .app bundle (from build-app.sh)   DEVICE  simulator name (default: iPhone 17)   OUT  folder for logs
set -u
APP=${APP:?set APP}
DEVICE=${DEVICE:-iPhone 17}
OUT=${OUT:-$PWD/captures}
ID=dev.oneplatform.probe
mkdir -p "$OUT"
fails=0
ok() { echo "PASS $1"; }
bad() { echo "FAIL $1"; fails=$((fails + 1)); }
xcrun simctl boot "$DEVICE" 2>/dev/null || true
xcrun simctl bootstatus "$DEVICE" -b > /dev/null
xcrun simctl uninstall "$DEVICE" $ID 2>/dev/null || true
xcrun simctl install "$DEVICE" "$APP"
data() { xcrun simctl get_app_container "$DEVICE" $ID data; }
run() { # name args... : launches the probe and leaves its probe lines in $OUT/name.txt after a few seconds
  n=$1; shift
  xcrun simctl terminate "$DEVICE" $ID 2>/dev/null || true
  rm -f "$(data)/Documents/oneplatform-stdout.txt"
  xcrun simctl launch "$DEVICE" $ID --shell "$@" > /dev/null
  sleep "${WAIT:-8}"
  grep 'probe: shell' "$(data)/Documents/oneplatform-stdout.txt" 2>/dev/null | tee "$OUT/$n.txt"
}
expect() { grep -q -- "$2" "$OUT/$1.txt" && ok "$1: $2" || bad "$1: wanted $2"; }
shot() { xcrun simctl io "$DEVICE" screenshot "$OUT/$1.png" > /dev/null 2>&1; }

echo "== camera"
xcrun simctl privacy "$DEVICE" reset all $ID
run capture capture
expect capture "capture unavailable"
expect capture "no camera"

echo "== location refused"
xcrun simctl privacy "$DEVICE" revoke location $ID
run locate-denied locate
expect locate-denied "location denied Denied"

echo "== location"
xcrun simctl privacy "$DEVICE" grant location $ID
xcrun simctl location "$DEVICE" set 52.5200,13.4050
run locate locate
expect locate "position lat=52.52 lon=13.405"

echo "== watch follows the simulated position"
xcrun simctl terminate "$DEVICE" $ID 2>/dev/null || true
rm -f "$(data)/Documents/oneplatform-stdout.txt"
xcrun simctl launch "$DEVICE" $ID --shell watch > /dev/null
sleep 6
xcrun simctl location "$DEVICE" set 48.8566,2.3522; sleep 4
xcrun simctl location "$DEVICE" set 40.7128,-74.0060; sleep 4
grep 'probe: shell' "$(data)/Documents/oneplatform-stdout.txt" | tee "$OUT/watch.txt"
expect watch "watch lat=52.52 lon=13.405"
expect watch "watch lat=48.8566 lon=2.3522"
expect watch "watch lat=40.7128 lon=-74.006"

echo "== Face ID not enrolled"
xcrun simctl spawn "$DEVICE" notifyutil -s com.apple.BiometricKit.enrollmentChanged 0
xcrun simctl spawn "$DEVICE" notifyutil -p com.apple.BiometricKit.enrollmentChanged
run bio-none biostatus
expect bio-none "bio can=NotEnrolled"

echo "== Face ID enrolled"
xcrun simctl spawn "$DEVICE" notifyutil -s com.apple.BiometricKit.enrollmentChanged 1
xcrun simctl spawn "$DEVICE" notifyutil -p com.apple.BiometricKit.enrollmentChanged
run bio-ready biostatus
expect bio-ready "bio can=Success"

echo "== Face ID matches"
xcrun simctl terminate "$DEVICE" $ID 2>/dev/null || true
rm -f "$(data)/Documents/oneplatform-stdout.txt"
xcrun simctl launch "$DEVICE" $ID --shell bio > /dev/null
sleep 9; shot bio-prompt
xcrun simctl spawn "$DEVICE" notifyutil -p com.apple.BiometricKit_Sim.pearl.match
sleep 4
grep 'probe: shell' "$(data)/Documents/oneplatform-stdout.txt" | tee "$OUT/bio-match.txt"
expect bio-match "bio result=Success"

echo "== Face ID does not match"
# The system keeps its prompt ("Face Not Recognized", Try Face ID Again / Cancel), so no result arrives until the user chooses.
xcrun simctl terminate "$DEVICE" $ID 2>/dev/null || true
rm -f "$(data)/Documents/oneplatform-stdout.txt"
xcrun simctl launch "$DEVICE" $ID --shell bio > /dev/null
sleep 8
for i in 1 2 3; do xcrun simctl spawn "$DEVICE" notifyutil -p com.apple.BiometricKit_Sim.pearl.nomatch; sleep 3; done
shot bio-nomatch
grep 'probe: shell' "$(data)/Documents/oneplatform-stdout.txt" | tee "$OUT/bio-nomatch.txt"
grep -q "bio result=" "$OUT/bio-nomatch.txt" && bad "a non-matching face ended the prompt" || ok "a non-matching face leaves the prompt for the user to retry or cancel"

xcrun simctl location "$DEVICE" clear 2>/dev/null || true
xcrun simctl uninstall "$DEVICE" $ID 2>/dev/null || true
[ $fails -eq 0 ] && echo "all ok" || { echo "$fails failed"; exit 1; }
