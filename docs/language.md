# 语言服务与代码操作

[返回首页](../README.md) · [快捷键](editor.md) · [配置项](configurations.md) · [安装排错](installation.md)

## 在命令行里查看帮助

输入 `Get-Date | Select-Object -`，查看管道后命令的参数。移动光标可以更新参数签名，按 `F1` 展开说明。选中候选后，面板优先显示该候选的文档。输入 `if (` 可以看到语法诊断，按 `Enter` 继续写下一行。

![展开帮助时显示参数签名和光标处的说明](../resources/assets/tooltip.png)

PowerShell 本地解析器提供语法颜色和解析错误。当前会话能找到的命令默认显示为绿色，找不到的显示为红色。临时定义的函数、别名和变量由本地补全器处理。

PowerShell Editor Services（PSES）在独立的本地 `pwsh` 进程中通过语言服务器协议（LSP）分析输入，补充语义颜色、文档、签名、诊断和代码操作。它不会载入当前会话的临时定义或执行你的启动配置。切换文件系统目录后，下一次请求会按需重启服务。

| 需要调整的行为 | 设置 |
| --- | --- |
| 延迟显示帮助 | `Set-SuperPwshOption @{ HoverDelay = 400 }`，默认延迟为 0 毫秒 |
| 需要时才看签名 | 关闭 `AutoSignatureHelp`，用 `F1` 展开 |
| 隐藏诊断末尾的文字，保留下划线和面板 | 关闭 `InlineDiagnostics`。关闭 `Diagnostics` 会同时隐藏诊断 |
| 只隐藏光标处同一符号的其他出现位置 | 关闭 `DocumentHighlights`。语义颜色由 `SemanticHighlighting` 单独控制 |

行内提示不会进入命令、选区或历史。空间不足时会为光标让位。`InlayHints` 需要服务器提供参数名或类型提示，`InlineValues` 还需要调试暂停帧。普通命令行会话没有调试暂停帧。

## 查命令、模块和详细帮助

输入 `Get-Item . | Get-Date -Format y`，把光标留在末尾。按 `Shift+F1` 可逐行阅读 `Get-Date` 的帮助。选中 `Get-Item` 再按同一组合键，就能查看前一个命令。帮助正文和语言取决于 PSES 所用的 PowerShell 及本机安装的帮助文件。

输入 `Get-Dat` 按 `F9`，可以按前缀查命令，查看每个结果所属的模块和版本。输入完整命令 `Get-Date` 按 `Shift+F9`，可以查看所属模块的作者、版本和路径。也可以直接选中模块名，比如 `Import-Module Microsoft.PowerShell.Utility` 中的 `Microsoft.PowerShell.Utility`，再按 `Shift+F9`。

这三个面板只读，按方向键浏览，`PageUp` / `PageDown` 翻页，`Home` / `End` 跳到首尾，`Esc` 退出。查询只在按键时发出，不会执行输入里的命令或打开返回的链接。

## 修复与重构

输入 `gci`，按 `F2` 或 `Ctrl+.`。如果服务返回把别名展开为完整命令的修复，方向键可以预览替换后的命令。按 `Enter` 或 `Tab` 接受，按 `Esc` 取消。应用后用 `Ctrl+Z` 撤销。即使配置了确认后直接执行，接受代码操作也只会改动当前输入。

快捷修复参考当前行或选区内的诊断。菜单还会根据输入提供本地重构。

| 可以试的输入 | 如何操作 |
| --- | --- |
| `Write-Output 'hello'` | 光标放在字符串里按 `F2`，在保持字符串值不变的前提下转换引号 |
| `Get-ChildItem -Path . -Filter '*.ps1'` | 按 `F2`，把成对的命名参数提取到 `$commandParams`，用 `@commandParams` 传参 |

提取参数适用于单条命令和至少两组不重复的命名常量参数。管道、注释、重定向、需要求值的复杂表达式等会使这项操作不可用。应用前请留意预览中生成的变量名。

**展开别名**　输入 `gci | select -First 1`，按 `Shift+F2` 预览 `Get-ChildItem | Select-Object -First 1`。有选区时，PSES 把选中文字当成独立的 PowerShell 片段处理。仅当前会话定义的别名在独立服务里不可见。

**生成注释帮助**　输入 `function Get-Greeting { param($Name) $Name }`，光标放在函数内按 `Ctrl+F2`。编辑器会在函数上方预览包含 `.SYNOPSIS` 和 `.PARAMETER Name` 的帮助模板。函数需要从独立一行开始，可以有缩进。已有 PowerShell 能识别的注释帮助时，会保留原文。

**格式化**　按 `Shift+F8` 格式化选区，没有选区时处理整段输入。选区外的内容保持原样。若服务没有返回可应用的改动，输入保持不变。

