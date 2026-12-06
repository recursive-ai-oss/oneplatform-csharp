# Runs OnePlatform.ToastProof twice on Windows: as an app with a sparse package identity (a manifest-only package that points at the
# folder holding the exe) and unpackaged. Packaged, it shows a toast with two buttons, this script presses "Accept" through UI Automation,
# and the app logs which action it received. Unpackaged, the same notification gets the typed error. Run it in the interactive desktop
# session so the toast can be seen. It installs a package signed by a throwaway certificate and removes the package and the certificate
# at the end.
#
#   buttons.ps1 [-Out C:\path]   pictures and results go to $Out (default C:\oneapp\toastbuttons)
param([string]$Out = 'C:\oneapp\toastbuttons')
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$kits = 'C:\Program Files (x86)\Windows Kits\10\bin'
$makeappx = (Get-ChildItem $kits -Recurse -Filter makeappx.exe | ? FullName -like '*x64*' | Select-Object -First 1).FullName
$signtool = (Get-ChildItem $kits -Recurse -Filter signtool.exe | ? FullName -like '*x64*' | Select-Object -First 1).FullName
New-Item -ItemType Directory -Force $Out | Out-Null
$app = "$Out\app"; $pkgDir = "$Out\pkg"; $msix = "$Out\toastbuttons.msix"
$name = 'OnePlatform.ToastButtons'; $publisher = 'CN=OnePlatform Test'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
function Shot($file) {
  $b = [System.Windows.Forms.SystemInformation]::VirtualScreen
  $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  [System.Drawing.Graphics]::FromImage($bmp).CopyFromScreen($b.X, $b.Y, 0, 0, $bmp.Size)
  $bmp.Save("$Out\$file.png"); $bmp.Dispose()
}
# The element under the desktop with this name, found by walking the notification host's windows.
function FindByName($label) {
  $cond = New-Object System.Windows.Automation.PropertyCondition ([System.Windows.Automation.AutomationElement]::NameProperty), $label
  [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}
$log = "$env:LOCALAPPDATA\toastproof.txt"
$cert = $null
try {
  dotnet publish "$repo\tests\OnePlatform.ToastProof" -c Release -r win-x64 --self-contained -o $app -nologo -v q | Select-Object -Last 3
  Copy-Item "$repo\assets\icon.png" "$app\logo.png"
  New-Item -ItemType Directory -Force $pkgDir | Out-Null
  Copy-Item "$repo\assets\icon.png" "$pkgDir\logo.png"
  @"
<?xml version="1.0" encoding="utf-8"?>
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10" xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10" xmlns:uap10="http://schemas.microsoft.com/appx/manifest/uap/windows10/10" xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities" IgnorableNamespaces="uap uap10 rescap">
  <Identity Name="$name" Publisher="$publisher" Version="1.0.0.0" ProcessorArchitecture="x64" />
  <Properties><DisplayName>Toast Buttons</DisplayName><PublisherDisplayName>Test</PublisherDisplayName><Logo>logo.png</Logo><uap10:AllowExternalContent>true</uap10:AllowExternalContent></Properties>
  <Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.19041.0" MaxVersionTested="10.0.26100.0" /></Dependencies>
  <Resources><Resource Language="en-us" /></Resources>
  <Applications>
    <Application Id="App" Executable="OnePlatform.ToastProof.exe" uap10:TrustLevel="mediumIL" uap10:RuntimeBehavior="win32App">
      <uap:VisualElements DisplayName="Toast Buttons" Description="Notification button proof" BackgroundColor="transparent" Square150x150Logo="logo.png" Square44x44Logo="logo.png" />
    </Application>
  </Applications>
  <Capabilities><rescap:Capability Name="runFullTrust" /></Capabilities>
</Package>
"@ | Set-Content "$pkgDir\AppxManifest.xml" -Encoding utf8
  & $makeappx pack /d $pkgDir /p $msix /nv /o | Select-Object -Last 2
  $cert = New-SelfSignedCertificate -Type Custom -Subject $publisher -KeyUsage DigitalSignature -CertStoreLocation Cert:\CurrentUser\My -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
  Export-Certificate -Cert $cert -FilePath "$Out\test.cer" | Out-Null
  Import-Certificate -FilePath "$Out\test.cer" -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
  & $signtool sign /fd SHA256 /sha1 $cert.Thumbprint $msix | Select-Object -Last 2
  Add-AppxPackage -Path $msix -ExternalLocation $app
  $pkg = Get-AppxPackage -Name $name
  "package: $($pkg.PackageFullName)"

  # Packaged: started through its application id, so the process has the identity. The shell passes no arguments, so a file stands in.
  Set-Content "$app\toastproof.args" '40 buttons'
  Remove-Item $log -ErrorAction SilentlyContinue
  Start-Process "shell:AppsFolder\$($pkg.PackageFamilyName)!App"
  for ($i = 0; $i -lt 40 -and -not ((Test-Path $log) -and (Get-Content $log -Raw) -match 'RESULT'); $i++) { Start-Sleep -Milliseconds 250 }
  '== packaged, after launch:'; Get-Content $log
  Start-Sleep 2; Shot 'packaged-toast'
  $accept = $null
  for ($i = 0; $i -lt 20 -and -not $accept; $i++) { $accept = FindByName 'Accept'; if (-not $accept) { Start-Sleep -Milliseconds 500 } }
  if ($accept) {
    "found button 'Accept' ($($accept.Current.ClassName), $($accept.Current.BoundingRectangle))"
    $accept.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
  } else { "no 'Accept' button found through UI Automation" }
  for ($i = 0; $i -lt 20 -and -not ((Get-Content $log -Raw) -match 'ACTIVATED'); $i++) { Start-Sleep -Milliseconds 250 }
  '== packaged, after pressing Accept:'; Get-Content $log
  Get-Process OnePlatform.ToastProof -ErrorAction SilentlyContinue | Stop-Process -Force

  # Unpackaged: the same exe started by path, with the same notification.
  Remove-Item $log -ErrorAction SilentlyContinue
  $p = Start-Process "$app\OnePlatform.ToastProof.exe" -ArgumentList '1', 'buttons' -PassThru -Wait
  '== unpackaged:'; Get-Content $log
}
catch { $_ | Out-String }
finally {
  Get-Process OnePlatform.ToastProof -ErrorAction SilentlyContinue | Stop-Process -Force
  Get-AppxPackage -Name $name | Remove-AppxPackage
  foreach ($store in 'Cert:\LocalMachine\TrustedPeople', 'Cert:\CurrentUser\My') { Get-ChildItem $store | ? Subject -eq $publisher | Remove-Item -Force }
  'cleaned up'
}
