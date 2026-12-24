[CmdletBinding()]
param(
    [string]$ModulePath = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'PowerShell/Modules'),
    [string]$ProfilePath = $PROFILE.CurrentUserCurrentHost
)
$ErrorActionPreference = 'Stop'
$modulePath = [IO.Path]::GetFullPath($ModulePath)
$profilePath = [IO.Path]::GetFullPath($ProfilePath)
$destination = Join-Path $modulePath 'SuperPwsh'
$statePath = Join-Path $modulePath '.SuperPwsh-install.json'
$backupPath = Join-Path $modulePath '.SuperPwsh-previous'
if (-not (Test-Path -LiteralPath $statePath)) { Write-Host 'SuperPwsh has no managed installation.'; return }
$state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
if ($state.ProfilePath -ne $profilePath) { throw "Installation uses a different profile: $($state.ProfilePath)" }
if (-not (Test-Path -LiteralPath $destination)) { throw 'Installed module is missing. Existing backup was kept.' }
$files = @(Get-ChildItem -LiteralPath $destination -File -Recurse)
if ($files.Count -ne @($state.Files).Count) { throw 'Installed module has changed. Existing files and backup were kept.' }
foreach ($file in $state.Files) {
    $path = Join-Path $destination $file.Path
    if (-not (Test-Path -LiteralPath $path) -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $file.Hash) { throw 'Installed module has changed. Existing files and backup were kept.' }
    if ($path.EndsWith('.dll')) { [IO.File]::Open($path, 'Open', 'ReadWrite', 'None').Dispose() }
}
if ($state.HadModule -and -not (Test-Path -LiteralPath $backupPath)) { throw 'Previous module backup is missing.' }
if (-not (Test-Path -LiteralPath $profilePath)) { throw 'Profile is missing. Existing files and backup were kept.' }
$profileText = [IO.File]::ReadAllText($profilePath)
if (-not $profileText.Contains($state.Block)) { throw 'The SuperPwsh profile block was changed or removed. Existing files and backup were kept.' }
foreach ($replacement in $state.Replacements) {
    if (-not $profileText.Contains($replacement.Replacement)) { throw 'A managed profile line was changed or removed. Existing files and backup were kept.' }
}
$profileText = $profileText.Replace($state.Block, '')
foreach ($replacement in $state.Replacements) { $profileText = $profileText.Replace($replacement.Replacement, $replacement.Original) }
[IO.File]::WriteAllText($profilePath, $profileText, [Text.UTF8Encoding]::new($false))
if (-not $state.ProfileExisted -and $profileText.Length -eq 0) { Remove-Item -LiteralPath $profilePath }
Remove-Item -LiteralPath $destination -Recurse -Force
if ($state.HadModule) { Move-Item -LiteralPath $backupPath -Destination $destination }
Remove-Item -LiteralPath $statePath -Force
Write-Host 'Uninstalled SuperPwsh.'