**重命名**　输入 `$before = 1; $before + 2`，将光标放到变量名上，按 `F3`，输入 `after`，按一次 `Enter` 预览，再确认应用。PSES 会在你输入新名字时检查目标。光标位于 `Get-Date` 这类内置命令时，会提示此处无法重命名。新名字省略 `$`，首字符用字母或下划线，后续可用字母、数字、下划线或连字符，最多 128 个字符。重命名只接受针对当前输入的修改，不会写入工程文件。

### 调整代码操作

下面的设置只影响当前会话。想长期使用，可把[配置手册](configurations.md#语言服务和提示)中的对应字段写进 YAML 的 `lsp` 段。

```powershell
Set-SuperPwshOption @{
    FormatTabSize = 2
    FormatInsertSpaces = $true
    BlockCommentHelp = $false
    RenameParameterAlias = $true
}
```

- 按 `Shift+F8` 试着格式化 `if($true){'ok'}`。整段、选区和 `F2` 菜单里的格式化都使用同一套缩进。需要制表符时把 `FormatInsertSpaces` 设为 `$false`。
- 在没有帮助的函数里按 `Ctrl+F2`，每行帮助以 `#` 开头。默认使用 `<# … #>`。
- 输入 `function Get-Test { param($Name) $Name }`，把光标放在参数声明上，按 `F3` 改名为 `Other`。启用 `RenameParameterAlias` 后，支持该设置的 PSES 会预览 `[Alias('Name')]$Other`，旧调用仍可用 `-Name`。确认前检查别名是否与其他参数冲突。

## 查定义、引用和符号

在一段多行输入中定义函数并调用它，把光标放到调用处试用以下按键。结果取决于服务器支持的功能和当前上下文。

| 按键 | 结果 |
| --- | --- |
| `F12` | 查找定义。只有一个当前输入内的结果时直接移动光标 |
| `Shift+F12` | 列出引用，包括声明位置 |
| `F4` | 查看当前输入中的符号 |
| `Shift+F4` | 以选中文字查询工作区符号。没有选区时发送空查询，可在空行使用 |
| `F6` | 浏览可折叠范围，确认后选中该段文字 |
| `F7` | 查看代码透镜标题和位置，确认可定位到输入内的位置，不执行透镜附带的命令 |

首次明确查询工作区符号时，服务可能重启并为当前文件系统目录建立索引。建议先进入要查的项目目录。普通输入默认只分析打开的文档。

`Shift+F4` 搜索时还会在当前目录补查最多 32 个不超过 64 KiB 的 `.psd1` 文件，只读取顶层哈希表中的常量键名。比如选中 `ModuleVersion` 再搜索，就能看到匹配的清单路径和行列。此补查不进入子目录，不执行文件，也不会显示键值。

用方向键切换结果，`Enter` 或 `Tab` 跳到当前输入内的位置，`Esc` 退出。外部文件只显示路径和位置，不会自动打开文件。导航面板中的行列从 1 开始计数。

## 关闭和重新启用语言服务

`Set-SuperPwshOption @{ LanguageServerEnabled = $false }` 会停止当前 PSES 进程。仍可使用本地解析、历史、命令补全和 `F2` 中的本地重构。重命名、导航和服务器格式化需要 PSES。设为 `$true` 后，下次编辑时会按需启动。

## 服务没有响应

```powershell
Get-SuperPwshStatus | Format-List Enabled, LanguageServer, LanguageServerDisplay, LanguageServerPowerShellVersion, ServerScript
```

| `LanguageServer` | 下一步 |
| --- | --- |
| `Disabled` | 已通过配置关闭，先打开 `LanguageServerEnabled` 再试。直接重启会报错 |
| `Stopped` | 首次编辑非空命令后再查看 |
| `Starting` | 等待后台初始化，期间可继续输入 |
| `Ready` | 服务可用。某项功能没有结果时，换一段适用的输入或检查[功能开关](configurations.md#语言服务和提示) |
| `Unavailable` | 用 `Test-Path -LiteralPath (Get-SuperPwshStatus).ServerScript` 检查服务文件，缺失时按[安装说明](installation.md)修复 |
| `Failed` | 查看状态附带的原因，运行 `Restart-SuperPwshLanguageServer` 后重新输入 |

脚本判断状态时使用 `LanguageServer`，错误状态可能带有括号和详情。`LanguageServerDisplay` 是随界面语言变化的显示文字。`LanguageServerPowerShellVersion` 是运行 PSES 的 PowerShell 版本，服务未启动或尚未返回版本时为空。超过 65,536 个 UTF-16 代码单元的输入会跳过语言分析和代码操作。
