[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$temp = Join-Path $root ('.tmp/install-' + [guid]::NewGuid())
$version = (Import-PowerShellDataFile "$root/resources/module/SuperPwsh.psd1").ModuleVersion
$assetName = "SuperPwsh-$version-win.zip"
$assetPath = Join-Path $root "dist/$assetName"
if (-not (Test-Path -LiteralPath $assetPath)) { throw 'Run Build.ps1 before testing installation.' }
$releaseUrl = 'https://github.com/NTS-Official/super-pwsh/releases'
$assetUrl = "$releaseUrl/download/v$version/$assetName"
$psesArchive = Join-Path $root '.tmp/PSES.zip'
if (-not (Test-Path -LiteralPath $psesArchive)) { $psesArchive = Join-Path $temp 'PSES.zip' }
$oldTemp, $oldTmp = $env:TEMP, $env:TMP

# Serve this build as the latest release. Use the real ZIP, hash check and installer.
function Invoke-WebRequest([string]$Uri, [string]$Method, [string]$OutFile) {
    switch ($Uri) {
        "$releaseUrl/latest" {
            if ($Method -ne 'Head') { throw 'Expected a release redirect lookup.' }
            return @{ BaseResponse = @{ RequestMessage = @{ RequestUri = [uri]"$releaseUrl/tag/v$version" } } }
        }
        "$assetUrl.sha256" { [IO.File]::WriteAllText($OutFile, $checksum) }
        $assetUrl { Copy-Item -LiteralPath $assetPath -Destination $OutFile }
        default {
            if ($Uri -notlike 'https://github.com/PowerShell/PowerShellEditorServices/releases/download/*/PowerShellEditorServices.zip') {
                throw "Unexpected download $Uri"
            }
            if (-not (Test-Path -LiteralPath $psesArchive)) {
                Microsoft.PowerShell.Utility\Invoke-WebRequest -Uri $Uri -OutFile $psesArchive
            }
            Copy-Item -LiteralPath $psesArchive -Destination $OutFile
        }
    }
}

try {
    $package = Join-Path $temp 'package'
    $modules = Join-Path $temp 'modules'
    $profile = Join-Path $temp 'profile.ps1'
    New-Item -ItemType Directory -Path (Join-Path $modules 'SuperPwsh') -Force | Out-Null
    $env:TEMP = $env:TMP = $temp
    Expand-Archive -LiteralPath $assetPath -DestinationPath $package
    foreach ($file in 'docs/configurations.md','resources/examples/super-pwsh.yml','SuperPwsh/super-pwsh.yml',
                      'SuperPwsh/lib/YamlDotNet.dll','licenses/LICENSE.MIT','licenses/overview.md') {
        if (-not [IO.File]::Exists((Join-Path $package $file))) { throw "Package is missing $file" }
    }
    if (-not [IO.File]::ReadAllText("$package/licenses/overview.md").Contains('YamlDotNet | 18.1.2')) { throw 'Missing YamlDotNet notice' }
    Set-Content -LiteralPath (Join-Path $modules 'SuperPwsh/old.txt') -Value 'previous module'
    $original = "Import-Module PSReadLine`nImport-Module syntax-highlighting`nImport-Module -Name 'PSAutocomplete' # retained`nInvoke-Expression (&starship init powershell)"
    [IO.File]::WriteAllText($profile, $original)
    $remote = [scriptblock]::Create((Get-Content -LiteralPath "$root/resources/Install.ps1" -Raw))
    $checksum = "$('0' * 64)  $assetName"
    try {
        & $remote -SkipDefenderPrompt -ModulePath $modules -ProfilePath $profile
        throw 'The installer accepted a mismatched checksum.'
    } catch [IO.InvalidDataException] {
        if (-not $_.Exception.Message.Contains($assetName)) { throw }
    }
    if ([IO.File]::ReadAllText($profile) -ne $original -or -not (Test-Path -LiteralPath "$modules/SuperPwsh/old.txt")) {
        throw 'Checksum failure modified the existing installation.'
    }
    $checksum = Get-Content -LiteralPath "$assetPath.sha256" -Raw
    & $remote -SkipDefenderPrompt -ModulePath $modules -ProfilePath $profile
    if ((Import-PowerShellDataFile "$modules/SuperPwsh/SuperPwsh.psd1").ModuleVersion -ne $version) { throw 'Wrong module version.' }
    $installed = [IO.File]::ReadAllText($profile)
    if (-not $installed.Contains('Import-Module PSReadLine') -or -not $installed.Contains('starship init powershell') -or -not $installed.Contains('SuperPwsh saved')) { throw 'Profile settings were not preserved.' }
    if (-not (Test-Path -LiteralPath (Join-Path $modules 'SuperPwsh/PSES/PowerShellEditorServices/Start-EditorServices.ps1'))) { throw 'PSES was not installed.' }
    $statePath = Join-Path $modules '.SuperPwsh-install.json'
    $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    $current = $state.Block
    if ($current.Contains('Enable-SuperPwsh')) { throw 'The profile bypassed startup.autoEnable' }
    $config = Join-Path $temp '启动.yml'
    $settings = 'startup: {autoEnable: false, scripts: [first.ps1, broken.ps1, last.ps1]}'
    [IO.File]::WriteAllText($config, $settings)
    [IO.File]::WriteAllText("$temp/first.ps1", @'
$startupOrder = 'first'
function Get-TestStartup { $startupOrder }
Set-Alias -Name TestStartupAlias -Value Get-TestStartup
'@)
    [IO.File]::WriteAllText("$temp/broken.ps1", '$startupOrder += ",broken"; throw "expected script failure"')
    [IO.File]::WriteAllText("$temp/last.ps1", '$startupOrder += ",last"')
    # Only replace the interactive host check. Run the actual managed block in a profile-free child.
    $testProfile = Join-Path $temp 'interactive.ps1'
    [IO.File]::WriteAllText($testProfile, [regex]::Replace($current, '(?m)^if \(.*\) \{$', 'if ($$true) {'))
    & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -NoLogo -NonInteractive -Command {
        param($root, $config, $testProfile)
        $ErrorActionPreference = 'Stop'
        $env:PSModulePath = "$root;$env:PSModulePath"
        $global:SuperPwshConfigPath = $config
        $global:PROFILE = $testProfile
        $warnings = @(. $PROFILE 3>&1)
        if ($warnings.Count -ne 1 -or "$warnings" -notmatch 'broken.ps1' -or (Get-SuperPwshStatus).Enabled) {
            throw "Unexpected startup result $warnings"
        }
        Set-SuperPwshOption -Path $config
        Import-Module SuperPwsh -Force
        if ($startupOrder -cne 'first,broken,last' -or (TestStartupAlias) -cne $startupOrder) {
            throw 'Unexpected startup order, repeated execution or missing profile definitions.'
        }
        Remove-Module SuperPwsh
    } -Args $modules,$config,$testProfile
    if ($LASTEXITCODE) { throw 'Profile integration failed' }
    Write-Host 'PASS scripts in profile scope, alias, function, variable, failure recovery and no re-execution'

    # Reproduce the block and state written by the previous installer, including its leading newline.
    $guard = [regex]::Match($current, '(?m)^if \(.*\) \{$').Value
    $legacy = "`n# SuperPwsh begin`n$guard`n    Import-Module SuperPwsh`n    Enable-SuperPwsh`n}`n# SuperPwsh end`n"
    $state.Block = $legacy
    $state | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $statePath -Encoding utf8NoBOM
    $oldProfile = $installed.Replace($current, $legacy) + "`n# user change`n"
    $edited = $oldProfile.Replace('    Enable-SuperPwsh', '    # customized')
    [IO.File]::WriteAllText($profile, $edited)
    $rejected = $false
    try { & (Join-Path $package 'Install.ps1') -SkipDefenderPrompt -ModulePath $modules -ProfilePath $profile } catch { $rejected = $true }
    if (-not $rejected -or [IO.File]::ReadAllText($profile) -cne $edited) { throw 'Modified legacy block was overwritten' }
    [IO.File]::WriteAllText($profile, $oldProfile)
    & (Join-Path $package 'Install.ps1') -SkipDefenderPrompt -ModulePath $modules -ProfilePath $profile
    $installed += "`n# user change`n"
    if ([IO.File]::ReadAllText($profile) -cne $installed -or (Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json).Block -cne $current) {
        throw 'Legacy profile and installation record did not migrate together'
    }
    # Keep a real stdio server alive across the update, as an open terminal would.
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    $serverScript = Join-Path $modules 'SuperPwsh/PSES/PowerShellEditorServices/Start-EditorServices.ps1'
    foreach ($arg in '-NoLogo','-NoProfile','-NonInteractive','-File',$serverScript,'-HostName','SuperPwsh',
        '-HostProfileId','SuperPwsh','-HostVersion',$version,'-SessionDetailsPath',"$temp/session.json",
        '-LogPath',"$temp/server.log",'-LogLevel','Error','-Stdio','-LanguageServiceOnly') {
        $start.ArgumentList.Add($arg)
    }
    $server = [Diagnostics.Process]::Start($start)
    try {
        if ($server.WaitForExit(1500)) { throw "PSES exited before reinstall: $($server.StandardError.ReadToEnd())" }
        & (Join-Path $package 'Install.ps1') -SkipDefenderPrompt -ModulePath $modules -ProfilePath $profile
        if (-not $server.HasExited) { throw 'Reinstallation left the old PSES running' }
        Write-Host 'PASS stopped the installed PSES before replacing files'
    } finally {
        if (-not $server.HasExited) { $server.Kill(); $server.WaitForExit() }
        $server.Dispose()
    }
    if ([IO.File]::ReadAllText($profile) -ne $installed) { throw 'Reinstallation changed the profile.' }
    & (Join-Path $package 'Uninstall.ps1') -ModulePath $modules -ProfilePath $profile
    if ([IO.File]::ReadAllText($config) -cne $settings) { throw 'Upgrade or uninstall changed the user YAML' }
    if ([IO.File]::ReadAllText($profile) -ne "$original`n# user change`n") { throw 'Uninstallation did not restore the profile and preserve later changes.' }
    if (-not (Test-Path -LiteralPath (Join-Path $modules 'SuperPwsh/old.txt'))) { throw 'Previous module was not restored.' }
    & (Join-Path $package 'Install.ps1') -SkipDefenderPrompt -ModulePath $modules -ProfilePath $profile
    Add-Content -LiteralPath (Join-Path $modules 'SuperPwsh/SuperPwsh.psd1') -Value 'user change'
    $rejected = $false
    try { & (Join-Path $package 'Uninstall.ps1') -ModulePath $modules -ProfilePath $profile } catch { $rejected = $true }
    if (-not $rejected -or -not (Test-Path -LiteralPath (Join-Path $modules '.SuperPwsh-previous/old.txt'))) { throw 'Uninstallation did not protect modified module files.' }
    Write-Host 'PASS checksum rejection, one-line install, ZIP reinstall, restoration, and user changes'
} finally {
    $env:TEMP, $env:TMP = $oldTemp, $oldTmp
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
