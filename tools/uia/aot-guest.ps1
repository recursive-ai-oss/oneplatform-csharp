# Runs the NativeAOT smoke app in the desktop session (it needs a desktop to create windows) and prints its output.
param([string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)))
$exe = Join-Path $Repo 'artifacts\publish\OnePlatform.AotSmoke\release_win-x64\OnePlatform.AotSmoke.exe'
& $exe 2>&1 | ForEach-Object { Write-Output "$_" }
exit $LASTEXITCODE
