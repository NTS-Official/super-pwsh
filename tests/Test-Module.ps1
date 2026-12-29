# After a Release build. Run every hook change in a throwaway, profile-free session.
[CmdletBinding()]
param([switch]$ChildRun)
$ErrorActionPreference = 'Stop'
if (-not $ChildRun) {
    & (Join-Path $PSHOME 'pwsh.exe') -NoLogo -NoProfile -NonInteractive -File $PSCommandPath -ChildRun
    if ($LASTEXITCODE -ne 0) { throw 'Module integration tests failed.' }
    & (Join-Path $PSScriptRoot 'Test-Configuration.ps1')
    return
}
function Check([bool]$Pass, [string]$Message) { if (-not $Pass) { throw $Message } }
function Hook { (Get-Item -LiteralPath Function:PSConsoleHostReadLine -ErrorAction Ignore).ScriptBlock }
function Same($a,$b) { [object]::ReferenceEquals($a,$b) }
$root = Split-Path -Parent $PSScriptRoot
$manifest = Join-Path $root 'bin/Release/SuperPwsh/SuperPwsh.psd1'
$lib = Join-Path (Split-Path -Parent $manifest) 'lib'
Check (Test-Path -LiteralPath (Join-Path $lib 'FSharp.Core.dll')) 'The module needs its own FSharp.Core runtime'
Check (-not (Test-Path -LiteralPath (Join-Path $lib 'SuperPwsh.FSharp.dll'))) 'Obsolete split assembly in module output'
$null = Test-ModuleManifest -Path $manifest
$env:PSModulePath = (Join-Path $root 'bin/Release') + [IO.Path]::PathSeparator + $env:PSModulePath
$json = [IO.Path]::GetTempFileName(); $data = [IO.Path]::GetTempFileName()
# Reserve unique fixture paths; Delete in finally only files created by this process.
$jsonFile = "$json.json"; $dataFile = "$data.psd1"
$global:SuperPwshConfigPath = Join-Path $root ".tmp/module-$([guid]::NewGuid()).yml"
try {
    $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $global:SuperPwshConfigPath))
    [IO.File]::WriteAllText($global:SuperPwshConfigPath, '{}')
    Import-Module PSReadLine
    $original = Hook; $prompt = (Get-Item Function:prompt).ScriptBlock; $enc = [Console]::OutputEncoding.CodePage
    $global:LASTEXITCODE = 67
    Import-Module SuperPwsh; $ours=Hook
    $owned = & (Get-Module SuperPwsh) { $script:session.ReaderHook }
    Check ((-not (Same $original $ours)) -and (Same $ours $owned) -and $null -eq $ours.Module) 'Name import did not acquire its caller-scope hook'
    Enable-SuperPwsh; Enable-SuperPwsh; Disable-SuperPwsh; Disable-SuperPwsh
    Check (Same (Hook) $original) 'Disable did not restore the original bound PSReadLine block'
    Enable-SuperPwsh; Import-Module SuperPwsh -Force; Remove-Module SuperPwsh
    Check (Same (Hook) $original) 'Force reimport stacked a hook or lost the previous binding'
    Check ((Same $prompt (Get-Item Function:prompt).ScriptBlock) -and [Console]::OutputEncoding.CodePage -eq $enc -and $global:LASTEXITCODE -eq 67) 'Import or unload changed host state'
    'PASS module name import, enable/disable/reimport/remove, exact PSReadLine fallback, host state'

    Remove-Item -LiteralPath Function:PSConsoleHostReadLine
    Import-Module SuperPwsh; Disable-SuperPwsh
    Check (-not (Test-Path -LiteralPath Function:PSConsoleHostReadLine)) 'Missing original hook was not restored to absent'
    Enable-SuperPwsh; function global:PSConsoleHostReadLine { 'external reader' }; $other=Hook
    Disable-SuperPwsh; Enable-SuperPwsh; Remove-Module SuperPwsh
    Check (Same $other (Hook)) 'A later hook was overwritten or not restored on explicit reacquisition'
    Set-Item -LiteralPath Function:global:PSConsoleHostReadLine -Value $original
    'PASS missing, replaced, and reacquired reader'

    Import-Module SuperPwsh
    [IO.File]::WriteAllText($jsonFile,'{"Theme":"Terminal16","GlyphMode":"Ascii","KeyMap":{"Ctrl+G":"History"}}')
    [IO.File]::WriteAllText($dataFile,"@{ LayoutMode='StackedSections'; MaxColumns=2; Colors=@{Command='#123456'}; SkipCommands=@('^skip') }")
    Set-SuperPwshOption -Path $jsonFile; Set-SuperPwshOption -Path $dataFile
    $o = Get-SuperPwshOption
    Check ($o.Theme -eq 'Terminal16' -and $o.LayoutMode -eq 'StackedSections' -and $o.KeyMap['Ctrl+G'] -eq 'History' -and $o.Colors.Command -eq '#123456' -and $o.SkipCommands.Count -eq 1) 'File config did not merge by field'
    $o.KeyMap.Clear(); Check ((Get-SuperPwshOption).KeyMap.Count -eq 1) 'Get exposed live mutable options'
    $before = (Get-SuperPwshOption | ConvertTo-Json -Depth 10 -Compress)
    foreach ($bad in @(@{Theme='missing'},@{Unknown=1},@{MaxRows=0;Theme='TokyoNight'},@{KeyMap=@{A='History'}},@{Colors=@{Text='red'}},@{SkipCommands=@('[')},@{HistoryPath='ConsoleHost_history.txt'})) {
        $rejected=$false; try { Set-SuperPwshOption $bad } catch { $rejected=$true }
        Check ($rejected -and $before -ceq (Get-SuperPwshOption | ConvertTo-Json -Depth 10 -Compress)) 'Invalid patch changed active configuration'
    }
    Set-SuperPwshOption @{LayoutMode=$null}; Check ((Get-SuperPwshOption).LayoutMode -eq 'SinglePaneSwitch') 'Field reset failed'
    $ps=[powershell]::Create(); try {
        $otherTheme=$ps.AddScript('param($p,$config) $global:SuperPwshConfigPath=$config; Import-Module $p; (Get-SuperPwshOption).Theme; Remove-Module SuperPwsh').AddArgument($manifest).AddArgument($global:SuperPwshConfigPath).Invoke()
        Check (-not $ps.HadErrors -and $otherTheme[0] -eq 'CatppuccinMocha' -and (Get-SuperPwshOption).Theme -eq 'Terminal16') 'Runspaces shared options'
    } finally { $ps.Dispose() }
    Set-SuperPwshOption -Reset; Check ((Get-SuperPwshOption).KeyMap.Count -eq 0) 'Full reset failed'
    Set-SuperPwshOption -Path (Join-Path $root 'resources/examples/compact.psd1')
    $example = Get-SuperPwshOption
    Check ($example.LayoutMode -eq 'StackedSections' -and $example.KeyMap['Ctrl+G'] -eq 'History') 'Documented example did not apply'
    'PASS PSD1/JSON options, atomic failures, snapshots, reset, isolated runspaces'

    $culture = [Globalization.CultureInfo]::CurrentUICulture
    try {
        $state = (Get-SuperPwshStatus).LanguageServer
        $defaults = Get-SuperPwshOption
        Check ($defaults.Language -ceq 'Auto' -and $defaults.InlayHints -and $defaults.InlineValues -and
            $defaults.InlineDiagnostics -and $defaults.AutoSignatureHelp -and $defaults.DocumentHighlights -and
            $defaults.HoverDelay -eq 0) 'Language feature defaults'
        $english = Get-Content -LiteralPath (Join-Path $root 'src/Resources/i18n/en-US.json') -Raw | ConvertFrom-Json -AsHashtable
        [Globalization.CultureInfo]::CurrentUICulture = 'fr-FR'
        Check ((Get-SuperPwshStatus).LanguageServerDisplay -ceq $english["Status$state"]) 'Auto language fallback'
        foreach ($locale in 'zh-CN','en-US') {
            $messages = Get-Content -LiteralPath (Join-Path $root "src/Resources/i18n/$locale.json") -Raw | ConvertFrom-Json -AsHashtable
            [Globalization.CultureInfo]::CurrentUICulture = $locale
            Set-SuperPwshOption @{ Language = 'Auto' }
            Check ((Get-SuperPwshStatus).LanguageServerDisplay -ceq $messages["Status$state"]) "Auto language for $locale"
            [Globalization.CultureInfo]::CurrentUICulture = if ($locale -eq 'zh-CN') { 'en-US' } else { 'zh-CN' }
            Set-SuperPwshOption @{ Language = $locale.ToLowerInvariant() }
            $status = Get-SuperPwshStatus
            Check ($status.LanguageServer -ceq $state -and $status.LanguageServerDisplay -ceq $messages["Status$state"]) "Explicit language for $locale"
            $issue = $null
            try { Set-SuperPwshOption @{ Language = 'unknown' } } catch { $issue = $_.Exception.GetBaseException() }
            Check ($issue.Message -ceq $messages.InvalidLanguage -and (Get-SuperPwshOption).Language -ceq $locale) "Invalid language changed $locale"
        }
    } finally {
        [Globalization.CultureInfo]::CurrentUICulture = $culture
        Set-SuperPwshOption @{ Language = $null }
    }
    'PASS automatic and explicit Chinese/English UI, localized errors and stable status codes'

    $specFile = Join-Path $root 'resources/examples/teamctl.json'
    Register-SuperPwshSpec -Path $specFile
    $names=@(Get-SuperPwshSpec | Where-Object Enabled | ForEach-Object Name)
    $builtInCount = @(Get-ChildItem -LiteralPath (Join-Path $root 'src/Resources/spec') -Filter *.json).Count
    Check ($names.Count -eq $builtInCount+1 -and 'agy' -in $names -and 'git' -in $names -and 'teamctl' -in $names) 'Active spec list'
    $custom=@{version=1;name='git';subcommands=@(@{name='company';argument='path';showPathsOnEmpty=$false})}
    $rejected=$false; try { Register-SuperPwshSpec -Spec $custom } catch { $rejected=$true }; Check $rejected 'Unforced built-in override'
    Register-SuperPwshSpec -Spec $custom -Force
    Check ((Get-SuperPwshSpec | Where-Object Name -eq git).Source -eq 'Session') 'Session override missing'
    foreach($bad in @(@{version=1;name='git';script='no'},@{version=2;name='git'},@{version=1;name='git';argument='native';showPathsOnEmpty=$false},@{version=1;name='git';options=@(@{name='--x';value='script'})})) {
        $rejected=$false; try { Register-SuperPwshSpec -Spec $bad -Force } catch { $rejected=$true }; Check $rejected 'Invalid replacement accepted'
    }
    $ps=[powershell]::Create(); try {
        $names=$ps.AddScript('param($p,$config) $global:SuperPwshConfigPath=$config; Import-Module $p; Get-SuperPwshSpec | ForEach-Object Source').AddArgument($manifest).AddArgument($global:SuperPwshConfigPath).Invoke()
        Check (-not $ps.HadErrors -and $names.Count -eq $builtInCount -and !@($names | Where-Object { $_ -ne 'BuiltIn' }).Count) 'Spec registry leaked to another runspace'
    } finally { $ps.Dispose() }
    Set-SuperPwshOption @{BuiltInSpecs=@('agy')}; Unregister-SuperPwshSpec git
    Check (-not (Get-SuperPwshSpec | Where-Object Name -eq git).Enabled) 'Removal did not restore configured built-in policy'
    $rejected=$false; try { Set-SuperPwshOption @{BuiltInSpecs=@('unknown'); NativeCompletion=$false} } catch { $rejected=$true }
    Check ($rejected -and (Get-SuperPwshOption).NativeCompletion) 'Invalid source config was not atomic'
    Set-SuperPwshOption @{SpecCompletion=$false}; Check (@(Get-SuperPwshSpec | Where-Object Enabled).Count -eq 0) 'Spec master switch ignored'
    Set-SuperPwshOption -Reset; Check ((Get-SuperPwshSpec | Where-Object Name -eq teamctl).Enabled) 'Option reset lost user spec'
    Unregister-SuperPwshSpec teamctl
    Check ((Get-SuperPwshSpec | Where-Object Name -eq git).Source -eq 'BuiltIn') 'Removed override did not uncover built-in'
    'PASS session JSON/hashtable registration, shadow/remove, atomic validation, source flags and isolated catalogs'
} finally {
    if (Get-Module SuperPwsh) { Remove-Module SuperPwsh }
    foreach ($path in $json,$data,$jsonFile,$dataFile,$global:SuperPwshConfigPath) { [IO.File]::Delete($path) }
}
