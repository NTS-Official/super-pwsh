[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
& dotnet build (Join-Path $root 'SuperPwsh.fsproj') -c Release
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }
$dist = Join-Path $root 'dist'
$stage = Join-Path $root ('.tmp/package-' + [guid]::NewGuid())
$resources = Join-Path $root 'resources'
$version = (Import-PowerShellDataFile (Join-Path $resources 'module/SuperPwsh.psd1')).ModuleVersion
$archive = Join-Path $dist "SuperPwsh-$version-win.zip"
try {
    $packageResources = Join-Path $stage 'resources'
    New-Item -ItemType Directory -Path $packageResources, $dist -Force | Out-Null
    Copy-Item -LiteralPath "$root/bin/Release/SuperPwsh", "$root/licenses", "$root/docs" -Destination $stage -Recurse
    Copy-Item -LiteralPath "$root/README.md", "$root/LICENSE", "$resources/Install.ps1", "$resources/Uninstall.ps1" -Destination $stage
    Copy-Item -LiteralPath "$resources/README.en.md", "$resources/assets", "$resources/examples" -Destination $packageResources -Recurse
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $archive -Force
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$archive.sha256", "$hash  $([IO.Path]::GetFileName($archive))`n", [Text.UTF8Encoding]::new($false))
    Write-Host "Created $archive"
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
