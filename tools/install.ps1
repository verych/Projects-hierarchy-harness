# Per-user installer of Hierarchy Harness, run from the unpacked package (Install.cmd calls it).
# Checks WebView2, installs or updates the program in %LOCALAPPDATA%\Programs\HierarchyHarness, adds a Start menu
# shortcut and an entry in "Apps and features". Data (%LOCALAPPDATA%\HierarchyHarness) is never touched:
# an update replaces only the program, and the uninstaller keeps the history unless asked explicitly.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\install.ps1 [-InstallDir <dir>] [-NoShortcut] [-SkipWebView2Check]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA "Programs\HierarchyHarness"),
    [switch]$NoShortcut,
    [switch]$SkipWebView2Check
)
$ErrorActionPreference = "Stop"
$source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$exe = Join-Path $source "HierarchyHarness.exe"
if (-not (Test-Path -LiteralPath $exe)) { throw "HierarchyHarness.exe не найден рядом с установщиком: $source" }
$version = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion.Split('+')[0]
Write-Host "Hierarchy Harness $version"

$webview = $false
foreach ($key in @("HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}",
                   "HKLM:\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}",
                   "HKCU:\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}")) {
    if (Test-Path $key) { $webview = $true; break }
}
if (-not $webview -and -not $SkipWebView2Check) {
    Write-Host "[FAIL] Нет WebView2 Runtime. Установите Evergreen WebView2 Runtime:"
    Write-Host "       https://developer.microsoft.com/microsoft-edge/webview2/  и запустите установку снова."
    exit 2
}
Write-Host "[OK]   WebView2 Runtime"

$InstallDir = [IO.Path]::GetFullPath($InstallDir)
$running = Get-Process -Name HierarchyHarness -ErrorAction SilentlyContinue | Where-Object {
    $_.Path -and $_.Path.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase) }
if ($running) {
    Write-Host "[FAIL] Приложение запущено из $InstallDir. Закройте его и запустите установку снова."
    exit 3
}

# Copy into a new folder first, then swap: a failed copy leaves the installed version working.
$staging = $InstallDir + ".new"
$previous = $InstallDir + ".old"
foreach ($dir in @($staging, $previous)) {
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
}
New-Item -ItemType Directory -Path $staging -Force | Out-Null
Get-ChildItem -LiteralPath $source -Force | Where-Object { $_.Name -notin @("Install.cmd") } |
    Copy-Item -Destination $staging -Recurse -Force
if (-not (Test-Path -LiteralPath (Join-Path $staging "HierarchyHarness.exe"))) { throw "Копирование не удалось: нет HierarchyHarness.exe" }
$updated = Test-Path -LiteralPath $InstallDir
if ($updated) { Rename-Item -LiteralPath $InstallDir -NewName (Split-Path $previous -Leaf) }
Rename-Item -LiteralPath $staging -NewName (Split-Path $InstallDir -Leaf)
if (Test-Path -LiteralPath $previous) { Remove-Item -LiteralPath $previous -Recurse -Force }
Write-Host ("[OK]   " + ($(if ($updated) { "Обновлено" } else { "Установлено" })) + " в $InstallDir")

$installedExe = Join-Path $InstallDir "HierarchyHarness.exe"
if (-not $NoShortcut) {
    $programs = [Environment]::GetFolderPath("Programs")
    $shell = New-Object -ComObject WScript.Shell
    $link = $shell.CreateShortcut((Join-Path $programs "Hierarchy Harness.lnk"))
    $link.TargetPath = $installedExe
    $link.WorkingDirectory = $InstallDir
    $link.Description = "Hierarchy Harness"
    $link.Save()
    Write-Host "[OK]   Ярлык в меню Пуск"
}

$uninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\HierarchyHarness"
New-Item -Path $uninstallKey -Force | Out-Null
$size = [int]((Get-ChildItem -LiteralPath $InstallDir -Recurse -File | Measure-Object Length -Sum).Sum / 1KB)
$values = @{
    DisplayName = "Hierarchy Harness"; DisplayVersion = $version; Publisher = "Hierarchy Harness";
    InstallLocation = $InstallDir; DisplayIcon = $installedExe;
    UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"" + (Join-Path $InstallDir "tools\uninstall.ps1") + "`"";
}
foreach ($name in $values.Keys) { Set-ItemProperty -Path $uninstallKey -Name $name -Value $values[$name] }
Set-ItemProperty -Path $uninstallKey -Name EstimatedSize -Value $size -Type DWord
Set-ItemProperty -Path $uninstallKey -Name NoModify -Value 1 -Type DWord
Set-ItemProperty -Path $uninstallKey -Name NoRepair -Value 1 -Type DWord
Write-Host "[OK]   Запись в «Приложения и возможности»"
Write-Host "Данные остаются в $(Join-Path $env:LOCALAPPDATA 'HierarchyHarness') и не удаляются при обновлении."
exit 0
