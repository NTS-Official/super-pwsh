[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$temp = Join-Path ([IO.Path]::GetTempPath()) ("SuperPwsh-test-" + [guid]::NewGuid())
try {
    $package = Join-Path $temp 'package'
    $modules = Join-Path $temp 'modules'
    $profile = Join-Path $temp 'profile.ps1'
    New-Item -ItemType Directory -Path (Join-Path $package 'SuperPwsh'), (Join-Path $package '.artifacts'), (Join-Path $modules 'SuperPwsh') -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $root 'Install.ps1'), (Join-Path $root 'Uninstall.ps1') -Destination $package
    Copy-Item -LiteralPath (Join-Path $root '.artifacts/PSES.zip') -Destination (Join-Path $package '.artifacts/PSES.zip')
    Set-Content -LiteralPath (Join-Path $package 'SuperPwsh/SuperPwsh.psd1') -Value 'module contents'
    Set-Content -LiteralPath (Join-Path $modules 'SuperPwsh/old.txt') -Value 'previous module'
    $original = "Import-Module PSReadLine`nImport-Module syntax-highlighting`nImport-Module -Name 'PSAutocomplete' # retained`nInvoke-Expression (&starship init powershell)"
    [IO.File]::WriteAllText($profile, $original)
    & (Join-Path $package 'Install.ps1') -ModulePath $modules -ProfilePath $profile
    $installed = [IO.File]::ReadAllText($profile)
    if (-not $installed.Contains('Import-Module PSReadLine') -or -not $installed.Contains('starship init powershell') -or -not $installed.Contains('SuperPwsh saved')) { throw 'Profile settings were not preserved.' }
    if (-not (Test-Path -LiteralPath (Join-Path $modules 'SuperPwsh/PSES/PowerShellEditorServices/Start-EditorServices.ps1'))) { throw 'PSES was not installed.' }
    & (Join-Path $package 'Install.ps1') -ModulePath $modules -ProfilePath $profile
    if ([IO.File]::ReadAllText($profile) -ne $installed) { throw 'Reinstallation changed the profile.' }
    [IO.File]::AppendAllText($profile, "`n# user change`n")
    & (Join-Path $package 'Uninstall.ps1') -ModulePath $modules -ProfilePath $profile
    if ([IO.File]::ReadAllText($profile) -ne "$original`n# user change`n") { throw 'Uninstallation did not restore the profile and preserve later changes.' }
    if (-not (Test-Path -LiteralPath (Join-Path $modules 'SuperPwsh/old.txt'))) { throw 'Previous module was not restored.' }
    & (Join-Path $package 'Install.ps1') -ModulePath $modules -ProfilePath $profile
    Add-Content -LiteralPath (Join-Path $modules 'SuperPwsh/SuperPwsh.psd1') -Value 'user change'
    $rejected = $false
    try { & (Join-Path $package 'Uninstall.ps1') -ModulePath $modules -ProfilePath $profile } catch { $rejected = $true }
    if (-not $rejected -or -not (Test-Path -LiteralPath (Join-Path $modules '.SuperPwsh-previous/old.txt'))) { throw 'Uninstallation did not protect modified module files.' }
    Write-Host 'PASS installation, reinstallation, restoration, and user changes'
} finally {
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
