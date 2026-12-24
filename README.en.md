# SuperPwsh

[中文](README.md) · Windows Terminal · PowerShell 7.6+

Type `Get-ChildItem -` at your usual prompt to see parameters. Press Down to preview, Enter to accept, then Enter again to execute. Commands turn green when the shell can resolve them and red when it cannot. Pause for 400 ms for help or press F1 for more detail.

![Live parameters and signature](docs/completion.png)

## Install

Open the download directory in PowerShell 7.6 or later on Windows. Compare `Get-FileHash .\SuperPwsh-0.3.1-win.zip` with the matching `.sha256` file. The packaged module needs no SDK. Installation downloads PowerShell Editor Services 4.7.0 and checks its SHA-256.

```powershell
Expand-Archive .\SuperPwsh-0.3.1-win.zip .\SuperPwsh-0.3.1
Set-Location .\SuperPwsh-0.3.1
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

The Nano-style shortcut bar is on by default. It follows the active menu and your key bindings, shrinking to fit the space available. `^` means Ctrl, `M-` means Alt and `S-` means Shift. The reserved `Ctrl+\` shortcut toggles the bar for this session. To start with it hidden, use `Set-SuperPwshOption @{ ShowHints = $false }`.

| Key | Action |
| --- | --- |
| `Ctrl+\` | Toggle the shortcut bar while keeping completions, diagnostics and tooltips |
| Tab / Shift+Tab | Select or confirm / cycle backwards |
| Arrows / PageUp / PageDown | Navigate the grid or change pages. Up at an empty prompt recalls the previous command |
| Enter | Confirm a selection, execute a complete line or continue an incomplete statement |
| Ctrl+Space | Refresh suggestions. Some input methods intercept this chord |
| F1 / Esc | Expand help / dismiss help, undo a preview or clear input in stages |
| Ctrl+. or F2 / F3 | Code actions / rename |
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
    BuiltInSpecs = @('*')
    Colors = @{ ValidCommand = '#A6E3A1'; InvalidCommand = '#F38BA8' }
    KeyMap = @{ 'Alt+H' = 'Help'; 'Alt+S' = 'Suggest' }
}
```

Themes include `CatppuccinMocha`, `TokyoNight` and `Terminal16`. Run `Set-SuperPwshOption -Reset` to restore defaults. Load settings with `Set-SuperPwshOption -Path .\examples\compact.psd1` or add a CLI specification with `Register-SuperPwshSpec .\examples\teamctl.json`.

SuperPwsh owns keys and rendering while enabled. Custom PSReadLine bindings do not carry over. The module reads the existing PSReadLine history without writing to it. New history goes to `$env:LOCALAPPDATA\SuperPwsh\history.jsonl`. Filters can miss sensitive values. Use `Set-SuperPwshOption @{ HistoryMode = 'Disabled' }` before working with secrets, or choose `MemoryOnly` for session history.

## Language services and external tools

The local parser colors input immediately. PSES analyzes the current input in a separate local pwsh, providing completion, semantic tokens, hover, signatures and diagnostics. It restarts on demand after a filesystem directory change. Local completion can see the current session's functions, aliases and variables. PSES does not share those definitions or load the shell profile. Project navigation and debugging are outside the scope of this editor.

Dynamic adapters run allowed tools on demand. Only enable executables you trust. External tools may use local configuration or contact a network. Disable adapters with `Set-SuperPwshOption @{ AutoLoadNativeCompleters = $false }`. Registered PowerShell completers still work. Inspect static rules and adapters with `Get-SuperPwshSpec` and `Get-SuperPwshNativeAdapter`.

### Code actions

Type `gci` and press F2 or Ctrl+. to preview PSES fixes. Use the arrows to browse, Enter or Tab to apply, Esc to cancel and Ctrl+Z to undo. Applying an action only edits the current buffer, even in confirm-and-execute mode. Rebind with `KeyMap = @{ 'Alt+A' = 'CodeActions'; 'Alt+N' = 'Rename' }` if necessary.

Fixes use diagnostics from the selection or current line. Formatting covers the entire input. Put the cursor on a variable or function, press F3, type a name without `$`, then press Enter to preview and Enter again to apply. Check all references in the preview. Edits stay in the current input. Server commands and cross-file edits are ignored.

Two local refactors supplement PSES. Switch quoting on literal strings or splat named constant parameters on a single command such as `Get-ChildItem -Path . -Filter '*.cs'`. Running the revised command assigns `$commandParams`.

### Gradle, Android and agent CLIs

Try `.\gradlew assembleD`, `adb logcat -b `, `android sdk list --`, `codex exec --`, `opencode run --`, `claude --output-format ` and `gemini --`. Gradle completion reads literal Groovy and Kotlin DSL declarations without executing the wrapper or project code. Tasks generated at runtime may be missing. Android suggestions read local SDK and AVD files and an already running local ADB service. Agent specs cover command-line arguments. Their interactive prompts are controlled by the respective programs.

### Native command completion

All 71 built-in specs are enabled by default. Try `docker compose up --`, `python -m pip install --`, `rg --color=` or `sc.exe config Example start= `. Select a subset with `BuiltInSpecs = @('git','cmake')` or restore all with `@('*')`. Custom v1 JSON accepts `aliases`, `positionals`, `global`, `repeatable` and `excludes`. See `src/SuperPwsh/Specs` in the source tree.

Interactive sessions query Git branches and remotes, SSH hosts, processes, services, scheduled tasks, WSL, CMake, npm, pnpm, Bun and Docker on demand. For example, `npm run ` reads script names from the nearest package.json. File changes refresh the cache. Process names expire after two seconds, services and tasks after 30 seconds. Setting `NativeAdapters` replaces the defaults.

Help parsing and local scripts are opt-in. Only enable executables and scripts you trust.

```powershell
Set-SuperPwshOption @{
    NativeHelpCommands = @('ninja','cmake','uv')
    NativeCompletionTimeoutMs = 1500
}
Get-SuperPwshNativeAdapter | Where-Object Enabled
Clear-SuperPwshCompletionCache
```

Help parsing tries `--help`, `-h`, then `/?` and follows only listed subcommands. Cache keys include the executable path, modification time and subcommand. Some tools interpret these arguments differently. Unrecognized output leaves static suggestions intact. Set `NativeCompletionScripts = @{ kubectl = "$HOME/.pwsh/completions/__kubectl.ps1" }` for a script that registers a native completer. It runs with your user privileges in a private pwsh and overrides a built-in adapter of the same name. Use distinct extensionless names for scripts and help. Clear the cache to retry after a timeout or load failure.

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
.\tests\Test-NativeValues.ps1
.\tests\Test-Help.ps1
.\tests\Test-Mobile.ps1
$server = (Join-Path (Get-Module -ListAvailable SuperPwsh | Select-Object -First 1).ModuleBase 'PSES/PowerShellEditorServices/Start-EditorServices.ps1')
.\tests\Test-Language.ps1 -ServerScript $server -AssemblyPath .\bin\Release\SuperPwsh\SuperPwsh.dll
.\tests\Test-WindowsTerminal.ps1 -ModulePath (Get-Module -ListAvailable SuperPwsh | Select-Object -First 1).Path
```

## Releases

Set the module manifest and project versions to the same `X.Y.Z` and commit. Create an annotated tag with `git tag -a vX.Y.Z -m "Release notes"` and push it with `git push origin vX.Y.Z`. GitHub Actions checks both versions, builds and tests the module, then publishes the tag notes, Windows ZIP and SHA-256 checksum on GitHub Releases.

See [third-party notices](THIRD-PARTY-NOTICES.md) for upstream code and dependencies.
