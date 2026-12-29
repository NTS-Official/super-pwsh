$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../resources/module/NativeAdapterWorker.ps1"
. "$PSScriptRoot/../resources/module/NativeValues.ps1"

function Assert-NativeValue($Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

$temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
$root = [IO.Path]::Join($temp, ('SuperPwsh-NativeValues-' + [guid]::NewGuid()))
$null = [IO.Directory]::CreateDirectory($root)
try {
    $manifest = Join-Path $root 'package.json'
    [IO.File]::WriteAllText($manifest, '{"scripts":{"dev":"throw-if-run","with spaces":"throw-if-run","x;evil":"throw-if-run"}}')
    foreach ($tool in 'npm','pnpm','bun') {
        $rows = @(Get-NativeValueCompletion $tool '' $root @($tool,'run',''))
        Assert-NativeValue ('dev' -cin $rows.ListItemText) "$tool did not offer the project script."
        Assert-NativeValue ("'with spaces'" -cin $rows.CompletionText) "$tool did not quote the script name."
        Assert-NativeValue ("'x;evil'" -cin $rows.CompletionText) "$tool did not treat the script name as a literal."
    }
    [IO.File]::WriteAllText($manifest, '{"scripts":{"serve":"throw-if-run"}}')
    [IO.File]::SetLastWriteTimeUtc($manifest, [DateTime]::UtcNow.AddSeconds(-5))
    $rows = @(Get-NativeValueCompletion npm '' $root @('npm','run',''))
    Assert-NativeValue ('serve' -cin $rows.ListItemText -and 'dev' -cnotin $rows.ListItemText) 'package.json changes did not clear the cached names.'
    [IO.File]::WriteAllText($manifest, '{ "scripts": ')
    $rows = @(Get-NativeValueCompletion npm '' $root @('npm','run',''))
    Assert-NativeValue ($rows.Count -eq 0) 'An invalid manifest returned a stale completion.'

    $config = Join-Path $root 'ssh_config'
    $include = Join-Path $root 'extra.conf'
    [IO.File]::WriteAllText($include, 'Host other-host !excluded-host also-host* # comment')
    $configContents = @('Host dev-host dev-alias','  HostName 127.0.0.1',('Include "{0}"' -f $include))
    [IO.File]::WriteAllLines($config, $configContents)
    $rows = @(Get-NativeValueCompletion ssh '' $root @('ssh','-F',$config,'alice@'))
    Assert-NativeValue ('alice@dev-host' -cin $rows.ListItemText) 'SSH did not read a literal host alias.'
    Assert-NativeValue ('alice@other-host' -cin $rows.ListItemText) 'SSH did not read a literal alias from Include.'
    Assert-NativeValue ($rows.Count -eq 3) 'SSH offered a hostname, comment, negated pattern, or wildcard.'
    $rows = @(Get-NativeValueCompletion ssh '' $root @('ssh','-F',$config,'dev-host',''))
    Assert-NativeValue ($rows.Count -eq 0) 'SSH offered a host alias after the destination.'

    [IO.File]::WriteAllText((Join-Path $root 'CMakePresets.json'),
        '{"version":4,"include":["extra-presets.json"],"configurePresets":[{"name":"visible"},{"name":"hidden","hidden":true}],"buildPresets":[{"name":"build-dev"}]}')
    [IO.File]::WriteAllText((Join-Path $root 'extra-presets.json'), '{"version":4,"configurePresets":[{"name":"included"}]}')
    $rows = @(Get-NativeValueCompletion cmake '' $root @('cmake','--preset',''))
    Assert-NativeValue ('visible' -cin $rows.ListItemText -and 'included' -cin $rows.ListItemText -and $rows.Count -eq 2) 'CMake configure presets omitted a visible include or offered a hidden preset.'
    $rows = @(Get-NativeValueCompletion cmake '' $root @('cmake','--build','--preset=b'))
    Assert-NativeValue ('--preset=build-dev' -cin $rows.CompletionText) 'CMake did not preserve the attached preset prefix.'

    $cmake = Get-Command cmake -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmake) {
        $rows = @(Get-NativeValueCompletion cmake $cmake.Path $root @('cmake','-G',''))
        Assert-NativeValue ($rows.Count -gt 0) 'CMake returned no installed generators.'
    } else { Write-Host 'Skipped CMake generator query because cmake is missing.' }

    $git = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($git) {
        $repo = Join-Path $root 'repo'
        $null = [IO.Directory]::CreateDirectory($repo)
        $null = Invoke-AdapterExe $git.Path @('init','--quiet') $repo
        $null = Invoke-AdapterExe $git.Path @('remote','add','fixture-origin','https://example.invalid/repository') $repo
        $rows = @(Get-NativeValueCompletion git $git.Path $root @('git','-C','repo','push','fix'))
        Assert-NativeValue ('fixture-origin' -cin $rows.ListItemText) 'Git did not read the selected repository remote.'
        $null = Invoke-AdapterExe $git.Path @('init','--quiet') $root
        $rows = @(Get-NativeValueCompletion git $git.Path $root @('git','push',''))
        Assert-NativeValue ('fixture-origin' -cnotin $rows.ListItemText) 'Git returned a different repository remote.'
    } else { Write-Host 'Skipped Git queries because git is missing.' }

    $rows = @(Get-NativeValueCompletion git '' $root @('git','checkout','--',''))
    Assert-NativeValue ($rows.Count -eq 0) 'Git queried branch refs after the end of options.'
    $rows = @(Get-NativeValueCompletion docker '' $root @('docker','exec','--user',''))
    Assert-NativeValue ($rows.Count -eq 0) 'Docker queried container names in the user slot.'
    $rows = @(Get-NativeValueCompletion docker '' $root @('docker','exec','my-container',''))
    Assert-NativeValue ($rows.Count -eq 0) 'Docker queried more container names after the target container.'
    $rows = @(Get-NativeValueCompletion docker '' $root @('docker','compose','up','--timeout',''))
    Assert-NativeValue ($rows.Count -eq 0) 'Docker queried Compose services in the timeout slot.'

    if ($IsWindows) {
        $rows = @(Get-NativeValueCompletion taskkill '' $root @('taskkill','/PID',"$PID"))
        Assert-NativeValue ("$PID" -in $rows.ListItemText) 'taskkill did not offer the current PowerShell PID.'
        $rows = @(Get-NativeValueCompletion taskkill '' $root @('taskkill','/IM','pwsh'))
        Assert-NativeValue ('pwsh.exe' -in $rows.ListItemText) 'taskkill did not offer the current PowerShell image.'
        $rows = @(Get-NativeValueCompletion sc '' $root @('sc.exe','query','RpcSs'))
        Assert-NativeValue ('RpcSs' -in $rows.ListItemText) 'sc.exe did not offer the Windows RPC service.'
        $rows = @(Get-NativeValueCompletion schtasks '' $root @('schtasks','/Run','/TN',''))
        if (!$rows.Count) { Write-Host 'No readable scheduled tasks were returned.' }
        Assert-NativeValue (@($rows | Where-Object { !$_.ListItemText.StartsWith('\') }).Count -eq 0) 'schtasks returned a task name without its folder path.'
        $rows = @(Get-NativeValueCompletion wsl '' $root @('wsl','-d',''))
        if (!$rows.Count) { Write-Host 'No installed WSL distribution was returned.' }
    }
    Write-Host 'Native value tests passed.'
} finally {
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($root)) -eq $temp) {
        [IO.Directory]::Delete($root, $true)
    }
}
