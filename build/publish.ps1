<#
.SYNOPSIS
  Builds a release of TeleSimple: self-contained win-x64 publish (ReadyToRun) and, when Inno Setup 6
  is installed, a per-user installer.

.EXAMPLE
  pwsh build/publish.ps1            # publish + installer
  pwsh build/publish.ps1 -NoInstaller
#>
param(
    [switch]$NoInstaller,
    [switch]$SkipTests
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root "artifacts\publish"
$dist = Join-Path $root "artifacts\dist"

# 1. MSVC runtime for TDLib (app-local deployment; no VC++ redistributable install required).
$vcDest = Join-Path $PSScriptRoot "vcruntime"
New-Item -ItemType Directory -Force $vcDest | Out-Null
$needed = "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll"
if (($needed | Where-Object { -not (Test-Path (Join-Path $vcDest $_)) }).Count -gt 0) {
    $crt = Get-ChildItem "${env:ProgramFiles}\Microsoft Visual Studio\*\*\VC\Redist\MSVC\*\x64\Microsoft.VC14*.CRT" -Directory -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1
    $source = if ($crt) { $crt.FullName } else { "$env:WINDIR\System32" }
    foreach ($f in $needed) { Copy-Item (Join-Path $source $f) $vcDest -Force }
    Write-Host "MSVC runtime copied from $source"
}

# 1b. WhatsApp bridge (Rust). Needs a stable Rust toolchain (rustup); skipped with a warning otherwise.
$bridgeDir = Join-Path $root "native\wa-bridge"
$bridgeExe = Join-Path $bridgeDir "target\release\telesimple-wa.exe"
if (Get-Command cargo -ErrorAction SilentlyContinue) {
    Push-Location $bridgeDir
    try {
        cargo build --release
        if ($LASTEXITCODE -ne 0) { throw "WhatsApp bridge build failed" }
    } finally { Pop-Location }
} elseif (-not (Test-Path $bridgeExe)) {
    Write-Warning "cargo not found and no prebuilt bridge: the release will not support WhatsApp accounts."
}

# 1c. Call media engine (NTgCalls, pinned and hash-verified).
& (Join-Path $root "native\ntgcalls\fetch.ps1")

# 2. Tests
if (-not $SkipTests) {
    dotnet test (Join-Path $root "tests\TeleSimple.Tests") -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "Tests failed" }
}

# 3. Publish
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish (Join-Path $root "src\TeleSimple.App\TeleSimple.csproj") -c Release -r win-x64 --self-contained true `
    -p:PublishReadyToRun=true -p:DebugType=none -p:SatelliteResourceLanguages=en -o $out --nologo
if ($LASTEXITCODE -ne 0) { throw "Publish failed" }

foreach ($f in "TeleSimple.exe", "tdjson.dll", "libcrypto-3-x64.dll", "libssl-3-x64.dll", "z.dll", "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll") {
    if (-not (Test-Path (Join-Path $out $f))) { throw "Missing $f in publish output" }
}
if ((Test-Path $bridgeExe) -and -not (Test-Path (Join-Path $out "telesimple-wa.exe"))) { throw "Missing telesimple-wa.exe in publish output" }
if (-not (Test-Path (Join-Path $out "ntgcalls.dll"))) { throw "Missing ntgcalls.dll in publish output" }
$size = (Get-ChildItem $out -Recurse | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("Published to {0} ({1:N0} MB)" -f $out, $size)

# 4. Installer
if (-not $NoInstaller) {
    $iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "${env:ProgramFiles}\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) { Write-Warning "Inno Setup 6 not found; skipping installer."; return }
    New-Item -ItemType Directory -Force $dist | Out-Null
    & $iscc /Q "/DPublishDir=$out" "/DOutputDir=$dist" (Join-Path $PSScriptRoot "TeleSimple.iss")
    if ($LASTEXITCODE -ne 0) { throw "Installer build failed" }
    Get-ChildItem $dist -Filter *.exe | ForEach-Object { Write-Host ("Installer: {0} ({1:N1} MB)" -f $_.FullName, ($_.Length / 1MB)) }
}
