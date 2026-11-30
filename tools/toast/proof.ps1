# Runs OnePlatform.ToastProof as a packaged app on Windows with the app's notification setting on and off, and checks what
# WindowsDesktop.ShowAsync reports. Run it in the interactive desktop session so the toast can be seen. It installs a test package signed
# by a throwaway certificate and removes the package, the certificate and the setting it created when it ends.
#
#   proof.ps1 [-Out C:\path]   pictures and the results go to $Out (default C:\oneapp\toastproof)
param([string]$Out = 'C:\oneapp\toastproof')
$ErrorActionPreference = 'Stop'
# the checkout this script sits in, or the one copied to the guest's work folder when the script itself was copied elsewhere
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not (Test-Path "$repo\tests\OnePlatform.ToastProof")) { $repo = 'C:\Users\oneapp\work\op' }
$kits = 'C:\Program Files (x86)\Windows Kits\10\bin'
$makeappx = (Get-ChildItem $kits -Recurse -Filter makeappx.exe | ? FullName -like '*x64*' | Select-Object -First 1).FullName
$signtool = (Get-ChildItem $kits -Recurse -Filter signtool.exe | ? FullName -like '*x64*' | Select-Object -First 1).FullName
New-Item -ItemType Directory -Force $Out | Out-Null
$layout = "$Out\layout"; $msix = "$Out\toastproof.msix"
$name = 'OnePlatform.ToastProof'; $publisher = 'CN=OnePlatform Test'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
function Shot($file) {
  $b = [System.Windows.Forms.SystemInformation]::VirtualScreen
  $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  [System.Drawing.Graphics]::FromImage($bmp).CopyFromScreen($b.X, $b.Y, 0, 0, $bmp.Size)
  $bmp.Save("$Out\$file.png"); $bmp.Dispose()
}
$settings = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Notifications\Settings'
$cert = $null; $key = $null; $existed = $false; $before = $null
try {
  dotnet publish "$repo\tests\OnePlatform.ToastProof" -c Release -r win-x64 --self-contained -o $layout -nologo -v q | Select-Object -Last 3
  Copy-Item "$repo\assets\icon.png" "$layout\logo.png"
  @"
<?xml version="1.0" encoding="utf-8"?>
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10" xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10" xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities" IgnorableNamespaces="uap rescap">
  <Identity Name="$name" Publisher="$publisher" Version="1.0.0.0" ProcessorArchitecture="x64" />
  <Properties><DisplayName>Toast Proof</DisplayName><PublisherDisplayName>Test</PublisherDisplayName><Logo>logo.png</Logo></Properties>
  <Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.17763.0" MaxVersionTested="10.0.26100.0" /></Dependencies>
  <Resources><Resource Language="en-us" /></Resources>
  <Applications>
    <Application Id="App" Executable="OnePlatform.ToastProof.exe" EntryPoint="Windows.FullTrustApplication">
      <uap:VisualElements DisplayName="Toast Proof" Description="Notification proof" BackgroundColor="transparent" Square150x150Logo="logo.png" Square44x44Logo="logo.png" />
    </Application>
  </Applications>
  <Capabilities><rescap:Capability Name="runFullTrust" /></Capabilities>
</Package>
"@ | Set-Content "$layout\AppxManifest.xml" -Encoding utf8
  & $makeappx pack /d $layout /p $msix /nv /o | Select-Object -Last 2
  $cert = New-SelfSignedCertificate -Type Custom -Subject $publisher -KeyUsage DigitalSignature -CertStoreLocation Cert:\CurrentUser\My -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
  Export-Certificate -Cert $cert -FilePath "$Out\test.cer" | Out-Null
  Import-Certificate -FilePath "$Out\test.cer" -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
  & $signtool sign /fd SHA256 /sha1 $cert.Thumbprint $msix | Select-Object -Last 2
  Add-AppxPackage -Path $msix
  $pkg = Get-AppxPackage -Name $name
  $app = "$($pkg.PackageFamilyName)!App"
  $key = "$settings\$app"
  $existed = Test-Path $key
  if ($existed) { $before = (Get-ItemProperty $key).Enabled }
  $result = "$env:LOCALAPPDATA\Packages\$($pkg.PackageFamilyName)\LocalCache\Local\toastproof.txt"
  # Launches the app and returns what it reported; the toast is photographed two seconds after the report.
  function Run($label) {
    Remove-Item $result -ErrorAction SilentlyContinue
    Start-Process "shell:AppsFolder\$app"
    for ($i = 0; $i -lt 40 -and -not (Test-Path $result); $i++) { Start-Sleep -Milliseconds 250 }
    (New-Object -ComObject Shell.Application).MinimizeAll(); Start-Sleep -Milliseconds 1500; Shot $label
    $r = @(if (Test-Path $result) { Get-Content $result } else { "no result file" })
    Start-Sleep 7
    Get-Process OnePlatform.ToastProof -ErrorAction SilentlyContinue | Stop-Process -Force
    $r
  }
  # Windows takes a change to the key into the notification platform in its own time, so launch again until the answer matches.
  function Until($label, $value, $want) {
    if ($null -eq $value) { Remove-Item -Recurse -Force $key -ErrorAction SilentlyContinue } else { Set-ItemProperty $key -Name Enabled -Value $value -Type DWord }
    $t0 = Get-Date
    for ($n = 1; $n -le 6; $n++) {
      $r = Run "$label-$n"
      "== $label try $n after $([int]((Get-Date) - $t0).TotalSeconds) s (Enabled=$value): $($r -join ' | ')"
      if (($r -join " ") -like "*$want*") { return }
      Start-Sleep 10
    }
    "== $label never reached $want"
  }
  $r = Run 'first-launch'; "== first-launch: $($r -join ' | ')"
  if (-not (Test-Path $key)) { New-Item $key | Out-Null }
  Until 'off' 0 'DisabledForApplication'
  # Writing 1 back does not re-enable the app: the platform keeps its own record. Neither does removing the key; a fresh registration
  # after the key is gone does, which is also what a person gets by uninstalling the app and installing it again.
  Get-AppxPackage -Name $name | Remove-AppxPackage
  Remove-Item -Recurse -Force $key -ErrorAction SilentlyContinue
  Add-AppxPackage -Path $msix
  Until 'on-reinstalled' $null 'sent'
}
finally {
  Get-Process OnePlatform.ToastProof -ErrorAction SilentlyContinue | Stop-Process -Force
  if ($key) { if ($existed -and $null -ne $before) { Set-ItemProperty $key -Name Enabled -Value $before -Type DWord } else { Remove-Item -Recurse -Force $key -ErrorAction SilentlyContinue } }
  Get-AppxPackage -Name $name | Remove-AppxPackage
  foreach ($store in 'Cert:\LocalMachine\TrustedPeople', 'Cert:\CurrentUser\My') { Get-ChildItem $store | ? Subject -eq $publisher | Remove-Item -Force }
  Remove-Item -Recurse -Force $layout, $msix -ErrorAction SilentlyContinue
  'cleaned up'
}
