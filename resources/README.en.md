# SuperPwsh

[简体中文](../README.md) · Windows Terminal · PowerShell 7.6+

SuperPwsh adds inline completion, parameter help and diagnostics to your existing prompt. Type `Get-ChildItem -Re`, press `↓` to preview a parameter and `Tab` to insert it. Press `Enter` when you are ready to run the command.

![Parameter completion and signature help](assets/completion.png)

## Install

Run this in PowerShell 7.6 or newer on Windows. No administrator privileges or .NET SDK are required.

```powershell
Invoke-RestMethod https://raw.githubusercontent.com/NTS-Official/super-pwsh/master/resources/Install.ps1 | Invoke-Expression
```

This runs the [installer](https://github.com/NTS-Official/super-pwsh/blob/master/resources/Install.ps1) directly. It verifies the module and PowerShell Editor Services archives, installs them for your account and updates your PowerShell profile. For manual installation, download the ZIP and checksum from [Releases](https://github.com/NTS-Official/super-pwsh/releases/latest), verify the archive with `Get-FileHash`, extract it and run `.\Install.ps1`.

Open a new PowerShell tab and run `Get-SuperPwshStatus`. Look for `Enabled` set to `True`. The language service starts in the background as you edit.

After installation, the optional Microsoft Defender prompt defaults to **No**. Choosing **Yes** requires administrator approval and excludes the module folder, including PSES and future files. Use `-SkipDefenderPrompt` to skip it. Uninstalling leaves existing exclusions in place.

## Everyday shortcuts

| Task | Keys |
| --- | --- |
| Preview a candidate or cancel the preview | `↓`, arrow keys, then `Esc` to go back |
| Expand help or preview a code action | `F1` or `F2` |
| Read command help, search by command prefix or inspect a module | `Shift+F1`, `F9` or `Shift+F9` |
| Preview expanded aliases or generate comment-based help for a function | `Shift+F2` or `Ctrl+F2` |
| Find a previous command | `Ctrl+R` |
| Accept a gray history suggestion at the end of the line | `→` for the whole suggestion or `Ctrl+→` for one word |
| Insert a line break or toggle the shortcut bar | `Ctrl+J` or `Ctrl+\` |

The first interactive session creates [`~/.config/super-pwsh.yml`](examples/super-pwsh.yml) with comments in Chinese. Set `panel.maxRows` to `5` for a shorter menu, validate the YAML with `Test-SuperPwshConfiguration`, then run `Set-SuperPwshOption -Path (Get-SuperPwshStatus).ConfigPath`. To choose another YAML file, set `$global:SuperPwshConfigPath` before the managed block in `$PROFILE`. Only use trusted startup scripts. See the [configuration guide](../docs/configurations.md) for defaults and examples.

Try `cl /analyze:qu`, `clang-cl /clang:-std=c++2` or `i686-w64-mingw32-g++ -Xlinker --subsystem=wi`. Keep the relevant compiler and linker definitions enabled when filtering `completion.builtInSpecs`. Static completion does not invoke the compiler.

Under `lsp`, set `formatTabSize: 2` for two-space indentation or `formatInsertSpaces: false` for tabs (`Shift+F8`). Use `blockCommentHelp: false` for line comments (`Ctrl+F2`) and `renameParameterAlias: true` to ask PSES to keep an old parameter name as an alias (`F3`). Review each edit before accepting it.

Try `Set-SuperPwshOption @{ MaxRows = 5 }` for a session-only change. Use `Set-SuperPwshOption -Reset` to restore the defaults. Switch back to your previous line reader with `Disable-SuperPwsh` and return with `Enable-SuperPwsh`.

To uninstall, close tabs using SuperPwsh and run `pwsh -NoProfile -File .\Uninstall.ps1` from the extracted package or the directory where you saved the [uninstaller](https://raw.githubusercontent.com/NTS-Official/super-pwsh/master/resources/Uninstall.ps1).

## Guides in Chinese

- [Installation and troubleshooting](../docs/installation.md) · [Editing and shortcuts](../docs/editor.md) · [Configuration reference](../docs/configurations.md)
- [Command completion](../docs/completion.md) · [Custom CLI definitions](../docs/specs.md) · [Language services](../docs/language.md)
- [Source guide](../docs/architecture.md) · [Build, test and release](../docs/development.md) · [Licenses](../licenses/overview.md)
