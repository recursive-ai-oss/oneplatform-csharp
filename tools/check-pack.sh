#!/bin/sh
# Packs OnePlatform into an artifacts root outside the repo and checks the result: no warnings, no empty or backslash path segments in
# the package, the Android dex under build/android/, and nothing written under src/. Needs ANDROID_HOME and a JDK (see OnePlatform.csproj).
#   $1  scratch folder for the artifacts and the package (default: a new temporary folder)
set -eu
repo=$(cd "$(dirname "$0")/.." && pwd)
if [ $# -ge 1 ]; then
  work=$1
else
  # A folder made here is removed on exit; one passed in is left for inspection.
  work=$(mktemp -d)
  trap 'rm -rf "$work"' EXIT
fi
mkdir -p "$work"
before=$(cd "$repo" && find src -type f | sort | cksum)
ONEPLATFORM_ARTIFACTS="$work/artifacts" dotnet pack "$repo/src/OnePlatform" -c Release -o "$work/pack" -warnaserror -nologo > "$work/pack.log" 2>&1 || { tail -n 20 "$work/pack.log"; exit 1; }
pkg=$(ls "$work"/pack/*.nupkg | head -n 1)
if unzip -Z1 "$pkg" | grep -E '//|\\|/$' > /dev/null; then echo "bad entry names in $pkg" >&2; exit 1; fi
unzip -Z1 "$pkg" | grep -qx 'build/android/OnePlatformActivity.dex' || { echo "no dex in $pkg" >&2; exit 1; }
after=$(cd "$repo" && find src -type f | sort | cksum)
[ "$before" = "$after" ] || { echo "files appeared or vanished under src/" >&2; exit 1; }
echo "pack ok: $pkg"
