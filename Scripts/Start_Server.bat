@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start_Server.ps1" %*
if errorlevel 1 (
  echo.
  pause
  exit /b 1
)
