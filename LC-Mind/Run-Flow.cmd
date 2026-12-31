@echo off
setlocal
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0run-tests.ps1" -Flow
if errorlevel 1 (
  echo Work injury test failed. See reports\flow-checks for details.
  pause
  exit /b 1
)
start "" "%~dp0reports\work-injury.html"
pause
