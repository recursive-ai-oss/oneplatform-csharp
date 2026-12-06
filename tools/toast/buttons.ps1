# Runs OnePlatform.ToastProof twice on Windows: as an app with a sparse package identity (a loose manifest that points at the
# folder holding the exe) and unpackaged. Packaged, it shows a toast with two buttons, this script presses "Accept" with injected mouse input,
# and the app logs which action it received. Unpackaged, the same notification gets the typed error. Run it in the interactive desktop
# session so the toast can be seen. It registers a test package (Developer Mode on) and removes it at the end.
#
#   buttons.ps1 [-Out C:\path]   pictures and results go to $Out (default C:\oneapp\toastbuttons)
param([string]$Out = 'C:\oneapp\toastbuttons')
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
New-Item -ItemType Directory -Force $Out | Out-Null
$app = "$Out\app"; $pkgDir = "$Out\pkg"; 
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
$log = "$env:LOCALAPPDATA\toastproof.txt"; $act = "$env:LOCALAPPDATA\toastactivated.txt"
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
  # Registered loose, which needs Developer Mode and no certificate; a signed manifest-only .msix added with -Path and -ExternalLocation gives the same identity.
  Add-AppxPackage -Register "$pkgDir\AppxManifest.xml" -ExternalLocation $app
  $pkg = Get-AppxPackage -Name $name
  "package: $($pkg.PackageFullName)"

  # Packaged: started through its application id, so the process has the identity. The shell passes no arguments, so a file stands in.
  Set-Content "$app\toastproof.args" '40 buttons'
  Remove-Item $log, $act -ErrorAction SilentlyContinue
  Start-Process "shell:AppsFolder\$($pkg.PackageFamilyName)!App"
  for ($i = 0; $i -lt 40 -and -not ((Test-Path $log) -and (Get-Content $log -Raw) -match 'RESULT'); $i++) { Start-Sleep -Milliseconds 250 }
  '== packaged, after launch:'; Get-Content $log
  # The toast stays up about five seconds. UI Automation from a service-launched session does not see the shell's toast window here, so
  # the script presses the button with real mouse input: the toast sits in the bottom-right corner of the work area, "Accept" being the
  # left of its two buttons (measured on a capture of the toast at 1280x800: 283 px left of the screen edge, 45 px above the taskbar).
  Start-Sleep 1
  Shot 'packaged-toast'
  $wa = [System.Windows.Forms.SystemInformation]::WorkingArea
  $x = $wa.Right - 283; $y = $wa.Bottom - 45
  Add-Type -Namespace W -Name M -MemberDefinition '[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y); [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, System.UIntPtr e);'
  [W.M]::SetCursorPos($x, $y) | Out-Null; Start-Sleep -Milliseconds 400
  [W.M]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 80; [W.M]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
  "clicked ($x, $y)"
  for ($i = 0; $i -lt 40 -and -not (Test-Path $act); $i++) { Start-Sleep -Milliseconds 250 }
  '== packaged, after pressing Accept:'; Get-Content $log; '-- activation log (ACTIVATED = in the running process, ACTIVATED-BY-LAUNCH = Windows started the app with the toast arguments):'; if (Test-Path $act) { Get-Content $act } else { '(none)' }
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
  'cleaned up'
}
