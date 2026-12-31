@echo off
setlocal
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0run-tests.ps1"
if errorlevel 1 (
  echo Simulation failed. See reports\mind-checks for details.
  pause
  exit /b 1
)
start "" "%~dp0reports\motivation.html"
pause
