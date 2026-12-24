$script:helpPages = @{}

function ConvertFrom-NativeHelp([string]$Text) {
    $commands = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $options = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $choices = [Collections.Generic.Dictionary[string,string[]]]::new([StringComparer]::Ordinal)
    $commandSection = $false
    $names = @()
    foreach ($raw in ($Text -split '\r?\n')) {
        if ($raw.Length -gt 2048) { continue }
        $line = ($raw -replace '\x1b\[[0-9;?]*[ -/]*[@-~]', '' -replace '[\x00-\x08\x0b-\x1f\x7f]', '').Trim()
        if (!$line) { continue }
        if ($line -match '^(?:available |additional |management |common |core |the )?(?:sub)?commands?(?: are)?[:：]?$|^(?:子)?命令[:：]?$') {
            $commandSection = $true
            continue
        }
        if ($line -match '^(?:[\w -]*options?|flags|arguments|usage|examples?|选项|参数)[:：]?$') {
            $commandSection = $false
            continue
        }
        if ($line -match '^(?:--?|/)[a-z0-9?]') {
            $columns = $line -split '(?: {2,}|\t+)',2
            $names = @([regex]::Matches($columns[0], '(?:^|[ ,|])((?:--?|/)[a-zA-Z0-9?][a-zA-Z0-9_.-]*)') | ForEach-Object { $_.Groups[1].Value })
            $tip = if ($columns.Count -gt 1) { $columns[1].TrimStart(' ', '=') } else { $line }
            foreach ($name in $names) { $options[$name] = $tip }
        } elseif ($commandSection -and $line -cmatch '^([a-zA-Z0-9][a-zA-Z0-9_-]{0,63})(?:\s{2,}|\t+)(.+)$') {
            $commands[$Matches[1]] = $Matches[2]
            $names = @()
        } elseif ($line -notmatch '^\[?possible values:') {
            $names = @()
        }
        if ($names.Count -and $line -match '(?:\{|possible values:\s*|choices:\s*)([\w.+-]+(?:\s*[,|]\s*[\w.+-]+)+)') {
            $values = $Matches[1] -split '\s*[,|]\s*'
            foreach ($name in $names) { $choices[$name] = $values }
        }
        if ($options.Count + $commands.Count -ge 1024) { break }
    }
    [pscustomobject]@{ Commands=$commands; Options=$options; Choices=$choices }
}

function Get-NativeHelpCompletion([string]$Exe, [string]$Directory, [string[]]$Words) {
    if (!$Words.Count -or ($Words.Count -gt 1 -and '--' -cin $Words[0..($Words.Count-2)])) { return }
    $key = $Exe + '|' + [IO.File]::GetLastWriteTimeUtc($Exe).Ticks
    $path = @()
    for ($depth=0; $depth -le 4; $depth++) {
        if (!$script:helpPages.ContainsKey($key)) {
            foreach ($flag in '--help','-h','/?') {
                $body = Invoke-AdapterExe -Path $Exe -Vector ($path + $flag) -Cwd $Directory -Limit 524288 -HelpText
                $page = ConvertFrom-NativeHelp $body
                if ($page.Commands.Count -or $page.Options.Count) { break }
            }
            if ($script:helpPages.Count -ge 64) { $script:helpPages.Clear() }
            $script:helpPages[$key] = $page
        }
        $page = $script:helpPages[$key]
        if ($depth -ge $Words.Count-1 -or !$page.Commands.ContainsKey($Words[$depth])) { break }
        $path += $Words[$depth]
        $key += '|' + $Words[$depth]
    }
    if ($depth -gt 4) { return }
    $prefix = $Words[-1]
    $previous = if ($Words.Count -gt 1) { $Words[-2] } else { '' }
    $leading = ''
    if ($prefix -cmatch '^((?:--?|/)[\w.-]+)([:=])(.*)$') {
        $previous = $Matches[1]
        $leading = $previous + $Matches[2]
        $prefix = $Matches[3]
    }
    if ($page.Choices.ContainsKey($previous)) {
        foreach ($value in $page.Choices[$previous]) {
            if ($value.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) {
                [Management.Automation.CompletionResult]::new($leading + $value,$value,'ParameterValue',$page.Options[$previous])
            }
        }
        return
    }
    if ($leading) { return }
    foreach ($table in $page.Commands,$page.Options) {
        $kind = if ($table -eq $page.Options) { 'ParameterName' } else { 'ParameterValue' }
        if ($kind -eq 'ParameterValue' -and $depth -lt $Words.Count-1) { continue }
        foreach ($pair in $table.GetEnumerator()) {
            if ($pair.Key.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) -and $pair.Key -cne $prefix) {
                [Management.Automation.CompletionResult]::new($pair.Key,$pair.Key,$kind,$pair.Value)
            }
        }
    }
}
