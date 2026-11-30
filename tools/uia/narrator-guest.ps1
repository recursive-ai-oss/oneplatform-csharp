# Starts Narrator beside the proof window, moves focus between its controls through UI Automation, and saves a screenshot of each, so the
# capture shows what Narrator drew for the focused element (its cursor box follows the bounding rectangle the provider reported).
param([string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)), [string]$Out = (Join-Path $env:TEMP 'uia'))
$repo = $Repo
$out = $Out
New-Item -ItemType Directory -Force $out | Out-Null
$stop = Join-Path $out 'uia-stop'
Remove-Item $stop -ErrorAction SilentlyContinue
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
$host_ = Start-Process -FilePath (Join-Path $repo 'artifacts\bin\OnePlatform.UiaProof\debug\OnePlatform.UiaProof.exe') -ArgumentList "`"$stop`"" -RedirectStandardOutput (Join-Path $out 'narrator-host.log') -PassThru
Start-Sleep -Seconds 3
$narrator = Start-Process -FilePath narrator.exe -PassThru
Start-Sleep -Seconds 10
Write-Output ("narrator processes: " + ((Get-Process -Name narrator -ErrorAction SilentlyContinue | ForEach-Object { $_.Id }) -join ','))
$AE = [System.Windows.Automation.AutomationElement]
$window = $AE::RootElement.FindFirst('Children', (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, 'UIA proof window')))
function Shot($file) {
    $b = [System.Windows.Forms.SystemInformation]::VirtualScreen
    $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
    [System.Drawing.Graphics]::FromImage($bmp).CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $bmp.Save((Join-Path $out $file))
}
foreach ($pair in @(@('Save', 'narrator-save.png'), @('Name', 'narrator-name.png'), @('Remember me', 'narrator-check.png'))) {
    $el = $window.FindFirst('Descendants', (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $pair[0])))
    $el.SetFocus()
    Start-Sleep -Seconds 4
    Shot $pair[1]
    Write-Output ("focused '{0}', Narrator running: {1}" -f $pair[0], [bool](Get-Process -Name narrator -ErrorAction SilentlyContinue))
}
Set-Content $stop 'stop'
Get-Process -Name narrator -ErrorAction SilentlyContinue | Stop-Process -Force
exit 0
