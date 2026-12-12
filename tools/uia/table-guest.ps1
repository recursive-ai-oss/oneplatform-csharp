# Runs inside the Windows desktop session: starts the table window with a number of rows (and an optional delay for the first question), runs
# tools\uia\table.ps1 against it, saves a capture of the window and stops it. Prints the host log at the end.
#   powershell -File tools\uia\table-guest.ps1 -Rows 100000 [-BuildMs 8000] [-Walk 0] [-Out out]
param([int]$Rows = 1000, [int]$BuildMs = 0, [int]$Walk = 0, [string]$Out = 'out')
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
New-Item -ItemType Directory -Force "$repo\$Out" | Out-Null
$stop = "$repo\$Out\stop-$Rows"
Remove-Item $stop -ErrorAction SilentlyContinue
$exe = Join-Path $repo 'artifacts\bin\OnePlatform.UiaProof\debug\OnePlatform.UiaProof.exe'
$log = "$repo\$Out\host-$Rows.log"
$hostArgs = @('--table', "$Rows", '--build-ms', "$BuildMs", "`"$stop`"")
$p = Start-Process -FilePath $exe -ArgumentList $hostArgs -RedirectStandardOutput $log -PassThru
Start-Sleep -Seconds 3
& powershell.exe -MTA -NoProfile -ExecutionPolicy Bypass -File "$repo\tools\uia\table.ps1" -HostPid $p.Id -Walk $Walk -Capture "$repo\$Out\table-$Rows.png"
$rc = $LASTEXITCODE
Set-Content $stop 'stop'
if (-not $p.WaitForExit(15000)) { Stop-Process -Id $p.Id }
'--- host log'
Get-Content $log
exit $rc
