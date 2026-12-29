# Run without a profile. The child owns its HOME, startup scripts and all configuration files.
[CmdletBinding()]
param([switch]$ChildRun, [switch]$Interactive)

$ErrorActionPreference = 'Stop'
if (-not $ChildRun) {
    $flags = @(if (-not $Interactive) { '-NonInteractive' })
    $childFlags = @(if ($Interactive) { '-Interactive' })
    & (Join-Path $PSHOME 'pwsh.exe') -NoLogo -NoProfile @flags -File $PSCommandPath -ChildRun @childFlags
    if ($LASTEXITCODE -ne 0) { throw "Configuration tests failed ($LASTEXITCODE)" }
    return
}
function Assert-Setting([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}
$root = Split-Path $PSScriptRoot -Parent
$temp = Join-Path $root ".tmp/配置 $([guid]::NewGuid())"
$manifest = Join-Path $root 'bin/Release/SuperPwsh/SuperPwsh.psd1'
$template = Join-Path $root 'resources/examples/super-pwsh.yml'
$manual = [IO.File]::ReadAllText((Join-Path $root 'docs/configurations.md'))
$default = Join-Path $temp '.config/super-pwsh.yml'
$config = Join-Path $temp '个人设置.yaml'
$reload = Join-Path $temp '重新加载.yml'
try {
    $null = [IO.Directory]::CreateDirectory($temp)
    Set-Variable -Name HOME -Scope Global -Force -Value $temp
    $global:PROFILE = Join-Path $temp 'profile.ps1'
    [Globalization.CultureInfo]::CurrentUICulture = 'en-US'
    Import-Module PSReadLine
    Set-PSReadLineOption -HistorySaveStyle SaveNothing
    Import-Module $manifest
    $status = Get-SuperPwshStatus
    Assert-Setting ($status.ConfigPath -ceq $default) 'Wrong default configuration path'
    if ($Interactive) {
        Assert-Setting ($status.ConfigLoaded -and [IO.File]::Exists($default)) 'No template at first interactive startup'
        Assert-Setting ([IO.File]::ReadAllText($default) -ceq [IO.File]::ReadAllText($template)) 'Installed template differs from the example'
    } else {
        Assert-Setting (-not $status.ConfigLoaded -and -not [IO.File]::Exists($default)) 'Non-interactive import wrote a file'
        Set-SuperPwshOption -Path $template
    }
    $options = Get-SuperPwshOption
    Assert-Setting ($options.HistoryMode -eq 'MemoryOnly' -and $options.HistoryMatch -eq 'Fuzzy' -and
        $options.AutoLoadNativeCompleters -and $options.NativeAdapters.Count -eq 20 -and $options.MemoryOnlyCommands.Count -eq 1 -and
        $options.LanguageServerEnabled -and $null -eq $options.HeightPercent -and $options.MenuWidthPercent -eq 60 -and
        $options.TipRows -eq 3 -and $options.ExpandedTipRows -eq 8) 'Template lost console defaults or PSReadLine preference'
    Remove-Module SuperPwsh
    $null = [IO.Directory]::CreateDirectory((Split-Path $default -Parent))
    $original = "# 用户自定义`npanel: {maxRows: 17}`nhistory: {mode: File}"
    [IO.File]::WriteAllText($default, $original)
    Import-Module $manifest
    Assert-Setting ((Get-SuperPwshOption).MaxRows -eq 17 -and (Get-SuperPwshOption).HistoryMode -eq 'File') 'Existing settings did not override defaults'
    Assert-Setting ([IO.File]::ReadAllText($default) -ceq $original) 'Existing file was changed'
    Remove-Module SuperPwsh
    'PASS default file handling, Chinese paths, template and PSReadLine precedence'

    $global:SuperPwshConfigPath = $config
    $messages = @(Import-Module $manifest 3>&1)
    Assert-Setting ($messages.Count -eq 1 -and "$messages".Contains($config) -and -not (Test-Path -LiteralPath $config)) 'Missing custom path was created or not reported'
    Assert-Setting ((Get-SuperPwshStatus).Enabled -and -not (Get-SuperPwshStatus).ConfigLoaded -and
        (Get-SuperPwshOption).MaxRows -eq 8) 'Missing custom path loaded the default file'
    Remove-Module SuperPwsh
    [IO.File]::WriteAllText($config, 'startup: {autoEnable: false, scripts: [never.ps1]}')
    $locked = [IO.File]::Open($config, 'Open', 'ReadWrite', 'None')
    try {
        $messages = @(Import-Module $manifest 3>&1)
        $status = Get-SuperPwshStatus
        Assert-Setting ($messages.Count -eq 1 -and "$messages".Contains($config) -and $status.Enabled -and
            -not $status.ConfigLoaded -and $status.Startup.Scripts.Count -eq 0) 'Unreadable config changed the session'
        Remove-Module SuperPwsh
    } finally { $locked.Dispose() }
    [IO.File]::WriteAllText($config, "startup: {autoEnable: false, scripts: [never.ps1]}`nlsp: {enabled: false}`npanel:`n  maxRows: 0")
    $messages = @(Import-Module $manifest 3>&1)
    $status = Get-SuperPwshStatus
    Assert-Setting ($messages.Count -eq 1 -and "$messages".Contains("$config (4,3)") -and -not $status.ConfigLoaded -and
        $status.Enabled -and $status.Startup.Scripts.Count -eq 0 -and $status.LanguageServer -ne 'Disabled') 'Invalid startup document changed the session or lost its position'
    Remove-Module SuperPwsh

    Copy-Item -LiteralPath (Join-Path $root 'resources/examples/teamctl.json') -Destination $temp
    [IO.File]::WriteAllText((Join-Path $temp '启动.ps1'), '$global:UnwantedStartup = 1')
    [IO.File]::WriteAllText($config, @'
startup:
  autoEnable: false
  specs: [missing.json, teamctl.json]
  scripts: [~/启动.ps1, other.ps1]
lsp: {enabled: false}
history: {path: './历史.jsonl'}
native: {scripts: {tool: '~/自定义.ps1'}}
'@)
    $messages = @(Import-Module $manifest 3>&1)
    $status = Get-SuperPwshStatus
    $options = Get-SuperPwshOption
    Assert-Setting ($messages.Count -eq 1 -and "$messages".Contains('missing.json') -and
        (Get-SuperPwshSpec | Where-Object Name -eq teamctl).Enabled) 'Failed spec suppressed a later rule'
    Assert-Setting ($status.ConfigLoaded -and $status.ConfigPath -ceq $config -and -not $status.Enabled -and
        $status.Startup.Scripts[0] -ceq (Join-Path $temp '启动.ps1') -and $status.Startup.Scripts[1] -ceq (Join-Path $temp 'other.ps1') -and
        $options.HistoryPath -ceq (Join-Path $temp '历史.jsonl') -and $options.NativeCompletionScripts.tool -ceq (Join-Path $temp '自定义.ps1')) 'Path expansion or startup settings'
    $status.Startup.Scripts[0] = 'changed.ps1'
    Assert-Setting ((Get-SuperPwshStatus).Startup.Scripts[0] -ceq (Join-Path $temp '启动.ps1')) 'Status exposed mutable startup scripts'
    Enable-SuperPwsh
    Assert-Setting ((Get-SuperPwshStatus).Enabled -and $status.LanguageServer -ceq 'Disabled' -and $status.LanguageServerDisplay -ceq 'Disabled') 'Manual enable or disabled LSP'
    $problem = $null
    try { Restart-SuperPwshLanguageServer } catch { $problem = $_.Exception.GetBaseException() }
    Assert-Setting ($problem -is [InvalidOperationException] -and $problem.Message.Contains('disabled')) 'Restart bypassed the master switch'
    Set-SuperPwshOption @{ Language='zh-CN' }
    Assert-Setting ((Get-SuperPwshStatus).LanguageServerDisplay -ceq '已关闭') 'Missing Chinese disabled status'
    'PASS custom path, invalid startup fallback, spec order, manual enable and disabled service'

    Assert-Setting ((Test-SuperPwshConfiguration) -eq $true) 'Default validation path did not use the imported YAML'
    [IO.File]::WriteAllText($reload, "startup: {autoEnable: true, scripts: [启动.ps1]}`nlsp: {enabled: true}`npanel: {maxRows: 1}")
    $validation = @(Test-SuperPwshConfiguration -Path $reload)
    $status = Get-SuperPwshStatus
    Assert-Setting ($validation.Count -eq 1 -and $validation[0] -is [bool] -and $validation[0]) 'Validation result must be a single true value'
    Assert-Setting ((Get-SuperPwshOption).MaxRows -eq $options.MaxRows -and $status.LanguageServer -eq 'Disabled' -and
        $status.Enabled -and -not $status.Startup.AutoEnable -and -not (Test-Path Variable:global:UnwantedStartup)) 'Validation applied settings or ran startup code'
    $problem = $null
    try { Test-SuperPwshConfiguration (Join-Path $temp '启动.ps1') } catch { $problem = $_.Exception.Message }
    Assert-Setting ($problem -like '*.yml*') 'Expected a YAML-specific extension error'
    'PASS YAML validation without applying options or running startup scripts'

    $yaml = [regex]::Match($manual, '(?ms)^```yaml\r?\n(.*?)^```').Groups[1].Value
    Assert-Setting ($yaml.Length -gt 0) 'Missing complete YAML example'
    [IO.File]::WriteAllText($reload, $yaml)
    $expected = @{
        LanguageServerEnabled=$true; SemanticHighlighting=$true; DocumentHighlights=$true; Diagnostics=$true
        InlineDiagnostics=$false; InlayHints=$true; InlineValues=$false; AutoSignatureHelp=$true; HoverDelay=250
        FormatTabSize=2; FormatInsertSpaces=$true; BlockCommentHelp=$false; RenameParameterAlias=$true
        LayoutMode='StackedSections'; MaxRows=6; HeightPercent=40; MenuWidthPercent=65; MaxColumns=4; MaxColumnWidth=42
        TipRows=2; ExpandedTipRows=10; ShowPanelHeaders=$true; ShowHints=$false; ShowTooltips=$true
        Language='zh-CN'; Theme='TokyoNight'; GlyphMode='Ascii'; Colors=[ordered]@{ValidCommand='#A6E3A1';InvalidCommand='#F38BA8'}
        InputMode='VT'; EnterBehaviorWhenSelected='ExecuteHistoryOnly'; LiveInsertOnNavigate=$false; AutoAppendDirectorySeparator=$false
        KeyMap=[ordered]@{'Ctrl+G'='History';'Alt+A'='CodeActions'}
        SpecCompletion=$true; OnlyInstalledCommands=$true; BuiltInSpecs=@('git','dotnet'); HistoryCompletion=$true; NativeCompletion=$true
        AutoLoadNativeCompleters=$true; NativeAdapters=@('git','dotnet','npm','docker'); NativeHelpCommands=@('mytool')
        NativeCompletionScripts=@{teamctl=(Join-Path $temp 'scripts/complete.ps1')}; NativeCompletionTimeoutMs=2000
        HistoryMode='MemoryOnly'; HistoryPath=(Join-Path $temp 'history/commands.jsonl'); MaxHistory=2500
        HistoryMatch='Prefix'; HistoryDuplicates='All'; SkipCommands=@('^private-')
        MemoryOnlyCommands=@('password|passwd|access.?token|api.?key|secret|asplaintext|bearer\s')
    }
    $before = @{Language='en-US';HistoryMode='Disabled'}
    foreach ($key in $expected.Keys) { if ($expected[$key] -is [bool]) { $before[$key] = -not $expected[$key] } }
    Set-SuperPwshOption $before
    Set-SuperPwshOption -Path $reload
    $actual = Get-SuperPwshOption
    Assert-Setting ($actual.Count -eq $expected.Count) "Unexpected number of settings $($actual.Count)"
    foreach ($key in $actual.Keys) {
        $wanted = ConvertTo-Json -InputObject $expected[$key] -Compress
        $got = ConvertTo-Json -InputObject $actual[$key] -Compress
        Assert-Setting ($got -ceq $wanted -and $manual.Contains("``$key``")) "Manual example mismatch for $key ($got vs $wanted)"
    }
    $status = Get-SuperPwshStatus
    Assert-Setting (-not $status.Startup.AutoEnable -and $status.Startup.Specs.Count -eq 2 -and
        $status.LanguageServer -ne 'Disabled' -and -not (Test-Path Variable:global:UnwantedStartup)) 'Manual load applied startup-only instructions or ran a script'
    'PASS all 45 flat options from the documented YAML and startup-only isolation'

    Set-SuperPwshOption @{MaxRows=4}
    [IO.File]::WriteAllText($reload, "panel: {heightPercent: null, menuWidthPercent: null}`nappearance: {colors: null}")
    Set-SuperPwshOption -Path $reload
    $actual = Get-SuperPwshOption
    Assert-Setting ($actual.MaxRows -eq 4 -and $actual.Colors.Count -eq 0 -and $actual.MenuWidthPercent -eq 60 -and $null -eq $actual.HeightPercent) 'Partial merge or null reset'
    $unchanged = ConvertTo-Json -InputObject $actual -Depth 10 -Compress
    [IO.File]::WriteAllText($reload, 'panel: {expandedTipRows: 2}')
    Assert-Setting (Test-SuperPwshConfiguration $reload) 'Validation ignored the active tipRows setting'
    foreach ($bad in @(
        'unknown: true', 'panel: {unknown: 3}', 'panel: {maxRows: 4, maxRows: 7}', "panel: {}`npanel: {}",
        'panel: {maxRows: 0}', 'panel: {heightPercent: 101}', 'panel: {heightPercent: 0}', 'panel: {maxRows: "8"}',
        'panel: {menuWidthPercent: 100}', 'panel: {tipRows: 0}', 'panel: {expandedTipRows: 41}',
        'panel: {tipRows: 6, expandedTipRows: 5}', 'lsp: {enabled: "false"}', 'lsp: {documentHighlights: 1}',
        'appearance: {theme: 1}', 'appearance: {theme: invalid}', 'appearance: {theme: "Terminal16, Terminal16"}',
        'appearance: {colors: {Text: red}}', 'appearance: {colors: {Text: "#aaaaaa", text: "#bbbbbb"}}',
        'editor: {keyMap: {Ctrl+G: History, ctrl+g: Help}}', 'history: {path: test.txt}',
        'native: {adapters: [unknown]}', 'native: {scripts: {foo: ./foo.txt}}',
        'history: {skipCommands: ["["]}', 'startup: {scripts: missing.ps1}', 'startup: {autoEnable: 1}',
        'completion: {builtInSpecs: [null]}', 'panel: [', "panel: {}`n---`npanel: {}",
        'editor: {keyMap: {Ctrl+G: [History]}}', 'lsp: {enabled: false, hoverDelay: -1}',
        'lsp: {formatTabSize: 0}', 'lsp: {formatTabSize: 17}', 'lsp: {blockCommentHelp: 1}'
    )) {
        [IO.File]::WriteAllText($reload, $bad)
        $validationError = $null
        try { Test-SuperPwshConfiguration -Path $reload } catch { $validationError = $_.Exception.GetBaseException() }
        $problem = $null
        try { Set-SuperPwshOption -Path $reload } catch { $problem = $_.Exception.GetBaseException() }
        Assert-Setting ($problem -is [IO.InvalidDataException] -and $problem.Message.Contains($reload)) "Missing YAML failure for $bad ($problem)"
        Assert-Setting ($validationError -is [IO.InvalidDataException] -and $validationError.Message -ceq $problem.Message) "Validation disagrees with loading for $bad"
        Assert-Setting ($unchanged -ceq (ConvertTo-Json -InputObject (Get-SuperPwshOption) -Depth 10 -Compress)) "Partial application of $bad"
    }
    'PASS missing fields, null resets, duplicate, type, range and atomic validation failures'
} finally {
    if (Get-Module SuperPwsh) { Remove-Module SuperPwsh }
    if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Recurse -Force }
}
