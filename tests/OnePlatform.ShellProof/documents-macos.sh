#!/bin/sh
# Opens documents the way Finder does, on macOS, with no window: a minimal app bundle declares a document type, `open -a` hands a file to the
# bundle (cold start, then to the running copy), and the proof prints what reached the app delegate.
# Usage: documents-macos.sh <directory holding the built OnePlatform.ShellProof and its dlls>
set -u
BIN=$1
W=$(mktemp -d /tmp/dp.XXXXXX)
APP=$W/ShellProof.app
mkdir -p "$APP/Contents/MacOS" "$W/files"
cp -R "$BIN"/. "$APP/Contents/MacOS/"
cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>dev.oneplatform.docproof</string>
<key>CFBundleName</key><string>ShellProof</string>
<key>CFBundleExecutable</key><string>OnePlatform.ShellProof</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleVersion</key><string>1</string>
<key>LSUIElement</key><true/>
<key>LSEnvironment</key><dict><key>ONEPLATFORM_PROOF_NOWINDOW</key><string>1</string><key>ONEPLATFORM_PROOF_LOG</key><string>$W/proof.log</string></dict>
<key>CFBundleDocumentTypes</key><array><dict>
<key>CFBundleTypeName</key><string>Proof document</string>
<key>CFBundleTypeRole</key><string>Editor</string>
<key>LSHandlerRank</key><string>Owner</string>
<key>CFBundleTypeExtensions</key><array><string>opdoc</string></array>
</dict></array>
</dict></plist>
PLIST
LSREG=/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister
"$LSREG" -f "$APP"
printf 'first document\n' > "$W/files/one.opdoc"
printf 'second document\n' > "$W/files/two.opdoc"
export ONEPLATFORM_PROOF_LOG=$W/proof.log
echo "== cold start: open -a with a file"
open -n -a "$APP" "$W/files/one.opdoc" --args documents dev.oneplatform.docproof 30 run
for i in $(seq 40); do grep -q "DOC .*one.opdoc" "$W/proof.log" 2>/dev/null && break; sleep 0.5; done
echo "== second file while running"
open -a "$APP" "$W/files/two.opdoc"
for i in $(seq 40); do grep -q "DOC .*two.opdoc" "$W/proof.log" 2>/dev/null && break; sleep 0.5; done
echo "== proof log"
cat "$W/proof.log"
echo "== recent documents"
ONEPLATFORM_PROOF_NOWINDOW=1 "$APP/Contents/MacOS/OnePlatform.ShellProof" documents dev.oneplatform.docproof 1 recent-add "$W/files/one.opdoc"
ONEPLATFORM_PROOF_NOWINDOW=1 "$APP/Contents/MacOS/OnePlatform.ShellProof" documents dev.oneplatform.docproof 1 recent-clear
echo "== stop the copies this proof started"
for p in $(sed -n 's/^\[\([0-9]*\)\].*/\1/p' "$W/proof.log" | sort -u); do kill "$p" 2>/dev/null; done
"$LSREG" -u "$APP"
rm -rf -- "$W"
