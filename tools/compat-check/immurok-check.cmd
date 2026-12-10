@echo off
rem immurok Windows compatibility check. Double-click to run. Read-only, no admin needed.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0immurok-check.ps1" %*
