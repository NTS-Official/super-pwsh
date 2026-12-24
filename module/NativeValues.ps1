$script:nativeValueCache = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)

function Get-NativeCachedValues([string]$Key, [timespan]$Lifetime, [scriptblock]$Query) {
    $now = [DateTimeOffset]::UtcNow
    $cached = $null
    if ($script:nativeValueCache.TryGetValue($Key, [ref]$cached) -and $cached.Expires -gt $now) {
        return $cached.Values
    }
    $values = @(& $Query)
    if ($script:nativeValueCache.Count -ge 128) { $script:nativeValueCache.Clear() }
    $script:nativeValueCache[$Key] = @{ Values = $values; Expires = $now + $Lifetime }
    $values
}

function Read-NativeValueFile([string]$Path, [string]$Format, [scriptblock]$Parse) {
    $file = [IO.FileInfo]::new($Path)
    if (!$file.Exists -or $file.Length -gt 1048576) { return }
    $key = "$Format|$($file.FullName)|$($file.LastWriteTimeUtc.Ticks)|$($file.Length)"
    Get-NativeCachedValues $key ([timespan]::FromMinutes(10)) {
        $stream = $file.Open([IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
        try {
            $length = $stream.Length
            if ($length -gt 1048576) { return }
            $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8, $true)
            try {
                $buffer = [char[]]::new([int]$length + 1)
                $size = $reader.ReadBlock($buffer, 0, $buffer.Length)
                if ($size -lt $buffer.Length) { & $Parse ([string]::new($buffer, 0, $size)) }
            } finally {
                $reader.Dispose()
            }
        } finally {
            $stream.Dispose()
        }
    }
}

function Read-NativeValueJson([string]$Path) {
    Read-NativeValueFile $Path 'json' {
        param($Content)
        try {
            $json = ConvertFrom-Json -InputObject $Content -AsHashtable -Depth 32 -NoEnumerate -ErrorAction Stop
            if ($json -is [Collections.IDictionary]) { $json }
        } catch [System.ArgumentException], [System.InvalidOperationException], [Newtonsoft.Json.JsonException] {
            Write-Verbose "Could not read completion JSON at $Path."
        }
    }
}

function Resolve-NativeLocalPath([string]$Path, [string]$Directory) {
    if (!$Path -or $Path -match '^[\\/]{2}') { return }
    try {
        $fullPath = [IO.Path]::GetFullPath($Path, $Directory)
        if ($fullPath -notmatch '^[\\/]{2}') { $fullPath }
    } catch [System.ArgumentException], [System.NotSupportedException], [System.IO.PathTooLongException] {
        Write-Verbose 'Skipped an invalid path in the completion request.'
    }
}

function Read-NativeSshHosts([string]$Config, [string]$SshDirectory, [Collections.Generic.HashSet[string]]$Visited) {
    if ($Visited.Count -ge 32 -or !$Visited.Add($Config)) { return }
    $directives = @(Read-NativeValueFile $Config 'ssh' {
        param($Content)
        foreach ($line in $Content -split '\r?\n') {
            if ($line -match '^\s*(Host|Include)(?:\s*=\s*|\s+)(.+)$') {
                $keyword = $Matches[1]
                foreach ($word in [regex]::Matches($Matches[2], '"[^"]*"|[^"\s#]+|#')) {
                    if ($word.Value -eq '#') { break }
                    [pscustomobject]@{ Keyword = $keyword; Value = $word.Value.Trim('"') }
                }
            }
        }
    })
    foreach ($directive in $directives) {
        if ($directive.Keyword -eq 'Host') {
            if ($directive.Value -cmatch '^[a-zA-Z0-9_][a-zA-Z0-9_.:-]*$') { $directive.Value }
            continue
        }
        $include = $directive.Value
        if ($include -match '^~[/\\]') {
            $include = [IO.Path]::Join([IO.Path]::GetDirectoryName($SshDirectory), $include.Substring(2))
        }
        $includeDirectory = [IO.Path]::GetDirectoryName($include)
        $includePattern = [IO.Path]::GetFileName($include)
        if ($includeDirectory -match '[*?\[\]]' -or !$includePattern) { continue }
        if (!$includeDirectory) { $includeDirectory = '.' }
        $includeDirectory = Resolve-NativeLocalPath $includeDirectory $SshDirectory
        if (!$includeDirectory -or ![IO.Directory]::Exists($includeDirectory)) { continue }
        foreach ($file in [IO.Directory]::EnumerateFiles($includeDirectory, $includePattern) | Select-Object -First 32) {
            Read-NativeSshHosts $file $SshDirectory $Visited
        }
    }
}

function Read-NativeCMakePresets([string]$Path, [string]$Property, [Collections.Generic.HashSet[string]]$Visited) {
    if ($Visited.Count -ge 32 -or !$Visited.Add($Path)) { return }
    $json = Read-NativeValueJson $Path
    if (!$json) { return }
    foreach ($preset in $json[$Property]) {
        if ($preset -is [Collections.IDictionary] -and $preset['name'] -is [string] -and $preset['hidden'] -ne $true) {
            $preset['name']
        }
    }
    foreach ($include in $json['include']) {
        if ($include -isnot [string] -or $include.Contains('$')) { continue }
        $target = Resolve-NativeLocalPath $include ([IO.Path]::GetDirectoryName($Path))
        if ($target) { Read-NativeCMakePresets $target $Property $Visited }
    }
}

function Read-NativeTaskNames {
    $scheduler = New-Object -ComObject Schedule.Service
    $scheduler.Connect()
    $folders = [Collections.Generic.Queue[object]]::new()
    $folders.Enqueue($scheduler.GetFolder('\'))
    $remaining = 512
    while ($folders.Count -gt 0 -and $remaining-- -gt 0) {
        $folder = $folders.Dequeue()
        try {
            foreach ($task in $folder.GetTasks(0)) { $task.Path }
            foreach ($child in $folder.GetFolders(0)) { $folders.Enqueue($child) }
        } catch [System.UnauthorizedAccessException], [System.Runtime.InteropServices.COMException] {
            Write-Verbose 'Skipped an inaccessible Task Scheduler folder.'
        }
    }
}

function Find-NativeGitValueSlot([string[]]$Words, [string]$Directory) {
    $subcommandIndex = 1
    while ($Words[$subcommandIndex] -ceq '-C' -and $subcommandIndex + 2 -lt $Words.Count) {
        $Directory = Resolve-NativeLocalPath $Words[$subcommandIndex + 1] $Directory
        if (!$Directory -or ![IO.Directory]::Exists($Directory)) { return }
        $subcommandIndex += 2
    }
    if ($subcommandIndex -ge $Words.Count - 1) { return }
    foreach ($index in $subcommandIndex..($Words.Count - 2)) {
        if ($Words[$index] -ceq '--') { return }
    }
    $subcommand = $Words[$subcommandIndex]
    if ($subcommand -cin 'switch','checkout','merge','rebase','branch','diff','log','restore','cherry-pick') {
        return [pscustomobject]@{ Kind = 'GitRefs'; Directory = $Directory }
    }
    if ($subcommand -cin 'push','pull','fetch') {
        for ($index = $subcommandIndex + 1; $index -lt $Words.Count - 1; $index++) {
            if ($Words[$index] -cnotin '-q','--quiet','-v','--verbose','-f','--force','-u','--set-upstream','--dry-run','--prune','--tags','--porcelain') {
                return
            }
        }
        [pscustomobject]@{ Kind = 'GitRemotes'; Directory = $Directory }
    }
}

function Find-NativeSshValueSlot([string[]]$Words, [string]$Directory) {
    $sshDirectory = [IO.Path]::Join([Environment]::GetFolderPath('UserProfile'), '.ssh')
    $config = [IO.Path]::Join($sshDirectory, 'config')
    for ($index = 1; $index -lt $Words.Count - 1; $index++) {
        $word = $Words[$index]
        if ($word -ceq '--' -and $index -eq $Words.Count - 2) { break }
        if ($word -cmatch '^-[BbcDEeFIiJLlmOoPpQRSWw]$') {
            $index++
            if ($index -ge $Words.Count - 1) { return }
            if ($word -ceq '-F') {
                if ($Words[$index] -ceq 'none') { return }
                $config = Resolve-NativeLocalPath $Words[$index] $Directory
            }
        } elseif ($word -cmatch '^-F(.+)$') {
            if ($Matches[1] -ceq 'none') { return }
            $config = Resolve-NativeLocalPath $Matches[1] $Directory
        } elseif ($word -cnotmatch '^-(?:[46AaCfGgKkMNnqsTtVvXxYy]+|[BbcDEeiIJLlmOoPpQRSWw].+)$') {
            return
        }
    }
    if ($config) { [pscustomobject]@{ Directory = $sshDirectory; Config = $config } }
}

function Find-NativeDockerValueQuery([string[]]$Words) {
    if ($Words[1] -ceq 'exec') {
        for ($index = 2; $index -lt $Words.Count - 1; $index++) {
            if ($Words[$index] -cmatch '^(-[dit]+|--detach|--interactive|--tty|--privileged)$') { continue }
            if ($Words[$index] -cmatch '^(-[euw]|--env|--env-file|--user|--workdir|--detach-keys)$') {
                if ($index + 1 -ge $Words.Count - 1) { return }
                $index++
                continue
            }
            if ($Words[$index] -cnotmatch '^--(env|env-file|user|workdir|detach-keys)=') { return }
        }
        return @('ps','--format','{{.Names}}')
    }
    if ($Words.Count -lt 4 -or $Words[1] -cne 'compose' -or $Words[2] -cne 'up') { return }
    for ($index = 3; $index -lt $Words.Count - 1; $index++) {
        $word = $Words[$index]
        if ($word -cmatch '^(-t|--attach|--no-attach|--exit-code-from|--scale|--timeout|--wait-timeout)$') {
            if ($index + 1 -ge $Words.Count - 1) { return }
            $index++
            continue
        }
        if ($word -cmatch '^[^-]|^--(attach|no-attach|exit-code-from|scale|timeout|wait-timeout)=' -or
            $word -cin '-d','--detach','--build','--no-build','--no-deps','--remove-orphans','--force-recreate','--no-recreate',
                      '--wait','--quiet-pull','--no-color','--no-log-prefix','--abort-on-container-exit','--abort-on-container-failure') { continue }
        return
    }
    @('compose','config','--services')
}

function Read-GradleLiteralDeclarations([string]$Path) {
    Read-NativeValueFile $Path 'gradle' {
        param($Content)
        $clean = [regex]::Replace($Content, '(?s)/\*.*?\*/|//[^\r\n]*|"(?:\\.|[^"\\])*"|''(?:\\.|[^''\\])*''', {
            param($Token)
            if ($Token.Value.StartsWith('/')) { ' ' } else { $Token.Value }
        })
        $quoted = '["'']([a-zA-Z][a-zA-Z0-9_.-]*)["'']'
        foreach ($declaration in [regex]::Matches($clean, "(?m)^\s*(?:tasks\s*\.\s*(?:register|create)\s*(?:<[^>]+>)?\s*\(\s*$quoted|task\s+([a-zA-Z][a-zA-Z0-9_.-]*))")) {
            if ($declaration.Groups[1].Success) { $declaration.Groups[1].Value } else { $declaration.Groups[2].Value }
        }
        foreach ($declaration in [regex]::Matches($clean, '(?m)^\s*val\s+([a-zA-Z][a-zA-Z0-9_.-]*)\s+by\s+tasks\.registering\b')) {
            $declaration.Groups[1].Value
        }
        if ($clean -cmatch '(?m)^\s*(?:id(?:\s*\(\s*|\s+)|apply\s+plugin\s*:\s*)["'']com\.android\.(?:application|library|test|dynamic-feature)["'']') {
            'assembleDebug','assembleRelease','lintDebug','lintRelease'
            if ($clean -cmatch '["'']com\.android\.application["'']') { 'installDebug','bundleDebug','bundleRelease' }
        }
        foreach ($include in [regex]::Matches($clean, '(?m)^\s*include(?:\s*\(([^)]*)\)|[ \t]+([^\r\n;]*))')) {
            $body = $include.Groups[1].Value + $include.Groups[2].Value
            $literalPattern = '["''](:?[a-zA-Z0-9_.-]+(?::[a-zA-Z0-9_.-]+)*)["'']'
            if ($body -cnotmatch "^\s*$literalPattern\s*(?:,\s*$literalPattern\s*)*,?\s*$") { continue }
            foreach ($literal in [regex]::Matches($body, $literalPattern)) {
                $module = $literal.Groups[1].Value.TrimStart(':')
                if (($module -split ':') -notcontains '..' -and ($module -split ':') -notcontains '.') { ':' + $module }
            }
        }
    }
}

function Get-GradleTaskNames([string[]]$Words, [string]$Directory) {
    $argumentFlags = '-p','--project-dir','-c','--settings-file','-b','--build-file','-I','--init-script',
        '-g','--gradle-user-home','--include-build','--project-cache-dir','--console','--warning-mode',
        '--max-workers','--configuration-cache-problems','--configuration','--group','--dependency',
        '--gradle-version','--gradle-distribution-url','--gradle-distribution-sha256-sum','--distribution-type'
    $end = $Words.Count - 2
    if ($Words[$end] -cin $argumentFlags) { return }
    for ($index=1; $index -le $end; $index++) {
        $word = $Words[$index]
        if ($word -cmatch '^(?:--project-dir=|-p)(.+)$') { $Directory = Resolve-NativeLocalPath $Matches[1] $Directory }
        elseif ($word -cin '-p','--project-dir') {
            $Directory = Resolve-NativeLocalPath $Words[++$index] $Directory
        }
        elseif ($word -cin ($argumentFlags + @('-x','--exclude-task','--task'))) { $index++ }
        if (!$Directory) { return }
    }
    $project = [IO.DirectoryInfo]::new($Directory)
    for ($depth=0; $project -and $depth -lt 32; $depth++) {
        $current = $project.FullName
        $project = $project.Parent
        $settings = @(foreach ($name in 'settings.gradle.kts','settings.gradle') {
            $path = [IO.Path]::Join($current, $name)
            if ([IO.File]::Exists($path)) { $path }
        })
        if (!$settings.Count -and $depth -gt 0) { continue }
        $tasks = @(foreach ($name in 'build.gradle.kts','build.gradle') {
            Read-GradleLiteralDeclarations ([IO.Path]::Join($current, $name))
        })
        $tasks | Where-Object { !$_.StartsWith(':') }
        if (!$settings.Count) { continue }
        $modules = @(foreach ($file in $settings) { Read-GradleLiteralDeclarations $file }) |
            Where-Object { $_.StartsWith(':') } | Select-Object -Unique -First 128
        foreach ($module in $modules) {
            $relative = $module.Substring(1).Replace(':',[IO.Path]::DirectorySeparatorChar)
            foreach ($name in 'build.gradle.kts','build.gradle') {
                foreach ($task in (Read-GradleLiteralDeclarations ([IO.Path]::Join($current,$relative,$name)))) {
                    if ($task.StartsWith(':')) { continue }
                    "${module}:$task"
                }
            }
        }
        break
    }
}

function Get-AndroidAvdNames {
    $profile = [Environment]::GetFolderPath('UserProfile')
    $androidUser = if ($env:ANDROID_USER_HOME) { $env:ANDROID_USER_HOME } else { [IO.Path]::Join($profile,'.android') }
    $emulatorHome = if ($env:ANDROID_EMULATOR_HOME) { $env:ANDROID_EMULATOR_HOME } else { $androidUser }
    foreach ($directory in $env:ANDROID_AVD_HOME,([IO.Path]::Join($emulatorHome,'avd')),([IO.Path]::Join($profile,'.android','avd'))) {
        if (!$directory -or ![IO.Path]::IsPathFullyQualified($directory) -or $directory -match '^[\\/]{2}' -or ![IO.Directory]::Exists($directory)) { continue }
        foreach ($ini in ([IO.Directory]::EnumerateFiles($directory,'*.ini') | Select-Object -First 512)) {
            [IO.Path]::GetFileNameWithoutExtension($ini)
        }
    }
}

function Get-AndroidSdkPackageNames([string]$Exe, [string]$Directory, [string[]]$Words) {
    for ($index=1; $index -lt $Words.Count-1; $index++) {
        if ($Words[$index] -cmatch '^--(?:sdk_root|sdk)=(.+)$') { $override = $Matches[1] }
        elseif ($Words[$index] -cin '--sdk_root','--sdk' -and $index+1 -lt $Words.Count-1) { $override = $Words[++$index] }
    }
    $sdk = if ($override) {
        Resolve-NativeLocalPath $override $Directory
    } elseif ($env:ANDROID_HOME) {
        Resolve-NativeLocalPath $env:ANDROID_HOME $Directory
    } elseif ($env:ANDROID_SDK_ROOT) {
        Resolve-NativeLocalPath $env:ANDROID_SDK_ROOT $Directory
    } elseif ($Exe -match '^(.*)[\\/]cmdline-tools[\\/]') {
        Resolve-NativeLocalPath $Matches[1] $Directory
    } else {
        [IO.Path]::Join([Environment]::GetFolderPath('LocalApplicationData'),'Android','Sdk')
    }
    if (!$sdk -or ![IO.Directory]::Exists($sdk)) { return }
    $imagesOnly = $Words[0] -eq 'avdmanager'
    $categories = if ($imagesOnly) { @('system-images') } else {
        @('platform-tools','emulator','platforms','system-images','build-tools','cmdline-tools','ndk','cmake','sources')
    }
    foreach ($category in $categories) {
        $path = [IO.Path]::Join($sdk,$category)
        if ([IO.File]::Exists([IO.Path]::Join($path,'source.properties'))) { $category }
        if (![IO.Directory]::Exists($path)) { continue }
        foreach ($properties in (Get-ChildItem -LiteralPath $path -Filter source.properties -File -Depth 3 | Select-Object -First 256)) {
            $relative = [IO.Path]::GetRelativePath($sdk,$properties.DirectoryName)
            if ($relative -ne $category) { $relative -replace '[\\/]',';' }
        }
    }
}

function Read-LocalAdbDevices {
    if ($env:ADB_SERVER_SOCKET -or $env:ANDROID_ADB_SERVER_ADDRESS -or $env:ANDROID_ADB_SERVER_PORT) { return }
    $client = [Net.Sockets.TcpClient]::new()
    $client.ReceiveTimeout = 200
    $client.SendTimeout = 200
    try {
        $client.ConnectAsync([Net.IPAddress]::Loopback,5037).WaitAsync([timespan]::FromMilliseconds(200)).GetAwaiter().GetResult()
        $stream = $client.GetStream()
        $request = [Text.Encoding]::ASCII.GetBytes('000Chost:devices')
        $stream.Write($request,0,$request.Length)
        $header = [byte[]]::new(8)
        $stream.ReadExactly($header,0,$header.Length)
        if ([Text.Encoding]::ASCII.GetString($header,0,4) -cne 'OKAY') { return }
        $lengthHex = [Text.Encoding]::ASCII.GetString($header,4,4)
        if ($lengthHex -cnotmatch '^[0-9A-Fa-f]{4}$') { return }
        $payload = [byte[]]::new([Convert]::ToInt32($lengthHex,16))
        $stream.ReadExactly($payload,0,$payload.Length)
        foreach ($row in ([Text.Encoding]::ASCII.GetString($payload) -split '\r?\n')) {
            if ($row -cmatch '^([a-zA-Z0-9_.:\[\]-]+)\tdevice$') { $Matches[1] }
        }
    } catch [IO.IOException], [Net.Sockets.SocketException], [TimeoutException] {
        Write-Verbose 'No local adb device list available.'
    } finally { $client.Dispose() }
}

function Get-NativeValueCompletion([string]$Name, [string]$Exe, [string]$Directory, [string[]]$Words) {
    if ($Words.Count -lt 2) { return }
    $prefix = $Words[-1]
    if ($prefix.StartsWith('-') -and !($Name -eq 'cmake' -and $prefix.StartsWith('--preset=', [StringComparison]::Ordinal))) { return }
    $previousWord = $Words[-2]
    $valuePrefix = ''
    $values = switch ($Name) {
        'gradle' { Get-GradleTaskNames $Words $Directory }
        'adb' {
            if ($Words.Count -eq 3 -and $previousWord -ceq '-s') {
                Get-NativeCachedValues 'local-adb-devices' ([timespan]::FromSeconds(2)) { Read-LocalAdbDevices }
            }
        }
        'emulator' { if ($previousWord -ceq '-avd') { Get-AndroidAvdNames } }
        'avdmanager' {
            if ($Words.Count -eq 5 -and $Words[1] -cin 'delete','move' -and $Words[2] -ceq 'avd' -and $previousWord -cin '-n','--name') {
                Get-AndroidAvdNames
            }
            if ($Words.Count -ge 5 -and $Words[1] -ceq 'create' -and $Words[2] -ceq 'avd' -and $previousWord -cin '-k','--package') {
                Get-AndroidSdkPackageNames $Exe $Directory $Words
            }
        }
        'sdkmanager' {
            if ('--uninstall' -cin $Words[0..($Words.Count-2)] -and $previousWord -cnotin '--sdk_root','--channel','--proxy','--proxy_host','--proxy_port','--package_file') {
                Get-AndroidSdkPackageNames $Exe $Directory $Words
            }
        }
        'android' {
            if ($Words.Count -ge 4 -and $Words[1] -ceq 'emulator' -and $Words[2] -cin 'start','stop','remove') {
                $arguments = $Words[3..($Words.Count-1)]
                if (@($arguments -cnotin '--headless','--cold','--force','--verbose','-v').Count -eq 1) {
                    Get-AndroidAvdNames
                }
            }
            if ($Words.Count -ge 4 -and $Words[1] -ceq 'sdk' -and $Words[2] -cin 'remove','update' -and $previousWord -cnotin '--platform','--sdk') {
                Get-AndroidSdkPackageNames $Exe $Directory $Words
            }
        }
        'git' {
            $slot = Find-NativeGitValueSlot $Words $Directory
            if (!$slot) { break }
            Get-NativeCachedValues "$Exe|$($slot.Directory)|$($slot.Kind)" ([timespan]::FromSeconds(2)) {
                $vector = if ($slot.Kind -eq 'GitRefs') {
                    @('for-each-ref','--count=2048','--format=%(refname:short)','refs/heads','refs/remotes')
                } else { @('remote') }
                (Invoke-AdapterExe $Exe $vector $slot.Directory 262144) -split '\r?\n'
            }
        }
        'ssh' {
            $slot = Find-NativeSshValueSlot $Words $Directory
            if (!$slot) { break }
            if ($prefix -match '^([a-zA-Z0-9_.-]+@)(.*)$') {
                $valuePrefix = $Matches[1]
                $prefix = $Matches[2]
            }
            Read-NativeSshHosts $slot.Config $slot.Directory ([Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase))
        }
        'taskkill' {
            if ($previousWord -notin '/IM','/PID' -or !$IsWindows) { break }
            $processes = Get-NativeCachedValues 'processes' ([timespan]::FromSeconds(2)) {
                foreach ($process in [Diagnostics.Process]::GetProcesses()) {
                    try {
                        [pscustomobject]@{ Id = [string]$process.Id; Image = $process.ProcessName + '.exe' }
                    } catch [System.InvalidOperationException], [System.ComponentModel.Win32Exception] {
                        Write-Verbose 'Skipped a process that exited during enumeration.'
                    } finally {
                        $process.Dispose()
                    }
                }
            }
            if ($previousWord -eq '/IM') { $processes.Image } else { $processes.Id }
        }
        'sc' {
            if ($Words.Count -ne 3 -or $previousWord -notin 'query','queryex','start','stop','qc','qdescription','pause','continue' -or !$IsWindows) { break }
            Get-NativeCachedValues 'services' ([timespan]::FromSeconds(30)) {
                foreach ($service in [System.ServiceProcess.ServiceController]::GetServices()) {
                    try { $service.ServiceName } finally { $service.Dispose() }
                }
            }
        }
        'schtasks' {
            if ($previousWord -ne '/TN' -or $Words[1] -eq '/Create' -or !$IsWindows) { break }
            Get-NativeCachedValues 'tasks' ([timespan]::FromSeconds(30)) { Read-NativeTaskNames }
        }
        'wsl' {
            if ($Words.Count -ne 3 -or $previousWord -cnotin '-d','--distribution','-t','--terminate','--unregister','--export' -or !$IsWindows) { break }
            Get-NativeCachedValues 'wsl-distros' ([timespan]::FromSeconds(30)) {
                $lxss = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Lxss')
                if (!$lxss) { return }
                try {
                    foreach ($subkey in $lxss.GetSubKeyNames()) {
                        $distribution = $lxss.OpenSubKey($subkey)
                        if (!$distribution) { continue }
                        try {
                            $distribution.GetValue('DistributionName') -as [string]
                        } finally {
                            $distribution.Dispose()
                        }
                    }
                } finally {
                    $lxss.Dispose()
                }
            }
        }
        { $_ -in 'npm','pnpm','bun' } {
            if ($Words.Count -ne 3 -or $previousWord -cnotin 'run','run-script') { break }
            $project = [IO.DirectoryInfo]::new($Directory)
            while ($project) {
                $manifest = [IO.Path]::Join($project.FullName, 'package.json')
                if ([IO.File]::Exists($manifest)) {
                    $json = Read-NativeValueJson $manifest
                    if ($json -and $json['scripts'] -is [Collections.IDictionary]) {
                        foreach ($scriptName in $json['scripts'].Keys) {
                            if ($scriptName -is [string] -and $json['scripts'][$scriptName] -is [string]) { $scriptName }
                        }
                    }
                    break
                }
                $project = $project.Parent
            }
        }
        'cmake' {
            if ($previousWord -ceq '-G') {
                Get-NativeCachedValues "$Exe|cmake-generators" ([timespan]::FromMinutes(5)) {
                    $json = Invoke-AdapterExe $Exe @('-E','capabilities') $Directory 262144 |
                        ConvertFrom-Json -AsHashtable -Depth 32 -NoEnumerate -ErrorAction Stop
                    if ($json -isnot [Collections.IDictionary]) { return }
                    foreach ($generator in $json['generators']) {
                        if ($generator -isnot [Collections.IDictionary] -or $generator['name'] -isnot [string]) { continue }
                        $generator['name']
                        foreach ($extra in $generator['extraGenerators']) {
                            if ($extra -is [string]) { "$extra - $($generator['name'])" }
                        }
                    }
                }
                break
            }
            if ($prefix.StartsWith('--preset=', [StringComparison]::Ordinal)) {
                $valuePrefix = '--preset='
                $prefix = $prefix.Substring($valuePrefix.Length)
            } elseif ($previousWord -cne '--preset') { break }
            $property = switch -CaseSensitive ($Words[1]) {
                '--build' { 'buildPresets' }
                '--workflow' { 'workflowPresets' }
                default { 'configurePresets' }
            }
            $visited = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($file in 'CMakePresets.json','CMakeUserPresets.json') {
                Read-NativeCMakePresets ([IO.Path]::Join($Directory, $file)) $property $visited
            }
        }
        'docker' {
            if ($Words.Count -lt 3) { break }
            $vector = Find-NativeDockerValueQuery $Words
            if ($vector) {
                Get-NativeCachedValues "$Exe|$Directory|$($vector -join ' ')" ([timespan]::FromSeconds(2)) {
                    (Invoke-AdapterExe $Exe $vector $Directory 262144) -split '\r?\n'
                }
            }
        }
    }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($value in $values) {
        if ($value -isnot [string] -or !$value -or $value.Length -gt 512 -or $value -match '[\p{Cc}\p{Cf}]' -or
            !$value.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -or !$seen.Add($value)) { continue }
        $insert = if ($valuePrefix -eq '--preset=') {
            $valuePrefix + (ConvertTo-AdapterLiteral $value)
        } else {
            ConvertTo-AdapterLiteral ($valuePrefix + $value)
        }
        [Management.Automation.CompletionResult]::new($insert, $valuePrefix + $value, 'ParameterValue', $value)
        if ($seen.Count -ge 512) { break }
    }
}
