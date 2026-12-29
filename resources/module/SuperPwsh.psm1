$startupClock = if ($env:SUPERPWSH_PROFILE_STARTUP -eq '1') { [Diagnostics.Stopwatch]::StartNew() }
if ($startupClock) { $startupStart = [Diagnostics.Stopwatch]::GetTimestamp() }
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or [Environment]::Version.Major -lt 10) { throw 'SuperPwsh requires Windows and pwsh running .NET 10 or later.' }
$dll = [IO.Path]::Combine($PSScriptRoot, 'SuperPwsh.dll')
$existingType = 'SuperPwsh.EditorSession' -as [type]
if (-not $existingType) {
    $editorAssembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($dll))
    $loader = [Runtime.Loader.AssemblyLoadContext]::GetLoadContext($editorAssembly)
    foreach ($library in [IO.Directory]::EnumerateFiles([IO.Path]::Combine($PSScriptRoot, 'lib'), '*.dll')) {
        if ([IO.Path]::GetFileName($library) -like 'System.*' -and [Environment]::Version.Major -ge 11 -and
            [IO.File]::Exists([IO.Path]::Combine($PSHOME, [IO.Path]::GetFileName($library)))) { continue }
        $stream = [IO.File]::OpenRead($library)
        try { $null = $loader.LoadFromStream($stream) } finally { $stream.Dispose() }
    }
} else {
    # A CLR type cannot be replaced by Import-Module -Force. Reject a mismatched build before taking the hook.
    $stream = [IO.File]::OpenRead($dll)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $mvid = $metadata.GetGuid($metadata.GetModuleDefinition().Mvid)
            if ($mvid -ne $existingType.Assembly.ManifestModule.ModuleVersionId) { throw 'A different editor build is already loaded. Restart pwsh to use this module.' }
        } finally { $pe.Dispose() }
    } finally { $stream.Dispose() }
}
if ($startupClock) {
    [Console]::Error.WriteLine('[SuperPwsh] assembly {0:F2} ms', $startupClock.Elapsed.TotalMilliseconds)
    $startupClock.Restart()
}
$script:session = [SuperPwsh.EditorSession]::new($PSScriptRoot,$ExecutionContext)
if ($startupClock) {
    [Console]::Error.WriteLine('[SuperPwsh] session {0:F2} ms', $startupClock.Elapsed.TotalMilliseconds)
    $startupClock.Restart()
}
if (Get-Module PSReadLine) {
    $lineOptions = Get-PSReadLineOption
    if ($lineOptions.HistorySaveStyle -ne 'SaveNothing') {
        $script:session.PreviousHistory = $lineOptions.HistorySavePath
    } else { $script:session.Configure('{"HistoryMode":"MemoryOnly"}') }
}
$script:hook = $script:session.ReaderHook
$script:previous = $null
$script:enabled = $false

