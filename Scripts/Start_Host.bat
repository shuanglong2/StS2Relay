@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Start_Host.ps1" %*
echo.
pause
