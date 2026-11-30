# Runs the NativeAOT smoke app in the desktop session (it needs a desktop to create windows) and prints its output.
$exe = 'C:\Users\oneapp\work\u35\artifacts\publish\OnePlatform.AotSmoke\release_win-x64\OnePlatform.AotSmoke.exe'
& $exe 2>&1 | ForEach-Object { Write-Output "$_" }
exit $LASTEXITCODE
