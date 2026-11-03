@echo off
setlocal DisableDelayedExpansion
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0Development\Workflow.ps1" -Action Publish %*
if errorlevel 1 (pause & exit /b 1)
