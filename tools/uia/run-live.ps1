# Starts the proof window in --live mode and runs the COM live-region client against it. See live.ps1.
param([string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)), [string]$Out = (Join-Path $env:TEMP 'uia'), [string]$Exe = '')
New-Item -ItemType Directory -Force $Out | Out-Null
$stop = Join-Path $Out 'live-stop'
Remove-Item $stop -ErrorAction SilentlyContinue
if ($Exe -eq '') { $Exe = Join-Path $Repo 'artifacts\bin\OnePlatform.UiaProof\debug\OnePlatform.UiaProof.exe' }
$h = Start-Process -FilePath $Exe -ArgumentList "`"$stop`" --live" -RedirectStandardOutput (Join-Path $Out 'live-host.log') -PassThru
Start-Sleep -Seconds 3
& powershell.exe -MTA -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Repo 'tools\uia\live.ps1') -HostPid $h.Id -Seconds 30
$rc = $LASTEXITCODE
Set-Content $stop 'stop'
if (-not $h.WaitForExit(10000)) { Stop-Process -Id $h.Id }
Write-Output '--- host log'
Get-Content (Join-Path $Out 'live-host.log')
exit $rc
