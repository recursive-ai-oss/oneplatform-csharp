# Starts the proof window in --changes mode and runs the listen-only client against it. See listen.ps1.
param([string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)), [string]$Out = (Join-Path $env:TEMP 'uia'))
New-Item -ItemType Directory -Force $Out | Out-Null
$stop = Join-Path $Out 'listen-stop'
Remove-Item $stop -ErrorAction SilentlyContinue
$exe = Join-Path $Repo 'artifacts\bin\OnePlatform.UiaProof\debug\OnePlatform.UiaProof.exe'
$h = Start-Process -FilePath $exe -ArgumentList "`"$stop`" --changes" -RedirectStandardOutput (Join-Path $Out 'listen-host.log') -PassThru
Start-Sleep -Seconds 3
& powershell.exe -MTA -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Repo 'tools\uia\listen.ps1') -HostPid $h.Id -Seconds 40
$rc = $LASTEXITCODE
Set-Content $stop 'stop'
if (-not $h.WaitForExit(10000)) { Stop-Process -Id $h.Id }
Write-Output '--- host log'
Get-Content (Join-Path $Out 'listen-host.log')
exit $rc
