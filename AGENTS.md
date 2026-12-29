# Repository Guidelines

## Project Structure

SuperPwsh is a PowerShell line editor for Windows. `SuperPwsh.slnx` and `SuperPwsh.fsproj` live at the repository root. The F# sources in `src/` are grouped by feature. `src/Resources/spec/` holds built-in command definitions such as `git.json`. The `resources/module/` directory contains the PowerShell manifest, exported functions, and native completion adapters.

Look in `resources/examples/` for sample settings and custom commands, `resources/assets/` for screenshots, and `tests/` for PowerShell scripts, C# checks, and JSON examples.

## Build and Run Locally

Use PowerShell 7.6 or later on Windows with the .NET 10 or 11 SDK. From the repository root, run `.\Build.ps1` to build the Release module and write a ZIP and SHA-256 checksum to `dist/`.

To skip packaging, build the module directly. The second command opens a fresh shell with the local build enabled for that session.

```powershell
dotnet build .\SuperPwsh.fsproj -c Release
pwsh -NoProfile -NoExit -Command "Import-Module .\bin\Release\SuperPwsh\SuperPwsh.psd1"
```

Run `Get-SuperPwshStatus` and check that `Enabled` is true. Restart the shell after rebuilding because PowerShell keeps the loaded assembly in memory.

## Coding Style and Naming

Prefer F# over C# for new code where practical. Follow `src/Localization/MergeLocalization.fsx` for F# scripts. Indent code with four spaces and JSON with two. Use PascalCase for C# types and methods, camelCase for locals, and `Verb-Noun` names such as `Get-SuperPwshStatus` for exported PowerShell functions.

Keep keys and numbered placeholders aligned across `en-US.json` and `zh-CN.json` in `src/Resources/i18n/`. The build checks both catalogs.

## Testing

After a Release build, run `.\tests\Test-Module.ps1` to check module loading and restoration of the previous line reader. Run `.\tests\Test-Phase1A.ps1` to build and run the C# editor and completion checks inside PowerShell. Name new test scripts `Test-<Feature>.ps1`.

Run `.\tests\Test-Install.ps1` after `.\Build.ps1` to check the ZIP and one-line installation in a temporary profile. It uses `.tmp/PSES.zip` if available or downloads the pinned release for the test. Keep temporary files under `.tmp/` and remove them after testing.

Every built-in command needs a case in `tests/SpecExamples.json`, `tests/AgentExamples.json`, or `tests/MobileExamples.json`. Each case pairs input with an expected suggestion.

```json
{ "line": "cargo build --rel", "expected": "--release" }
```

## Commits and Pull Requests

The two existing commits use plain subjects without a fixed prefix. Use a short subject naming the change, such as `Fix completion for quoted Git paths`.

In pull requests, describe the behavior change, link related issues, and list the tests you ran. Include before-and-after screenshots for terminal layout changes.
