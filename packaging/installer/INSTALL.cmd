@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-TokenScope.ps1"
if errorlevel 1 (
  echo.
  echo TokenScope installation failed. Review the error above.
  pause
  exit /b 1
)
