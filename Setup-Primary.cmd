@echo off
setlocal DisableDelayedExpansion
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-SaftThings.ps1" -Action PreparePrimary %*
if errorlevel 1 (
  echo Saft Things primary setup failed. Review the message above.
  pause
  exit /b 1
)
