@echo off
rem Drag and drop between two probe processes on Windows, with real pointer input from the system. Run from the repository root after
rem building the probe with ONEPLATFORM_ARTIFACTS=%CD%\.art. Needs a desktop session that takes input.
cd /d %~dp0..\..\.art\bin\OnePlatform.DragProbe\debug
echo hello from a file> "%TEMP%\drag file.txt"
start "" /b OnePlatform.DragProbe.exe target --at 100,100 --seconds 30 > t.out 2>&1
start "" /b OnePlatform.DragProbe.exe source --at 600,100 --seconds 30 --file "%TEMP%\drag file.txt" --move > s.out 2>&1
ping -n 7 127.0.0.1 > nul
OnePlatform.DragProbe.exe drive 800 220 300 220
ping -n 4 127.0.0.1 > nul
echo ===== target
findstr /V /B "POINTER" t.out
echo ===== source
findstr /V /B "POINTER" s.out
