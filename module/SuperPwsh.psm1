Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or [Environment]::Version.Major -lt 10) { throw 'SuperPwsh requires Windows and pwsh running .NET 10 or later.' }
$dll = Join-Path $PSScriptRoot 'SuperPwsh.dll'
$existingType = 'SuperPwsh.EditorSession' -as [type]
if (-not $existingType) {
    $editorAssembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($dll))
    $loader = [Runtime.Loader.AssemblyLoadContext]::GetLoadContext($editorAssembly)
    foreach ($library in [IO.Directory]::EnumerateFiles((Join-Path $PSScriptRoot 'lib'), '*.dll')) {
        if ([IO.Path]::GetFileName($library) -like 'System.*' -and [Environment]::Version.Major -ge 11 -and
            [IO.File]::Exists((Join-Path $PSHOME ([IO.Path]::GetFileName($library))))) { continue }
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
$script:session = [SuperPwsh.EditorSession]::new($PSScriptRoot,$ExecutionContext)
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
        throw 'PSConsoleHostReadLine is protected; the module has not replaced it.'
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
            if ($file -isnot [IO.FileInfo]) { throw 'Expected a JSON or PSD1 file.' }
            switch ($file.Extension) {
                '.psd1' { $Option = Import-PowerShellDataFile -LiteralPath $file.FullName }
                '.json' { $script:session.Configure([IO.File]::ReadAllText($file.FullName)); return }
                default { throw 'Expected a .json or .psd1 file.' }
            }
        }
    }
    $script:session.Configure((ConvertTo-Json -InputObject $Option -Depth 12 -Compress -WarningAction Stop))
}

function Get-SuperPwshNativeAdapter {
    [CmdletBinding()] param()
    $script:session.Adapters.List()
}

function Clear-SuperPwshCompletionCache {
    [CmdletBinding()] param()
    $script:session.Adapters.ClearCache()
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
        if ($file -isnot [IO.FileInfo] -or $file.Extension -ne '.json' -or $file.Length -gt 1MB) { throw 'Expected a CLI spec .json file (up to 1 MiB on disk / 256 Ki UTF-16 units).' }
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
        LanguageServer = $script:session.LanguageStatus
        ServerScript = $script:session.ServerScript
        NativeCompletion = (Get-SuperPwshOption).AutoLoadNativeCompleters
    }
}
function Restart-SuperPwshLanguageServer {
    [CmdletBinding()] param()
    $script:session.RestartLanguageServer()
}
$ExecutionContext.SessionState.Module.OnRemove = { try { Disable-SuperPwsh } finally { $script:session.Dispose() } }
Export-ModuleMember -Function Enable-SuperPwsh,Disable-SuperPwsh,Get-SuperPwshOption,Set-SuperPwshOption,Register-SuperPwshSpec,Get-SuperPwshSpec,Unregister-SuperPwshSpec,Get-SuperPwshNativeAdapter,Clear-SuperPwshCompletionCache,Get-SuperPwshStatus,Restart-SuperPwshLanguageServer
Enable-SuperPwsh
