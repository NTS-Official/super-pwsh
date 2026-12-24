[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$module = Join-Path $root 'bin/Release/SuperPwsh'
. (Join-Path $module 'NativeHelp.ps1')

$page = ConvertFrom-NativeHelp @'
Available Commands:
  generate    Generate sources
Options:
  -s, --style {flat,compact}  Choose style
  --color <WHEN>    Color output
      [possible values: auto, always, never]
  /R:COUNT    Retries
  -o FILE, --output FILE   Write to file
'@
if ($page.Commands['generate'] -ne 'Generate sources') { throw 'Missing subcommand' }
if ($page.Options['-o'] -ne 'Write to file' -or $page.Options['--output'] -ne 'Write to file') { throw 'Option aliases' }
if ($page.Options['/R'] -ne 'Retries' -or $page.Choices['-s'][1] -ne 'compact' -or $page.Choices['--color'][2] -ne 'never') { throw 'Missing choices' }

function Assert-Candidate([string]$Line, [string]$Expected) {
    $actual = [Management.Automation.CommandCompletion]::CompleteInput($Line,$Line.Length,$null).CompletionMatches
    if ($Expected -cnotin $actual.CompletionText) {
        Get-SuperPwshNativeAdapter | Where-Object Enabled | Format-Table Name,State,Kind,CandidateCount | Out-String | Write-Host
        throw "[$Line] missing $Expected"
    }
}
Import-Module (Join-Path $module 'SuperPwsh.psd1')
$temp = [IO.Directory]::CreateTempSubdirectory('SuperPwsh-help-').FullName
try {
    $scriptPath = Join-Path $temp '__pwsh.ps1'
    $source = 'Register-ArgumentCompleter -Native -CommandName pwsh -ScriptBlock { "from-first" }'
    [IO.File]::WriteAllText($scriptPath,$source)
    Set-SuperPwshOption @{
        AutoLoadNativeCompleters=$true
        NativeAdapters=@()
        NativeHelpCommands=@('cmake','ninja','uv')
        NativeCompletionScripts=@{pwsh=$scriptPath}
    }
    foreach ($query in @(@('cmake --pre','--preset'),@('ninja --ver','--version'),@('uv run --act','--active'))) {
        if (!(Get-Command ($query[0].Split(' ')[0]+'.exe') -ErrorAction Ignore)) { "SKIP $($query[0])"; continue }
        Assert-Candidate $query[0] $query[1]
    }
    Assert-Candidate 'pwsh from' 'from-first'
    [IO.File]::WriteAllText($scriptPath,$source.Replace('first','second'))
    Assert-Candidate 'pwsh from' 'from-second'
    if (!(Get-SuperPwshNativeAdapter | Where-Object { $_.Kind -eq 'File' -and $_.CandidateCount -gt 0 })) { throw 'Adapter status missing' }
    Clear-SuperPwshCompletionCache
    if (Get-SuperPwshNativeAdapter | Where-Object State -ne NotLoaded) { throw 'Stale cache' }
    foreach ($patch in @(@{NativeHelpCommands=@('../abc')},@{NativeHelpCommands=@('pwsh')},@{NativeCompletionScripts=@{test='relative.ps1'}},@{NativeCompletionTimeoutMs=0})) {
        $rejected=$false
        try { Set-SuperPwshOption $patch } catch { $rejected=$true }
        if (!$rejected) { throw 'Invalid configuration accepted' }
    }
    Assert-Candidate 'pwsh from' 'from-second'
    'PASS help, aliases, subcommands, trusted scripts, invalid options, cache reset'
    Set-SuperPwshOption @{NativeAdapters=@('npm','pnpm','bun','ssh','cmake','git');NativeHelpCommands=@()}
    Push-Location -LiteralPath $temp
    try {
        [IO.File]::WriteAllText((Join-Path $temp 'package.json'),'{"scripts":{"test-completion":"throw-if-run"}}')
        [IO.File]::WriteAllText((Join-Path $temp 'config'),'Host example-test')
        foreach ($tool in 'npm','npm.cmd','pnpm','bun') {
            if (Get-Command $tool -ErrorAction Ignore) { Assert-Candidate "$tool run test-" 'test-completion' }
        }
        if (Get-Command ssh.exe -ErrorAction Ignore) { Assert-Candidate 'ssh -F config ex' 'example-test' }
        if (Get-Command cmake.exe -ErrorAction Ignore) { Assert-Candidate 'cmake -G Ni' 'Ninja' }
    } finally { Pop-Location }
    'PASS live project data in the PowerShell fallback'
} finally {
    Remove-Module SuperPwsh
    Remove-Item -LiteralPath $temp -Recurse -Force
}
