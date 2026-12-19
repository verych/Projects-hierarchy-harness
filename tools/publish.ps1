# Builds the distributable package: frontend bundle + self-contained Windows x64 host + checksum.
# Usage: powershell -File tools\publish.ps1 [-OutDir dist]
param(
    [string]$OutDir = "dist"
)
$ErrorActionPreference = "Stop"
Set-Location -LiteralPath (Join-Path $PSScriptRoot "..")

Write-Host "1/5 Frontend build (npm ci if needed, then vite build into Harness.App/wwwroot)"
Push-Location src\Harness.Web
try {
    if (-not (Test-Path "node_modules")) {
        npm.cmd ci
        if ($LASTEXITCODE -ne 0) { throw "npm ci failed" }
    }
    npm.cmd run build
    if ($LASTEXITCODE -ne 0) { throw "frontend build failed" }
} finally { Pop-Location }

Write-Host "2/5 dotnet publish (self-contained win-x64)"
# A fresh staging directory prevents removed DLLs/assets from leaking out of an older package.
$outputRoot = [IO.Path]::GetFullPath($OutDir)
$publish = Join-Path $outputRoot ("publish-" + [Guid]::NewGuid().ToString('N'))
dotnet publish src\Harness.App\Harness.App.csproj -c Release -r win-x64 --self-contained true `
    -o $publish -p:PublishSingleFile=false -p:IncludeAllContentForSelfExtract=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# The MCP bridge is its own process in broker\ with its own runtime: the build-time copy of Harness.App
# is framework-dependent and would not start on a machine without .NET.
Write-Host "3/5 MCP bridge (self-contained, broker\)"
$broker = Join-Path $publish "broker"
if (Test-Path -LiteralPath $broker) {
    $brokerFull = [IO.Path]::GetFullPath($broker)
    if (-not $brokerFull.StartsWith($publish.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Broker staging directory is outside the generated publish directory"
    }
    if ((Get-Item -LiteralPath $brokerFull).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Broker staging directory must not be a link"
    }
    Remove-Item -LiteralPath $brokerFull -Recurse -Force
}
dotnet publish src\Harness.ToolBroker\Harness.ToolBroker.csproj -c Release -r win-x64 --self-contained true -o $broker -p:PublishSingleFile=false
if ($LASTEXITCODE -ne 0) { throw "bridge publish failed" }
if (-not (Test-Path (Join-Path $broker "Harness.ToolBroker.exe"))) { throw "bridge executable missing in broker\" }

Write-Host "4/5 Package"
New-Item -ItemType Directory -Path (Join-Path $publish "tools"), (Join-Path $publish "docs") -Force | Out-Null
Copy-Item -LiteralPath "tools\preflight.ps1" -Destination (Join-Path $publish "tools\preflight.ps1")
foreach ($script in @("install.ps1", "uninstall.ps1")) { Copy-Item -LiteralPath ("tools\" + $script) -Destination (Join-Path $publish ("tools\" + $script)) }
Copy-Item -LiteralPath "tools\Install.cmd" -Destination (Join-Path $publish "Install.cmd")
Copy-Item -LiteralPath "docs\user-guide.md" -Destination (Join-Path $publish "docs\user-guide.md")
foreach ($doc in @("LICENSE", "THIRD_PARTY_NOTICES.md")) {
    if (Test-Path -LiteralPath $doc) { Copy-Item -LiteralPath $doc -Destination (Join-Path $publish $doc) }
}
$version = (Select-String -Path "src\Harness.App\Harness.App.csproj" -Pattern "<Version>(.*)</Version>").Matches[0].Groups[1].Value
$zip = Join-Path $OutDir ("HierarchyHarness-{0}-win-x64.zip" -f $version)
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
Compress-Archive -Path (Join-Path $publish "*") -DestinationPath $zip -ErrorAction Stop
if (-not (Test-Path -LiteralPath $zip -PathType Leaf)) { throw "Package was not created" }

Write-Host "5/5 Checksum"
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256 -ErrorAction Stop).Hash
if (-not $hash) { throw "Package checksum is missing" }
Set-Content -LiteralPath ($zip + ".sha256") -Value $hash
Write-Host ("Package: " + $zip)
Write-Host ("Unpacked: " + $publish)
Write-Host ("SHA256:  " + $hash)
