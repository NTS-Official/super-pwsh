param([string]$ModulePath)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../resources/module/NativeAdapterWorker.ps1"
. "$PSScriptRoot/../resources/module/NativeValues.ps1"

function Assert-Completion([string]$Tool, [string[]]$Words, [string]$Expected, [string]$Excluded) {
    $values = @(Get-NativeValueCompletion $Tool '' $root (@($Tool) + $Words)).ListItemText
    if ($Expected -and $Expected -cnotin $values) { throw "$Tool failed to complete '$Expected' for $Words." }
    if ($Excluded -and $Excluded -cin $values) { throw "$Tool offered '$Excluded' for $Words." }
}

$root = [IO.Directory]::CreateTempSubdirectory('SuperPwsh-mobile-').FullName
$originalAvd = $env:ANDROID_AVD_HOME
try {
    $null = [IO.Directory]::CreateDirectory((Join-Path $root 'app'))
    [IO.File]::WriteAllText((Join-Path $root 'settings.gradle.kts'), @'
include(":app")
include(providers.gradleProperty("notLiteral").get())
'@)
    [IO.File]::WriteAllText((Join-Path $root 'build.gradle.kts'), @'
tasks.register<DefaultTask>("printInfo") {}
val publishReport by tasks.registering
// tasks.register("notATask")
/*
tasks.register("notATask")
*/
'@)
    [IO.File]::WriteAllLines((Join-Path $root 'app/build.gradle'), @("apply plugin: 'com.android.application'", 'task deviceChecks {}'))
    Assert-Completion gradle @('pr') 'printInfo' ''
    Assert-Completion gradle @('-x','pub') 'publishReport' ''
    Assert-Completion gradle @(':app:d') ':app:deviceChecks' ''
    Assert-Completion gradle @(':app:a') ':app:assembleDebug' ''
    Assert-Completion gradle @('-p','app','de') 'deviceChecks' ''
    Assert-Completion gradle @('--project-dir','app','--console','') '' 'deviceChecks'
    Assert-Completion gradle @('') '' 'notATask'
    Assert-Completion gradle @('') '' ':notLiteral'

    $env:ANDROID_AVD_HOME = Join-Path $root 'avd'
    $null = [IO.Directory]::CreateDirectory($env:ANDROID_AVD_HOME)
    [IO.File]::WriteAllText((Join-Path $env:ANDROID_AVD_HOME 'SuperPwsh_Test_Phone.ini'),'')
    Assert-Completion emulator @('-avd','SuperPwsh_Test_') 'SuperPwsh_Test_Phone' ''
    Assert-Completion avdmanager @('delete','avd','-n','SuperPwsh_Test_') 'SuperPwsh_Test_Phone' ''
    Assert-Completion android @('emulator','start','SuperPwsh_Test_') 'SuperPwsh_Test_Phone' ''
    Assert-Completion android @('emulator','start','--headless','SuperPwsh_Test_') 'SuperPwsh_Test_Phone' ''
    Assert-Completion avdmanager @('create','avd','-n','SuperPwsh_Test_') '' 'SuperPwsh_Test_Phone'

    $sdk = Join-Path $root 'sdk'
    $package = Join-Path $sdk 'platforms/android-36'
    $null = [IO.Directory]::CreateDirectory($package)
    [IO.File]::WriteAllText((Join-Path $package 'source.properties'),'Pkg.Revision=1')
    Assert-Completion sdkmanager @("--sdk_root=$sdk",'--uninstall','plat') 'platforms;android-36' ''
    Assert-Completion android @('sdk','remove',"--sdk=$sdk",'plat') 'platforms;android-36' ''

    if ($ModulePath) {
        Import-Module (Resolve-Path -LiteralPath $ModulePath).Path
        Set-SuperPwshOption @{AutoLoadNativeCompleters=$true;NativeAdapters=@('gradle')}
        foreach ($wrapper in 'gradlew.bat','gradlew.cmd') {
            [IO.File]::WriteAllLines((Join-Path $root $wrapper), @('@echo off', 'echo wrapper executed>WRAPPER_RAN'))
        }
        Push-Location -LiteralPath $root
        try {
            $query = 'gradle printI'
            $null = [Management.Automation.CommandCompletion]::CompleteInput($query,$query.Length,$null)
            foreach ($line in @('.\gradlew printI','.\gradlew.bat printI','.\gradlew.cmd printI',"& '$root\gradlew.bat' printI")) {
                $matches = [Management.Automation.CommandCompletion]::CompleteInput($line,$line.Length,$null).CompletionMatches
                if ('printInfo' -cnotin $matches.ListItemText) { throw "Gradle wrapper completion failed for $line." }
            }
            if ([IO.File]::Exists((Join-Path $root 'WRAPPER_RAN'))) { throw 'Gradle wrapper ran during completion.' }
        } finally { Pop-Location; Remove-Module SuperPwsh }
    }
} finally {
    $env:ANDROID_AVD_HOME = $originalAvd
    $fullRoot = [IO.Path]::GetFullPath($root)
    if ([IO.Path]::GetDirectoryName($fullRoot) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        [IO.Path]::GetFileName($fullRoot).StartsWith('SuperPwsh-mobile-',[StringComparison]::Ordinal)) {
        [IO.Directory]::Delete($fullRoot,$true)
    }
}
'PASS Gradle literal tasks and Android SDK packages, AVD names and argument slots'