function Get-CurrentReader { Get-Item -LiteralPath Function:PSConsoleHostReadLine -ErrorAction Ignore }
function Test-OwnReader {
    $f = Get-CurrentReader
    $null -ne $f -and [object]::ReferenceEquals($f.ScriptBlock, $script:hook)
}
function Enable-SuperPwsh {
    [CmdletBinding()] param()
    if ($script:enabled -and (Test-OwnReader)) { return }
    $previous = Get-CurrentReader
    if ($previous -and ($previous.Options -band [Management.Automation.ScopedItemOptions]'ReadOnly, Constant')) {
        throw $script:session.Messages['ProtectedReader']
    }
    # FunctionInfo is mutable in place: snapshot the bound ScriptBlock before Set-Item.
    $saved = if ($null -ne $previous) { $previous.ScriptBlock }
    $script:session.SetReaderEnabled($true)
    try { Set-Item -LiteralPath Function:global:PSConsoleHostReadLine -Value $script:hook }
    catch { $script:session.SetReaderEnabled($false); throw }
    $script:previous = $saved
    $script:enabled = $true
}
function Disable-SuperPwsh {
    [CmdletBinding()] param()
    if (-not $script:enabled) { return }
    $script:session.SetReaderEnabled($false)
    # Never overwrite a replacement installed after this module acquired the hook.
    if (Test-OwnReader) {
        if ($null -ne $script:previous) {
            Set-Item -LiteralPath Function:global:PSConsoleHostReadLine -Value $script:previous
        } else { Remove-Item -LiteralPath Function:PSConsoleHostReadLine }
    }
    $script:previous = $null
    $script:enabled = $false
}
function Get-SuperPwshOption {
    [CmdletBinding()] param()
    ConvertFrom-Json -AsHashtable -InputObject $script:session.Configuration
}
function Set-SuperPwshOption {
    [CmdletBinding(DefaultParameterSetName='Option')]
    param(
        [Parameter(Mandatory,Position=0,ParameterSetName='Option')][hashtable]$Option,
        [Parameter(Mandatory,ParameterSetName='File')][string]$Path,
        [Parameter(Mandatory,ParameterSetName='Reset')][switch]$Reset
    )
    switch ($PSCmdlet.ParameterSetName) {
        'Reset' { $script:session.Reset(); return }
        'File' {
            $file = Get-Item -LiteralPath $Path
            if ($file -isnot [IO.FileInfo]) { throw $script:session.Messages['OptionFile'] }
            switch ($file.Extension) {
                '.psd1' { $Option = Import-PowerShellDataFile -LiteralPath $file.FullName }
                '.json' { $script:session.Configure([IO.File]::ReadAllText($file.FullName)); return }
                { $_ -in '.yml', '.yaml' } { $null = $script:session.ConfigureYaml($file.FullName, $HOME); return }
                default { throw $script:session.Messages['OptionFile'] }
            }
        }
    }
    $script:session.Configure((ConvertTo-Json -InputObject $Option -Depth 12 -Compress -WarningAction Stop))
}

function Test-SuperPwshConfiguration {
    <#
    .SYNOPSIS
    Validates a YAML file against the current options without applying it or loading startup files.
    .DESCRIPTION
    Returns $true on success. Throws if the file cannot be read or the settings are invalid.
    .PARAMETER Path
    Literal path to a .yml or .yaml file. Defaults to the configuration path used at import.
    #>
    [CmdletBinding()]
    param([Parameter(Position=0)][ValidateNotNullOrEmpty()][string]$Path = $script:configPath)
    $file = Get-Item -LiteralPath $Path -ErrorAction Stop
    if ($file -isnot [IO.FileInfo] -or $file.Extension -notin '.yml', '.yaml') {
        throw $script:session.Messages['YamlFile']
    }
    $script:session.ValidateYaml($file.FullName, $HOME)
    $true
}

function Get-SuperPwshNativeAdapter {
    [CmdletBinding()] param()
    $script:session.Adapters.List()
}

function Clear-SuperPwshCompletionCache {
    [CmdletBinding()] param()
    $script:session.ClearCompletionCache()
}

function Register-SuperPwshSpec {
    [CmdletBinding(DefaultParameterSetName='File')]
    param(
        [Parameter(Mandatory,Position=0,ParameterSetName='File')][string]$Path,
        [Parameter(Mandatory,ParameterSetName='Data')][hashtable]$Spec,
        [switch]$Force
    )
    if ($PSCmdlet.ParameterSetName -eq 'File') {
        $file = Get-Item -LiteralPath $Path
        if ($file -isnot [IO.FileInfo] -or $file.Extension -ne '.json' -or $file.Length -gt 1MB) { throw $script:session.Messages['SpecFile'] }
        $json = [IO.File]::ReadAllText($file.FullName)
    } else { $json = ConvertTo-Json -InputObject $Spec -Depth 32 -Compress -WarningAction Stop }
    $script:session.RegisterSpec($json, $Force.IsPresent)
}
function Get-SuperPwshSpec {
    [CmdletBinding()] param()
    $script:session.GetSpecs()
}
function Unregister-SuperPwshSpec {
    [CmdletBinding()] param([Parameter(Mandatory,Position=0)][string]$Name)
    $script:session.UnregisterSpec($Name)
}

