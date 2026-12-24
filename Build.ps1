[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
& dotnet build (Join-Path $root 'src/SuperPwsh/SuperPwsh.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }
$dist = Join-Path $root 'dist'
$stage = Join-Path ([IO.Path]::GetTempPath()) ("SuperPwsh-package-" + [guid]::NewGuid())
$archive = Join-Path $dist 'SuperPwsh-0.1.0-win.zip'
try {
    New-Item -ItemType Directory -Path $stage, $dist -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $root 'bin/Release/SuperPwsh') -Destination $stage -Recurse
    foreach ($name in @('README.md', 'README.en.md', 'LICENSE.PSAutocomplete', 'THIRD-PARTY-NOTICES.md', 'Install.ps1', 'Uninstall.ps1')) {
        Copy-Item -LiteralPath (Join-Path $root $name) -Destination $stage
    }
    if (Test-Path -LiteralPath (Join-Path $root 'docs')) { Copy-Item -LiteralPath (Join-Path $root 'docs') -Destination $stage -Recurse }
    Copy-Item -LiteralPath (Join-Path $root 'examples') -Destination $stage -Recurse
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $archive
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$archive.sha256", "$hash  $([IO.Path]::GetFileName($archive))`n", [Text.UTF8Encoding]::new($false))
    Write-Host "Created $archive"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
