# Removes the program installed by install.ps1: Start menu shortcut, "Apps and features" entry and the program folder.
# The history (%LOCALAPPDATA%\HierarchyHarness: database, backups, agent folders) is kept unless -RemoveData is given.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\uninstall.ps1 [-RemoveData]
param([switch]$RemoveData)
$ErrorActionPreference = "Stop"
$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\HierarchyHarness"
$installDir = if (Test-Path $uninstallKey) { (Get-ItemProperty $uninstallKey).InstallLocation } else { [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..")) }
$running = Get-Process -Name HierarchyHarness -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -and $_.Path.StartsWith($installDir, [StringComparison]::OrdinalIgnoreCase) }
if ($running) {
    Write-Host "Приложение запущено. Закройте его и запустите удаление снова."
    exit 3
}
$link = Join-Path ([Environment]::GetFolderPath("Programs")) "Hierarchy Harness.lnk"
if (Test-Path -LiteralPath $link) { Remove-Item -LiteralPath $link -Force }
if (Test-Path $uninstallKey) { Remove-Item -Path $uninstallKey -Recurse -Force }
if ($RemoveData) {
    $data = Join-Path $env:LOCALAPPDATA "HierarchyHarness"
    if (Test-Path -LiteralPath $data) { Remove-Item -LiteralPath $data -Recurse -Force }
    Write-Host "Данные удалены: $data"
} else {
    Write-Host "История сохранена в $(Join-Path $env:LOCALAPPDATA 'HierarchyHarness'). Удалить её можно запуском с -RemoveData."
}
# This script lives inside the folder it removes: the folder goes away after the script exits.
if ($installDir -and (Test-Path -LiteralPath $installDir)) {
    Start-Process -FilePath "cmd.exe" -ArgumentList "/c", "ping -n 3 127.0.0.1 >nul & rd /s /q `"$installDir`"" -WindowStyle Hidden
}
Write-Host "Программа удалена."
exit 0
