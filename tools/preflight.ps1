# End-user preflight: verifies WebView2 Runtime, Git and the optional CLI adapters before first run.
$ErrorActionPreference = "Continue"
$ok = $true

function Check([string]$name, [bool]$condition, [string]$hint) {
    if ($condition) { Write-Host ("[OK]   " + $name) }
    else { Write-Host ("[FAIL] " + $name + " - " + $hint); $script:ok = $false }
}

# WebView2 Runtime: the app host refuses to start without it; this check lets the user fix it beforehand.
$webview = $false
foreach ($key in @("HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}",
                   "HKLM:\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}",
                   "HKCU:\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}")) {
    if (Test-Path $key) { $webview = $true; break }
}
Check "WebView2 Runtime" $webview "Install Evergreen WebView2 Runtime (https://developer.microsoft.com/microsoft-edge/webview2/)."

$git = Get-Command git -ErrorAction SilentlyContinue
Check "Git for Windows" ($null -ne $git) "Install Git for Windows; worktree projects need it."

$claudeCommand = Get-Command claude.exe -ErrorAction SilentlyContinue
$claudePath = if ($null -ne $claudeCommand) { $claudeCommand.Source } else { $null }
if (-not $claudePath) {
    $candidates = @((Join-Path $env:USERPROFILE '.local\bin\claude.exe'))
    $extensions = Join-Path $env:USERPROFILE '.vscode\extensions'
    if (Test-Path -LiteralPath $extensions) {
        $candidates += Get-ChildItem -LiteralPath $extensions -Directory -Filter 'anthropic.claude-code-*' |
            Sort-Object Name -Descending | ForEach-Object { Join-Path $_.FullName 'resources\native-binary\claude.exe' }
    }
    $claudePath = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if ($claudePath) {
    Write-Host ("[OK]   Claude Code CLI: " + (& $claudePath --version 2>$null))
    Write-Host ("       Executable: " + $claudePath)
    Write-Host "       Sign-in happens through the Claude Code account (claude auth login), not an API key."
} else {
    Write-Host "[SKIP] Claude Code CLI not found - the Claude adapter will be unavailable; other providers keep working."
}

$codex = Get-Command codex -ErrorAction SilentlyContinue
if ($null -ne $codex) {
    Write-Host ("[OK]   Codex CLI: " + (& codex --version 2>$null))
    Write-Host "       NOTE: the Codex adapter is admitted only after its tool-isolation boundary is verified."
} else {
    Write-Host "[SKIP] Codex CLI not found - the Codex adapter is unavailable; other providers keep working."
}

Write-Host "The API provider needs any OpenAI-compatible server (Ollama, llama.cpp server, vLLM, LM Studio); check its /v1 address in the app."

if (-not $ok) { exit 1 }
