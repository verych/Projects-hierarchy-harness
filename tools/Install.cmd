@echo off
rem Double-click installer of the unpacked package: per-user install with WebView2 check (tools\install.ps1).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\install.ps1" %*
pause