function Get-SuperPwshStatus {
    [CmdletBinding()] param()
    [pscustomobject]@{
        Enabled = $script:enabled -and (Test-OwnReader)
        ConfigPath = $script:configPath
        ConfigLoaded = $script:configLoaded
        Startup = [pscustomobject]@{
            AutoEnable = $script:startup.AutoEnable
            Specs = $script:startup.Specs.Clone()
            Scripts = $script:startup.Scripts.Clone()
        }
        LanguageServer = $script:session.LanguageStatus
        LanguageServerDisplay = $script:session.LanguageStatusDisplay
        LanguageServerPowerShellVersion = $script:session.LanguageServerPowerShellVersion
        ServerScript = $script:session.ServerScript
        NativeCompletion = (Get-SuperPwshOption).AutoLoadNativeCompleters
    }
}
function Restart-SuperPwshLanguageServer {
    [CmdletBinding()] param()
    $script:session.RestartLanguageServer()
}
$ExecutionContext.SessionState.Module.OnRemove = { try { Disable-SuperPwsh } finally { $script:session.Dispose() } }
Export-ModuleMember -Function Enable-SuperPwsh,Disable-SuperPwsh,Get-SuperPwshOption,Set-SuperPwshOption,Test-SuperPwshConfiguration,Register-SuperPwshSpec,Get-SuperPwshSpec,Unregister-SuperPwshSpec,Get-SuperPwshNativeAdapter,Clear-SuperPwshCompletionCache,Get-SuperPwshStatus,Restart-SuperPwshLanguageServer

if ($startupClock) {
    [Console]::Error.WriteLine('[SuperPwsh] reader setup {0:F2} ms', $startupClock.Elapsed.TotalMilliseconds)
    $startupClock.Restart()
}
$script:startup = [SuperPwsh.StartupSettings]::Default
$script:configLoaded = $false
$customPath = $ExecutionContext.SessionState.PSVariable.Get('global:SuperPwshConfigPath')
$script:configPath = if ($customPath) { [string]$customPath.Value } else { [IO.Path]::Combine($HOME, '.config/super-pwsh.yml') }
try {
    if ([string]::IsNullOrWhiteSpace($script:configPath)) { throw $script:session.Messages['OptionFile'] }
    if ($script:configPath -match '^~[\\/]') { $script:configPath = Join-Path $HOME $script:configPath.Substring(2) }
    $script:configPath = [IO.Path]::GetFullPath($script:configPath, $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.ProviderPath)
    $interactive = $Host.Name -eq 'ConsoleHost' -and [Environment]::UserInteractive -and
        -not [Console]::IsInputRedirected -and -not [Console]::IsOutputRedirected -and
        -not (@([Environment]::GetCommandLineArgs()) -match '^-(noninteractive|noni)(:|$)')
    if (-not $customPath -and $interactive -and -not [IO.File]::Exists($script:configPath)) {
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($script:configPath))
        try { [IO.File]::Copy((Join-Path $PSScriptRoot 'super-pwsh.yml'), $script:configPath, $false) }
        catch [IO.IOException] {
            # Another shell may have created the file after the existence check.
            if (-not [IO.File]::Exists($script:configPath)) { throw }
        }
    }
    if ($customPath -or $interactive -or [IO.File]::Exists($script:configPath)) {
        $script:startup = $script:session.ConfigureYaml($script:configPath, $HOME)
        $script:configLoaded = $true
    }
} catch {
    $cause = $_.Exception.GetBaseException()
    if ($cause -is [IO.InvalidDataException]) { Write-Warning $cause.Message }
    else { Write-Warning ($script:session.Messages['ConfigError'] -f $script:configPath, 1, 1, $cause.Message) }
}
if ($startupClock) {
    [Console]::Error.WriteLine('[SuperPwsh] configuration {0:F2} ms', $startupClock.Elapsed.TotalMilliseconds)
    $startupClock.Restart()
}
foreach ($specPath in $script:startup.Specs) {
    try { Register-SuperPwshSpec -Path $specPath }
    catch { Write-Warning ($script:session.Messages['StartupSpec'] -f $specPath, $_.Exception.Message) }
}
if ($script:startup.AutoEnable) { Enable-SuperPwsh }
if ($startupClock) {
    [Console]::Error.WriteLine('[SuperPwsh] enable {0:F2} ms', $startupClock.Elapsed.TotalMilliseconds)
    $startupClock.Restart()
}
if ($startupClock) {
    $startupClock.Stop()
    [Console]::Error.WriteLine('[SuperPwsh] module {0:F2} ms', [Diagnostics.Stopwatch]::GetElapsedTime($startupStart).TotalMilliseconds)
}
