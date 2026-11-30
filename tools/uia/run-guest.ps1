# Runs inside the Windows desktop session: starts the proof window, runs the UI Automation client against it, saves a screenshot of the
# desktop while the window is still up, then stops the window.
# The session wrapper copies this script elsewhere, so the checkout's place in the guest is spelled out.
$repo = 'C:\Users\oneapp\work\u35'
$out = 'C:\oneapp'
New-Item -ItemType Directory -Force $out | Out-Null
$stop = Join-Path $out 'uia-stop'
Remove-Item $stop -ErrorAction SilentlyContinue
$exe = Join-Path $repo 'artifacts\bin\OnePlatform.UiaProof\debug\OnePlatform.UiaProof.exe'
$host_ = Start-Process -FilePath $exe -ArgumentList "`"$stop`"" -RedirectStandardOutput (Join-Path $out 'uia-host.log') -PassThru
Start-Sleep -Seconds 3
# UI Automation clients take their events on worker threads; an STA PowerShell never pumps messages, so the client runs in the MTA.
& powershell.exe -MTA -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repo 'tools\uia\client.ps1') -StopFile $stop -NoStop
$rc = $LASTEXITCODE

Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$bounds = [System.Windows.Forms.SystemInformation]::VirtualScreen
$bmp = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
[System.Drawing.Graphics]::FromImage($bmp).CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
$bmp.Save((Join-Path $out 'uia-desktop.png'))

Set-Content $stop 'stop'
if (-not $host_.WaitForExit(10000)) { Stop-Process -Id $host_.Id }
Write-Output '--- host log'
Get-Content (Join-Path $out 'uia-host.log')
exit $rc
