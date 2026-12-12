@echo off
rem Opens documents through the Windows file association the library registers (HKCU), as Explorer would:
rem register a type, open a file with the shell (cold start), open another while the first copy runs (hand-over), add a recent document,
rem then unregister and show the keys are gone. Usage: documents-windows.cmd <path of the built OnePlatform.ShellProof.exe>
setlocal
set PROOF=%~1
set APP=dev.oneplatform.docproof
set ONEPLATFORM_PROOF_LOG=%TEMP%\docproof.log
set DIR=%TEMP%\docproof-files
if exist "%ONEPLATFORM_PROOF_LOG%" del "%ONEPLATFORM_PROOF_LOG%"
mkdir "%DIR%" 2>nul
echo first document> "%DIR%\one.opdoc"
echo second document> "%DIR%\two.opdoc"
echo == register
"%PROOF%" documents %APP% 5 register .opdoc application/x-oneplatform-proof
reg query "HKCU\Software\Classes\.opdoc" /s
reg query "HKCU\Software\Classes\%APP%.document" /s
echo == cold start through the shell
start "" "%DIR%\one.opdoc"
ping -n 9 127.0.0.1 >nul
echo == second launch while running
start "" "%DIR%\two.opdoc"
ping -n 9 127.0.0.1 >nul
echo == proof log
type "%ONEPLATFORM_PROOF_LOG%"
echo == recent documents
"%PROOF%" documents %APP% 1 recent-add "%DIR%\one.opdoc"
dir /b "%APPDATA%\Microsoft\Windows\Recent\one.opdoc*"
"%PROOF%" documents %APP% 1 recent-clear
echo == stop the copies this proof started
for /f "tokens=2 delims=[]" %%p in ('findstr /b "\[" "%ONEPLATFORM_PROOF_LOG%"') do taskkill /pid %%p /f >nul 2>&1
echo == unregister
"%PROOF%" documents %APP% 1 unregister
reg query "HKCU\Software\Classes\.opdoc" 2>&1
rem the extension key itself is left (empty) because other programs may share it; this proof made it, so it removes it
reg delete "HKCU\Software\Classes\.opdoc" /f >nul 2>&1
reg query "HKCU\Software\Classes\%APP%.document" 2>&1
del "%DIR%\one.opdoc" "%DIR%\two.opdoc"
rmdir "%DIR%"
del "%APPDATA%\Microsoft\Windows\Recent\one.opdoc.lnk" 2>nul
endlocal
