# Run build/publish.ps1 -NoInstaller first to prepare all native Windows helpers.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$stage = Join-Path $root "artifacts\preview-$([guid]::NewGuid().ToString('N'))"
$out = Join-Path $stage 'TeleSimple'
dotnet publish (Join-Path $root 'src\TeleSimple.App\TeleSimple.csproj') -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -p:DebugType=none -p:SatelliteResourceLanguages=en -p:InformationalVersion=0.9.0-companion.1 -o $out --nologo
if ($LASTEXITCODE) { throw 'Publish failed' }
foreach ($name in 'TeleSimple.exe','telesimple-wa.exe','telesimple-pdf.exe','tdjson.dll','ntgcalls.dll','ffmpeg.exe') {
    if (!(Test-Path -LiteralPath (Join-Path $out $name))) { throw "Missing $name" }
}
New-Item -ItemType File -Path "$out\companion.experimental" | Out-Null
Copy-Item -LiteralPath "$root\companion\README.md" -Destination "$out\Read Me.txt"
if (Get-ChildItem -LiteralPath $out -Recurse -Force | Where-Object Name -Match '^(portable\.txt|UserData|accounts|accounts\.json|settings\.json|endpoint\.json)$|\.(db|bin|pem|key|pfx|log|ppk)$') {
    throw 'Unexpected data in portable output'
}
$previous = $env:TELESIMPLE_HOME
try {
    $env:TELESIMPLE_HOME = Join-Path $stage 'test-data'
    $result = Start-Process -FilePath "$out\TeleSimple.exe" -ArgumentList '--selftest-views' -PassThru -Wait -WindowStyle Hidden
    if ($result.ExitCode) { throw 'View checks failed' }
} finally { $env:TELESIMPLE_HOME = $previous }
$dist = New-Item -ItemType Directory -Force "$root\artifacts\dist"
$zip = Join-Path $dist 'TeleSimple-0.9.0-companion.1-win-x64.zip'
[System.IO.Compression.ZipFile]::CreateFromDirectory($out, "$stage\preview.zip", 'Optimal', $true)
Copy-Item -LiteralPath "$stage\preview.zip" -Destination $zip -Force
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $(Split-Path $zip -Leaf)" | Set-Content "$zip.sha256" -Encoding ascii
Write-Host "Portable preview: $out\TeleSimple.exe"
Write-Host "Archive: $zip"
