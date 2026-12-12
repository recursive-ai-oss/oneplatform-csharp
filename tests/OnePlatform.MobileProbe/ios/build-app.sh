#!/bin/sh
# Builds the probe as an iOS Simulator app bundle on a Mac with Xcode: NativeAOT executable, Info.plist, ad-hoc signature.
#   OUT   output folder (default ./out); result: $OUT/probe.app
#   BUNDLE_ID  the bundle id (default dev.oneplatform.probe); a push check against the real push service needs an id the sender's push key is registered for
set -eu

here=$(cd "$(dirname "$0")" && pwd)
out=${OUT:-$PWD/out}
bundle=${BUNDLE_ID:-dev.oneplatform.probe}
mkdir -p "$out"

# The push capability. A simulator app carries its entitlements inside the executable (a __TEXT,__entitlements section); an ad-hoc
# signature that names them is refused at launch. A device build gets aps-environment from its provisioning profile instead.
cat > "$out/probe.entitlements" <<'ENT'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict><key>aps-environment</key><string>development</string></dict></plist>
ENT

dotnet publish "$here/../OnePlatform.MobileProbe.csproj" -p:ProbeEntitlements="$out/probe.entitlements" -c Release -r iossimulator-arm64 -o "$out/publish" -v quiet -clp:NoSummary
app=$out/probe.app
rm -rf "$app"
mkdir -p "$app"
cp "$out/publish/probe" "$app/probe"
sdk=$(xcrun --sdk iphonesimulator --show-sdk-version)

cat > "$app/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleIdentifier</key><string>$bundle</string>
  <key>CFBundleExecutable</key><string>probe</string>
  <key>CFBundleName</key><string>probe</string>
  <key>CFBundleDisplayName</key><string>OnePlatform probe</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>CFBundleVersion</key><string>1</string>
  <key>CFBundleShortVersionString</key><string>1.0</string>
  <key>MinimumOSVersion</key><string>15.0</string>
  <key>CFBundleSupportedPlatforms</key><array><string>iPhoneSimulator</string></array>
  <key>DTPlatformName</key><string>iphonesimulator</string>
  <key>DTSDKName</key><string>iphonesimulator$sdk</string>
  <key>UIDeviceFamily</key><array><integer>1</integer><integer>2</integer></array>
  <key>UIRequiredDeviceCapabilities</key><array><string>arm64</string></array>
  <key>UISupportedInterfaceOrientations</key><array><string>UIInterfaceOrientationPortrait</string><string>UIInterfaceOrientationLandscapeLeft</string><string>UIInterfaceOrientationLandscapeRight</string></array>
  <key>UISupportedInterfaceOrientations~ipad</key><array><string>UIInterfaceOrientationPortrait</string><string>UIInterfaceOrientationPortraitUpsideDown</string><string>UIInterfaceOrientationLandscapeLeft</string><string>UIInterfaceOrientationLandscapeRight</string></array>
  <key>UIRequiresFullScreen</key><true/>
  <key>UIViewControllerBasedStatusBarAppearance</key><true/>
  <key>UIApplicationSupportsIndirectInputEvents</key><true/>
  <key>UILaunchScreen</key><dict/>
  <key>NSCameraUsageDescription</key><string>The probe takes a test photo.</string>
  <key>NSLocationWhenInUseUsageDescription</key><string>The probe reads a test position.</string>
  <key>NSFaceIDUsageDescription</key><string>The probe confirms it is you in a test.</string>
  <key>NSPhotoLibraryAddUsageDescription</key><string>The probe can save a test photo.</string>
  <key>UIBackgroundModes</key><array><string>remote-notification</string></array>
  <key>UIFileSharingEnabled</key><true/>
  <key>LSSupportsOpeningDocumentsInPlace</key><true/>
  <key>UTImportedTypeDeclarations</key>
  <array><dict>
    <key>UTTypeIdentifier</key><string>dev.oneplatform.proof-document</string>
    <key>UTTypeDescription</key><string>Probe document</string>
    <key>UTTypeConformsTo</key><array><string>public.data</string></array>
    <key>UTTypeTagSpecification</key><dict><key>public.filename-extension</key><array><string>opdoc</string></array><key>public.mime-type</key><array><string>application/x-oneplatform-proof</string></array></dict>
  </dict></array>
  <key>CFBundleDocumentTypes</key>
  <array><dict>
    <key>CFBundleTypeName</key><string>Probe document</string>
    <key>CFBundleTypeRole</key><string>Editor</string>
    <key>LSHandlerRank</key><string>Owner</string>
    <key>LSItemContentTypes</key><array><string>dev.oneplatform.proof-document</string></array>
  </dict></array>
  <key>UIApplicationSceneManifest</key>
  <dict>
    <key>UIApplicationSupportsMultipleScenes</key><false/>
    <key>UISceneConfigurations</key>
    <dict>
      <key>UIWindowSceneSessionRoleApplication</key>
      <array><dict>
        <key>UISceneConfigurationName</key><string>Default</string>
        <key>UISceneDelegateClassName</key><string>OnePlatformSceneDelegate</string>
      </dict></array>
    </dict>
  </dict>
</dict>
</plist>
PLIST

codesign --force --sign - --timestamp=none "$app"
echo "built $app"
