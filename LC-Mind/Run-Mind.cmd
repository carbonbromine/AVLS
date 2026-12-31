@echo off
setlocal
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0run-tests.ps1"
if errorlevel 1 (
  echo Mind checks failed. See messages above.
  pause
  exit /b 1
)
start "" "%~dp0reports\index.html"
pause
