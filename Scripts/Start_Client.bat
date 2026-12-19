@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start_Client.ps1" %*
if errorlevel 1 (
  echo.
  pause
  exit /b 1
)
