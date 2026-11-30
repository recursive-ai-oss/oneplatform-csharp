#!/usr/bin/env bash
# Builds the proof window in the Windows test VM and checks it with the UI Automation client, then publishes the NativeAOT smoke app for
# win-x64 and runs it, then runs Narrator beside the window. Run inside the VM session wrapper:
#   winvm.sh session -- bash tools/uia/session.sh
set -uo pipefail
W=~/oneapp/winvm/bin/winvm.sh
OUT=${OUT:-results}; mkdir -p "$OUT"
$W put . C:/Users/oneapp/work/u35 >/dev/null
$W ssh 'cd C:\Users\oneapp\work\u35; dotnet build tests/OnePlatform.UiaProof -v q -nologo' | tail -5
rc=0
echo "=== UI Automation client"
$W interactive tools/uia/run-guest.ps1 600 | tee "$OUT/uia-run.log" || rc=1
$W get C:/oneapp/uia-desktop.png "$OUT/uia-desktop.png" 2>/dev/null || true
echo "=== NativeAOT publish (win-x64)"
$W ssh 'cd C:\Users\oneapp\work\u35; dotnet publish tests/OnePlatform.AotSmoke -c Release -r win-x64 -nologo -v n' 2>&1 | grep -E 'warning|error|Warning\(s\)|Error\(s\)|->' | tail -15 | tee "$OUT/aot-publish.log"
echo "=== NativeAOT smoke"
$W interactive tools/uia/aot-guest.ps1 300 | tee "$OUT/aot-run.log" || rc=1
echo "=== Narrator"
$W interactive tools/uia/narrator-guest.ps1 300 | tee "$OUT/narrator-run.log" || true
for f in save name check; do $W get C:/oneapp/narrator-$f.png "$OUT/narrator-$f.png" 2>/dev/null || true; done
$W shot "$OUT/vm-screen.png" >/dev/null 2>&1 || true
exit $rc
