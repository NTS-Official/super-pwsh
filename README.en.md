# SuperPwsh

[中文](README.md) · Windows Terminal · PowerShell 7.6+

Type `Get-ChildItem -` at your usual prompt to see parameters. Press Down to preview, Enter to accept, then Enter again to execute. Commands turn green when the shell can resolve them and red when it cannot. Pause for 400 ms for help or press F1 for more detail.

![Live parameters and signature](docs/completion.png)

## Install

Open the download directory in PowerShell 7.6 or later on Windows. Compare `Get-FileHash .\SuperPwsh-0.1.0-win.zip` with the matching `.sha256` file. The packaged module needs no SDK. Installation downloads PowerShell Editor Services 4.7.0 and checks its SHA-256.

```powershell
Expand-Archive .\SuperPwsh-0.1.0-win.zip .\SuperPwsh-0.1.0
Set-Location .\SuperPwsh-0.1.0
.\Install.ps1
```

Open a new **PowerShell** tab, start typing, and check the module after a few seconds.

```powershell
Get-SuperPwshStatus
Get-SuperPwshOption
Get-SuperPwshNativeAdapter
```

`Enabled` should be True. The language server starts in the background on the first edit. Local editing works while its status changes from Stopped to Starting to Ready.

Installation backs up the current user's ConsoleHost profile and installs the module under that user's PowerShell modules directory. It preserves your prompt, aliases and functions, handles direct PSAutocomplete and syntax-highlighting imports, and guards Starship initialization if the executable is missing. Check dot-sourced scripts for competing line editors.

## Using the editor

Try `Get-ChildItem -Re` to preview parameters, `Get-Date | Select-Object -` for pipeline completion or `git switch ` in a repository for branches. Type `if (` for a diagnostic and press Enter to continue the statement.

![Expanded help](docs/tooltip.png)

The examples render the actual screen contents of an isolated ConPTY session. Fonts and colors depend on your terminal.

| Key | Action |
| --- | --- |
| Tab / Shift+Tab | Select or confirm / cycle backwards |
| Arrows / PageUp / PageDown | Navigate the grid or change pages. Up at an empty prompt recalls the previous command |
| Enter | Confirm a selection, execute a complete line or continue an incomplete statement |
| Ctrl+Space | Refresh suggestions. Some input methods intercept this chord |
| F1 / Esc | Expand help / dismiss help, undo a preview or clear input in stages |
| Right / Ctrl+Right | Accept a history prediction or its next word at the end of an unselected line |
| Ctrl+R | Toggle history search |
| Ctrl+J / Shift+Enter | Insert a newline. Use Ctrl+J when the terminal maps Shift+Enter to Enter |
| Ctrl+Z / Ctrl+Y | Undo / redo |
| Ctrl+C | Copy selected text or cancel input |

## Configure

Options apply to the next prompt. For persistent settings, place this block after the managed section in `$PROFILE` and wrap it in `if (Get-Module SuperPwsh) { … }`. Keep the managed section intact for removal.

```powershell
Set-SuperPwshOption @{
    Theme = 'CatppuccinMocha'
    HoverDelay = 400
    SemanticHighlighting = $true
    Diagnostics = $true
    ShowTooltips = $true
    NativeAdapters = @('git', 'dotnet', 'winget', 'gh', 'docker')
    Colors = @{ ValidCommand = '#A6E3A1'; InvalidCommand = '#F38BA8' }
    KeyMap = @{ 'Alt+H' = 'Help'; 'Alt+S' = 'Suggest' }
}
```

Themes include `CatppuccinMocha`, `TokyoNight` and `Terminal16`. Run `Set-SuperPwshOption -Reset` to restore defaults. Load settings with `Set-SuperPwshOption -Path .\examples\compact.psd1` or add a CLI specification with `Register-SuperPwshSpec .\examples\teamctl.json`.

SuperPwsh owns keys and rendering while enabled. Custom PSReadLine bindings do not carry over. The module reads the existing PSReadLine history without writing to it. New history goes to `$env:LOCALAPPDATA\SuperPwsh\history.jsonl`. Filters can miss sensitive values. Use `Set-SuperPwshOption @{ HistoryMode = 'Disabled' }` before working with secrets, or choose `MemoryOnly` for session history.

## Language services and external tools

The local parser colors input immediately. PSES analyzes the current input in a separate local pwsh, providing completion, semantic tokens, hover, signatures and diagnostics. It restarts on demand after a filesystem directory change. Local completion can see the current session's functions, aliases and variables. PSES does not share those definitions or load the shell profile. Project navigation and debugging are outside the scope of this editor.

Dynamic adapters run allowed tools on demand. Only enable executables you trust. External tools may use local configuration or contact a network. Disable adapters with `Set-SuperPwshOption @{ AutoLoadNativeCompleters = $false }`. Registered PowerShell completers still work. Inspect static rules and adapters with `Get-SuperPwshSpec` and `Get-SuperPwshNativeAdapter`.

## Troubleshooting and removal

- If only local completion works, check `Get-SuperPwshStatus` and try `Restart-SuperPwshLanguageServer`. Reinstall if server files are missing.
- Check `$PROFILE` if startup is skipped. Automatic activation targets interactive ConsoleHost, skipping redirected input, scripts, non-interactive commands and VS Code. Start `pwsh -NoProfile` to bypass it.
- Run `Disable-SuperPwsh` to restore the previous reader and `Enable-SuperPwsh` to return. Close tabs running the module before updating to release server files.
- From the installation folder run `pwsh -NoProfile -File .\Uninstall.ps1`. This restores original imports and the previous module while keeping later profile edits, backups and history. Review any modified managed files if removal stops.

## Build from source

Use the .NET 10 or 11 SDK. Run these commands in the repository. The ZIP and checksum appear under `dist`. The Windows Terminal test opens a temporary window and closes it automatically.

```powershell
.\Build.ps1
.\Install.ps1
.\tests\Test-Module.ps1
.\tests\Test-Phase1A.ps1
.\tests\Test-NativeAdapters.ps1
$server = (Join-Path (Get-Module -ListAvailable SuperPwsh | Select-Object -First 1).ModuleBase 'PSES/PowerShellEditorServices/Start-EditorServices.ps1')
.\tests\Test-Language.ps1 -ServerScript $server -AssemblyPath .\bin\Release\SuperPwsh\SuperPwsh.dll
.\tests\Test-WindowsTerminal.ps1 -ModulePath (Get-Module -ListAvailable SuperPwsh | Select-Object -First 1).Path
```

See [third-party notices](THIRD-PARTY-NOTICES.md) for upstream code and dependencies.
