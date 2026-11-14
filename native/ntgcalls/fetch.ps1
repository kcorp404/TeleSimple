<#
.SYNOPSIS
  Downloads the pinned NTgCalls release (Telegram call media engine, LGPL-3.0) used for
  voice/video calls, verifies its SHA-256 and extracts ntgcalls.dll into native/ntgcalls/bin.
  TeleSimple loads the DLL dynamically; replace it with a build of your own if you prefer.
#>
$ErrorActionPreference = "Stop"
$version = "v3.0.5"
$zipSha256 = "880e4a0c0123b7d92a60649097f5846c84f85830ac6e608020387aeb26e71d07"
$dllSha256 = "7c277b047210d45f39c2eabd8f6d975c02cb0782251acb997d0abaf9e8e1230d"
$bin = Join-Path $PSScriptRoot "bin"
$dll = Join-Path $bin "ntgcalls.dll"
if ((Test-Path $dll) -and ((Get-FileHash $dll -Algorithm SHA256).Hash -eq $dllSha256)) { Write-Host "ntgcalls $version present"; return }

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("ntgcalls-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force $tmp | Out-Null
try {
    $zip = Join-Path $tmp "ntgcalls.zip"
    Invoke-WebRequest "https://github.com/pytgcalls/ntgcalls/releases/download/$version/ntgcalls.windows-x86_64-shared_libs.zip" -OutFile $zip
    if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $zipSha256) { throw "ntgcalls download failed verification" }
    Expand-Archive $zip (Join-Path $tmp "x")
    New-Item -ItemType Directory -Force $bin | Out-Null
    Copy-Item (Join-Path $tmp "x\lib\Release\ntgcalls.dll") $dll -Force
    if ((Get-FileHash $dll -Algorithm SHA256).Hash -ne $dllSha256) { throw "ntgcalls.dll failed verification" }
    Write-Host "ntgcalls $version installed"
} finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
