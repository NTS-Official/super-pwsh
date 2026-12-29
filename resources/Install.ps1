# Keep installer variables out of the caller's session when run through irm | iex.
& {
    [CmdletBinding()]
    param(
        [string]$ModulePath = (Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'PowerShell/Modules'),
        [string]$ProfilePath = $PROFILE.CurrentUserCurrentHost,
        [switch]$SkipDefenderPrompt
    )
    $ErrorActionPreference = 'Stop'
    if (-not $IsWindows -or $PSVersionTable.PSVersion -lt [version]'7.6') {
        throw 'SuperPwsh requires PowerShell 7.6 or later on Windows.'
    }

    function Save-SuperPwshRelease([string]$Directory) {
        # Resolve one tag for both files, even if a release is published during the download.
        $releases = 'https://github.com/NTS-Official/super-pwsh/releases'
        $latest = Invoke-WebRequest -Uri "$releases/latest" -Method Head
        if ($latest.BaseResponse.RequestMessage.RequestUri.AbsolutePath -cnotmatch '/releases/tag/v([0-9]+\.[0-9]+\.[0-9]+)$') {
            throw [IO.InvalidDataException]::new('Could not determine the latest SuperPwsh release.')
        }
        $version = $Matches[1]
        $name = "SuperPwsh-$version-win.zip"
        $url = "$releases/download/v$version/$name"
        $archive = Join-Path $Directory $name
        Invoke-WebRequest -Uri "$url.sha256" -OutFile "$archive.sha256"
        Invoke-WebRequest -Uri $url -OutFile $archive
        $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
        if ((Get-Content -LiteralPath "$archive.sha256" -Raw).Trim() -ne "$hash  $name") {
            throw [IO.InvalidDataException]::new("SHA-256 verification failed for $name.")
        }
        Expand-Archive -LiteralPath $archive -DestinationPath $Directory
    }

    function Stop-SuperPwshLanguageServer([string]$Directory) {
        $scriptPath = Join-Path $Directory 'PSES/PowerShellEditorServices/Start-EditorServices.ps1'
        if (-not [IO.File]::Exists($scriptPath)) { return }
        # Match the direct -File invocation in LanguageConnection, never a shell containing the path as text.
        $pattern = '^(?:"[^"]+"|\S+) -NoLogo -NoProfile -NonInteractive -File (?:"{0}"|{0}) -HostName SuperPwsh -HostProfileId SuperPwsh -HostVersion \S+ -SessionDetailsPath .+ -LogPath .+ -LogLevel Error -Stdio -LanguageServiceOnly$' -f [regex]::Escape($scriptPath)
        $owner = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        foreach ($candidate in Get-CimInstance Win32_Process -Filter "Name='pwsh.exe'") {
            if ($candidate.ProcessId -eq $PID -or $candidate.CommandLine -notmatch $pattern) { continue }
            $server = Get-Process -Id $candidate.ProcessId -ErrorAction Ignore
            if (-not $server) { continue }
            try {
                # Hold a handle and check creation time to guard against PID reuse.
                $null = $server.Handle
                if ([Math]::Abs(($server.StartTime - $candidate.CreationDate).Ticks) -ge 10) { continue }
                if ((Invoke-CimMethod -InputObject $candidate -MethodName GetOwnerSid).Sid -ne $owner) { continue }
                $server.Kill()
                if (-not $server.WaitForExit(10000)) { throw "SuperPwsh PSES (PID $($server.Id)) did not exit. Installation stopped." }
                Write-Host "Stopped SuperPwsh PSES (PID $($server.Id))."
            } catch {
                if (-not $server.HasExited) { throw }
            } finally { $server.Dispose() }
        }
    }

    $modulePath = [IO.Path]::GetFullPath($ModulePath)
    $profilePath = [IO.Path]::GetFullPath($ProfilePath)
    $destination = Join-Path $modulePath 'SuperPwsh'
    $statePath = Join-Path $modulePath '.SuperPwsh-install.json'
    $backupPath = Join-Path $modulePath '.SuperPwsh-previous'
    $guard = '($IsWindows -and $Host.Name -eq ''ConsoleHost'' -and [Environment]::UserInteractive -and -not [Console]::IsInputRedirected -and -not [Console]::IsOutputRedirected -and $env:TERM_PROGRAM -ne ''vscode'' -and -not (@([Environment]::GetCommandLineArgs()) -match ''^-(file|f|command|c|encodedcommand|enc|noninteractive|noni)(:|$)''))'
    $legacyBlock = "# SuperPwsh begin`nif ($guard) {`n    Import-Module SuperPwsh`n    Enable-SuperPwsh`n}`n# SuperPwsh end"
    # Dot-source here so definitions survive in the profile's scope.
    $block = @'
# SuperPwsh begin
if (__GUARD__) {
    Import-Module SuperPwsh -ErrorAction Stop
    foreach ($__superPwshScript in (Get-SuperPwshStatus).Startup.Scripts) {
        try {
            if ([IO.Path]::GetExtension($__superPwshScript) -ne '.ps1' -or -not [IO.File]::Exists($__superPwshScript)) {
                throw 'Expected an existing .ps1 file.'
            }
            . $__superPwshScript
        } catch {
            Write-Warning "SuperPwsh ($__superPwshScript) $($_.Exception.Message)"
        }
    }
    Remove-Variable __superPwshScript -ErrorAction Ignore
}
# SuperPwsh end
'@
    $block = $block.ReplaceLineEndings("`n").Replace('__GUARD__', $guard)
    $stage = [IO.Directory]::CreateTempSubdirectory('SuperPwsh-install-').FullName
    try {
        $root = $PSScriptRoot
        $stageModule = Join-Path $stage 'SuperPwsh'
        if (-not $root) {
            # Invoke-Expression has no script directory. Use only the module from the verified ZIP.
            Save-SuperPwshRelease $stage
            $root = $stage
        } else {
            $packageModule = Join-Path $root 'SuperPwsh'
            if (-not (Test-Path -LiteralPath "$packageModule/SuperPwsh.psd1" -PathType Leaf)) {
                $root = Split-Path -Parent $root
                $project = Join-Path $root 'SuperPwsh.fsproj'
                if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw 'Missing SuperPwsh module or source project.' }
                & dotnet build $project -c Release
                if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }
                $packageModule = Join-Path $root 'bin/Release/SuperPwsh'
            }
            Copy-Item -LiteralPath $packageModule -Destination $stageModule -Recurse
        }
        foreach ($file in 'SuperPwsh.psd1', 'SuperPwsh.psm1', 'SuperPwsh.dll', 'super-pwsh.yml', 'lib/YamlDotNet.dll') {
            if (-not (Test-Path -LiteralPath (Join-Path $stageModule $file) -PathType Leaf)) {
                throw [IO.InvalidDataException]::new("SuperPwsh package is missing $file.")
            }
        }

        $zip = Join-Path $root '.tmp/PSES.zip'
        if (-not (Test-Path -LiteralPath $zip)) {
            $zip = Join-Path $stage 'PSES.zip'
            Invoke-WebRequest -Uri 'https://github.com/PowerShell/PowerShellEditorServices/releases/download/v4.7.0/PowerShellEditorServices.zip' -OutFile $zip
        }
        if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne '5084f0326cc88539e9d880b08f6c52ce5be4672bb8ecee8921e35f8895a6b9d7') {
            throw [IO.InvalidDataException]::new('PSES archive SHA256 mismatch.')
        }
        $pses = Join-Path $stageModule 'PSES'
        Expand-Archive -LiteralPath $zip -DestinationPath $pses
        if (-not (Test-Path -LiteralPath (Join-Path $pses 'PowerShellEditorServices/Start-EditorServices.ps1'))) { throw 'PSES archive has an unexpected layout.' }
        $existingState = Test-Path -LiteralPath $statePath
        if ($existingState) {
            $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
            if ($state.ProfilePath -ne $profilePath) { throw 'An installation already uses a different profile path.' }
        } else {
            if (Test-Path -LiteralPath $backupPath) { throw "Backup path already exists: $backupPath" }
            $state = [pscustomobject]@{ ProfilePath = $profilePath; ProfileExisted = (Test-Path -LiteralPath $profilePath); HadModule = (Test-Path -LiteralPath $destination); Block = $block; Replacements = @(); Files = @() }
        }
        $profileText = if (Test-Path -LiteralPath $profilePath) { [IO.File]::ReadAllText($profilePath) } else { '' }
        $writeProfile = -not $existingState
        if ($existingState) {
            $saved = $state.Block
            if ([string]::IsNullOrEmpty($saved) -or -not $profileText.Contains($saved) -or
                $profileText.IndexOf($saved, [StringComparison]::Ordinal) -ne $profileText.LastIndexOf($saved, [StringComparison]::Ordinal)) {
                throw 'The SuperPwsh profile block was changed, duplicated or removed.'
            }
            # The old installer owned the optional leading newline as well as the final newline.
            if ($saved -cin "${legacyBlock}`n", "`n${legacyBlock}`n") {
                $state.Block = $saved.Replace($legacyBlock, $block)
                $profileText = $profileText.Replace($saved, $state.Block)
                $writeProfile = $true
            } elseif ($saved -cnotin "${block}`n", "`n${block}`n") {
                throw 'Unrecognized SuperPwsh profile block. Existing installation was kept.'
            }
        } else {
            $pattern = '(?im)^[ \t]*(?:Import-Module[ \t]+(?:-Name[ \t]+)?["'']?(?:syntax-highlighting|PSAutocomplete)["'']?|Invoke-Expression \(&starship init powershell\)|Set-PSReadLineOption -PredictionSource History)[ \t]*(?:#[^\r\n]*)?(?=\r?$)'
            $replacements = [Collections.Generic.List[object]]::new()
            $profileText = [regex]::Replace($profileText, $pattern, [Text.RegularExpressions.MatchEvaluator]{ param($match)
                $original = $match.Value.TrimEnd("`r", "`n")
                $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($original))
                $condition = switch -Regex ($original) {
                    '^\s*Invoke-Expression' { 'Get-Command starship -CommandType Application -ErrorAction Ignore' }
                    '^\s*Set-PSReadLineOption' { '-not [Console]::IsOutputRedirected -and $Host.UI.SupportsVirtualTerminal' }
                    default { "-not $guard" }
                }
                $replacement = "if ($condition) {`n$original`n} # SuperPwsh saved $encoded"
                $replacements.Add([pscustomobject]@{ Original = $original; Replacement = $replacement })
                return $replacement
            })
            $state.Replacements = @($replacements)
            $separator = if ($profileText.Length -gt 0 -and -not $profileText.EndsWith("`n")) { "`n" } else { '' }
            $state.Block = "$separator$block`n"
            $profileText += $state.Block
        }
        $state.Files = @(Get-ChildItem -LiteralPath $stageModule -File -Recurse | ForEach-Object { [pscustomobject]@{ Path = [IO.Path]::GetRelativePath($stageModule, $_.FullName); Hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash } })
        New-Item -ItemType Directory -Path $modulePath, (Split-Path -Parent $profilePath) -Force | Out-Null
        if (-not $existingState -and $state.ProfileExisted) {
            $profileBackup = "$profilePath.SuperPwsh-$([guid]::NewGuid()).bak"
            [IO.File]::Copy($profilePath, $profileBackup)
            Write-Host "Profile backup: $profileBackup"
        }
        if ($existingState) {
            $oldFiles = @(Get-ChildItem -LiteralPath $destination -File -Recurse -ErrorAction Stop)
            $oldState = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
            if ($oldFiles.Count -ne @($oldState.Files).Count) { throw 'Installed module has changed. Keep it and resolve the changes before reinstalling.' }
            foreach ($file in $oldState.Files) {
                $path = Join-Path $destination $file.Path
                if (-not (Test-Path -LiteralPath $path) -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $file.Hash) { throw 'Installed module has changed. Keep it and resolve the changes before reinstalling.' }
            }
        }
        if ($existingState -or $state.HadModule) { Stop-SuperPwshLanguageServer $destination }
        if ($existingState) {
            foreach ($path in $oldFiles.FullName) {
                if ($path.EndsWith('.dll')) { [IO.File]::Open($path, 'Open', 'ReadWrite', 'None').Dispose() }
            }
            Move-Item -LiteralPath $destination -Destination (Join-Path $stage 'previous')
        } elseif ($state.HadModule) {
            Move-Item -LiteralPath $destination -Destination $backupPath
        }
        try { Move-Item -LiteralPath $stageModule -Destination $destination }
        catch {
            if ($existingState) { Move-Item -LiteralPath (Join-Path $stage 'previous') -Destination $destination }
            elseif ($state.HadModule) { Move-Item -LiteralPath $backupPath -Destination $destination }
            throw
        }
        $state | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $statePath -Encoding utf8NoBOM
        if ($writeProfile) { [IO.File]::WriteAllText($profilePath, $profileText, [Text.UTF8Encoding]::new($false)) }
        Write-Host "Installed SuperPwsh to $destination"
    } finally {
        if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    }

    if ($SkipDefenderPrompt -or $Host.Name -ne 'ConsoleHost' -or
        -not [Environment]::UserInteractive -or [Console]::IsInputRedirected -or
        [Console]::IsOutputRedirected -or ([Environment]::GetCommandLineArgs() -match '^-(noni|noninteractive)$')) {
        return
    }
    try {
        Write-Host "Microsoft Defender would skip scans for all current and future files under $destination (including PSES)."
        $answer = Read-Host 'Add this folder to Defender exclusions? Requires administrator approval [y/N]'
        if ($answer.Trim() -notin 'y', 'yes') { return }
        if ($destination -match '[*?%"\x00-\x1f]' -or $destination -notmatch '^[A-Za-z]:\\') {
            Write-Warning 'Defender exclusion requires a local folder without variables or wildcards.'
            return
        }
        # Pass the path as a quoted literal, never as executable PowerShell.
        $literal = [Management.Automation.Language.CodeGeneration]::EscapeSingleQuotedStringContent($destination)
        $command = @"
            `$ErrorActionPreference = 'Stop'
            `$folder = '$literal'
            if ((Get-MpPreference).ExclusionPath -notcontains `$folder) {
                Add-MpPreference -ExclusionPath `$folder
            }
            if ((Get-MpPreference).ExclusionPath -notcontains `$folder) { exit 1 }
"@
        $admin = Start-Process -FilePath (Join-Path $PSHOME 'pwsh.exe') -Verb RunAs -Wait -PassThru -ArgumentList "-NoProfile -NonInteractive -Command `"$command`""
        if ($admin.ExitCode -ne 0) {
            Write-Warning "Could not verify Defender exclusion for $destination (exit $($admin.ExitCode))."
            return
        }
        Write-Host "Verified Defender exclusion for $destination"
    } catch {
        Write-Warning "SuperPwsh is installed. Defender exclusion was not confirmed. $($_.Exception.Message)"
    }
} @args
